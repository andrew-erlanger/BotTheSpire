using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;

namespace BotTheSpire.PureCs.Tests;

/// <summary>
/// Fast static cross-version Harmony &amp; Reflection ABI verifier powered purely by
/// <see cref="PEReader"/> and <see cref="MetadataReader"/> (zero Godot runtime, zero extra NuGet deps).
/// Inspects compiled <c>BotTheSpire.dll</c> IL bytecode directly — zero duplicate patch registry to drift —
/// and verifies every Harmony patch target, overload, hook parameter binding, and static reflection lookup
/// against the paired <c>sts2.publicized.dll</c> (+ <c>GodotSharp.dll</c>).
/// </summary>
public static class HarmonyAbiAudit
{
    public sealed record HarmonyAbiResult(
        string Label,
        string ModDllPath,
        string Sts2DllPath,
        int HarmonyPatchCount,
        int StaticReflectionCount,
        int DynamicReflectionCount,
        int UnresolvedPatchCallCount,
        double ElapsedMs,
        List<string> Findings,
        List<string> DynamicSites);

    public sealed record MultiVersionReport(
        List<HarmonyAbiResult> Results,
        int TotalFindings,
        double TotalElapsedMs)
    {
        public bool IsClean => TotalFindings == 0 && Results.Count > 0;
    }

