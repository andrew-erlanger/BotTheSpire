using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.Json;
using BotTheSpire.PureCs;
using BotTheSpire.PureCs.Runtime;
using BotTheSpire.PureCs.Tokenizer;

namespace BotTheSpire.PureCs.Tests;

internal sealed class GoldenCase
{
    public string Name { get; init; } = "";
    public int Kind { get; init; }
    public int NSeats { get; init; }
    public int ActSeat { get; init; }
    public int NActions { get; init; }
    public int Floor { get; init; }
    public int StepId { get; init; }
    public byte[] RawFrame { get; init; } = Array.Empty<byte>();
    public Dictionary<string, Tensor> Inputs { get; init; } = new();
    public Dictionary<string, Tensor> RefOutputs { get; init; } = new();

    public static GoldenCase Load(string path)
    {
        using var fs = File.OpenRead(path);
        using var br = new BinaryReader(fs, Encoding.UTF8);
        var magic = br.ReadBytes(4);
        if (magic[0] != 'G' || magic[1] != 'C' || magic[2] != 'S' || magic[3] != '1')
            throw new InvalidDataException($"Bad gcase magic in {path}");

        int kind = br.ReadInt32();
        int nSeats = br.ReadInt32();
        int actSeat = br.ReadInt32();
        int nActions = br.ReadInt32();
        int floor = br.ReadInt32();
        int stepId = br.ReadInt32();
        int rawLen = (int)br.ReadUInt32();
        byte[] raw = br.ReadBytes(rawLen);

        int nIn = (int)br.ReadUInt32();
        var inputs = new Dictionary<string, Tensor>(nIn);
        for (int i = 0; i < nIn; i++)
        {
            var (name, t) = ReadTensor(br);
            inputs[name] = t;
        }
        int nOut = (int)br.ReadUInt32();
        var outs = new Dictionary<string, Tensor>(nOut);
        for (int i = 0; i < nOut; i++)
        {
            var (name, t) = ReadTensor(br);
            outs[name] = t;
        }

        return new GoldenCase
        {
            Name = Path.GetFileName(path),
            Kind = kind,
            NSeats = nSeats,
            ActSeat = actSeat,
            NActions = nActions,
            Floor = floor,
            StepId = stepId,
            RawFrame = raw,
            Inputs = inputs,
            RefOutputs = outs,
        };
    }

    private static (string Name, Tensor Tensor) ReadTensor(BinaryReader br)
    {
        int nl = (int)br.ReadUInt32();
        string name = Encoding.UTF8.GetString(br.ReadBytes(nl));
        int dtCode = (int)br.ReadUInt32();
        int nd = (int)br.ReadUInt32();
        var shape = new int[nd];
        for (int i = 0; i < nd; i++) shape[i] = (int)br.ReadUInt32();
        int bl = (int)br.ReadUInt32();
        byte[] raw = br.ReadBytes(bl);

        Tensor.ComputeStrides(shape, out int n);
        Tensor t = dtCode switch
        {
            1 => MakeFloat(shape, raw, n),
            2 => MakeInt64(shape, raw, n),
            3 => MakeBool(shape, raw, n),
            4 => MakeInt32(shape, raw, n),
            6 => MakeUInt8(shape, raw, n),
            7 => MakeInt16(shape, raw, n),
            _ => throw new NotSupportedException($"gcase dtype code {dtCode}"),
        };
        return (name, t);
    }

    private static Tensor MakeFloat(int[] shape, byte[] raw, int n)
    {
        var f = new float[n];
        Buffer.BlockCopy(raw, 0, f, 0, raw.Length);
        return new Tensor(DType.Float32, shape, f: f);
    }

    private static Tensor MakeInt64(int[] shape, byte[] raw, int n)
    {
        var arr = new long[n];
        Buffer.BlockCopy(raw, 0, arr, 0, raw.Length);
        return new Tensor(DType.Int64, shape, i: arr);
    }

    private static Tensor MakeInt32(int[] shape, byte[] raw, int n)
    {
        var arr = new long[n];
        ReadOnlySpan<byte> s = raw;
        for (int i = 0; i < n; i++) arr[i] = BinaryPrimitives.ReadInt32LittleEndian(s.Slice(i * 4, 4));
        return new Tensor(DType.Int32, shape, i: arr);
    }

    private static Tensor MakeInt16(int[] shape, byte[] raw, int n)
    {
        var arr = new long[n];
        ReadOnlySpan<byte> s = raw;
        for (int i = 0; i < n; i++) arr[i] = BinaryPrimitives.ReadInt16LittleEndian(s.Slice(i * 2, 2));
        return new Tensor(DType.Int16, shape, i: arr);
    }

    private static Tensor MakeUInt8(int[] shape, byte[] raw, int n)
    {
        var arr = new long[n];
        for (int i = 0; i < n; i++) arr[i] = raw[i];
        return new Tensor(DType.UInt8, shape, i: arr);
    }

    private static Tensor MakeBool(int[] shape, byte[] raw, int n)
    {
        var b = new bool[n];
        for (int i = 0; i < n; i++) b[i] = raw[i] != 0;
        return new Tensor(DType.Bool, shape, b: b);
    }
}

public static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length >= 2 && args[0] == "--audit-il")
            return AuditWorkshopIl(args.Skip(1).ToArray());

        if (args.Length >= 1 && args[0] == "--audit-harmony-abi")
            return HarmonyAbiAudit.RunCli(args.Skip(1).ToArray());

        if (args.Length >= 1 && args[0] == "--test-platt")
            return RunPlattCalibrationTests();

        if (args.Length >= 3 && args[0] == "--smoke-btsm")
        {
            int iters = args.Length >= 4 && int.TryParse(args[3], out int nIt) ? Math.Max(1, nIt) : 6;
            double sloP95Ms = args.Length >= 5 && double.TryParse(args[4], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double slo) ? slo : 55.0;
            int smokeThreads = args.Length >= 6 && int.TryParse(args[5], out int th) ? th : 4;
            return RunBtsmRealWeightsSmoke(args[1], args[2], iters, sloP95Ms, smokeThreads);
        }

        if (args.Length >= 2 && args[0] == "--test-sketch")
            return RunSketchParityTests(args[1], args.Length >= 3 ? args[2] : null);

        if (args.Length >= 3 && args[0] == "--test-sgpt")
        {
            int sgptThreads = 4;
            bool bench135m = false;
            for (int i = 3; i < args.Length; i++)
            {
                if (args[i] == "--bench-135m") bench135m = true;
                else if (int.TryParse(args[i], out int t)) sgptThreads = t;
            }
            return RunSgptParityTests(args[1], args[2], sgptThreads, bench135m);
        }

        if (args.Length >= 3 && args[0] == "--sgpt-infer")
        {
            int sgptThreads = 4;
            string? outJson = null;
            for (int i = 3; i < args.Length; i++)
            {
                if (args[i] == "--out" && i + 1 < args.Length) { outJson = args[++i]; }
                else if (int.TryParse(args[i], out int t)) sgptThreads = t;
            }
            return RunSgptRealInfer(args[1], args[2], sgptThreads, outJson);
        }

        if (args.Length >= 5 && args[0] == "--live-run")
            return RunLiveSpireHostSmoke(args[1], args[2], args[3], args[4], args.Length >= 6 ? int.Parse(args[5]) : 20);

        if (args.Length < 2)
        {
            Console.WriteLine("Usage: BotTheSpire.PureCs.Tests <model.btsm> <golden_frames_dir> [threads=4] [vocab.json]");
            Console.WriteLine("       BotTheSpire.PureCs.Tests --audit-il <dll1> [dll2 ...]");
            Console.WriteLine("       BotTheSpire.PureCs.Tests --audit-harmony-abi [--refs <sts2-refs>] [--dist <dist-dir>]");
            Console.WriteLine("       BotTheSpire.PureCs.Tests --live-run <models_dir> <vocab.json> <SpireHost.dll> <game_dir> [target_floors=20]");
            return 2;
        }
        string modelPath = args[0];
        string goldenDir = args[1];
        int threads = args.Length >= 3 ? int.Parse(args[2]) : 4;

        var swLoad = Stopwatch.StartNew();
        var model = BtsmModel.Load(modelPath);
        swLoad.Stop();
        long memAfterLoadMb = GC.GetTotalMemory(true) / (1024 * 1024);
        Console.WriteLine($"Loaded {Path.GetFileName(modelPath)} in {swLoad.ElapsedMilliseconds} ms (slots={model.NumSlots}, nodes={model.Nodes.Length}, managed_ram={memAfterLoadMb} MB, threads={threads})");

        var runner = new MiniOnnxRunner(model, threads);
        var files = Directory.GetFiles(goldenDir, "*.gcase").OrderBy(f => f).ToArray();
        Console.WriteLine($"Running Gate 1 parity & latency test on {files.Length} golden frames...");

        var cases = files.Select(GoldenCase.Load).ToArray();
        // Profile frame 0 first!
        var prof = new Dictionary<OpCode, (int Count, double Ms)>();
        try
        {
            var sw0 = Stopwatch.StartNew();
            runner.Run(cases[0].Inputs, prof);
            sw0.Stop();
            Console.WriteLine($"Frame 0 profiled in {sw0.Elapsed.TotalMilliseconds:F1} ms. Top ops:");
            foreach (var kv in prof.OrderByDescending(x => x.Value.Ms).Take(12))
                Console.WriteLine($"  {kv.Key,-20} {kv.Value.Ms,7:F1} ms ({kv.Value.Count} calls)");
            Console.Out.Flush();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Frame 0 EXC: {ex.Message} | inner={ex.InnerException?.Message}");
            Console.Out.Flush();
        }
        int passed = 0;
        int failed = 0;
        int top1Agree = 0;
        double worstLogit = 0, worstVal = 0, worstPwin = 0;
        string worstCase = "";
        var latencies = new List<double>(cases.Length);

        for (int ci = 0; ci < cases.Length; ci++)
        {
            var c = cases[ci];
            Dictionary<string, Tensor> outs;
            var sw = Stopwatch.StartNew();
            try
            {
                outs = runner.Run(c.Inputs);
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine($"EXC  [{ci}] {c.Name} (k={c.Kind} p={c.NSeats} f={c.Floor} acts={c.NActions}): {ex.Message} | inner={ex.InnerException?.Message}");
                if (failed >= 5) break;
                continue;
            }
            sw.Stop();
            if (ci > 0) latencies.Add(sw.Elapsed.TotalMilliseconds);

            float[] gotL = outs["logits"].F!;
            float[] refL = c.RefOutputs["logits"].F!;
            float gotV = outs["value"].F![0];
            float refV = c.RefOutputs["value"].F![0];
            float gotP = outs["pwin_logit"].F![0];
            float refP = c.RefOutputs["pwin_logit"].F![0];

            double maxDl = 0;
            int argGot = 0, argRef = 0;
            float bestGot = float.NegativeInfinity, bestRef = float.NegativeInfinity;
            for (int a = 0; a < c.NActions; a++)
            {
                double d = Math.Abs(gotL[a] - refL[a]);
                if (d > maxDl) maxDl = d;
                if (gotL[a] > bestGot) { bestGot = gotL[a]; argGot = a; }
                if (refL[a] > bestRef) { bestRef = refL[a]; argRef = a; }
            }
            double dv = Math.Abs(gotV - refV);
            double dp = Math.Abs(gotP - refP);

            if (maxDl > worstLogit) { worstLogit = maxDl; worstCase = c.Name; }
            if (dv > worstVal) worstVal = dv;
            if (dp > worstPwin) worstPwin = dp;

            bool okTop1 = argGot == argRef;
            if (okTop1) top1Agree++;
            bool ok = maxDl < 0.002 && dv < 0.002 && dp < 0.002 && okTop1 && !double.IsNaN(maxDl);
            if (ok) passed++;
            else
            {
                failed++;
                Console.WriteLine($"FAIL [{ci}] {c.Name} (k={c.Kind} p={c.NSeats} f={c.Floor} acts={c.NActions}): max|dl|={maxDl:E3} |dv|={dv:E3} |dp|={dp:E3} top1={argGot} vs {argRef}");
            }
            if ((ci + 1) % 25 == 0 || ci == 0)
            {
                Console.WriteLine($"  progress {ci + 1}/{cases.Length}: passed={passed} failed={failed} last_ms={sw.Elapsed.TotalMilliseconds:F1} max_dl={worstLogit:E2}");
                Console.Out.Flush();
            }
        }

        latencies.Sort();
        double p50 = latencies[latencies.Count / 2];
        double p95 = latencies[(int)(latencies.Count * 0.95)];
        double avg = latencies.Average();
        long peakRamMb = GC.GetTotalMemory(false) / (1024 * 1024);

        Console.WriteLine("=== GATE 1 SUMMARY ===");
        Console.WriteLine($"Passed:     {passed}/{cases.Length} (top1_agree={top1Agree}/{cases.Length})");
        Console.WriteLine($"Max diffs:  logit={worstLogit:E3} ({worstCase}), value={worstVal:E3}, pwin={worstPwin:E3}");
        Console.WriteLine($"Latency:    avg={avg:F1} ms, p50={p50:F1} ms, p95={p95:F1} ms (threads={threads})");
        Console.WriteLine($"ManagedRAM: {peakRamMb} MB");

        // ---- GATE 2: Single-frame SpireTokenizer bit-exact parity + End-to-End Frame->Logits ----
        if (args.Length >= 4)
        {
            string vocabPath = args[3];
            var vocab = VocabIndex.Load(vocabPath);
            var tokCfg = TokenizerConfig.FromMetaJson(model.MetaJson);
            var tokenizer = new SpireTokenizer(vocab, tokCfg);

            Console.WriteLine($"\nRunning Gate 2 bit-exact tokenizer + E2E test on {cases.Length} golden frames...");
            int tokExact = 0;
            int e2ePassed = 0;
            int e2eTop1 = 0;
            double e2eWorstL = 0, e2eWorstV = 0, e2eWorstP = 0;
            var tokMs = new List<double>(cases.Length);
            var e2eMs = new List<double>(cases.Length);
            int mismatchPrinted = 0;

            for (int ci = 0; ci < cases.Length; ci++)
            {
                var c = cases[ci];
                var swT = Stopwatch.StartNew();
                var gotIn = tokenizer.Tokenize(c.RawFrame, out int gotActs, out _);
                swT.Stop();
                tokMs.Add(swT.Elapsed.TotalMilliseconds);

                bool exact = gotActs == c.NActions;
                string? diffMsg = exact ? null : $"nActions {gotActs} != {c.NActions}";
                if (exact)
                {
                    foreach (var kv in c.Inputs)
                    {
                        if (!gotIn.TryGetValue(kv.Key, out var gt))
                        {
                            exact = false; diffMsg = $"missing key {kv.Key}"; break;
                        }
                        if (!TensorEqual(gt, kv.Value, out string why))
                        {
                            exact = false; diffMsg = $"{kv.Key}: {why}"; break;
                        }
                    }
                }
                if (exact) tokExact++;
                else if (mismatchPrinted < 10)
                {
                    mismatchPrinted++;
                    Console.WriteLine($"TOK MISMATCH [{ci}] {c.Name} (k={c.Kind} p={c.NSeats} f={c.Floor}): {diffMsg}");
                }

                // End-to-end inference using PureCs tokenizer output!
                var swE = Stopwatch.StartNew();
                var outs = runner.Run(gotIn);
                swE.Stop();
                e2eMs.Add(swT.Elapsed.TotalMilliseconds + swE.Elapsed.TotalMilliseconds);

                float[] gotL = outs["logits"].F!;
                float[] refL = c.RefOutputs["logits"].F!;
                float gotV = outs["value"].F![0];
                float refV = c.RefOutputs["value"].F![0];
                float gotP = outs["pwin_logit"].F![0];
                float refP = c.RefOutputs["pwin_logit"].F![0];

                double maxDl = 0;
                int argGot = 0, argRef = 0;
                float bestGot = float.NegativeInfinity, bestRef = float.NegativeInfinity;
                for (int a = 0; a < c.NActions; a++)
                {
                    double d = Math.Abs(gotL[a] - refL[a]);
                    if (d > maxDl) maxDl = d;
                    if (gotL[a] > bestGot) { bestGot = gotL[a]; argGot = a; }
                    if (refL[a] > bestRef) { bestRef = refL[a]; argRef = a; }
                }
                double dv = Math.Abs(gotV - refV);
                double dp = Math.Abs(gotP - refP);
                if (maxDl > e2eWorstL) e2eWorstL = maxDl;
                if (dv > e2eWorstV) e2eWorstV = dv;
                if (dp > e2eWorstP) e2eWorstP = dp;

                bool okTop1 = argGot == argRef;
                if (okTop1) e2eTop1++;
                if (maxDl < 0.002 && dv < 0.002 && dp < 0.002 && okTop1 && !double.IsNaN(maxDl))
                    e2ePassed++;
            }

            tokMs.Sort();
            e2eMs.Sort();
            Console.WriteLine("=== GATE 2 SUMMARY ===");
            Console.WriteLine($"Tokenizer bit-exact: {tokExact}/{cases.Length} (median={tokMs[tokMs.Count / 2]:F2} ms, p95={tokMs[(int)(tokMs.Count * 0.95)]:F2} ms)");
            Console.WriteLine($"E2E Frame->Logits:   {e2ePassed}/{cases.Length} (top1_agree={e2eTop1}/{cases.Length})");
            Console.WriteLine($"E2E max diffs:       logit={e2eWorstL:E3}, value={e2eWorstV:E3}, pwin={e2eWorstP:E3}");
            Console.WriteLine($"E2E total latency:   avg={e2eMs.Average():F1} ms, p50={e2eMs[e2eMs.Count / 2]:F1} ms, p95={e2eMs[(int)(e2eMs.Count * 0.95)]:F1} ms");
            return (passed == cases.Length && tokExact == cases.Length && e2ePassed == cases.Length) ? 0 : 1;
        }
        return passed == cases.Length ? 0 : 1;
    }

    private static bool TensorEqual(Tensor a, Tensor b, out string why)
    {
        if (!Tensor.SameShape(a.Shape, b.Shape))
        {
            why = $"shape [{string.Join(",", a.Shape)}] != [{string.Join(",", b.Shape)}]";
            return false;
        }
        if (a.B != null && b.B != null)
        {
            for (int i = 0; i < a.Length; i++)
                if (a.B[i] != b.B[i]) { why = $"bool[{i}] {a.B[i]} != {b.B[i]}"; return false; }
            why = "";
            return true;
        }
        if (a.I != null && b.I != null)
        {
            for (int i = 0; i < a.Length; i++)
                if (a.I[i] != b.I[i])
                {
                    string coord = a.Rank == 2 ? $"[{i / a.Shape[1]},{i % a.Shape[1]}]" : $"[{i}]";
                    why = $"int{coord} {a.I[i]} != {b.I[i]}";
                    return false;
                }
            why = "";
            return true;
        }
        why = $"dtype mismatch {a.DType} vs {b.DType}";
        return false;
    }

    private static int AuditWorkshopIl(string[] dllPaths)
    {
        string[] bannedNamespaces =
        {
            "System.Net.Sockets",
            "System.Net.Http",
            "System.Net.WebSockets",
            "System.Reflection.Emit",
            "System.Runtime.InteropServices.NativeLibrary",
            "System.Runtime.Loader",
            "System.CodeDom",
            "Microsoft.CodeAnalysis",
        };
        string[] bannedTypes =
        {
            "System.Diagnostics.Process",
            "System.Diagnostics.ProcessStartInfo",
            "System.Runtime.InteropServices.DllImportAttribute",
            "System.Runtime.InteropServices.NativeLibrary",
            "System.Net.HttpListener",
            "System.Net.WebClient",
            "System.Net.Sockets.TcpClient",
            "System.Net.Sockets.Socket",
            "System.Net.Sockets.NetworkStream",
            "MonoMod.Utils.DynamicMethodDefinition",
            "Godot.CSharpScript",
            "Godot.GDScript",
        };
        string[] bannedMemberRefs =
        {
            // Mega Crit Workshop Rule 2: No launching external programs / shell commands.
            "Godot.OS::ShellOpen",
            "Godot.OS::ShellShowInFileManager",
            "Godot.OS::CreateProcess",
            "Godot.OS::Execute",
            "Godot.OS::ExecuteWithPipe",
            "Godot.OS::Kill",
            // Mega Crit Workshop Rule 3: No loading DLLs/packs or generating code at runtime.
            "Godot.ProjectSettings::LoadResourcePack",
            "System.Reflection.Assembly::Load",
            "System.Reflection.Assembly::LoadFrom",
            "System.Reflection.Assembly::LoadFile",
            "System.Reflection.Assembly::UnsafeLoadFrom",
            "System.Runtime.Loader.AssemblyLoadContext::LoadFromAssemblyPath",
            "System.Runtime.Loader.AssemblyLoadContext::LoadFromStream",
            "System.Runtime.Loader.AssemblyLoadContext::LoadFromNativeImagePath",
            "System.Linq.Expressions.Expression::Compile",
        };

        int totalFindings = 0;
        foreach (string path in dllPaths)
        {
            using var fs = File.OpenRead(path);
            using var pe = new PEReader(fs);
            var mr = pe.GetMetadataReader();

            var findings = new List<string>();
            int pinvokes = 0;
            foreach (var mh in mr.MethodDefinitions)
            {
                var md = mr.GetMethodDefinition(mh);
                var imp = md.GetImport();
                if (!imp.Name.IsNil)
                {
                    pinvokes++;
                    string mName = mr.GetString(md.Name);
                    string modName = mr.GetString(mr.GetModuleReference(imp.Module).Name);
                    findings.Add($"P/Invoke: {mName} -> {modName}");
                }
            }

            foreach (var tr in mr.TypeReferences)
            {
                var t = mr.GetTypeReference(tr);
                string ns = mr.GetString(t.Namespace);
                string nm = mr.GetString(t.Name);
                string full = string.IsNullOrEmpty(ns) ? nm : $"{ns}.{nm}";
                if (bannedTypes.Contains(full) || bannedNamespaces.Any(b => full.StartsWith(b, StringComparison.Ordinal)))
                    findings.Add($"Banned TypeRef: {full}");
            }

            foreach (var mrh in mr.MemberReferences)
            {
                var m = mr.GetMemberReference(mrh);
                if (m.Parent.Kind != HandleKind.TypeReference) continue;
                var tr = mr.GetTypeReference((TypeReferenceHandle)m.Parent);
                string ns = mr.GetString(tr.Namespace);
                string tn = mr.GetString(tr.Name);
                string parent = string.IsNullOrEmpty(ns) ? tn : $"{ns}.{tn}";
                string sig = $"{parent}::{mr.GetString(m.Name)}";
                if (bannedMemberRefs.Contains(sig))
                    findings.Add($"Banned MemberRef: {sig}");
            }

            Console.WriteLine($"[IL AUDIT] {Path.GetFileName(path)} ({new FileInfo(path).Length / 1024} KB): TypeRefs={mr.TypeReferences.Count}, MemberRefs={mr.MemberReferences.Count}, P/Invokes={pinvokes}, Findings={findings.Count}");
            foreach (string f in findings) Console.WriteLine($"  !! {f}");
            totalFindings += findings.Count;
        }

        Console.WriteLine(totalFindings == 0
            ? "=== WORKSHOP IL AUDIT: CLEAN (0 banned APIs, 0 P/Invokes) ==="
            : $"=== WORKSHOP IL AUDIT: FAILED ({totalFindings} findings) ===");
        int abiRc = HarmonyAbiAudit.RunForWorkshopAudit(dllPaths);
        return (totalFindings == 0 && abiRc == 0) ? 0 : 1;
    }

    private static int RunLiveSpireHostSmoke(string modelsDir, string vocabPath, string spireHostDll, string gameDir, int targetFloors)
    {
        Console.WriteLine($"Loading PureCsEngine from {modelsDir} (threads=4)...");
        var engine = PureCsEngine.Load(modelsDir, vocabPath, threads: 4);
        Console.WriteLine($"Loaded {engine.PrimaryModelName} in {engine.LoadMs:F1} ms");

        var vocab = VocabIndex.Load(vocabPath);
        int ic = vocab.Id("character", "IRONCLAD");
        int si = vocab.Id("character", "SILENT");
        int de = vocab.Id("character", "DEFECT");
        int ne = vocab.Id("character", "NECROBINDER");

        var psi = new ProcessStartInfo
        {
            FileName = "/opt/dotnet/dotnet",
            Arguments = $"\"{spireHostDll}\" --serve",
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.Environment["SPIREHOST_GAME_DIR"] = gameDir;
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start SpireHost");
        var stdin = proc.StandardInput.BaseStream;
        var stdout = proc.StandardOutput.BaseStream;

        // RESET command (16 int32 words = 64 bytes, schema 7.1)
        int resetFlags = (1 << 0) | (1 << 1) | (1 << 2) | (1 << 3) | (1 << 4) | (1 << 8) | (1 << 9) | (1 << 11) | (1 << 12) | (1 << 13);
        var resetWords = new int[16];
        resetWords[0] = 0x4D435053; // "SPCM"
        resetWords[1] = 1;          // CmdType.RESET
        resetWords[2] = 4;          // n_seats (4P Mixed Co-op!)
        resetWords[3] = 0;          // ViewMode.TEAM
        resetWords[4] = -1;         // view_seat
        resetWords[5] = 10;         // Ascension 10!
        resetWords[6] = ic;
        resetWords[7] = si;
        resetWords[8] = de;
        resetWords[9] = ne;
        resetWords[10] = 1;         // seed_present
        resetWords[11] = 20261212;  // seed_lo
        resetWords[12] = 0;         // seed_hi
        resetWords[13] = resetFlags;
        resetWords[14] = 0;         // max_decisions (default)
        resetWords[15] = 0;         // reserved
        SendMsg(stdin, resetWords);

        var stepWords = new int[4];
        stepWords[0] = 0x4D435053;
        stepWords[1] = 2; // CmdType.STEP

        int steps = 0;
        int maxFloor = 0;
        int lastFloor = -1;
        int errors = 0;
        var lats = new List<double>();
        var cycleBans = new Dictionary<ulong, List<int>>();
        var kindVisits = new Dictionary<int, int>();
        var swTotal = Stopwatch.StartNew();

        while (steps < 1500)
        {
            byte[] frame = RecvMsg(stdout);
            int msgType = BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(Schema.HMsgType * 4, 4));
            int stepId = BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(Schema.HStepId * 4, 4));
            int nActions = BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(Schema.HNActions * 4, 4));
            int floor = BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan((Schema.GlobalWord0 + Schema.GTotalFloor) * 4, 4));
            int kind = BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan((Schema.GlobalWord0 + Schema.GKind) * 4, 4));
            int result = BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(11 * 4, 4));

            if (floor > maxFloor) { maxFloor = floor; cycleBans.Clear(); }
            if (msgType == 2 || nActions <= 0) // TERMINAL
            {
                Console.WriteLine($"[LiveRun] TERMINAL at step={steps} floor={floor} result={result}");
                break;
            }
            if (floor >= targetFloors)
            {
                Console.WriteLine($"[LiveRun] Reached target floor={floor} at step={steps}!");
                break;
            }

            // Lightweight state-hash CycleBan (matches SpireHost eval: prevents Reward <-> CardReward open/back cycles)
            ulong h = 14695981039346656037UL;
            for (int i = 64; i < frame.Length; i++) h = (h ^ frame[i]) * 1099511628211UL;
            cycleBans.TryGetValue(h, out var bans);

            var rep = engine.Infer(frame, "IRONCLAD", seat: -1, temperature: 0f, bannedRows: bans);
            if (!rep.Ok)
            {
                errors++;
                Console.WriteLine($"[LiveRun] ERROR at step={steps} floor={floor} kind={kind}: {rep.Error}");
                break;
            }
            if (bans == null) { bans = new List<int>(); cycleBans[h] = bans; }
            bans.Add(rep.ActionRow);
            kindVisits.TryGetValue(kind, out int kc);
            kindVisits[kind] = kc + 1;
            lats.Add(rep.InferMs);

            if (floor != lastFloor)
            {
                lastFloor = floor;
                Console.WriteLine($"  [Floor {floor,2}] step={steps,4} kind={kind} acts={nActions,2} act={rep.ActionRow,2} val={rep.Value:F3} infer={rep.InferMs:F1}ms");
                Console.Out.Flush();
            }

            stepWords[2] = stepId;
            stepWords[3] = rep.ActionRow;
            SendMsg(stdin, stepWords);
            steps++;
        }

        // QUIT
        var quitWords = new int[2];
        quitWords[0] = 0x4D435053; quitWords[1] = 3;
        try { SendMsg(stdin, quitWords); } catch { }
        try { proc.WaitForExit(2000); } catch { }
        if (!proc.HasExited) proc.Kill();

        lats.Sort();
        long ramMb = GC.GetTotalMemory(true) / (1024 * 1024);
        Console.WriteLine("=== LIVE 4P A10 PURE-C# SMOKE SUMMARY ===");
        Console.WriteLine($"Lineup:     4P Mixed (IC+SI+DE+NE) A10, seed=20261212, ZERO Python / ZERO ONNX");
        Console.WriteLine($"Progress:   max_floor={maxFloor}, decisions={steps}, errors={errors}, wall={swTotal.Elapsed.TotalSeconds:F1}s");
        Console.WriteLine($"Kinds:      {string.Join(", ", kindVisits.OrderBy(k => k.Key).Select(k => $"k{k.Key}={k.Value}"))}");
        if (lats.Count > 0)
            Console.WriteLine($"Latency:    avg={lats.Average():F1} ms, p50={lats[lats.Count / 2]:F1} ms, p95={lats[(int)(lats.Count * 0.95)]:F1} ms, max={lats[^1]:F1} ms");
        Console.WriteLine($"ManagedRAM: {ramMb} MB (post-GC)");
        return (errors == 0 && maxFloor >= targetFloors) ? 0 : 1;
    }

    private static void SendMsg(Stream s, int[] words)
    {
        int byteLen = words.Length * 4;
        var buf = new byte[4 + byteLen];
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0, 4), byteLen);
        Buffer.BlockCopy(words, 0, buf, 4, byteLen);
        s.Write(buf, 0, buf.Length);
        s.Flush();
    }

    private static byte[] RecvMsg(Stream s)
    {
        var lenBuf = new byte[4];
        ReadExact(s, lenBuf);
        int len = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
        var payload = new byte[len];
        ReadExact(s, payload);
        return payload;
    }

    private static int RunPlattCalibrationTests()
    {
        Console.WriteLine("=== PureCs Floor-Aware Platt Calibration Unit Test ===");
        string meta3 = """{"pwin_platt_a":0.47635,"pwin_platt_c":-4.47339,"pwin_platt_b":5.66120,"pwin_platt_floor_scale":48.0}""";
        var p3 = PwinPlattConfig.TryParse(meta3);
        if (!p3.Enabled) throw new Exception("Expected 3-param Platt enabled");

        // Backwards compat: missing pwin_platt_a -> raw sigmoid
        var pNone = PwinPlattConfig.TryParse("""{"version":510}""");
        if (pNone.Enabled) throw new Exception("Expected missing pwin_platt_a disabled");

        // Backwards compat: 2-param Platt (missing c -> c=0)
        var p2 = PwinPlattConfig.TryParse("""{"pwin_platt_a":0.16035,"pwin_platt_b":2.58049}""");
        if (!p2.Enabled || MathF.Abs(p2.C) > 1e-6f) throw new Exception("Expected 2-param Platt with c=0");

        // Floor extraction & clamping
        var fakeFrame = new byte[128];
        BinaryPrimitives.WriteInt32LittleEndian(fakeFrame.AsSpan((Schema.GlobalWord0 + Schema.GTotalFloor) * 4, 4), 0);
        if (PureCsEngine.ExtractTotalFloor(fakeFrame) != 1) throw new Exception("Expected floor=0 -> 1");
        BinaryPrimitives.WriteInt32LittleEndian(fakeFrame.AsSpan((Schema.GlobalWord0 + Schema.GTotalFloor) * 4, 4), 99);
        if (PureCsEngine.ExtractTotalFloor(fakeFrame) != 60) throw new Exception("Expected floor=99 -> 60");
        BinaryPrimitives.WriteInt32LittleEndian(fakeFrame.AsSpan((Schema.GlobalWord0 + Schema.GTotalFloor) * 4, 4), 24);
        if (PureCsEngine.ExtractTotalFloor(fakeFrame) != 24) throw new Exception("Expected floor=24 -> 24");

        (string Label, float Logit, int Floor)[] cases =
        {
            ("Act 1 (Fl 1)", -5.33f, 1),
            ("Act 1 (Fl 8)", -5.33f, 8),
            ("Act 2 (Fl 24)", -0.82f, 24),
            ("Act 3 normal (Fl 45)", 2.39f, 45),
            ("Act 3 blunder (Fl 45)", -3.00f, 45),
        };
        foreach (var (label, logit, fl) in cases)
        {
            float raw = pNone.Calibrate(logit, fl);
            float cal = p3.Calibrate(logit, fl);
            Console.WriteLine($"  {label,-22} logit={logit,6:F2} floor={fl,2} | raw={raw * 100f,5:F1}% -> cal={cal * 100f,5:F1}%");
        }

        float act3Norm = p3.Calibrate(2.39f, 45);
        float act3Blunder = p3.Calibrate(-3.00f, 45);
        Console.WriteLine($"  Act 3 blunder delta: {(act3Blunder - act3Norm) * 100f:+0.0;-0.0} pp");
        if (p3.Calibrate(-5.33f, 1) < 0.85f) throw new Exception("Act 1 calibrated pwin too low");
        if (act3Norm - act3Blunder < 0.30f) throw new Exception("Act 3 blunder delta too small");
        Console.WriteLine("PASS: all PureCs Platt calibration assertions succeeded.");
        return 0;
    }

    private static int RunSketchParityTests(string parityJsonPath, string? btskPath)
    {
        Console.WriteLine($"=== PureCs QuickDraw Sketch-CNN Parity Test ({parityJsonPath}) ===");
        SketchClassifier clf = string.IsNullOrEmpty(btskPath)
            ? (SketchClassifier.LoadEmbedded() ?? throw new InvalidOperationException("Embedded sketch_cnn.btsk not found!"))
            : SketchClassifier.Load(btskPath);
        Console.WriteLine($"Loaded SketchClassifier v{clf.FormatVersion} ({(string.IsNullOrEmpty(btskPath) ? "embedded resource" : btskPath)}): {clf.NumClasses} classes | SIMD={System.Numerics.Vector.IsHardwareAccelerated} (vecF={System.Numerics.Vector<float>.Count})");

        using var doc = JsonDocument.Parse(File.ReadAllText(parityJsonPath));
        var root = doc.RootElement;
        int total = root.GetArrayLength();
        int top1Agree = 0;
        int top2Agree = 0;
        int trueCorrect = 0;
        double worstLogitDiff = 0;
        double worstProbDiff = 0;
        var lats = new List<double>(total);

        // Warmup JIT on case 0
        {
            var c0 = root[0];
            var st0 = ParseParityStrokes(c0.GetProperty("strokes"));
            clf.Classify(st0);
        }

        for (int i = 0; i < total; i++)
        {
            var item = root[i];
            string trueLabel = item.GetProperty("true_label").GetString() ?? "";
            string refTop1 = item.GetProperty("ref_top1").GetString() ?? "";
            float refTop1Prob = item.GetProperty("ref_top1_prob").GetSingle();
            string refTop2 = item.GetProperty("ref_top2").GetString() ?? "";
            var refLogitsEl = item.GetProperty("ref_logits");
            float[] refLogits = new float[refLogitsEl.GetArrayLength()];
            for (int k = 0; k < refLogits.Length; k++) refLogits[k] = refLogitsEl[k].GetSingle();

            var strokes = ParseParityStrokes(item.GetProperty("strokes"));
            SketchPrediction pred = clf.Classify(strokes, returnLogits: true);
            lats.Add(pred.InferMs);

            double maxDl = 0;
            for (int k = 0; k < refLogits.Length; k++)
            {
                double d = Math.Abs(pred.Logits![k] - refLogits[k]);
                if (d > maxDl) maxDl = d;
            }
            double dp = Math.Abs(pred.Top1Prob - refTop1Prob);
            if (maxDl > worstLogitDiff) worstLogitDiff = maxDl;
            if (dp > worstProbDiff) worstProbDiff = dp;

            bool eq1 = string.Equals(pred.Top1Label, refTop1, StringComparison.Ordinal);
            bool eq2 = string.Equals(pred.Top2Label, refTop2, StringComparison.Ordinal);
            if (eq1) top1Agree++;
            if (eq2) top2Agree++;
            if (string.Equals(pred.Top1Label, trueLabel, StringComparison.Ordinal)) trueCorrect++;

            if (!eq1 || maxDl > 5e-3)
            {
                Console.WriteLine($"  DIFF [{i}] true={trueLabel} got={pred.Top1Label}({pred.Top1Prob:F3}) ref={refTop1}({refTop1Prob:F3}) max_dl={maxDl:E3}");
            }
        }

        lats.Sort();
        double avg = lats.Average();
        double p50 = lats[lats.Count / 2];
        double p95 = lats[(int)(lats.Count * 0.95)];

        Console.WriteLine($"Top-1 C#/Python agree: {top1Agree}/{total} ({100.0 * top1Agree / total:F1}%)");
        Console.WriteLine($"Top-2 C#/Python agree: {top2Agree}/{total} ({100.0 * top2Agree / total:F1}%)");
        Console.WriteLine($"Sample true accuracy:  {trueCorrect}/{total} ({100.0 * trueCorrect / total:F1}%)");
        Console.WriteLine($"Max diffs:             logit={worstLogitDiff:E3}, prob={worstProbDiff:E3}");
        Console.WriteLine($"Latency (Pure C#):     avg={avg:F3} ms, p50={p50:F3} ms, p95={p95:F3} ms");

        bool pass = top1Agree == total && worstLogitDiff < 5e-3;
        Console.WriteLine(pass ? "=== SKETCH PARITY: PASS ===" : "=== SKETCH PARITY: FAIL ===");
        return pass ? 0 : 1;
    }

    private static List<IReadOnlyList<(float X, float Y)>> ParseParityStrokes(JsonElement strokesEl)
    {
        var list = new List<IReadOnlyList<(float X, float Y)>>(strokesEl.GetArrayLength());
        foreach (var stEl in strokesEl.EnumerateArray())
        {
            var pts = new (float X, float Y)[stEl.GetArrayLength()];
            int idx = 0;
            foreach (var ptEl in stEl.EnumerateArray())
            {
                pts[idx++] = (ptEl[0].GetSingle(), ptEl[1].GetSingle());
            }
            list.Add(pts);
        }
        return list;
    }

    private static int RunSgptParityTests(string sgptPath, string parityJsonPath, int threads, bool bench135m)
    {
        Console.WriteLine($"=== PureCs SpireGptRunner (SGTP v1) C# vs Python Parity Test ===");
        Console.WriteLine($"Model: {sgptPath} | Parity: {parityJsonPath} | Threads: {threads} | SIMD: {System.Numerics.Vector.IsHardwareAccelerated} (vecF={System.Numerics.Vector<float>.Count}, vecB={System.Numerics.Vector<byte>.Count})");

        using var runner = SpireGptRunner.Load(sgptPath, threads);
        Console.WriteLine($"Loaded {runner.ModelName} in {runner.LoadMs:F2} ms (layers={runner.Header.NumLayers}, hidden={runner.Header.HiddenSize}, inter={runner.Header.IntermediateSize}, heads={runner.Header.NumHeads}/{runner.Header.NumKvHeads}, headDim={runner.Header.HeadDim}, vocab={runner.Header.VocabSize}, tied={runner.Header.TieWordEmbeddings})");

        using var doc = JsonDocument.Parse(File.ReadAllText(parityJsonPath));
        JsonElement root = doc.RootElement;

        int[] probeIds = root.GetProperty("probe_ids").EnumerateArray().Select(e => e.GetInt32()).ToArray();
        float[] refPrefill = root.GetProperty("prefill_logits").EnumerateArray().Select(e => e.GetSingle()).ToArray();
        int genSteps = root.GetProperty("gen_steps").GetInt32();
        int[] refGenIds = root.GetProperty("greedy_generated_ids").EnumerateArray().Select(e => e.GetInt32()).ToArray();

        var refStepLogits = new Dictionary<int, float[]>();
        if (root.TryGetProperty("step_logits", out JsonElement slEl))
        {
            foreach (JsonProperty prop in slEl.EnumerateObject())
            {
                int stepIdx = int.Parse(prop.Name);
                refStepLogits[stepIdx] = prop.Value.EnumerateArray().Select(e => e.GetSingle()).ToArray();
            }
        }

        // 1. Prefill parity check
        float[] gotPrefill = runner.ForwardSequence(probeIds);
        double prefillMaxDiff = 0.0;
        double dot = 0.0, n1 = 0.0, n2 = 0.0;
        for (int i = 0; i < refPrefill.Length; i++)
        {
            double d = Math.Abs(gotPrefill[i] - refPrefill[i]);
            if (d > prefillMaxDiff) prefillMaxDiff = d;
            dot += (double)gotPrefill[i] * refPrefill[i];
            n1 += (double)gotPrefill[i] * gotPrefill[i];
            n2 += (double)refPrefill[i] * refPrefill[i];
        }
        double prefillCos = (n1 > 0 && n2 > 0) ? dot / (Math.Sqrt(n1) * Math.Sqrt(n2)) : 0.0;
        Console.WriteLine($"[1/5] Prefill logits:       max_diff={prefillMaxDiff:E3}, cosine={prefillCos:F8}");

        // 2. Multi-token KV-cached greedy autoregressive parity check (16+ steps)
        double worstStepDiff = prefillMaxDiff;
        var stepDiffs = new List<string>();
        int[] gotGenIds = runner.GenerateTokens(
            probeIds,
            maxNewTokens: genSteps,
            temperature: 0.0f,
            stopTokenIds: null,
            onStepLogits: (step, logits) =>
            {
                if (refStepLogits.TryGetValue(step, out float[]? refL))
                {
                    double maxD = 0.0;
                    for (int i = 0; i < refL.Length; i++)
                    {
                        double d = Math.Abs(logits[i] - refL[i]);
                        if (d > maxD) maxD = d;
                    }
                    if (maxD > worstStepDiff) worstStepDiff = maxD;
                    stepDiffs.Add($"s{step}={maxD:E2}");
                }
            });

        int tokenMatches = 0;
        for (int i = 0; i < Math.Min(gotGenIds.Length, refGenIds.Length); i++)
        {
            if (gotGenIds[i] == refGenIds[i]) tokenMatches++;
        }
        bool exactTokens = gotGenIds.Length == refGenIds.Length && tokenMatches == refGenIds.Length;
        Console.WriteLine($"[2/5] KV-cached greedy:     {tokenMatches}/{refGenIds.Length} exact tokens (steps: {string.Join(", ", stepDiffs)})");
        Console.WriteLine($"      Python IDs: [{string.Join(", ", refGenIds)}]");
        Console.WriteLine($"      C#     IDs: [{string.Join(", ", gotGenIds)}]");

        // 3. BPE tokenizer merge + ByteLevel BPE round-trip verification
        int[] synthEnc = runner.Tokenizer.Encode("tok_4tok_5");
        bool synthMergeOk = synthEnc.Length == 1 && synthEnc[0] == 6; // merge (4, 5) -> 6
        bool byteBpeOk = VerifyByteLevelBpeRoundTrip();
        Console.WriteLine($"[3/5] BPE tokenizer:        synth_merge_ok={synthMergeOk} (got=[{string.Join(",", synthEnc)}]), byte_bpe_roundtrip_ok={byteBpeOk}");

        // 4. Sampling + Step-0 logit bias + Async cancellation test
        int[] sampledA = runner.GenerateTokens(probeIds, maxNewTokens: 8, temperature: 0.8f, topP: 0.9f, repetitionPenalty: 1.1f, seed: 42);
        int[] sampledB = runner.GenerateTokens(probeIds, maxNewTokens: 8, temperature: 0.8f, topP: 0.9f, repetitionPenalty: 1.1f, seed: 42);
        bool sampleDetOk = sampledA.Length == 8 && sampledA.SequenceEqual(sampledB);

        // Step-0 logit bias must suppress target token at step 0, and NEVER leak to step >= 1
        bool step0BiasOk = false;
        if (gotGenIds.Length >= 2)
        {
            int banTok = gotGenIds[0];
            var banDict = new Dictionary<int, float> { [banTok] = -1e9f };
            float step1BanLogit = float.NaN;
            int[] bannedGen = runner.GenerateTokens(
                probeIds, maxNewTokens: 4, temperature: 0.0f,
                onStepLogits: (st, lg) => { if (st == 1) step1BanLogit = lg[banTok]; },
                step0LogitBiases: banDict);
            bool bannedAt0 = bannedGen.Length > 0 && bannedGen[0] != banTok;
            bool unbannedAt1 = float.IsFinite(step1BanLogit) && step1BanLogit > -1e6f;

            // Default null bias still matches exact greedy parity
            int[] unbiasedAgain = runner.GenerateTokens(probeIds, maxNewTokens: genSteps, temperature: 0.0f, step0LogitBiases: null);
            step0BiasOk = bannedAt0 && unbannedAt1 && unbiasedAgain.SequenceEqual(gotGenIds);
        }

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelRes = runner.GenerateAsync("tok_4tok_5", new SgptGenerateOptions { MaxNewTokens = 16 }, cts.Token).GetAwaiter().GetResult();
        bool cancelOk = !cancelRes.Ok || cancelRes.TimedOutOrCancelled;
        Console.WriteLine($"[4/5] Sampling & Cancel:    deterministic_seeded_top_p={sampleDetOk}, step0_bias_ok={step0BiasOk}, pre_cancelled_ok={cancelOk}");

        // 5. Tiny model throughput & GC allocation check
        GC.Collect();
        GC.WaitForPendingFinalizers();
        // Warmup
        runner.GenerateTokens(probeIds, maxNewTokens: 16, temperature: 0.0f);
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var swTiny = Stopwatch.StartNew();
        const int tinyIters = 20;
        for (int it = 0; it < tinyIters; it++)
            runner.GenerateTokens(probeIds, maxNewTokens: 16, temperature: 0.0f);
        swTiny.Stop();
        long allocPerGen = (GC.GetAllocatedBytesForCurrentThread() - allocBefore) / tinyIters;
        double tinyTps = (tinyIters * 16.0) / swTiny.Elapsed.TotalSeconds;
        Console.WriteLine($"[5/5] Tiny decode speed:    {tinyTps:F1} tok/s (alloc/16-tok-gen={allocPerGen} bytes)");

        if (bench135m)
        {
            RunSmolLm135MBenchmark(threads);
        }

        bool pass = exactTokens && prefillMaxDiff < 1e-3 && worstStepDiff < 1e-3 && synthMergeOk && byteBpeOk && sampleDetOk && step0BiasOk && cancelOk;
        Console.WriteLine(pass
            ? $"=== SGTP PARITY: PASS (max_diff={worstStepDiff:E3}, exact_tokens={tokenMatches}/{refGenIds.Length}) ==="
            : $"=== SGTP PARITY: FAIL (max_diff={worstStepDiff:E3}, exact_tokens={tokenMatches}/{refGenIds.Length}) ===");
        return pass ? 0 : 1;
    }

    private static bool VerifyByteLevelBpeRoundTrip()
    {
        // Build a minimal GPT-2 ByteLevel BPE vocab covering ASCII bytes + common merges + special tokens
        var bs = new List<int>(256);
        for (int b = 33; b <= 126; b++) bs.Add(b);
        for (int b = 161; b <= 172; b++) bs.Add(b);
        for (int b = 174; b <= 255; b++) bs.Add(b);
        var cs = new List<int>(bs);
        int n = 0;
        for (int b = 0; b < 256; b++)
        {
            if (!bs.Contains(b)) { bs.Add(b); cs.Add(256 + n); n++; }
        }
        var byteToStr = new string[256];
        for (int i = 0; i < 256; i++) byteToStr[bs[i]] = ((char)cs[i]).ToString();

        var pieceList = new List<byte[]>();
        var typeList = new List<byte>();
        var symToId = new Dictionary<string, int>(StringComparer.Ordinal);
        int AddTok(string s, byte t = 0)
        {
            int id = pieceList.Count;
            pieceList.Add(Encoding.UTF8.GetBytes(s));
            typeList.Add(t);
            symToId[s] = id;
            return id;
        }
        for (int b = 0; b < 256; b++) AddTok(byteToStr[b], 0);
        int spMode = AddTok("<|mode:TUTOR|>", 1);
        int spImEnd = AddTok("<|im_end|>", 1);

        // Add merges: 't'+'h' -> "th", "th"+'e' -> "the", 'Ġ'+"the" -> "Ġthe"
        int idT = symToId["t"];
        int idH = symToId["h"];
        int idE = symToId["e"];
        int idSpace = symToId["\u0120"];
        int idTh = AddTok("th");
        int idThe = AddTok("the");
        int idSpThe = AddTok("\u0120the");

        var merges = new (uint Left, uint Right, uint Merged)[]
        {
            ((uint)idT, (uint)idH, (uint)idTh),
            ((uint)idTh, (uint)idE, (uint)idThe),
            ((uint)idSpace, (uint)idThe, (uint)idSpThe),
        };

        var tok = new SgptTokenizer(pieceList.ToArray(), typeList.ToArray(), merges, bosTokenId: -1, eosTokenId: spImEnd, padTokenId: -1, stopTokenIds: new[] { spImEnd });
        string sample = "<|mode:TUTOR|>\nHold the line, Ironclad! Δpwin=+4.2pp";
        int[] encoded = tok.Encode(sample);
        if (encoded.Length < 4 || encoded[0] != spMode) return false;
        if (!encoded.Contains(idSpThe)) return false; // Verify BPE merged " the" into idSpThe!
        string decoded = tok.Decode(encoded, skipSpecialTokens: false);
        return string.Equals(decoded, sample, StringComparison.Ordinal);
    }

    private static void RunSmolLm135MBenchmark(int threads)
    {
        Console.WriteLine($"\n--- Full-Scale SmolLM2-135M Synthetic Decode Benchmark (30L, h=576, i=1536, 9Q/3KV, vocab=16384, Q4_0+Q8_0, threads={threads}) ---");
        const int vocab = 16384;
        const int hidden = 576;
        const int inter = 1536;
        const int layers = 30;
        const int nHeads = 9;
        const int nKv = 3;
        const int headDim = 64;
        const int maxSeq = 256;

        byte[] sgptBytes = BuildSyntheticSgptBinary(vocab, hidden, inter, layers, nHeads, nKv, headDim, maxSeq);
        Console.WriteLine($"Built synthetic SmolLM2-135M SGTP binary: {sgptBytes.Length / (1024.0 * 1024.0):F2} MB");

        using var runner = SpireGptRunner.LoadFromBytes(sgptBytes, "smollm2-135m-bench.sgpt", threads);
        long ramMb = GC.GetTotalMemory(true) / (1024 * 1024);
        Console.WriteLine($"Loaded 135M model in {runner.LoadMs:F1} ms (managed_ram={ramMb} MB)");

        int[] prompt = Enumerable.Range(10, 64).ToArray(); // 64-token prompt
        // Warmup 4 tokens
        runner.GenerateTokens(prompt, maxNewTokens: 4, temperature: 0.0f);

        // Timed run: 64-tok prefill + 24-tok KV-cached decode
        var swPrefill = Stopwatch.StartNew();
        runner.ForwardSequence(prompt);
        swPrefill.Stop();

        var swFull = Stopwatch.StartNew();
        int[] gen = runner.GenerateTokens(prompt, maxNewTokens: 24, temperature: 0.0f);
        swFull.Stop();

        double prefillMs = swPrefill.Elapsed.TotalMilliseconds;
        double decodeOnlyMs = Math.Max(1.0, swFull.Elapsed.TotalMilliseconds - prefillMs);
        double decodeTps = gen.Length / (decodeOnlyMs / 1000.0);
        double e2eTps = gen.Length / (swFull.Elapsed.TotalSeconds);
        Console.WriteLine($"135M Prefill (64 tok): {prefillMs:F1} ms ({64.0 / (prefillMs / 1000.0):F1} tok/s)");
        Console.WriteLine($"135M Decode  (24 tok): {decodeOnlyMs:F1} ms ({decodeTps:F2} tok/s) | Total={swFull.Elapsed.TotalMilliseconds:F1} ms (e2e={e2eTps:F2} tok/s)");
    }

    private static byte[] BuildSyntheticSgptBinary(
        int vocab, int hidden, int inter, int layers, int nHeads, int nKv, int headDim, int maxSeq)
    {
        int kvDim = nKv * headDim;
        using var ms = new MemoryStream(80 * 1024 * 1024);
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        byte[] metaBytes = Encoding.UTF8.GetBytes("{\"model_name\":\"smollm2-135m-bench\",\"bos_token_id\":1,\"eos_token_id\":2,\"pad_token_id\":0,\"stop_token_ids\":[2]}");

        // Header (64 bytes)
        bw.Write(Encoding.ASCII.GetBytes("SGTP"));
        bw.Write(1u); // version
        bw.Write(1u); // arch
        bw.Write((uint)vocab);
        bw.Write((uint)hidden);
        bw.Write((uint)inter);
        bw.Write((uint)layers);
        bw.Write((uint)nHeads);
        bw.Write((uint)nKv);
        bw.Write((uint)headDim);
        bw.Write((uint)maxSeq);
        bw.Write(32u); // q_group_size
        bw.Write(100000.0f);
        bw.Write(1e-5f);
        bw.Write(1u); // FLAG_TIE_WORD_EMBEDDINGS
        bw.Write((uint)metaBytes.Length);
        bw.Write(metaBytes);
        PadTo32(bw, ms);

        // Vocab (tiny dummy pieces)
        bw.Write((uint)vocab);
        bw.Write(0u); // merges
        byte[] dummyPiece = Encoding.ASCII.GetBytes("t");
        for (int i = 0; i < vocab; i++)
        {
            bw.Write((ushort)1);
            bw.Write(0.0f);
            bw.Write((byte)0);
            bw.Write((byte)0);
            bw.Write(dummyPiece);
        }
        PadTo32(bw, ms);

        // Tensor specs
        var specs = new List<(string Name, byte DType, int[] Shape, long NBytes)>();
        long Q4Bytes(int r, int c) => ((long)r * c / 32) * 18;
        long Q8Bytes(int r, int c) => ((long)r * c / 32) * 34;
        long F32Bytes(int n) => (long)n * 4;

        specs.Add(("model.embed_tokens.weight", (byte)SgptDType.Q8_0, new[] { vocab, hidden }, Q8Bytes(vocab, hidden)));
        specs.Add(("model.norm.weight", (byte)SgptDType.F32, new[] { hidden }, F32Bytes(hidden)));
        for (int l = 0; l < layers; l++)
        {
            string p = $"model.layers.{l}";
            specs.Add(($"{p}.input_layernorm.weight", (byte)SgptDType.F32, new[] { hidden }, F32Bytes(hidden)));
            specs.Add(($"{p}.post_attention_layernorm.weight", (byte)SgptDType.F32, new[] { hidden }, F32Bytes(hidden)));
            specs.Add(($"{p}.self_attn.q_proj.weight", (byte)SgptDType.Q4_0, new[] { hidden, hidden }, Q4Bytes(hidden, hidden)));
            specs.Add(($"{p}.self_attn.k_proj.weight", (byte)SgptDType.Q4_0, new[] { kvDim, hidden }, Q4Bytes(kvDim, hidden)));
            specs.Add(($"{p}.self_attn.v_proj.weight", (byte)SgptDType.Q4_0, new[] { kvDim, hidden }, Q4Bytes(kvDim, hidden)));
            specs.Add(($"{p}.self_attn.o_proj.weight", (byte)SgptDType.Q4_0, new[] { hidden, hidden }, Q4Bytes(hidden, hidden)));
            specs.Add(($"{p}.mlp.gate_proj.weight", (byte)SgptDType.Q4_0, new[] { inter, hidden }, Q4Bytes(inter, hidden)));
            specs.Add(($"{p}.mlp.up_proj.weight", (byte)SgptDType.Q4_0, new[] { inter, hidden }, Q4Bytes(inter, hidden)));
            specs.Add(($"{p}.mlp.down_proj.weight", (byte)SgptDType.Q4_0, new[] { hidden, inter }, Q4Bytes(hidden, inter)));
        }

        bw.Write((uint)specs.Count);
        long relOff = 0;
        var offsets = new long[specs.Count];
        for (int i = 0; i < specs.Count; i++)
        {
            long rem = relOff & 31;
            if (rem != 0) relOff += 32 - rem;
            offsets[i] = relOff;

            var s = specs[i];
            byte[] nb = Encoding.UTF8.GetBytes(s.Name);
            bw.Write((ushort)nb.Length);
            bw.Write(nb);
            bw.Write(s.DType);
            bw.Write((byte)s.Shape.Length);
            for (int d = 0; d < s.Shape.Length; d++) bw.Write((uint)s.Shape[d]);
            bw.Write((ulong)relOff);
            bw.Write((ulong)s.NBytes);
            relOff += s.NBytes;
        }
        PadTo32(bw, ms);

        long blobStart = ms.Position;
        // Fill valid non-zero block patterns (f16 scale ~0.01 = 0x211E) so math isn't all zeros
        byte[] f32One = BitConverter.GetBytes(1.0f);
        byte[] q4Pattern = new byte[18];
        BinaryPrimitives.WriteHalfLittleEndian(q4Pattern.AsSpan(0, 2), (Half)0.01f);
        for (int k = 2; k < 18; k++) q4Pattern[k] = 0x97; // nibbles 7 (-1) and 9 (+1)
        byte[] q8Pattern = new byte[34];
        BinaryPrimitives.WriteHalfLittleEndian(q8Pattern.AsSpan(0, 2), (Half)0.01f);
        for (int k = 2; k < 34; k++) q8Pattern[k] = (byte)((k & 1) == 0 ? 1 : 255);

        for (int i = 0; i < specs.Count; i++)
        {
            long target = blobStart + offsets[i];
            while (ms.Position < target) bw.Write((byte)0);
            var s = specs[i];
            if (s.DType == (byte)SgptDType.F32)
            {
                int cnt = (int)(s.NBytes / 4);
                for (int k = 0; k < cnt; k++) bw.Write(f32One);
            }
            else if (s.DType == (byte)SgptDType.Q4_0)
            {
                long blocks = s.NBytes / 18;
                for (long b = 0; b < blocks; b++) bw.Write(q4Pattern);
            }
            else if (s.DType == (byte)SgptDType.Q8_0)
            {
                long blocks = s.NBytes / 34;
                for (long b = 0; b < blocks; b++) bw.Write(q8Pattern);
            }
        }
        bw.Flush();
        return ms.ToArray();
    }

    private static void PadTo32(BinaryWriter bw, MemoryStream ms)
    {
        long rem = ms.Position & 31;
        if (rem != 0)
        {
            for (long i = 0; i < 32 - rem; i++) bw.Write((byte)0);
        }
    }

    private static int RunSgptRealInfer(string sgptPath, string promptsJsonPath, int threads, string? outJsonPath)
    {
        var fi = new FileInfo(sgptPath);
        Console.WriteLine($"=== Pure-C# SpireGptRunner Real Model Verification ===");
        Console.WriteLine($"Model: {sgptPath} ({fi.Length / (1024.0 * 1024.0):F2} MB), threads={threads}");

        using var runner = SpireGptRunner.Load(sgptPath, threads);
        long ramMb = GC.GetTotalMemory(true) / (1024 * 1024);
        Console.WriteLine(
            $"Loaded in {runner.LoadMs:F1} ms | managed_ram={ramMb} MB | " +
            $"vocab={runner.Header.VocabSize} layers={runner.Header.NumLayers} " +
            $"hidden={runner.Header.HiddenSize} max_seq={runner.Header.MaxSeqLen} " +
            $"byte_bpe={runner.Tokenizer.IsByteLevelBpe} merges={runner.Tokenizer.NumMerges}");

        using var doc = JsonDocument.Parse(File.ReadAllText(promptsJsonPath));
        var items = doc.RootElement.EnumerateArray().ToList();
        Console.WriteLine($"Loaded {items.Count} test prompts from {promptsJsonPath}");

        // Warmup
        if (items.Count > 0)
        {
            string warm = items[0].GetProperty("chat_prompt").GetString() ?? "";
            runner.Generate(warm, new SgptGenerateOptions { MaxNewTokens = 8, Temperature = 0.0f });
        }

        int tokExactMatches = 0;
        int tokChecked = 0;
        double sumPrefillMs = 0.0;
        double sumDecodeMs = 0.0;
        int totalGenTokens = 0;
        var resultsOut = new List<Dictionary<string, object?>>();

        for (int idx = 0; idx < items.Count; idx++)
        {
            var el = items[idx];
            string id = el.TryGetProperty("id", out var idEl) ? (idEl.GetString() ?? $"p{idx}") : $"p{idx}";
            string mode = el.TryGetProperty("mode", out var mEl) ? (mEl.GetString() ?? "UNKNOWN") : "UNKNOWN";
            string chatPrompt = el.GetProperty("chat_prompt").GetString() ?? "";
            string? pyReply = el.TryGetProperty("python_reply", out var prEl) ? prEl.GetString() : null;

            int[] csPromptIds = runner.Tokenizer.Encode(chatPrompt, addBos: false);
            bool? tokMatch = null;
            if (el.TryGetProperty("expected_token_ids", out var expEl) && expEl.ValueKind == JsonValueKind.Array)
            {
                tokChecked++;
                int[] pyIds = expEl.EnumerateArray().Select(x => x.GetInt32()).ToArray();
                bool eq = csPromptIds.SequenceEqual(pyIds);
                tokMatch = eq;
                if (eq) tokExactMatches++;
                else
                {
                    Console.WriteLine($"  [TOK MISMATCH {id}] py_len={pyIds.Length} cs_len={csPromptIds.Length}");
                }
            }

            var res = runner.Generate(chatPrompt, new SgptGenerateOptions
            {
                MaxNewTokens = 56,
                Temperature = 0.0f,
                AddBos = false,
            });

            sumPrefillMs += res.PrefillMs;
            sumDecodeMs += res.DecodeMs;
            totalGenTokens += res.GeneratedTokenIds.Length;

            string reply = (res.Text ?? "").Trim();
            Console.WriteLine(
                $"[{idx + 1,2}/{items.Count}] [{mode,-11}] " +
                $"p_tok={res.PromptTokenIds.Length,3} g_tok={res.GeneratedTokenIds.Length,2} " +
                $"prefill={res.PrefillMs,6:F1}ms decode={res.DecodeMs,6:F1}ms ({res.TokensPerSecond,5:F1} tok/s) " +
                $"eos={res.StoppedByEos} tok_eq={tokMatch?.ToString() ?? "n/a"}");
            Console.WriteLine($"    C# : {reply}");
            if (!string.IsNullOrEmpty(pyReply))
                Console.WriteLine($"    PY : {pyReply}");

            resultsOut.Add(new Dictionary<string, object?>
            {
                ["id"] = id,
                ["mode"] = mode,
                ["prompt_tokens"] = res.PromptTokenIds.Length,
                ["gen_tokens"] = res.GeneratedTokenIds.Length,
                ["prefill_ms"] = Math.Round(res.PrefillMs, 2),
                ["decode_ms"] = Math.Round(res.DecodeMs, 2),
                ["tokens_per_second"] = Math.Round(res.TokensPerSecond, 2),
                ["stopped_by_eos"] = res.StoppedByEos,
                ["tokenizer_exact_match"] = tokMatch,
                ["cs_reply"] = reply,
                ["python_reply"] = pyReply,
            });
        }

        double avgDecodeTps = sumDecodeMs > 0 ? totalGenTokens / (sumDecodeMs / 1000.0) : 0.0;
        double avgPrefillMs = items.Count > 0 ? sumPrefillMs / items.Count : 0.0;
        Console.WriteLine($"\n=== Pure-C# SpireGPT Summary ===");
        Console.WriteLine($"File size:        {fi.Length / (1024.0 * 1024.0):F2} MB");
        Console.WriteLine($"Load time:        {runner.LoadMs:F1} ms | Managed RAM: {ramMb} MB");
        Console.WriteLine($"Tokenizer match:  {tokExactMatches}/{tokChecked}");
        Console.WriteLine($"Avg prefill:      {avgPrefillMs:F1} ms");
        Console.WriteLine($"Decode speed:     {avgDecodeTps:F2} tok/s ({totalGenTokens} tokens in {sumDecodeMs:F1} ms)");

        if (!string.IsNullOrEmpty(outJsonPath))
        {
            var summary = new Dictionary<string, object?>
            {
                ["sgpt_path"] = sgptPath,
                ["file_size_mb"] = Math.Round(fi.Length / (1024.0 * 1024.0), 2),
                ["load_ms"] = Math.Round(runner.LoadMs, 2),
                ["managed_ram_mb"] = ramMb,
                ["threads"] = threads,
                ["tokenizer_exact_matches"] = tokExactMatches,
                ["tokenizer_checked"] = tokChecked,
                ["avg_prefill_ms"] = Math.Round(avgPrefillMs, 2),
                ["total_gen_tokens"] = totalGenTokens,
                ["total_decode_ms"] = Math.Round(sumDecodeMs, 2),
                ["avg_decode_tps"] = Math.Round(avgDecodeTps, 2),
                ["results"] = resultsOut,
            };
            File.WriteAllText(outJsonPath, JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"Wrote C# eval report to: {outJsonPath}");
        }
        return 0;
    }

    private static byte[] BuildSyntheticCombatFrame()
    {
        // Minimal valid 27-table SPOB frame (2 seats, 2 hand cards, 3 creatures, 3 actions, empty trailers).
        int[] baseRows = new int[Schema.NTables];
        baseRows[Schema.TSeats] = 2;
        baseRows[Schema.TCards] = 2;
        baseRows[Schema.TCreatures] = 3;
        baseRows[Schema.TActions] = 3;

        int dataWords = 0;
        for (int t = 0; t < Schema.NTables; t++)
            dataWords += baseRows[t] * Schema.BaseNCols[t];

        // 11 trailer tables (16..26): Forecast(16), Turn(17), Foe(18), Route(19), StructRef(20), PubV2(21..26)
        const int nTrailers = 11;
        int totalWords = Schema.DataWord0 + dataWords + nTrailers * Schema.DirStride;
        var w = new int[totalWords];

        // Header
        w[Schema.HMagic] = Schema.FrameMagic;
        w[Schema.HMsgType] = 1;
        w[Schema.HStepId] = 1;
        w[Schema.HFrameBytes] = totalWords * Schema.Word;
        w[Schema.HNTables] = Schema.NTables + nTrailers;
        w[Schema.HFlags] = 15131;
        w[Schema.HNActions] = 3;

        // Globals
        int g = Schema.GlobalWord0;
        w[g + Schema.GKind] = 2; // COMBAT
        w[g + Schema.GNSeats] = 2;
        w[g + Schema.GActingSeat] = 0;
        w[g + Schema.GActIndex] = 0;
        w[g + Schema.GActFloor] = 4;
        w[g + Schema.GTotalFloor] = 4;
        w[g + Schema.GInCombat] = 1;
        w[g + Schema.GCombatRound] = 1;
        w[g + Schema.GPlayersAlive] = 2;

        // Base table directory & offsets
        int curWord = Schema.DataWord0;
        int[] baseOff = new int[Schema.NTables];
        for (int t = 0; t < Schema.NTables; t++)
        {
            int d = Schema.DirWord0 + t * Schema.DirStride;
            baseOff[t] = curWord;
            w[d + 0] = t;
            w[d + 1] = baseRows[t];
            w[d + 2] = Schema.BaseNCols[t];
            w[d + 3] = curWord * Schema.Word;
            w[d + 4] = 0;
            curWord += baseRows[t] * Schema.BaseNCols[t];
        }

        // Seats (2 rows x 32 cols)
        for (int s = 0; s < 2; s++)
        {
            int r = baseOff[Schema.TSeats] + s * Schema.BaseNCols[Schema.TSeats];
            w[r + Schema.SeatSeat] = s;
            w[r + Schema.SeatCharId] = 1;
            w[r + Schema.SeatCreatureRow] = s;
        }

        // Cards (2 rows x 25 cols)
        for (int c = 0; c < 2; c++)
        {
            int r = baseOff[Schema.TCards] + c * Schema.BaseNCols[Schema.TCards];
            w[r + Schema.CardZone] = 1; // Hand
            w[r + Schema.CardSeat] = 0;
            w[r + Schema.CardPos] = c;
            w[r + Schema.CardCount] = 1;
            w[r + Schema.CardId] = c + 1;
        }

        // Creatures (3 rows x 16 cols: 2 players + 1 enemy)
        for (int cr = 0; cr < 3; cr++)
        {
            int r = baseOff[Schema.TCreatures] + cr * Schema.BaseNCols[Schema.TCreatures];
            w[r + Schema.CreKind] = cr < 2 ? Schema.CreaturePlayer : 2;
            w[r + Schema.CreModelId] = 1;
            w[r + Schema.CreHp] = cr < 2 ? 72 : 42;
        }

        // Actions (3 rows x 7 cols: Play card 0 -> enemy 2, Play card 1 -> self, End turn)
        int a0 = baseOff[Schema.TActions];
        w[a0 + Schema.ActVerb] = 1; w[a0 + Schema.ActSeat] = 0; w[a0 + Schema.ActSrcTable] = Schema.TCards; w[a0 + Schema.ActSrcRow] = 0; w[a0 + Schema.ActTgtRow] = 2;
        int a1 = baseOff[Schema.TActions] + 7;
        w[a1 + Schema.ActVerb] = 1; w[a1 + Schema.ActSeat] = 0; w[a1 + Schema.ActSrcTable] = Schema.TCards; w[a1 + Schema.ActSrcRow] = 1; w[a1 + Schema.ActTgtRow] = -1;
        int a2 = baseOff[Schema.TActions] + 14;
        w[a2 + Schema.ActVerb] = 2; w[a2 + Schema.ActSeat] = 0; w[a2 + Schema.ActSrcTable] = -1; w[a2 + Schema.ActSrcRow] = -1; w[a2 + Schema.ActTgtRow] = -1;

        // Trailer table directory headers (0 rows each)
        int[] trailerIds = { 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26 };
        int[] trailerCols =
        {
            Schema.ForecastNCols, Schema.TurnNCols, Schema.FoeNCols, Schema.RouteNCols,
            Schema.StructRefNCols, 12, 13, 5, 6, 7, 8
        };
        for (int k = 0; k < nTrailers; k++)
        {
            w[curWord + 0] = trailerIds[k];
            w[curWord + 1] = 0;
            w[curWord + 2] = trailerCols[k];
            w[curWord + 3] = (curWord + Schema.DirStride) * Schema.Word;
            w[curWord + 4] = 0;
            curWord += Schema.DirStride;
        }

        var bytes = new byte[totalWords * Schema.Word];
        Buffer.BlockCopy(w, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    private static int RunBtsmRealWeightsSmoke(string modelsDir, string vocabPath, int iters, double sloP95Ms, int threads)
    {
        Console.WriteLine($"[PureCs Smoke] Loading real weights from modelsDir={modelsDir}, vocab={vocabPath} (threads={threads}, iters={iters}, slo_p95_ms={sloP95Ms:F1})...");
        using var engine = PureCsEngine.Load(modelsDir, vocabPath, threads: threads, log: Console.WriteLine);
        byte[] frame = BuildSyntheticCombatFrame();

        // Warmup call (absorbs any cold JIT/cache effects)
        var warm = engine.Infer(frame, character: "IRONCLAD", seat: 0, floor: 4);
        if (!warm.Ok)
        {
            Console.WriteLine($"REAL_WEIGHTS_SMOKE FAIL reason=warmup_failed error={warm.Error}");
            return 1;
        }

        var latencies = new List<double>(iters);
        int nanViolations = 0;
        for (int i = 0; i < iters; i++)
        {
            var rep = engine.Infer(frame, character: "IRONCLAD", seat: 0, floor: 4);
            if (!rep.Ok)
            {
                Console.WriteLine($"REAL_WEIGHTS_SMOKE FAIL iter={i} error={rep.Error}");
                return 1;
            }
            if (!float.IsFinite(rep.Value) || !float.IsFinite(rep.Pwin) || rep.Pwin < 0f || rep.Pwin > 1f)
                nanViolations++;
            if (rep.ActionLogits != null)
            {
                foreach (float lv in rep.ActionLogits)
                    if (!float.IsFinite(lv)) nanViolations++;
            }
            if (rep.ActionProbs != null)
            {
                foreach (float pv in rep.ActionProbs)
                    if (!float.IsFinite(pv)) nanViolations++;
            }
            latencies.Add(rep.InferMs);
        }

        latencies.Sort();
        double p50 = latencies[latencies.Count / 2];
        int p95Idx = Math.Min(latencies.Count - 1, (int)Math.Ceiling(latencies.Count * 0.95) - 1);
        double p95 = latencies[Math.Max(0, p95Idx)];
        double max = latencies[^1];
        bool pass = nanViolations == 0 && p95 <= sloP95Ms;

        Console.WriteLine(
            $"REAL_WEIGHTS_SMOKE {(pass ? "PASS" : "FAIL")} model={engine.PrimaryModelName} " +
            $"load_ms={engine.LoadMs:F1} p50_ms={p50:F2} p95_ms={p95:F2} max_ms={max:F2} " +
            $"slo_p95_ms={sloP95Ms:F1} nan_violations={nanViolations} platt={engine.PrimaryPlatt.Enabled}");
        return pass ? 0 : 1;
    }

    private static void ReadExact(Stream s, byte[] buf)
    {
        int off = 0;
        while (off < buf.Length)
        {
            int n = s.Read(buf, off, buf.Length - off);
            if (n <= 0) throw new EndOfStreamException("SpireHost closed stdout");
            off += n;
        }
    }
}