    public static int RunCli(string[] args)
    {
        string? refsRoot = null;
        string? distRoot = null;
        bool includeWorkshop = true;
        bool verbose = false;
        int minPatches = 40;
        var explicitPairs = new List<(string Label, string ModDll, string Sts2Dll)>();

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--refs" when i + 1 < args.Length:
                    refsRoot = args[++i];
                    break;
                case "--dist" when i + 1 < args.Length:
                    distRoot = args[++i];
                    break;
                case "--pair" when i + 2 < args.Length:
                    string mod = args[++i];
                    string sts2 = args[++i];
                    explicitPairs.Add((Path.GetFileName(Path.GetDirectoryName(mod) ?? mod), mod, sts2));
                    break;
                case "--no-workshop":
                    includeWorkshop = false;
                    break;
                case "--verbose":
                    verbose = true;
                    break;
                case "--min-patches" when i + 1 < args.Length && int.TryParse(args[++i], out int mp):
                    minPatches = Math.Max(0, mp);
                    break;
                default:
                    Console.Error.WriteLine($"Unknown option for --audit-harmony-abi: {args[i]}");
                    Console.Error.WriteLine("Usage: --audit-harmony-abi [--refs <sts2-refs-dir>] [--dist <mod-dist-dir>] [--no-workshop] [--verbose] [--min-patches N]");
                    Console.Error.WriteLine("       --audit-harmony-abi --pair <mod.dll> <sts2.publicized.dll> [--pair ...]");
                    return 2;
            }
        }

        MultiVersionReport report;
        if (explicitPairs.Count > 0)
        {
            report = AuditPairs(explicitPairs, minPatches);
        }
        else
        {
            string? resolvedRefs = refsRoot ?? TryResolveRefsRoot();
            string? resolvedDist = distRoot ?? TryResolveDistRoot();
            if (resolvedRefs == null || !Directory.Exists(resolvedRefs))
            {
                Console.Error.WriteLine("=== HARMONY ABI AUDIT: FAILED (missing .local/sts2-refs directory; pass --refs <dir>) ===");
                return 1;
            }
            if (resolvedDist == null || !Directory.Exists(resolvedDist))
            {
                Console.Error.WriteLine("=== HARMONY ABI AUDIT: FAILED (missing mod/BotTheSpire/dist directory; pass --dist <dir>) ===");
                return 1;
            }

            report = AuditStandardTargets(resolvedDist, resolvedRefs, includeWorkshop, minPatches);
        }

        PrintReport(report, verbose);
        return report.IsClean ? 0 : 1;
    }

    /// <summary>
    /// Invoked automatically inside <c>--audit-il</c>. Checks each provided Workshop DLL against its
    /// matching <c>refs-v011{1,4,5}/sts2.publicized.dll</c> whenever <c>.local/sts2-refs</c> is reachable.
    /// Returns 0 when clean (or when refs are genuinely absent in an unmounted container), 1 on any ABI violation.
    /// </summary>
    public static int RunForWorkshopAudit(string[] workshopDllPaths)
    {
        string? refsRoot = TryResolveRefsRoot();
        if (refsRoot == null)
        {
            Console.WriteLine("[HARMONY ABI] SKIP (.local/sts2-refs not reachable in this environment; run --audit-harmony-abi --refs <dir>).");
            return 0;
        }

        var pairs = new List<(string Label, string ModDll, string Sts2Dll)>();
        foreach (string dll in workshopDllPaths)
        {
            string? tag = InferVersionTag(dll);
            if (tag == null) continue;
            string sts2 = Path.Combine(refsRoot, $"refs-{tag}", "sts2.publicized.dll");
            if (!File.Exists(sts2)) continue;
            pairs.Add((Path.GetFileName(Path.GetDirectoryName(dll) ?? dll), dll, sts2));
        }

        if (pairs.Count == 0)
        {
            Console.WriteLine("[HARMONY ABI] SKIP (no matching refs-v011{1,4,5}/sts2.publicized.dll pairs matched Workshop DLLs).");
            return 0;
        }

        var report = AuditPairs(pairs, minHarmonyPatches: 40);
        PrintReport(report, verbose: false);
        return report.IsClean ? 0 : 1;
    }

    public static MultiVersionReport AuditStandardTargets(
        string distRoot,
        string refsRoot,
        bool includeWorkshop = true,
        int minHarmonyPatches = 40)
    {
        var specs = new List<(string Label, string ModSubdir, string RefTag)>
        {
            ("BotTheSpire-v0111", "BotTheSpire-v0111", "v0111"),
            ("BotTheSpire-v0114", "BotTheSpire-v0114", "v0114"),
            ("BotTheSpire-v0115", "BotTheSpire-v0115", "v0115"),
        };
        if (includeWorkshop)
        {
            specs.Add(("BotTheSpire-Workshop-v0111", "BotTheSpire-Workshop-v0111", "v0111"));
            specs.Add(("BotTheSpire-Workshop-v0114", "BotTheSpire-Workshop-v0114", "v0114"));
            specs.Add(("BotTheSpire-Workshop-v0115", "BotTheSpire-Workshop-v0115", "v0115"));
        }

        var pairs = new List<(string Label, string ModDll, string Sts2Dll)>();
        var missingFindings = new List<HarmonyAbiResult>();
        foreach (var (label, modSubdir, refTag) in specs)
        {
            string modDll = Path.Combine(distRoot, modSubdir, "BotTheSpire.dll");
            string sts2Dll = Path.Combine(refsRoot, $"refs-{refTag}", "sts2.publicized.dll");
            if (!File.Exists(modDll) || !File.Exists(sts2Dll))
            {
                var errs = new List<string>();
                if (!File.Exists(modDll)) errs.Add($"Missing built mod DLL: {modDll}");
                if (!File.Exists(sts2Dll)) errs.Add($"Missing STS2 reference DLL: {sts2Dll}");
                missingFindings.Add(new HarmonyAbiResult(label, modDll, sts2Dll, 0, 0, 0, 0, 0, errs, new()));
                continue;
            }
            pairs.Add((label, modDll, sts2Dll));
        }

        var report = AuditPairs(pairs, minHarmonyPatches);
        if (missingFindings.Count > 0)
        {
            var all = new List<HarmonyAbiResult>(missingFindings);
            all.AddRange(report.Results);
            return new MultiVersionReport(all, report.TotalFindings + missingFindings.Sum(r => r.Findings.Count), report.TotalElapsedMs);
        }
        return report;
    }

    public static MultiVersionReport AuditPairs(
        IReadOnlyList<(string Label, string ModDll, string Sts2Dll)> pairs,
        int minHarmonyPatches = 40)
    {
        var swTotal = Stopwatch.StartNew();
        var results = new List<HarmonyAbiResult>(pairs.Count);
        int totalFindings = 0;

        // Group by sts2DllPath so Standard + Workshop DLLs share a single parsed sts2.publicized.dll + GodotSharp.dll index!
        foreach (var group in pairs.GroupBy(p => Path.GetFullPath(p.Sts2Dll), StringComparer.Ordinal))
        {
            string sts2Dll = group.Key;
            var extraDllPaths = new List<string>();
            string? refDir = Path.GetDirectoryName(sts2Dll);
            if (refDir != null)
            {
                foreach (string sibling in new[] { "GodotSharp.dll", "0Harmony.dll" })
                {
                    string p = Path.Combine(refDir, sibling);
                    if (File.Exists(p)) extraDllPaths.Add(p);
                }
            }

            using var sharedIndex = new MetadataIndex();
            var targetAsm = sharedIndex.LoadAssembly(sts2Dll, isMod: false);
            foreach (string extra in extraDllPaths)
                sharedIndex.LoadAssembly(extra, isMod: false);
            sharedIndex.FinalizeIndexes();

            foreach (var (label, modDll, _) in group)
            {
                var res = AuditSingleAssemblyWithSharedRefs(label, modDll, sharedIndex, targetAsm, minHarmonyPatches);
                results.Add(res);
                totalFindings += res.Findings.Count;
            }
        }

        swTotal.Stop();
        return new MultiVersionReport(results, totalFindings, swTotal.Elapsed.TotalMilliseconds);
    }

    public static HarmonyAbiResult AuditSingleAssembly(
        string label,
        string modDllPath,
        string targetDllPath,
        IReadOnlyList<string>? extraRefDllPaths = null,
        int minHarmonyPatches = 1)
    {
        using var index = new MetadataIndex();
        var targetAsm = index.LoadAssembly(targetDllPath, isMod: false);
        if (extraRefDllPaths != null)
        {
            foreach (string extra in extraRefDllPaths)
            {
                if (File.Exists(extra))
                    index.LoadAssembly(extra, isMod: false);
            }
        }
        index.FinalizeIndexes();
        return AuditSingleAssemblyWithSharedRefs(label, modDllPath, index, targetAsm, minHarmonyPatches);
    }

    private static HarmonyAbiResult AuditSingleAssemblyWithSharedRefs(
        string label,
        string modDllPath,
        MetadataIndex refIndex,
        LoadedAssembly targetAsm,
        int minHarmonyPatches)
    {
        var sw = Stopwatch.StartNew();
        var findings = new List<string>();
        var dynamicSites = new List<string>();

        using var modAsm = new LoadedAssembly(modDllPath, isMod: true);
        var overlayIndex = refIndex.CreateWithModOverlay(modAsm);
        var analyzer = new IlAnalyzer(overlayIndex, modAsm, targetAsm);
        analyzer.Analyze(findings, dynamicSites);

        if (minHarmonyPatches > 0 && analyzer.HarmonyPatchCount < minHarmonyPatches)
        {
            findings.Add($"Non-vacuous guard failed: expected >= {minHarmonyPatches} Harmony patches in {label}, discovered {analyzer.HarmonyPatchCount}.");
        }

        sw.Stop();
        return new HarmonyAbiResult(
            label,
            modDllPath,
            targetAsm.Path,
            analyzer.HarmonyPatchCount,
            analyzer.StaticReflectionCount,
            dynamicSites.Count,
            analyzer.UnresolvedPatchCallCount,
            sw.Elapsed.TotalMilliseconds,
            findings,
            dynamicSites);
    }

    public static void PrintReport(MultiVersionReport report, bool verbose = false)
    {
        foreach (var r in report.Results)
        {
            Console.WriteLine(
                $"[HARMONY ABI] {r.Label}: patches={r.HarmonyPatchCount}, static_refl={r.StaticReflectionCount}, " +
                $"dynamic_refl={r.DynamicReflectionCount}, unresolved_patch_calls={r.UnresolvedPatchCallCount}, " +
                $"violations={r.Findings.Count}, {r.ElapsedMs:F1} ms");
            if (verbose)
            {
                foreach (string d in r.DynamicSites)
                    Console.WriteLine($"  [dyn] {d}");
            }
            foreach (string f in r.Findings)
                Console.WriteLine($"  !! {f}");
        }
        Console.WriteLine(report.IsClean
            ? $"=== HARMONY ABI AUDIT: CLEAN ({report.Results.Count} targets, 0 violations, {report.TotalElapsedMs:F1} ms) ==="
            : $"=== HARMONY ABI AUDIT: FAILED ({report.TotalFindings} violations across {report.Results.Count} targets, {report.TotalElapsedMs:F1} ms) ===");
    }

    public static string? TryResolveRefsRoot()
    {
        string? env = Environment.GetEnvironmentVariable("STS2_REFS_ROOT");
        if (!string.IsNullOrWhiteSpace(env) && HasAllThreeRefs(env))
            return Path.GetFullPath(env);

        foreach (string probe in new[] { "/refs", "/work/.local/sts2-refs" })
        {
            if (HasAllThreeRefs(probe)) return probe;
        }

        foreach (string start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var dir = new DirectoryInfo(start);
            while (dir != null)
            {
                string direct = Path.Combine(dir.FullName, ".local", "sts2-refs");
                if (HasAllThreeRefs(direct)) return direct;

                // Resolve git worktree pointer (.git file containing "gitdir: .../worktrees/...") -> main repo root.
                string gitEntry = Path.Combine(dir.FullName, ".git");
                if (File.Exists(gitEntry))
                {
                    string? mainRoot = TryResolveMainRepoFromGitFile(gitEntry);
                    if (mainRoot != null)
                    {
                        string mainRefs = Path.Combine(mainRoot, ".local", "sts2-refs");
                        if (HasAllThreeRefs(mainRefs)) return mainRefs;
                    }
                }
                dir = dir.Parent;
            }
        }
        return null;
    }

    public static string? TryResolveDistRoot()
    {
        foreach (string start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var dir = new DirectoryInfo(start);
            while (dir != null)
            {
                string cand = Path.Combine(dir.FullName, "mod", "BotTheSpire", "dist");
                if (Directory.Exists(cand)) return cand;
                dir = dir.Parent;
            }
        }
        return null;
    }

    private static bool HasAllThreeRefs(string root) =>
        File.Exists(Path.Combine(root, "refs-v0111", "sts2.publicized.dll"))
        && File.Exists(Path.Combine(root, "refs-v0114", "sts2.publicized.dll"))
        && File.Exists(Path.Combine(root, "refs-v0115", "sts2.publicized.dll"));

    private static string? TryResolveMainRepoFromGitFile(string gitFile)
    {
        try
        {
            string line = File.ReadAllText(gitFile).Trim();
            if (!line.StartsWith("gitdir:", StringComparison.Ordinal)) return null;
            string gitDir = line.Substring("gitdir:".Length).Trim();
            if (!Path.IsPathRooted(gitDir))
                gitDir = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(gitFile)!, gitDir));
            string commonFile = Path.Combine(gitDir, "commondir");
            if (File.Exists(commonFile))
            {
                string common = File.ReadAllText(commonFile).Trim();
                if (!Path.IsPathRooted(common))
                    common = Path.GetFullPath(Path.Combine(gitDir, common));
                return Directory.GetParent(common)?.FullName;
            }
            // Typical path: <main>/.git/worktrees/<name>
            var d = new DirectoryInfo(gitDir);
            if (d.Parent?.Name == "worktrees" && d.Parent.Parent?.Name == ".git")
                return d.Parent.Parent.Parent?.FullName;
        }
        catch { }
        return null;
    }

    private static string? InferVersionTag(string dllPath)
    {
        string normalized = dllPath.Replace('\\', '/');
        if (normalized.Contains("v0111", StringComparison.OrdinalIgnoreCase)) return "v0111";
        if (normalized.Contains("v0114", StringComparison.OrdinalIgnoreCase)) return "v0114";
        if (normalized.Contains("v0115", StringComparison.OrdinalIgnoreCase)) return "v0115";
        return null;
    }

    // =========================================================================
    // Metadata model (zero runtime assembly loading; pure ECMA-335 PEReader)
    // =========================================================================

    private sealed class LoadedAssembly : IDisposable
    {
        public string Path { get; }
        public string SimpleName { get; }
        public bool IsMod { get; }
        public FileStream Stream { get; }
        public PEReader Pe { get; }
        public MetadataReader Mr { get; }
        public Dictionary<TypeDefinitionHandle, TypeModel> TypesByHandle { get; } = new();

        public LoadedAssembly(string path, bool isMod)
        {
            Path = path;
            IsMod = isMod;
            Stream = File.OpenRead(path);
            Pe = new PEReader(Stream);
            Mr = Pe.GetMetadataReader();
            SimpleName = Mr.IsAssembly ? Mr.GetString(Mr.GetAssemblyDefinition().Name) : System.IO.Path.GetFileNameWithoutExtension(path);
        }

        public void Dispose()
        {
            Pe.Dispose();
            Stream.Dispose();
        }
    }

    private sealed record TypeSig(string FullName, bool IsByRef = false, bool IsArray = false, bool IsGenericInstance = false, ImmutableArray<TypeSig> GenericArgs = default)
    {
        public TypeSig StripByRef() => IsByRef ? this with { IsByRef = false } : this;
        public string NormalizedName => StripByRef().ToDisplayString();

        public string ToDisplayString()
        {
            var sb = new StringBuilder();
            if (IsByRef) sb.Append("ref ");
            sb.Append(FullName);
            if (!GenericArgs.IsDefaultOrEmpty)
            {
                sb.Append('<');
                for (int i = 0; i < GenericArgs.Length; i++)
                {
                    if (i > 0) sb.Append(", ");
                    sb.Append(GenericArgs[i].ToDisplayString());
                }
                sb.Append('>');
            }
            if (IsArray) sb.Append("[]");
            return sb.ToString();
        }

        public static readonly TypeSig Void = new("System.Void");
        public static readonly TypeSig Object = new("System.Object");
        public static readonly TypeSig Boolean = new("System.Boolean");
        public static readonly TypeSig String = new("System.String");
        public static readonly TypeSig Int32 = new("System.Int32");
        public static readonly TypeSig Unknown = new("<unknown>");
    }

    private sealed class ParamModel
    {
        public int Sequence { get; init; }
        public string Name { get; init; } = "";
        public TypeSig Type { get; init; } = TypeSig.Unknown;
        public bool IsOut { get; init; }
    }

    private sealed class MethodModel
    {
        public TypeModel DeclaringType { get; init; } = null!;
        public string Name { get; init; } = "";
        public bool IsStatic { get; init; }
        public bool IsVirtual { get; init; }
        public bool IsPublic { get; init; }
        public TypeSig ReturnType { get; init; } = TypeSig.Void;
        public ParamModel[] Parameters { get; init; } = Array.Empty<ParamModel>();
        public int GenericParamCount { get; init; }
        public MethodDefinitionHandle Handle { get; init; }

        public string SignatureKey
        {
            get
            {
                var sb = new StringBuilder();
                sb.Append(Name);
                if (GenericParamCount > 0) sb.Append('`').Append(GenericParamCount);
                sb.Append('(');
                for (int i = 0; i < Parameters.Length; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append(Parameters[i].Type.ToDisplayString());
                }
                sb.Append(')');
                return sb.ToString();
            }
        }

        public string FriendlySignature
        {
            get
            {
                var sb = new StringBuilder();
                sb.Append(DeclaringType.FullName).Append('.').Append(Name).Append('(');
                for (int i = 0; i < Parameters.Length; i++)
                {
                    if (i > 0) sb.Append(", ");
                    sb.Append(Parameters[i].Type.ToDisplayString());
                    if (!string.IsNullOrEmpty(Parameters[i].Name))
                        sb.Append(' ').Append(Parameters[i].Name);
                }
                sb.Append(')');
                return sb.ToString();
            }
        }
    }

    private sealed class FieldModel
    {
        public TypeModel DeclaringType { get; init; } = null!;
        public string Name { get; init; } = "";
        public bool IsStatic { get; init; }
        public TypeSig Type { get; init; } = TypeSig.Unknown;
    }

    private sealed class PropertyModel
    {
        public TypeModel DeclaringType { get; init; } = null!;
        public string Name { get; init; } = "";
        public TypeSig Type { get; init; } = TypeSig.Unknown;
    }

    private sealed class TypeModel
    {
        public LoadedAssembly Assembly { get; init; } = null!;
        public TypeDefinitionHandle Handle { get; init; }
        public string FullName { get; init; } = "";
        public string? BaseTypeName { get; init; }
        public List<string> InterfaceNames { get; } = new();
        public bool IsValueType { get; init; }
        public bool IsInterface { get; init; }
        public List<MethodModel> Methods { get; } = new();
        public List<FieldModel> Fields { get; } = new();
        public List<PropertyModel> Properties { get; } = new();
    }

    private sealed class MetadataIndex : IDisposable
    {
        private readonly List<LoadedAssembly> _assemblies = new();
        private readonly Dictionary<string, TypeModel> _typesByFullName;
        private readonly SigProvider _sigProvider = new();

        public MetadataIndex()
        {
            _typesByFullName = new Dictionary<string, TypeModel>(StringComparer.Ordinal);
        }

        private MetadataIndex(Dictionary<string, TypeModel> baseTypes, LoadedAssembly modAsm)
        {
            _typesByFullName = new Dictionary<string, TypeModel>(baseTypes, StringComparer.Ordinal);
            IndexAssemblyTypes(modAsm, overwrite: false);
            PopulateAssemblyMembers(modAsm);
        }

        public MetadataIndex CreateWithModOverlay(LoadedAssembly modAsm) => new(_typesByFullName, modAsm);

        public LoadedAssembly LoadAssembly(string path, bool isMod)
        {
            var asm = new LoadedAssembly(path, isMod);
            _assemblies.Add(asm);
            return asm;
        }

        public void FinalizeIndexes()
        {
            foreach (var asm in _assemblies)
                IndexAssemblyTypes(asm, overwrite: false);

            foreach (var asm in _assemblies)
                PopulateAssemblyMembers(asm);
        }

        private void IndexAssemblyTypes(LoadedAssembly asm, bool overwrite)
        {
            var mr = asm.Mr;
            foreach (var tdh in mr.TypeDefinitions)
            {
                var td = mr.GetTypeDefinition(tdh);
                string fullName = GetTypeDefFullName(mr, td);
                if (fullName == "<Module>") continue;

                string? baseName = null;
                if (!td.BaseType.IsNil)
                    baseName = GetEntityTypeName(mr, td.BaseType);

                var model = new TypeModel
                {
                    Assembly = asm,
                    Handle = tdh,
                    FullName = fullName,
                    BaseTypeName = baseName,
                    IsValueType = baseName is "System.ValueType" or "System.Enum",
                    IsInterface = (td.Attributes & TypeAttributes.Interface) != 0,
                };

                foreach (var ifaceHandle in td.GetInterfaceImplementations())
                {
                    var iface = mr.GetInterfaceImplementation(ifaceHandle);
                    string? iname = GetEntityTypeName(mr, iface.Interface);
                    if (!string.IsNullOrEmpty(iname)) model.InterfaceNames.Add(iname);
                }

                asm.TypesByHandle[tdh] = model;
                if (overwrite) _typesByFullName[fullName] = model;
                else _typesByFullName.TryAdd(fullName, model);
            }
        }

        private void PopulateAssemblyMembers(LoadedAssembly asm)
        {
            var mr = asm.Mr;
            foreach (var (tdh, model) in asm.TypesByHandle)
            {
                var td = mr.GetTypeDefinition(tdh);

                foreach (var fdh in td.GetFields())
                {
                    var fd = mr.GetFieldDefinition(fdh);
                    model.Fields.Add(new FieldModel
                    {
                        DeclaringType = model,
                        Name = mr.GetString(fd.Name),
                        IsStatic = (fd.Attributes & FieldAttributes.Static) != 0,
                        Type = fd.DecodeSignature(_sigProvider, mr),
                    });
                }

                foreach (var pdh in td.GetProperties())
                {
                    var pd = mr.GetPropertyDefinition(pdh);
                    var ps = pd.DecodeSignature(_sigProvider, mr);
                    model.Properties.Add(new PropertyModel
                    {
                        DeclaringType = model,
                        Name = mr.GetString(pd.Name),
                        Type = ps.ReturnType,
                    });
                }

                foreach (var mdh in td.GetMethods())
                {
                    var md = mr.GetMethodDefinition(mdh);
                    var sig = md.DecodeSignature(_sigProvider, mr);
                    var paramNames = new Dictionary<int, (string Name, bool IsOut)>();
                    foreach (var ph in md.GetParameters())
                    {
                        var p = mr.GetParameter(ph);
                        paramNames[p.SequenceNumber] = (mr.GetString(p.Name), (p.Attributes & ParameterAttributes.Out) != 0);
                    }

                    var parms = new ParamModel[sig.ParameterTypes.Length];
                    for (int i = 0; i < sig.ParameterTypes.Length; i++)
                    {
                        paramNames.TryGetValue(i + 1, out var info);
                        parms[i] = new ParamModel
                        {
                            Sequence = i + 1,
                            Name = info.Name ?? "",
                            Type = sig.ParameterTypes[i],
                            IsOut = info.IsOut,
                        };
                    }

                    model.Methods.Add(new MethodModel
                    {
                        DeclaringType = model,
                        Name = mr.GetString(md.Name),
                        IsStatic = (md.Attributes & MethodAttributes.Static) != 0,
                        IsVirtual = (md.Attributes & MethodAttributes.Virtual) != 0,
                        IsPublic = (md.Attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.Public,
                        ReturnType = sig.ReturnType,
                        Parameters = parms,
                        GenericParamCount = sig.GenericParameterCount,
                        Handle = mdh,
                    });
                }
            }
        }

        public TypeModel? FindType(string fullName) =>
            _typesByFullName.TryGetValue(StripGenericAritySuffixIfNeeded(fullName), out var t)
                ? t
                : (_typesByFullName.TryGetValue(fullName, out var exact) ? exact : null);

        private static string StripGenericAritySuffixIfNeeded(string s) => s;

        public IEnumerable<TypeModel> WalkHierarchy(TypeModel start)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            TypeModel? cur = start;
            while (cur != null && seen.Add(cur.FullName))
            {
                yield return cur;
                cur = cur.BaseTypeName != null ? FindType(cur.BaseTypeName) : null;
            }
        }

        public FieldModel? FindField(TypeModel start, string name)
        {
            foreach (var t in WalkHierarchy(start))
            {
                var f = t.Fields.FirstOrDefault(x => x.Name == name);
                if (f != null) return f;
            }
            return null;
        }

        public PropertyModel? FindProperty(TypeModel start, string name)
        {
            foreach (var t in WalkHierarchy(start))
            {
                var p = t.Properties.FirstOrDefault(x => x.Name == name);
                if (p != null) return p;
            }
            return null;
        }

        public List<MethodModel> FindMethods(TypeModel start, string name, TypeSig[]? explicitParamTypes)
        {
            // Match AccessTools.Method semantics: walk declaring type -> base types, deduplicating virtual overrides
            // with the same signature key so an override isn't falsely treated as an overload ambiguity.
            var seenSigs = new HashSet<string>(StringComparer.Ordinal);
            var matches = new List<MethodModel>();

            foreach (var t in WalkHierarchy(start))
            {
                foreach (var m in t.Methods)
                {
                    if (m.Name != name) continue;
                    if (explicitParamTypes != null && !ParamListsMatch(m.Parameters, explicitParamTypes))
                        continue;
                    if (seenSigs.Add(m.SignatureKey))
                        matches.Add(m);
                }
            }
            return matches;
        }

        public bool IsAssignable(TypeSig source, TypeSig target)
        {
            TypeSig src = source.StripByRef();
            TypeSig dst = target.StripByRef();

            if (dst.FullName == "System.Object" && dst.GenericArgs.IsDefaultOrEmpty && !dst.IsArray)
                return true;
            if (src.FullName == "<unknown>" || dst.FullName == "<unknown>")
                return true;
            if (TypesEqual(src, dst))
                return true;
            if (src.FullName == "System.Object")
                return false;

            // Generic parameter fallback (uninstantiated generics in target signatures).
            if (src.FullName.StartsWith("!") || dst.FullName.StartsWith("!"))
                return true;

            // Nullable<T> unwrapping compatibility if Harmony passes boxed/value T or Nullable<T>.
            if (dst.FullName == "System.Nullable`1" && !dst.GenericArgs.IsDefaultOrEmpty && TypesEqual(src, dst.GenericArgs[0]))
                return true;

            // Walk inheritance & implemented interfaces using our loaded metadata.
            TypeModel? srcModel = FindType(src.FullName);
            if (srcModel != null)
            {
                var visited = new HashSet<string>(StringComparer.Ordinal);
                var queue = new Queue<TypeModel>();
                queue.Enqueue(srcModel);
                while (queue.Count > 0)
                {
                    var cur = queue.Dequeue();
                    if (!visited.Add(cur.FullName)) continue;
                    if (cur.FullName == dst.FullName)
                    {
                        // If both are generic instances, check generic arg names too.
                        if (!dst.GenericArgs.IsDefaultOrEmpty && !src.GenericArgs.IsDefaultOrEmpty && cur.FullName == src.FullName)
                            return GenericArgsEqual(src.GenericArgs, dst.GenericArgs);
                        return true;
                    }
                    if (cur.BaseTypeName != null)
                    {
                        var bt = FindType(cur.BaseTypeName);
                        if (bt != null) queue.Enqueue(bt);
                        else if (cur.BaseTypeName == dst.FullName) return true;
                    }
                    foreach (string iface in cur.InterfaceNames)
                    {
                        if (iface == dst.FullName) return true;
                        var im = FindType(iface);
                        if (im != null) queue.Enqueue(im);
                    }
                }
            }

            // Well-known BCL interface / base relationships for unindexed System.* types.
            if (src.FullName == "System.Reflection.MethodInfo" && dst.FullName == "System.Reflection.MethodBase")
                return true;
            if (src.IsArray && dst.FullName is "System.Array" or "System.Collections.IList" or "System.Collections.ICollection" or "System.Collections.IEnumerable")
                return true;

            return false;
        }

        private static bool TypesEqual(TypeSig a, TypeSig b)
        {
            if (a.IsArray != b.IsArray) return false;
            if (!string.Equals(a.FullName, b.FullName, StringComparison.Ordinal)) return false;
            return GenericArgsEqual(a.GenericArgs, b.GenericArgs);
        }

        private static bool GenericArgsEqual(ImmutableArray<TypeSig> a, ImmutableArray<TypeSig> b)
        {
            int la = a.IsDefault ? 0 : a.Length;
            int lb = b.IsDefault ? 0 : b.Length;
            if (la != lb) return false;
            for (int i = 0; i < la; i++)
            {
                if (!TypesEqual(a[i].StripByRef(), b[i].StripByRef())) return false;
            }
            return true;
        }

        private static bool ParamListsMatch(ParamModel[] actual, TypeSig[] expected)
        {
            if (actual.Length != expected.Length) return false;
            for (int i = 0; i < actual.Length; i++)
            {
                if (!TypesEqual(actual[i].Type.StripByRef(), expected[i].StripByRef()))
                    return false;
            }
            return true;
        }

        public static string GetTypeDefFullName(MetadataReader mr, TypeDefinition td)
        {
            string name = mr.GetString(td.Name);
            if (td.IsNested)
            {
                var enc = td.GetDeclaringType();
                return $"{GetTypeDefFullName(mr, mr.GetTypeDefinition(enc))}+{name}";
            }
            string ns = mr.GetString(td.Namespace);
            return string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
        }

        public static string GetTypeRefFullName(MetadataReader mr, TypeReference tr)
        {
            string name = mr.GetString(tr.Name);
            if (tr.ResolutionScope.Kind == HandleKind.TypeReference)
            {
                var enc = mr.GetTypeReference((TypeReferenceHandle)tr.ResolutionScope);
                return $"{GetTypeRefFullName(mr, enc)}+{name}";
            }
            string ns = mr.GetString(tr.Namespace);
            return string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
        }

        public string GetEntityTypeName(MetadataReader mr, EntityHandle handle) =>
            handle.Kind switch
            {
                HandleKind.TypeDefinition => GetTypeDefFullName(mr, mr.GetTypeDefinition((TypeDefinitionHandle)handle)),
                HandleKind.TypeReference => GetTypeRefFullName(mr, mr.GetTypeReference((TypeReferenceHandle)handle)),
                HandleKind.TypeSpecification => mr.GetTypeSpecification((TypeSpecificationHandle)handle).DecodeSignature(_sigProvider, mr).FullName,
                _ => "<unknown>",
            };

        public TypeSig ResolveTypeToken(MetadataReader mr, EntityHandle handle) =>
            handle.Kind switch
            {
                HandleKind.TypeDefinition => new TypeSig(GetTypeDefFullName(mr, mr.GetTypeDefinition((TypeDefinitionHandle)handle))),
                HandleKind.TypeReference => new TypeSig(GetTypeRefFullName(mr, mr.GetTypeReference((TypeReferenceHandle)handle))),
                HandleKind.TypeSpecification => mr.GetTypeSpecification((TypeSpecificationHandle)handle).DecodeSignature(_sigProvider, mr),
                _ => TypeSig.Unknown,
            };

        public void Dispose()
        {
            foreach (var asm in _assemblies) asm.Dispose();
        }
    }

    private sealed class SigProvider : ISignatureTypeProvider<TypeSig, MetadataReader>
    {
        public TypeSig GetPrimitiveType(PrimitiveTypeCode typeCode) => new(typeCode switch
        {
            PrimitiveTypeCode.Void => "System.Void",
            PrimitiveTypeCode.Boolean => "System.Boolean",
            PrimitiveTypeCode.Char => "System.Char",
            PrimitiveTypeCode.SByte => "System.SByte",
            PrimitiveTypeCode.Byte => "System.Byte",
            PrimitiveTypeCode.Int16 => "System.Int16",
            PrimitiveTypeCode.UInt16 => "System.UInt16",
            PrimitiveTypeCode.Int32 => "System.Int32",
            PrimitiveTypeCode.UInt32 => "System.UInt32",
            PrimitiveTypeCode.Int64 => "System.Int64",
            PrimitiveTypeCode.UInt64 => "System.UInt64",
            PrimitiveTypeCode.Single => "System.Single",
            PrimitiveTypeCode.Double => "System.Double",
            PrimitiveTypeCode.String => "System.String",
            PrimitiveTypeCode.Object => "System.Object",
            PrimitiveTypeCode.IntPtr => "System.IntPtr",
            PrimitiveTypeCode.UIntPtr => "System.UIntPtr",
            PrimitiveTypeCode.TypedReference => "System.TypedReference",
            _ => typeCode.ToString(),
        });

        public TypeSig GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) =>
            new(MetadataIndex.GetTypeDefFullName(reader, reader.GetTypeDefinition(handle)));

        public TypeSig GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) =>
            new(MetadataIndex.GetTypeRefFullName(reader, reader.GetTypeReference(handle)));

        public TypeSig GetTypeFromSpecification(MetadataReader reader, MetadataReader genericContext, TypeSpecificationHandle handle, byte rawTypeKind) =>
            reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);

        public TypeSig GetSZArrayType(TypeSig elementType) => elementType with { IsArray = true };
        public TypeSig GetArrayType(TypeSig elementType, ArrayShape shape) => elementType with { IsArray = true };
        public TypeSig GetByReferenceType(TypeSig elementType) => elementType with { IsByRef = true };
        public TypeSig GetPointerType(TypeSig elementType) => new(elementType.FullName + "*");
        public TypeSig GetPinnedType(TypeSig elementType) => elementType;
        public TypeSig GetModifiedType(TypeSig modifier, TypeSig unmodifiedType, bool isRequired) => unmodifiedType;

        public TypeSig GetGenericInstantiation(TypeSig genericType, ImmutableArray<TypeSig> typeArguments) =>
            genericType with { IsGenericInstance = true, GenericArgs = typeArguments };

        public TypeSig GetGenericTypeParameter(MetadataReader genericContext, int index) => new($"!{index}");
        public TypeSig GetGenericMethodParameter(MetadataReader genericContext, int index) => new($"!!{index}");
        public TypeSig GetFunctionPointerType(MethodSignature<TypeSig> signature) => new("System.IntPtr");
    }

    // =========================================================================
    // Forward IL symbolic analyzer (generic: zero hardcoded installer names!)
    // =========================================================================

    private abstract record SymVal;
    private sealed record SymUnknown(string Hint = "") : SymVal;
    private sealed record SymNull : SymVal { public static readonly SymNull Instance = new(); }
    private sealed record SymConstStr(string Value) : SymVal;
    private sealed record SymConstInt(int Value) : SymVal;
    private sealed record SymConstType(TypeSig Type) : SymVal;
    private sealed record SymArg(int Index) : SymVal;
    private sealed record SymTypeArray(SymVal[] Elements) : SymVal;
    private sealed record SymMethodLookup(SymVal OwnerType, SymVal MethodName, SymVal SigArray, bool IsAccessTools) : SymVal;
    private sealed record SymHarmonyMethod(SymVal MethodLookup) : SymVal;

    private sealed record ResolvedPatch(
        string InstallerSite,
        TypeSig TargetType,
        string TargetMethod,
        TypeSig[]? ExplicitParamTypes,
        TypeSig? HookOwnerType,
        string? PrefixName,
        string? PostfixName,
        string? TranspilerName,
        string? FinalizerName);

    private sealed record PatchHelperSpec(
        string HelperKey,
        string HelperFriendlyName,
        SymVal TargetType,
        SymVal MethodName,
        SymVal SigArray,
        SymVal? PrefixOwner,
        SymVal? PrefixName,
        SymVal? PostfixOwner,
        SymVal? PostfixName,
        SymVal? TranspilerOwner,
        SymVal? TranspilerName,
        SymVal? FinalizerOwner,
        SymVal? FinalizerName);

    private sealed record CallSite(
        string CallerMethod,
        string TargetTypeName,
        string TargetMethodName,
        int ParamCount,
        SymVal Receiver,
        SymVal[] Args,
        bool IsConstructor);

    private sealed class IlAnalyzer
    {
        private readonly MetadataIndex _index;
        private readonly LoadedAssembly _modAsm;
        private readonly LoadedAssembly _targetAsm;

        public int HarmonyPatchCount { get; private set; }
        public int StaticReflectionCount { get; private set; }
        public int UnresolvedPatchCallCount { get; private set; }

        public IlAnalyzer(MetadataIndex index, LoadedAssembly modAsm, LoadedAssembly targetAsm)
        {
            _index = index;
            _modAsm = modAsm;
            _targetAsm = targetAsm;
        }

        public void Analyze(List<string> findings, List<string> dynamicSites)
        {
            var helperSpecs = new Dictionary<string, PatchHelperSpec>(StringComparer.Ordinal);
            var resolvedPatches = new List<ResolvedPatch>();
            var allCalls = new List<CallSite>();
            var reflectionSeen = new HashSet<string>(StringComparer.Ordinal);

            // Pass 0 (fast token pre-filter): identify MemberReference tokens for HarmonyLib / Type reflection
            // so we only symbolically evaluate methods that actually touch Harmony, reflection, or a helper!
            var interestingMemberTokens = BuildInterestingMemberRefTokens();
            var helperMethodDefs = new HashSet<MethodDefinitionHandle>();
            var directCandidates = new List<(TypeModel Type, MethodModel Method, MethodDefinition Md, string CallerName)>();
            var otherMethods = new List<(TypeModel Type, MethodModel Method, MethodDefinition Md, string CallerName, byte[] Il)>();

            foreach (var (_, typeModel) in _modAsm.TypesByHandle)
            {
                foreach (var method in typeModel.Methods)
                {
                    var md = _modAsm.Mr.GetMethodDefinition(method.Handle);
                    if (md.RelativeVirtualAddress == 0) continue;
                    byte[] il;
                    try { il = _modAsm.Pe.GetMethodBody(md.RelativeVirtualAddress).GetILBytes() ?? Array.Empty<byte>(); }
                    catch { continue; }
                    if (il.Length == 0) continue;

                    string callerName = $"{typeModel.FullName}.{method.Name}";
                    if (ContainsAnyToken(il, interestingMemberTokens))
                    {
                        directCandidates.Add((typeModel, method, md, callerName));
                        var calls = ExtractCalls(md, method, callerName, maxVisitsPerOffset: 32);
                        allCalls.AddRange(calls);
                        if (calls.Any(c => c.TargetTypeName == "HarmonyLib.Harmony" && c.TargetMethodName == "Patch"))
                            helperMethodDefs.Add(method.Handle);
                    }
                    else
                    {
                        otherMethods.Add((typeModel, method, md, callerName, il));
                    }
                }
            }

            // Pass 1: Find every direct call to HarmonyLib.Harmony::Patch(...) and MERGE across ternary branches!
            foreach (var call in allCalls)
            {
                if (call.TargetTypeName == "HarmonyLib.Harmony" && call.TargetMethodName == "Patch")
                {
                    SymVal targetLookup = call.Args.Length > 0 ? call.Args[0] : new SymUnknown("missing target");
                    SymVal prefixArg = call.Args.Length > 1 ? call.Args[1] : SymNull.Instance;
                    SymVal postfixArg = call.Args.Length > 2 ? call.Args[2] : SymNull.Instance;
                    SymVal transpilerArg = call.Args.Length > 3 ? call.Args[3] : SymNull.Instance;
                    SymVal finalizerArg = call.Args.Length > 4 ? call.Args[4] : SymNull.Instance;

                    UnpackHook(prefixArg, out var preOwner, out var preName);
                    UnpackHook(postfixArg, out var postOwner, out var postName);
                    UnpackHook(transpilerArg, out var trOwner, out var trName);
                    UnpackHook(finalizerArg, out var finOwner, out var finName);

                    if (targetLookup is not SymMethodLookup tml)
                    {
                        UnresolvedPatchCallCount++;
                        findings.Add($"Unresolvable Harmony.Patch target at {call.CallerMethod}: target={targetLookup}");
                        continue;
                    }

                    bool hasArgSlot = ContainsArg(tml.OwnerType) || ContainsArg(tml.MethodName) || ContainsArg(tml.SigArray)
                        || ContainsArg(preOwner) || ContainsArg(preName)
                        || ContainsArg(postOwner) || ContainsArg(postName)
                        || ContainsArg(trOwner) || ContainsArg(trName)
                        || ContainsArg(finOwner) || ContainsArg(finName);

                    if (hasArgSlot)
                    {
                        var incoming = new PatchHelperSpec(
                            call.CallerMethod,
                            call.CallerMethod,
                            tml.OwnerType,
                            tml.MethodName,
                            tml.SigArray,
                            preOwner, preName,
                            postOwner, postName,
                            trOwner, trName,
                            finOwner, finName);
                        if (helperSpecs.TryGetValue(call.CallerMethod, out var existing))
                            helperSpecs[call.CallerMethod] = MergeHelperSpec(existing, incoming);
                        else
                            helperSpecs[call.CallerMethod] = incoming;
                    }
                    else
                    {
                        TryEmitPatch(
                            call.CallerMethod,
                            tml.OwnerType, tml.MethodName, tml.SigArray,
                            preOwner, preName, postOwner, postName, trOwner, trName, finOwner, finName,
                            resolvedPatches, findings);
                    }
                }
            }

            // Pass 1b: Evaluate callers of discovered helper methods (e.g. Install / InstallDreadPatches)
            // even if the caller itself doesn't directly reference HarmonyLib.AccessTools or Harmony.Patch!
            if (helperMethodDefs.Count > 0)
            {
                var helperTokenInts = new HashSet<int>();
                foreach (var h in helperMethodDefs)
                {
                    helperTokenInts.Add(MetadataTokens.GetToken(h));
                }
                foreach (var (typeModel, method, md, callerName, il) in otherMethods)
                {
                    if (ContainsAnyToken(il, helperTokenInts))
                    {
                        allCalls.AddRange(ExtractCalls(md, method, callerName, maxVisitsPerOffset: 16));
                    }
                }
            }

            // Pass 2: Resolve calls to every discovered Harmony patch helper.
            foreach (var call in allCalls)
            {
                string calleeKey = $"{call.TargetTypeName}.{call.TargetMethodName}";
                if (!helperSpecs.TryGetValue(calleeKey, out var spec)) continue;

                // Map instance vs static arg positions (instance/local methods don't have Harmony in arg 0 if static).
                SymVal Substitute(SymVal? v)
                {
                    if (v == null) return SymNull.Instance;
                    return v switch
                    {
                        SymArg a => a.Index < call.Args.Length ? call.Args[a.Index] : new SymUnknown($"arg{a.Index}"),
                        SymTypeArray ta => new SymTypeArray(ta.Elements.Select(Substitute).ToArray()),
                        _ => v,
                    };
                }

                TryEmitPatch(
                    $"{call.CallerMethod} -> {spec.HelperFriendlyName}",
                    Substitute(spec.TargetType),
                    Substitute(spec.MethodName),
                    Substitute(spec.SigArray),
                    Substitute(spec.PrefixOwner),
                    Substitute(spec.PrefixName),
                    Substitute(spec.PostfixOwner),
                    Substitute(spec.PostfixName),
                    Substitute(spec.TranspilerOwner),
                    Substitute(spec.TranspilerName),
                    Substitute(spec.FinalizerOwner),
                    Substitute(spec.FinalizerName),
                    resolvedPatches,
                    findings);
            }

            // Deduplicate identical resolved patch specs across multi-path branch joins.
            var deduped = new List<ResolvedPatch>();
            var patchSeen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in resolvedPatches)
            {
                string sig = p.ExplicitParamTypes != null
                    ? string.Join(",", p.ExplicitParamTypes.Select(t => t.ToDisplayString()))
                    : "*";
                string key = $"{p.InstallerSite}|{p.TargetType.FullName}|{p.TargetMethod}|{sig}|{p.PrefixName}|{p.PostfixName}|{p.TranspilerName}|{p.FinalizerName}";
                if (patchSeen.Add(key)) deduped.Add(p);
            }

            // Validate every resolved Harmony patch against STS2 + mod metadata.
            HarmonyPatchCount = deduped.Count;
            foreach (var patch in deduped)
                ValidateHarmonyPatch(patch, findings);

            // Pass 3: Audit every AccessTools.* and Type.Get{Field,Property,Method,Constructor} lookup across the mod.
            foreach (var call in allCalls)
            {
                bool isAccessTools = call.TargetTypeName == "HarmonyLib.AccessTools"
                    && call.TargetMethodName is "Method" or "DeclaredMethod" or "Field" or "DeclaredField"
                        or "Property" or "DeclaredProperty" or "Constructor" or "DeclaredConstructor";
                bool isTypeRefl = call.TargetTypeName == "System.Type"
                    && call.TargetMethodName is "GetMethod" or "GetField" or "GetProperty" or "GetConstructor";
                if (!isAccessTools && !isTypeRefl) continue;

                // Skip lookups strictly inside Harmony patch helper bodies (those use Arg slots validated in Pass 2).
                if (helperSpecs.ContainsKey(call.CallerMethod)) continue;
                // Skip hook self-lookups performed inside direct Harmony.Patch callers (already validated in Pass 1).
                if (call.Args.Any(a => a is SymConstStr s && resolvedPatches.Any(p =>
                        p.PrefixName == s.Value || p.PostfixName == s.Value || p.TranspilerName == s.Value || p.FinalizerName == s.Value)))
                    continue;

                SymVal ownerVal;
                SymVal memberNameVal;
                SymVal sigVal = SymNull.Instance;
                if (isAccessTools)
                {
                    if (call.TargetMethodName is "Constructor" or "DeclaredConstructor")
                    {
                        ownerVal = call.Args.Length > 0 ? call.Args[0] : new SymUnknown();
                        memberNameVal = new SymConstStr(".ctor");
                        sigVal = call.Args.Length > 1 ? call.Args[1] : SymNull.Instance;
                    }
                    else
                    {
                        ownerVal = call.Args.Length > 0 ? call.Args[0] : new SymUnknown();
                        memberNameVal = call.Args.Length > 1 ? call.Args[1] : new SymUnknown();
                        if (call.TargetMethodName is "Method" or "DeclaredMethod" && call.Args.Length > 2)
                            sigVal = call.Args[2];
                    }
                }
                else
                {
                    ownerVal = call.Receiver;
                    if (call.TargetMethodName == "GetConstructor")
                    {
                        memberNameVal = new SymConstStr(".ctor");
                        sigVal = call.Args.Length > 0 ? call.Args[0] : SymNull.Instance;
                    }
                    else
                    {
                        memberNameVal = call.Args.Length > 0 ? call.Args[0] : new SymUnknown();
                        if (call.TargetMethodName == "GetMethod" && call.Args.Length > 1 && call.Args[1] is SymTypeArray)
                            sigVal = call.Args[1];
                    }
                }

                string kind = call.TargetMethodName switch
                {
                    "Field" or "DeclaredField" or "GetField" => "Field",
                    "Property" or "DeclaredProperty" or "GetProperty" => "Property",
                    "Constructor" or "DeclaredConstructor" or "GetConstructor" => "Constructor",
                    _ => "Method",
                };

                if (memberNameVal is not SymConstStr memberStr)
                {
                    if (ownerVal is SymConstType)
                        dynamicSites.Add($"{call.CallerMethod}: dynamic {kind} name on {((SymConstType)ownerVal).Type.ToDisplayString()}");
                    continue;
                }

                if (ownerVal is not SymConstType ownerConst)
                {
                    string key = $"{call.CallerMethod}|{kind}|{memberStr.Value}";
                    if (reflectionSeen.Add(key))
                        dynamicSites.Add($"{call.CallerMethod}: {kind} \"{memberStr.Value}\" (dynamic receiver)");
                    continue;
                }

                string staticKey = $"{call.CallerMethod}|{ownerConst.Type.FullName}|{kind}|{memberStr.Value}";
                if (!reflectionSeen.Add(staticKey)) continue;
                StaticReflectionCount++;

                ValidateReflectionLookup(call.CallerMethod, ownerConst.Type, kind, memberStr.Value, sigVal, findings);
            }
        }

        private void TryEmitPatch(
            string site,
            SymVal targetTypeVal,
            SymVal methodNameVal,
            SymVal sigArrayVal,
            SymVal? preOwner, SymVal? preName,
            SymVal? postOwner, SymVal? postName,
            SymVal? trOwner, SymVal? trName,
            SymVal? finOwner, SymVal? finName,
            List<ResolvedPatch> outPatches,
            List<string> findings)
        {
            if (targetTypeVal is not SymConstType tt || methodNameVal is not SymConstStr mn)
            {
                UnresolvedPatchCallCount++;
                findings.Add($"Unresolvable Harmony patch site at {site}: targetType={targetTypeVal}, method={methodNameVal}");
                return;
            }

            TypeSig[]? explicitTypes = null;
            if (sigArrayVal is SymTypeArray ta)
            {
                var parsed = new TypeSig[ta.Elements.Length];
                for (int i = 0; i < ta.Elements.Length; i++)
                {
                    if (ta.Elements[i] is SymConstType ct)
                    {
                        parsed[i] = ct.Type;
                    }
                    else
                    {
                        UnresolvedPatchCallCount++;
                        findings.Add($"Unresolvable Harmony parameter type[{i}] at {site} for {tt.Type.FullName}.{mn.Value}: {ta.Elements[i]}");
                        return;
                    }
                }
                explicitTypes = parsed;
            }
            else if (sigArrayVal is not SymNull)
            {
                UnresolvedPatchCallCount++;
                findings.Add($"Unresolvable Harmony parameter type array at {site} for {tt.Type.FullName}.{mn.Value}: {sigArrayVal}");
                return;
            }

            static (TypeSig? Owner, string? Name, bool Bad) ExtractHookPair(SymVal? o, SymVal? n)
            {
                if (n == null || n is SymNull) return (null, null, false);
                if (o is SymConstType ot && n is SymConstStr ns) return (ot.Type, ns.Value, false);
                return (null, null, true);
            }

            var pre = ExtractHookPair(preOwner, preName);
            var post = ExtractHookPair(postOwner, postName);
            var tr = ExtractHookPair(trOwner, trName);
            var fin = ExtractHookPair(finOwner, finName);
            if (pre.Bad || post.Bad || tr.Bad || fin.Bad)
            {
                UnresolvedPatchCallCount++;
                findings.Add($"Unresolvable Harmony hook reference at {site} for {tt.Type.FullName}.{mn.Value}");
                return;
            }

            TypeSig? hookOwner = pre.Owner ?? post.Owner ?? tr.Owner ?? fin.Owner;
            if (hookOwner == null)
            {
                UnresolvedPatchCallCount++;
                findings.Add($"Harmony patch at {site} for {tt.Type.FullName}.{mn.Value} specifies no prefix/postfix/transpiler/finalizer");
                return;
            }

            outPatches.Add(new ResolvedPatch(site, tt.Type, mn.Value, explicitTypes, hookOwner, pre.Name, post.Name, tr.Name, fin.Name));
        }

        private static void UnpackHook(SymVal hookVal, out SymVal? ownerType, out SymVal? methodName)
        {
            if (hookVal is SymHarmonyMethod hm && hm.MethodLookup is SymMethodLookup ml)
            {
                ownerType = ml.OwnerType;
                methodName = ml.MethodName;
                return;
            }
            if (hookVal is SymNull)
            {
                ownerType = SymNull.Instance;
                methodName = SymNull.Instance;
                return;
            }
            ownerType = new SymUnknown("hookOwner");
            methodName = new SymUnknown("hookName");
        }

        private static bool ContainsArg(SymVal? v) => v switch
        {
            SymArg => true,
            SymTypeArray ta => ta.Elements.Any(ContainsArg),
            _ => false,
        };

        private void ValidateHarmonyPatch(ResolvedPatch patch, List<string> findings)
        {
            TypeModel? targetType = _index.FindType(patch.TargetType.FullName);
            if (targetType == null)
            {
                findings.Add($"[{patch.InstallerSite}] Target type not found in STS2 metadata: {patch.TargetType.FullName} (method {patch.TargetMethod})");
                return;
            }

            List<MethodModel> candidates = _index.FindMethods(targetType, patch.TargetMethod, patch.ExplicitParamTypes);
            if (candidates.Count == 0)
            {
                string sigNote = patch.ExplicitParamTypes != null
                    ? $"({string.Join(", ", patch.ExplicitParamTypes.Select(t => t.ToDisplayString()))})"
                    : "()";
                findings.Add($"[{patch.InstallerSite}] Target method not found: {targetType.FullName}.{patch.TargetMethod}{sigNote}");
                return;
            }
            if (candidates.Count > 1)
            {
                string overloads = string.Join(" | ", candidates.Select(c => c.FriendlySignature));
                findings.Add($"[{patch.InstallerSite}] Ambiguous Harmony target {targetType.FullName}.{patch.TargetMethod} ({candidates.Count} overloads without explicit ParamTypes): {overloads}");
                return;
            }

            MethodModel targetMethod = candidates[0];
            TypeModel? hookOwner = patch.HookOwnerType != null ? _index.FindType(patch.HookOwnerType.FullName) : null;
            if (hookOwner == null)
            {
                findings.Add($"[{patch.InstallerSite}] Hook owner type not found: {patch.HookOwnerType?.FullName}");
                return;
            }

            if (patch.PrefixName != null)
                ValidateHookMethod(patch.InstallerSite, targetType, targetMethod, hookOwner, patch.PrefixName, "prefix", findings);
            if (patch.PostfixName != null)
                ValidateHookMethod(patch.InstallerSite, targetType, targetMethod, hookOwner, patch.PostfixName, "postfix", findings);
            if (patch.TranspilerName != null)
                ValidateHookMethod(patch.InstallerSite, targetType, targetMethod, hookOwner, patch.TranspilerName, "transpiler", findings);
            if (patch.FinalizerName != null)
                ValidateHookMethod(patch.InstallerSite, targetType, targetMethod, hookOwner, patch.FinalizerName, "finalizer", findings);
        }

        private void ValidateHookMethod(
            string site,
            TypeModel targetType,
            MethodModel targetMethod,
            TypeModel hookOwner,
            string hookName,
            string role,
            List<string> findings)
        {
            var hooks = hookOwner.Methods.Where(m => m.Name == hookName).ToList();
            if (hooks.Count == 0)
            {
                findings.Add($"[{site}] Harmony {role} method missing: {hookOwner.FullName}.{hookName}");
                return;
            }
            if (hooks.Count > 1)
            {
                findings.Add($"[{site}] Harmony {role} method ambiguous: {hookOwner.FullName}.{hookName} ({hooks.Count} overloads)");
                return;
            }
            MethodModel hook = hooks[0];
            if (!hook.IsStatic)
            {
                findings.Add($"[{site}] Harmony {role} {hookOwner.FullName}.{hookName} must be static");
            }

            if (role == "prefix")
            {
                if (hook.ReturnType.FullName is not ("System.Void" or "System.Boolean"))
                {
                    findings.Add($"[{site}] Harmony prefix {hookOwner.FullName}.{hookName} has invalid return type '{hook.ReturnType.ToDisplayString()}' (must be void or bool)");
                }
            }

            // Transpilers receive CodeInstruction/ILGenerator/MethodBase rather than target args.
            if (role == "transpiler") return;

            string targetSig = targetMethod.FriendlySignature;
            string expectedNames = targetMethod.Parameters.Length == 0
                ? "<none>"
                : string.Join(", ", targetMethod.Parameters.Select(p => $"{p.Type.ToDisplayString()} {p.Name}"));

            foreach (var p in hook.Parameters)
            {
                string pn = p.Name;
                TypeSig pt = p.Type;

                if (pn == "__instance")
                {
                    if (targetMethod.IsStatic)
                        findings.Add($"[{site}] {role} {hook.Name}: '__instance' injected on static target {targetSig}");
                    else if (!_index.IsAssignable(new TypeSig(targetType.FullName), pt))
                        findings.Add($"[{site}] {role} {hook.Name}: '__instance' type '{pt.ToDisplayString()}' incompatible with target '{targetType.FullName}'");
                    continue;
                }

                if (pn == "__result")
                {
                    if (targetMethod.ReturnType.FullName == "System.Void")
                        findings.Add($"[{site}] {role} {hook.Name}: '__result' injected on void target {targetSig}");
                    else if (!_index.IsAssignable(targetMethod.ReturnType, pt) && !_index.IsAssignable(pt, targetMethod.ReturnType))
                        findings.Add($"[{site}] {role} {hook.Name}: '__result' type '{pt.ToDisplayString()}' incompatible with return type '{targetMethod.ReturnType.ToDisplayString()}' of {targetSig}");
                    continue;
                }

                if (pn == "__resultRef")
                {
                    if (!targetMethod.ReturnType.IsByRef)
                        findings.Add($"[{site}] {role} {hook.Name}: '__resultRef' injected on non-ref-return target {targetSig}");
                    continue;
                }

                if (pn == "__state") continue;

                if (pn == "__originalMethod")
                {
                    if (pt.StripByRef().FullName is not ("System.Reflection.MethodBase" or "System.Reflection.MethodInfo" or "System.Object"))
                        findings.Add($"[{site}] {role} {hook.Name}: '__originalMethod' type '{pt.ToDisplayString()}' must be MethodBase/MethodInfo/object");
                    continue;
                }

                if (pn == "__args")
                {
                    if (!pt.StripByRef().IsArray || pt.StripByRef().FullName != "System.Object")
                        findings.Add($"[{site}] {role} {hook.Name}: '__args' type '{pt.ToDisplayString()}' must be object[]");
                    continue;
                }

                if (pn == "__runOriginal")
                {
                    if (pt.StripByRef().FullName != "System.Boolean")
                        findings.Add($"[{site}] {role} {hook.Name}: '__runOriginal' type '{pt.ToDisplayString()}' must be bool");
                    continue;
                }

                if (pn == "__exception")
                {
                    if (role != "finalizer")
                        findings.Add($"[{site}] {role} {hook.Name}: '__exception' is only valid in a Harmony finalizer (target {targetSig})");
                    else if (pt.StripByRef().FullName != "System.Exception" && !_index.IsAssignable(new TypeSig("System.Exception"), pt))
                        findings.Add($"[{site}] {role} {hook.Name}: '__exception' type '{pt.ToDisplayString()}' incompatible with System.Exception");
                    continue;
                }

                if (pn.StartsWith("___", StringComparison.Ordinal) && pn.Length > 3)
                {
                    string fieldName = pn.Substring(3);
                    FieldModel? field = _index.FindField(targetType, fieldName);
                    if (field == null)
                    {
                        findings.Add($"[{site}] {role} {hook.Name}: injected field '{pn}' (field '{fieldName}') does not exist on {targetType.FullName} or its base types");
                    }
                    else if (!_index.IsAssignable(field.Type, pt) && !_index.IsAssignable(pt, field.Type))
                    {
                        findings.Add($"[{site}] {role} {hook.Name}: injected field '{pn}' type '{pt.ToDisplayString()}' incompatible with field '{field.Type.ToDisplayString()}' on {field.DeclaringType.FullName}");
                    }
                    continue;
                }

                if (pn.StartsWith("__", StringComparison.Ordinal) && pn.Length > 2 && int.TryParse(pn.Substring(2), out int posIdx))
                {
                    if (posIdx < 0 || posIdx >= targetMethod.Parameters.Length)
                        findings.Add($"[{site}] {role} {hook.Name}: positional injection '{pn}' out of range for {targetSig}");
                    else if (!_index.IsAssignable(targetMethod.Parameters[posIdx].Type, pt) && !_index.IsAssignable(pt, targetMethod.Parameters[posIdx].Type))
                        findings.Add($"[{site}] {role} {hook.Name}: positional injection '{pn}' type '{pt.ToDisplayString()}' incompatible with '{targetMethod.Parameters[posIdx].Type.ToDisplayString()}'");
                    continue;
                }

                // Exact parameter name + compatible type match against the target STS2 method!
                ParamModel? matched = targetMethod.Parameters.FirstOrDefault(tp => string.Equals(tp.Name, pn, StringComparison.Ordinal));
                if (matched == null)
                {
                    findings.Add(
                        $"[{site}] {role} {hook.Name}: parameter '{pt.ToDisplayString()} {pn}' does NOT match any parameter name of {targetSig} (actual params: [{expectedNames}])");
                    continue;
                }

                bool compat = _index.IsAssignable(matched.Type, pt)
                    || (p.Type.IsByRef && _index.IsAssignable(pt, matched.Type))
                    || (pt.StripByRef().FullName == "System.Object");
                if (!compat)
                {
                    findings.Add(
                        $"[{site}] {role} {hook.Name}: parameter '{pn}' type '{pt.ToDisplayString()}' incompatible with target parameter '{matched.Type.ToDisplayString()} {matched.Name}' on {targetSig}");
                }
            }
        }

        private void ValidateReflectionLookup(
            string callerMethod,
            TypeSig ownerSig,
            string kind,
            string memberName,
            SymVal sigVal,
            List<string> findings)
        {
            TypeModel? owner = _index.FindType(ownerSig.FullName);
            if (owner == null)
            {
                // External BCL/Godot types not in our indexed set aren't STS2 ABI drift unless they live in MegaCrit.Sts2.*
                if (ownerSig.FullName.StartsWith("MegaCrit.", StringComparison.Ordinal))
                    findings.Add($"[{callerMethod}] Reflection {kind} lookup target type missing in STS2 metadata: {ownerSig.FullName}.{memberName}");
                return;
            }

            switch (kind)
            {
                case "Field":
                    if (_index.FindField(owner, memberName) == null)
                        findings.Add($"[{callerMethod}] Reflection Field missing: {owner.FullName}.{memberName}");
                    break;
                case "Property":
                    if (_index.FindProperty(owner, memberName) == null)
                        findings.Add($"[{callerMethod}] Reflection Property missing: {owner.FullName}.{memberName}");
                    break;
                case "Method":
                case "Constructor":
                    TypeSig[]? explicitTypes = null;
                    if (sigVal is SymTypeArray ta && ta.Elements.All(e => e is SymConstType))
                        explicitTypes = ta.Elements.Cast<SymConstType>().Select(e => e.Type).ToArray();
                    var matches = _index.FindMethods(owner, memberName, explicitTypes);
                    if (matches.Count == 0)
                        findings.Add($"[{callerMethod}] Reflection {kind} missing: {owner.FullName}.{memberName}");
                    else if (matches.Count > 1 && explicitTypes == null)
                        findings.Add($"[{callerMethod}] Reflection {kind} ambiguous ({matches.Count} overloads without Type[]): {owner.FullName}.{memberName}");
                    break;
            }
        }

        // ---- Lightweight ECMA-335 IL stack evaluator ----

        private HashSet<int> BuildInterestingMemberRefTokens()
        {
            var tokens = new HashSet<int>();
            var mr = _modAsm.Mr;
            foreach (var mrh in mr.MemberReferences)
            {
                var mem = mr.GetMemberReference(mrh);
                if (mem.GetKind() != MemberReferenceKind.Method) continue;
                string parent = _index.GetEntityTypeName(mr, mem.Parent);
                string name = mr.GetString(mem.Name);
                if (IsInterestingCallTarget(parent, name))
                    tokens.Add(MetadataTokens.GetToken(mrh));
            }
            // Also include same-assembly MethodDefinitions (e.g. IL-merged / synthetic assemblies).
            foreach (var mdh in mr.MethodDefinitions)
            {
                var md = mr.GetMethodDefinition(mdh);
                var td = mr.GetTypeDefinition(md.GetDeclaringType());
                string parent = MetadataIndex.GetTypeDefFullName(mr, td);
                string name = mr.GetString(md.Name);
                if (IsInterestingCallTarget(parent, name))
                    tokens.Add(MetadataTokens.GetToken(mdh));
            }
            return tokens;
        }

        private static bool IsInterestingCallTarget(string parent, string name) =>
            (parent == "HarmonyLib.Harmony" && name == "Patch")
            || (parent == "HarmonyLib.AccessTools" && name is "Method" or "DeclaredMethod" or "Field" or "DeclaredField" or "Property" or "DeclaredProperty" or "Constructor" or "DeclaredConstructor")
            || (parent == "System.Type" && name is "GetMethod" or "GetField" or "GetProperty" or "GetConstructor");

        private static bool ContainsAnyToken(byte[] il, HashSet<int> tokens)
        {
            if (tokens.Count == 0 || il.Length < 5) return false;
            // Scan little-endian 4-byte metadata tokens after call(0x28), callvirt(0x6F), newobj(0x73).
            for (int i = 0; i <= il.Length - 5; i++)
            {
                byte op = il[i];
                if (op is 0x28 or 0x6F or 0x73)
                {
                    int tok = BinaryPrimitives.ReadInt32LittleEndian(il.AsSpan(i + 1, 4));
                    if (tokens.Contains(tok)) return true;
                }
            }
            return false;
        }

        private static PatchHelperSpec MergeHelperSpec(PatchHelperSpec a, PatchHelperSpec b) => new(
            a.HelperKey,
            a.HelperFriendlyName,
            PreferRich(a.TargetType, b.TargetType),
            PreferRich(a.MethodName, b.MethodName),
            PreferRich(a.SigArray, b.SigArray),
            PreferRichNullable(a.PrefixOwner, b.PrefixOwner),
            PreferRichNullable(a.PrefixName, b.PrefixName),
            PreferRichNullable(a.PostfixOwner, b.PostfixOwner),
            PreferRichNullable(a.PostfixName, b.PostfixName),
            PreferRichNullable(a.TranspilerOwner, b.TranspilerOwner),
            PreferRichNullable(a.TranspilerName, b.TranspilerName),
            PreferRichNullable(a.FinalizerOwner, b.FinalizerOwner),
            PreferRichNullable(a.FinalizerName, b.FinalizerName));

        private static SymVal PreferRich(SymVal a, SymVal b) => RankSym(b) > RankSym(a) ? b : a;
        private static SymVal? PreferRichNullable(SymVal? a, SymVal? b) =>
            a == null ? b : (b == null ? a : PreferRich(a, b));

        private static int RankSym(SymVal v) => v switch
        {
            SymArg => 4,
            SymConstType or SymConstStr or SymTypeArray => 3,
            SymUnknown => 1,
            SymNull => 0,
            _ => 2,
        };

        private List<CallSite> ExtractCalls(MethodDefinition md, MethodModel model, string callerName, int maxVisitsPerOffset = 16)
        {
            var calls = new List<CallSite>();
            MethodBodyBlock body;
            try
            {
                body = _modAsm.Pe.GetMethodBody(md.RelativeVirtualAddress);
            }
            catch
            {
                return calls;
            }
            byte[] il = body.GetILBytes() ?? Array.Empty<byte>();
            if (il.Length == 0) return calls;

            int argOffset = model.IsStatic ? 0 : 1;
            var initLocals = new Dictionary<int, SymVal>();
            var startState = new VmState(0, ImmutableArray<SymVal>.Empty, initLocals);
            var work = new Queue<VmState>();
            work.Enqueue(startState);
            var visits = new Dictionary<int, int>();

            while (work.Count > 0)
            {
                var st = work.Dequeue();
                int offset = st.Offset;
                if (offset < 0 || offset >= il.Length) continue;
                int v = visits.GetValueOrDefault(offset, 0);
                if (v >= maxVisitsPerOffset) continue;
                visits[offset] = v + 1;

                var stack = new List<SymVal>(st.Stack);
                var locals = new Dictionary<int, SymVal>(st.Locals);

                while (offset >= 0 && offset < il.Length)
                {
                    int cur = offset;
                    if (cur != st.Offset)
                    {
                        int vc = visits.GetValueOrDefault(cur, 0);
                        if (vc >= maxVisitsPerOffset) break;
                        visits[cur] = vc + 1;
                    }

                    int op = il[offset++];
                    if (op == 0xFE)
                    {
                        if (offset >= il.Length) break;
                        op = 0xFE00 | il[offset++];
                    }

                    SymVal Pop() => stack.Count > 0 ? TakeLast(stack) : new SymUnknown("underflow");
                    void Push(SymVal val) => stack.Add(val);

                    switch (op)
                    {
                        case 0x00: // nop
                        case 0x26: // pop
                            if (op == 0x26) Pop();
                            break;
                        case 0x25: // dup
                        {
                            SymVal top = stack.Count > 0 ? stack[^1] : new SymUnknown();
                            Push(top);
                            break;
                        }

                        // ldarg
                        case 0x02: Push(ArgSym(0, argOffset)); break;
                        case 0x03: Push(ArgSym(1, argOffset)); break;
                        case 0x04: Push(ArgSym(2, argOffset)); break;
                        case 0x05: Push(ArgSym(3, argOffset)); break;
                        case 0x0E: Push(ArgSym(il[offset++], argOffset)); break;
                        case 0xFE09: Push(ArgSym(ReadU16(il, ref offset), argOffset)); break;
                        case 0x0F: { int idx = il[offset++]; Push(new SymUnknown($"ldarga.{idx}")); break; }
                        case 0xFE0A: { int idx = ReadU16(il, ref offset); Push(new SymUnknown($"ldarga.{idx}")); break; }
                        case 0x10: offset++; Pop(); break; // starg.s
                        case 0xFE0B: ReadU16(il, ref offset); Pop(); break; // starg

                        // ldloc / stloc
                        case 0x06: Push(locals.GetValueOrDefault(0, new SymUnknown("loc0"))); break;
                        case 0x07: Push(locals.GetValueOrDefault(1, new SymUnknown("loc1"))); break;
                        case 0x08: Push(locals.GetValueOrDefault(2, new SymUnknown("loc2"))); break;
                        case 0x09: Push(locals.GetValueOrDefault(3, new SymUnknown("loc3"))); break;
                        case 0x11: { int li = il[offset++]; Push(locals.GetValueOrDefault(li, new SymUnknown($"loc{li}"))); break; }
                        case 0xFE0C: { int li = ReadU16(il, ref offset); Push(locals.GetValueOrDefault(li, new SymUnknown($"loc{li}"))); break; }
                        case 0x12: { int li = il[offset++]; Push(new SymUnknown($"ldloca.{li}")); break; }
                        case 0xFE0D: { int li = ReadU16(il, ref offset); Push(new SymUnknown($"ldloca.{li}")); break; }

                        case 0x0A: locals[0] = Pop(); break;
                        case 0x0B: locals[1] = Pop(); break;
                        case 0x0C: locals[2] = Pop(); break;
                        case 0x0D: locals[3] = Pop(); break;
                        case 0x13: { int li = il[offset++]; locals[li] = Pop(); break; }
                        case 0xFE0E: { int li = ReadU16(il, ref offset); locals[li] = Pop(); break; }

                        // Constants
                        case 0x14: Push(SymNull.Instance); break; // ldnull
                        case 0x15: Push(new SymConstInt(-1)); break;
                        case >= 0x16 and <= 0x1E: Push(new SymConstInt(op - 0x16)); break;
                        case 0x1F: Push(new SymConstInt((sbyte)il[offset++])); break;
                        case 0x20: Push(new SymConstInt(ReadI32(il, ref offset))); break;
                        case 0x21: ReadI64(il, ref offset); Push(new SymUnknown("i8")); break;
                        case 0x22: ReadI32(il, ref offset); Push(new SymUnknown("r4")); break;
                        case 0x23: ReadI64(il, ref offset); Push(new SymUnknown("r8")); break;

                        case 0x72: // ldstr
                        {
                            int tok = ReadI32(il, ref offset);
                            try
                            {
                                var ush = MetadataTokens.UserStringHandle(tok);
                                Push(new SymConstStr(_modAsm.Mr.GetUserString(ush)));
                            }
                            catch { Push(new SymUnknown("ldstr")); }
                            break;
                        }

                        case 0xD0: // ldtoken
                        {
                            int tok = ReadI32(il, ref offset);
                            try
                            {
                                var eh = MetadataTokens.EntityHandle(tok);
                                if (eh.Kind is HandleKind.TypeDefinition or HandleKind.TypeReference or HandleKind.TypeSpecification)
                                    Push(new SymConstType(_index.ResolveTypeToken(_modAsm.Mr, eh)));
                                else
                                    Push(new SymUnknown("ldtoken"));
                            }
                            catch { Push(new SymUnknown("ldtoken")); }
                            break;
                        }

                        // Array creation & element store (needed for new Type[] { ... })
                        case 0x8D: // newarr
                        {
                            int tok = ReadI32(il, ref offset);
                            SymVal lenVal = Pop();
                            string elemType = ResolveEntityTypeName(tok);
                            if (elemType == "System.Type" && lenVal is SymConstInt ci && ci.Value >= 0 && ci.Value <= 32)
                                Push(new SymTypeArray(Enumerable.Repeat<SymVal>(new SymUnknown("elem"), ci.Value).ToArray()));
                            else
                                Push(new SymUnknown($"newarr:{elemType}"));
                            break;
                        }
                        case 0xA2: // stelem.ref
                        {
                            SymVal elem = Pop();
                            SymVal idx = Pop();
                            SymVal arr = Pop();
                            if (arr is SymTypeArray ta && idx is SymConstInt ci && ci.Value >= 0 && ci.Value < ta.Elements.Length)
                                ta.Elements[ci.Value] = elem;
                            break;
                        }
                        case 0x9E or 0x9F or 0xA0 or 0xA1 or 0xA3 or 0x9C or 0x9D:
                        {
                            if (op == 0xA3) ReadI32(il, ref offset);
                            Pop(); Pop(); Pop();
                            break;
                        }
                        case 0x8E: Pop(); Push(new SymUnknown("ldlen")); break;
                        case 0x9A: Pop(); Pop(); Push(new SymUnknown("ldelem.ref")); break;
                        case >= 0x90 and <= 0x99: Pop(); Pop(); Push(new SymUnknown("ldelem")); break;
                        case 0xA4: ReadI32(il, ref offset); Pop(); Pop(); Push(new SymUnknown("ldelem.any")); break;

                        // Calls & newobj
                        case 0x28 or 0x6F or 0x73: // call, callvirt, newobj
                        {
                            bool isCtor = op == 0x73;
                            int tok = ReadI32(il, ref offset);
                            if (!TryDescribeCallable(tok, out string tType, out string tMethod, out bool hasThis, out int paramCount, out bool hasRet))
                            {
                                Push(new SymUnknown("call"));
                                break;
                            }
                            var args = new SymVal[paramCount];
                            for (int i = paramCount - 1; i >= 0; i--) args[i] = Pop();
                            SymVal recv = (hasThis && !isCtor) ? Pop() : SymNull.Instance;

                            calls.Add(new CallSite(callerName, tType, tMethod, paramCount, recv, args, isCtor));

                            SymVal result = SynthesizeCallResult(tType, tMethod, recv, args, isCtor);
                            if (hasRet || isCtor) Push(result);
                            break;
                        }
                        case 0x29: ReadI32(il, ref offset); break; // calli

                        // Field access
                        case 0x7B or 0x7C: ReadI32(il, ref offset); Pop(); Push(new SymUnknown("ldfld")); break;
                        case 0x7E: // ldsfld
                        {
                            int tok = ReadI32(il, ref offset);
                            if (IsTypeEmptyTypesField(tok))
                                Push(new SymTypeArray(Array.Empty<SymVal>()));
                            else
                                Push(new SymUnknown("ldsfld"));
                            break;
                        }
                        case 0x7F: ReadI32(il, ref offset); Push(new SymUnknown("ldsflda")); break;
                        case 0x7D: ReadI32(il, ref offset); Pop(); Pop(); break;
                        case 0x80: ReadI32(il, ref offset); Pop(); break;

                        // Type casts & boxing (preserve SymVal for casts to same/base refs where harmless)
                        case 0x74 or 0x75: ReadI32(il, ref offset); break; // castclass, isinst (keep value)
                        case 0x8C or 0xA5 or 0x71: ReadI32(il, ref offset); break; // box, unbox.any, ldobj
                        case 0x79 or 0x81: ReadI32(il, ref offset); if (op == 0x81) { Pop(); Pop(); } break;
                        case 0x70: ReadI32(il, ref offset); Pop(); Pop(); break; // cpobj
                        case 0xC2: ReadI32(il, ref offset); break; // refanyval
                        case 0xC6: ReadI32(il, ref offset); break; // mkrefany
                        case 0x8F: ReadI32(il, ref offset); Pop(); Pop(); Push(new SymUnknown("ldelema")); break;
                        case 0xFE15: ReadI32(il, ref offset); Pop(); break; // initobj
                        case 0xFE16: ReadI32(il, ref offset); break; // constrained.
                        case 0xFE1C: ReadI32(il, ref offset); break; // sizeof
                        case 0xFE06 or 0xFE07: ReadI32(il, ref offset); if (op == 0xFE07) Pop(); Push(new SymUnknown("ldftn")); break;

                        // Arithmetic / logic / comparisons (pop 2, push 1)
                        case (>= 0x58 and <= 0x64) or (>= 0xFE01 and <= 0xFE05) or (>= 0xD6 and <= 0xDB):
                            Pop(); Pop(); Push(new SymUnknown("binop")); break;
                        // Unary neg/not/conv/ckfinite/localloc
                        case 0x65 or 0x66 or (>= 0x67 and <= 0x6E) or (>= 0xB3 and <= 0xBA) or 0xC3 or (>= 0xD1 and <= 0xD5) or 0xE0:
                            Pop(); Push(new SymUnknown("unary")); break;
                        case 0xDC: // endfinally
                            goto EndBlock;

                        // Branches: enqueue target & handle unconditional termination
                        case 0x2B: { int tgt = offset + (sbyte)il[offset] + 1; offset = tgt; break; } // br.s
                        case 0x38: { int d = ReadI32(il, ref offset); offset += d; break; } // br
                        case 0xDE: { int d = (sbyte)il[offset++]; Enqueue(work, offset + d, new List<SymVal>(), locals); goto EndBlock; } // leave.s
                        case 0xDD: { int d = ReadI32(il, ref offset); Enqueue(work, offset + d, new List<SymVal>(), locals); goto EndBlock; } // leave

                        case 0x2C or 0x2D: // brfalse.s, brtrue.s
                        {
                            int d = (sbyte)il[offset++];
                            Pop();
                            Enqueue(work, offset + d, stack, locals);
                            break;
                        }
                        case 0x39 or 0x3A: // brfalse, brtrue
                        {
                            int d = ReadI32(il, ref offset);
                            Pop();
                            Enqueue(work, offset + d, stack, locals);
                            break;
                        }
                        case >= 0x2E and <= 0x37: // beq.s .. blt.un.s
                        {
                            int d = (sbyte)il[offset++];
                            Pop(); Pop();
                            Enqueue(work, offset + d, stack, locals);
                            break;
                        }
                        case >= 0x3B and <= 0x44: // beq .. blt.un
                        {
                            int d = ReadI32(il, ref offset);
                            Pop(); Pop();
                            Enqueue(work, offset + d, stack, locals);
                            break;
                        }
                        case 0x45: // switch
                        {
                            int n = ReadI32(il, ref offset);
                            Pop();
                            int baseOff = offset + n * 4;
                            for (int i = 0; i < n; i++)
                                Enqueue(work, baseOff + ReadI32(il, ref offset), stack, locals);
                            break;
                        }

                        // Return / throw / end
                        case 0x2A or 0x7A or 0xFE1A:
                            goto EndBlock;
                        case 0x27: ReadI32(il, ref offset); goto EndBlock; // jmp
                        case 0xFE00: break; // arglist
                        case 0xFE0F: offset++; break; // unaligned.
                        case 0xFE11 or 0xFE13 or 0xFE14 or 0xFE19: break; // volatile, tail, readonly, no.
                        case 0xFE12: offset++; break;
                        case 0xFE17 or 0xFE18: Pop(); Pop(); Pop(); break; // cpblk, initblk
                        case >= 0x46 and <= 0x50:
                            Pop(); Push(new SymUnknown("ldind")); break;
                        case >= 0x51 and <= 0x57:
                            Pop(); Pop(); break;
                        case 0xFE1E: Push(new SymUnknown("endfilter")); goto EndBlock;
                        default:
                            // Unrecognized rare opcode: bail out of this path cleanly rather than mis-decoding operands.
                            goto EndBlock;
                    }
                }
            EndBlock:
                ;
            }
            return calls;
        }

        private SymVal SynthesizeCallResult(string tType, string tMethod, SymVal recv, SymVal[] args, bool isCtor)
        {
            if (tType == "System.Type" && tMethod == "GetTypeFromHandle" && args.Length == 1)
                return args[0];

            if (tType == "HarmonyLib.AccessTools" && tMethod is "Method" or "DeclaredMethod" && args.Length >= 2)
                return new SymMethodLookup(args[0], args[1], args.Length >= 3 ? args[2] : SymNull.Instance, IsAccessTools: true);

            if (tType == "System.Type" && tMethod == "GetMethod" && args.Length >= 1)
            {
                SymVal sig = args.Length >= 2 && args[1] is SymTypeArray ? args[1] : SymNull.Instance;
                return new SymMethodLookup(recv, args[0], sig, IsAccessTools: false);
            }

            if (isCtor && tType == "HarmonyLib.HarmonyMethod" && args.Length >= 1)
                return new SymHarmonyMethod(args[0]);

            return new SymUnknown($"{tType}.{tMethod}");
        }

        private static SymVal ArgSym(int ilArgIndex, int instanceOffset) => new SymArg(ilArgIndex - instanceOffset);

        private static void Enqueue(Queue<VmState> work, int targetOffset, List<SymVal> stack, Dictionary<int, SymVal> locals)
        {
            if (work.Count > 512) return;
            // Clone mutable SymTypeArray entries so branch paths don't overwrite each other.
            var clonedStack = stack.Select(CloneSym).ToImmutableArray();
            var clonedLocals = locals.ToDictionary(kv => kv.Key, kv => CloneSym(kv.Value));
            work.Enqueue(new VmState(targetOffset, clonedStack, clonedLocals));
        }

        private static SymVal CloneSym(SymVal v) =>
            v is SymTypeArray ta ? new SymTypeArray(ta.Elements.Select(CloneSym).ToArray()) : v;

        private string ResolveEntityTypeName(int token)
        {
            try
            {
                return _index.GetEntityTypeName(_modAsm.Mr, MetadataTokens.EntityHandle(token));
            }
            catch { return "<unknown>"; }
        }

        private bool IsTypeEmptyTypesField(int token)
        {
            try
            {
                var eh = MetadataTokens.EntityHandle(token);
                if (eh.Kind != HandleKind.MemberReference) return false;
                var mem = _modAsm.Mr.GetMemberReference((MemberReferenceHandle)eh);
                return mem.GetKind() == MemberReferenceKind.Field
                    && _index.GetEntityTypeName(_modAsm.Mr, mem.Parent) == "System.Type"
                    && _modAsm.Mr.GetString(mem.Name) == "EmptyTypes";
            }
            catch { return false; }
        }

        private bool TryDescribeCallable(
            int token,
            out string targetType,
            out string targetMethod,
            out bool hasThis,
            out int paramCount,
            out bool hasReturn)
        {
            targetType = "";
            targetMethod = "";
            hasThis = false;
            paramCount = 0;
            hasReturn = false;

            try
            {
                EntityHandle eh = MetadataTokens.EntityHandle(token);
                var mr = _modAsm.Mr;
                var sp = new SigProvider();
                if (eh.Kind == HandleKind.MethodDefinition)
                {
                    var md = mr.GetMethodDefinition((MethodDefinitionHandle)eh);
                    var td = mr.GetTypeDefinition(md.GetDeclaringType());
                    targetType = MetadataIndex.GetTypeDefFullName(mr, td);
                    targetMethod = mr.GetString(md.Name);
                    var sig = md.DecodeSignature(sp, mr);
                    hasThis = sig.Header.IsInstance;
                    paramCount = sig.ParameterTypes.Length;
                    hasReturn = sig.ReturnType.FullName != "System.Void";
                    return true;
                }
                if (eh.Kind == HandleKind.MemberReference)
                {
                    var mem = mr.GetMemberReference((MemberReferenceHandle)eh);
                    if (mem.GetKind() != MemberReferenceKind.Method) return false;
                    targetType = _index.GetEntityTypeName(mr, mem.Parent);
                    targetMethod = mr.GetString(mem.Name);
                    var sig = mem.DecodeMethodSignature(sp, mr);
                    hasThis = sig.Header.IsInstance;
                    paramCount = sig.ParameterTypes.Length;
                    hasReturn = sig.ReturnType.FullName != "System.Void";
                    return true;
                }
                if (eh.Kind == HandleKind.MethodSpecification)
                {
                    var ms = mr.GetMethodSpecification((MethodSpecificationHandle)eh);
                    return TryDescribeCallable(MetadataTokens.GetToken(ms.Method), out targetType, out targetMethod, out hasThis, out paramCount, out hasReturn);
                }
            }
            catch { }
            return false;
        }

        private static SymVal TakeLast(List<SymVal> s)
        {
            var last = s[^1];
            s.RemoveAt(s.Count - 1);
            return last;
        }

        private static ushort ReadU16(byte[] il, ref int offset)
        {
            ushort v = BinaryPrimitives.ReadUInt16LittleEndian(il.AsSpan(offset, 2));
            offset += 2;
            return v;
        }

        private static int ReadI32(byte[] il, ref int offset)
        {
            int v = BinaryPrimitives.ReadInt32LittleEndian(il.AsSpan(offset, 4));
            offset += 4;
            return v;
        }

        private static long ReadI64(byte[] il, ref int offset)
        {
            long v = BinaryPrimitives.ReadInt64LittleEndian(il.AsSpan(offset, 8));
            offset += 8;
            return v;
        }

        private sealed record VmState(int Offset, ImmutableArray<SymVal> Stack, Dictionary<int, SymVal> Locals);
    }
}
