using System.Reflection;
using System.Reflection.Emit;
using BotTheSpire.PureCs.Tests;
using Xunit;
using Xunit.Abstractions;

namespace BotTheSpire.Tests;

/// <summary>
/// Tier-1 (&lt;2s) static cross-version Harmony &amp; Reflection ABI verifier tests.
/// Runs negative mutation self-tests unconditionally via .NET 9 <see cref="PersistedAssemblyBuilder"/>
/// AND verifies all 3 STS2 versions (v0.111.1, v0.114.0, v0.115.0) whenever <c>.local/sts2-refs</c>
/// and built <c>mod/BotTheSpire/dist</c> artifacts are mounted.
/// </summary>
public sealed class HarmonyAbiAuditTests
{
    private readonly ITestOutputHelper _output;

    public HarmonyAbiAuditTests(ITestOutputHelper output)
    {
        _output = output;
    }

    // -------------------------------------------------------------------------
    // Real 3-Version STS2 ABI Gate
    // -------------------------------------------------------------------------

    [Fact]
    public void BuiltModDlls_PassHarmonyAndReflectionAbiAudit_AcrossAllThreeSts2Versions()
    {
        string? refsRoot = HarmonyAbiAudit.TryResolveRefsRoot();
        string? distRoot = HarmonyAbiAudit.TryResolveDistRoot();
        if (refsRoot == null || distRoot == null)
        {
            _output.WriteLine($"SKIP real-DLL audit (refsRoot={refsRoot ?? "<null>"}, distRoot={distRoot ?? "<null>"}).");
            return;
        }

        // Verify all 3 standard DLLs (and any Workshop DLLs that exist in distRoot).
        bool allWorkshopExist =
            File.Exists(Path.Combine(distRoot, "BotTheSpire-Workshop-v0111", "BotTheSpire.dll"))
            && File.Exists(Path.Combine(distRoot, "BotTheSpire-Workshop-v0114", "BotTheSpire.dll"))
            && File.Exists(Path.Combine(distRoot, "BotTheSpire-Workshop-v0115", "BotTheSpire.dll"));

        var report = HarmonyAbiAudit.AuditStandardTargets(distRoot, refsRoot, includeWorkshop: allWorkshopExist, minHarmonyPatches: 40);
        foreach (var r in report.Results)
        {
            _output.WriteLine(
                $"{r.Label}: patches={r.HarmonyPatchCount}, static_refl={r.StaticReflectionCount}, " +
                $"dynamic_refl={r.DynamicReflectionCount}, unresolved={r.UnresolvedPatchCallCount}, " +
                $"violations={r.Findings.Count}, {r.ElapsedMs:F1} ms");
            foreach (string d in r.DynamicSites)
                _output.WriteLine($"  [dyn] {d}");
        }

        Assert.True(
            report.IsClean,
            "Harmony & Reflection ABI audit failed:\n" + string.Join("\n", report.Results.SelectMany(r => r.Findings.Select(f => $"[{r.Label}] {f}"))));
        Assert.True(report.TotalElapsedMs < 5000, $"Expected fast static ABI audit (<5s), took {report.TotalElapsedMs:F1} ms");
    }

    // -------------------------------------------------------------------------
    // Unconditional Negative Mutation Self-Tests (Synthetic ECMA-335 PE DLLs)
    // -------------------------------------------------------------------------

    private sealed class SyntheticSandbox : IDisposable
    {
        public string Dir { get; }
        public string HarmonyDll { get; }
        public string TargetDll { get; }

        public SyntheticSandbox()
        {
            Dir = Path.Combine(Path.GetTempPath(), "bts-abi-selftest-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Dir);
            HarmonyDll = Path.Combine(Dir, "0Harmony.dll");
            TargetDll = Path.Combine(Dir, "FakeSts2.dll");
            BuildFakeHarmony(HarmonyDll);
            BuildFakeTarget(TargetDll);
        }

        public HarmonyAbiAudit.HarmonyAbiResult BuildAndAuditMod(
            Action<TypeBuilder, Func<string, Type>, MethodInfo, ConstructorInfo, ConstructorInfo, MethodInfo, MethodInfo, MethodInfo> emitModTypes,
            int minHarmonyPatches = 1)
        {
            string modPath = Path.Combine(Dir, "FakeMod-" + Guid.NewGuid().ToString("N") + ".dll");
            var coreAsm = typeof(object).Assembly;
            var ab = new PersistedAssemblyBuilder(new AssemblyName("FakeMod"), coreAsm);
            var mb = ab.DefineDynamicModule("FakeMod");
            var stubCache = new Dictionary<string, Type>(StringComparer.Ordinal);
            Type DefineStub(string fullName)
            {
                if (stubCache.TryGetValue(fullName, out var existing)) return existing;
                var tb = mb.DefineType(fullName, TypeAttributes.Public | TypeAttributes.Class);
                var created = tb.CreateType();
                stubCache[fullName] = created;
                return created;
            }

            var hType = mb.DefineType("HarmonyLib.Harmony", TypeAttributes.Public | TypeAttributes.Class);
            var hCtor = hType.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, new[] { typeof(string) });
            hCtor.GetILGenerator().Emit(OpCodes.Ret);
            var hmType = mb.DefineType("HarmonyLib.HarmonyMethod", TypeAttributes.Public | TypeAttributes.Class);
            var hmCtor = hmType.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, new[] { typeof(MethodInfo) });
            hmCtor.GetILGenerator().Emit(OpCodes.Ret);
            var hPatch = hType.DefineMethod("Patch", MethodAttributes.Public, typeof(void),
                new[] { typeof(MethodBase), hmType, hmType, hmType, hmType });
            hPatch.GetILGenerator().Emit(OpCodes.Ret);

            var atType = mb.DefineType("HarmonyLib.AccessTools", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
            var atMethod2 = atType.DefineMethod("Method", MethodAttributes.Public | MethodAttributes.Static, typeof(MethodInfo),
                new[] { typeof(Type), typeof(string) });
            atMethod2.GetILGenerator().Emit(OpCodes.Ldnull);
            atMethod2.GetILGenerator().Emit(OpCodes.Ret);
            var atMethod3 = atType.DefineMethod("Method", MethodAttributes.Public | MethodAttributes.Static, typeof(MethodInfo),
                new[] { typeof(Type), typeof(string), typeof(Type[]) });
            atMethod3.GetILGenerator().Emit(OpCodes.Ldnull);
            atMethod3.GetILGenerator().Emit(OpCodes.Ret);
            var atField = atType.DefineMethod("Field", MethodAttributes.Public | MethodAttributes.Static, typeof(FieldInfo),
                new[] { typeof(Type), typeof(string) });
            atField.GetILGenerator().Emit(OpCodes.Ldnull);
            atField.GetILGenerator().Emit(OpCodes.Ret);

            var modType = mb.DefineType("FakeMod.Installer", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
            emitModTypes(modType, DefineStub, hPatch, hCtor, hmCtor, atMethod2, atMethod3, atField);

            hType.CreateType();
            hmType.CreateType();
            atType.CreateType();
            modType.CreateType();

            ab.Save(modPath);
            return HarmonyAbiAudit.AuditSingleAssembly("SelfTestMod", modPath, TargetDll, new[] { HarmonyDll }, minHarmonyPatches);
        }

        private static void BuildFakeHarmony(string path)
        {
            var ab = new PersistedAssemblyBuilder(new AssemblyName("0Harmony"), typeof(object).Assembly);
            var mb = ab.DefineDynamicModule("0Harmony");
            var marker = mb.DefineType("HarmonyLib.Marker", TypeAttributes.Public);
            marker.CreateType();
            ab.Save(path);
        }

        private static void BuildFakeTarget(string path)
        {
            var ab = new PersistedAssemblyBuilder(new AssemblyName("FakeSts2"), typeof(object).Assembly);
            var mb = ab.DefineDynamicModule("FakeSts2");

            var nButton = mb.DefineType("MegaCrit.Sts2.Core.Nodes.GodotExtensions.NButton", TypeAttributes.Public | TypeAttributes.Class);
            nButton.CreateType();

            var screen = mb.DefineType("MegaCrit.Sts2.Core.Nodes.Screens.NDeckSelectScreen", TypeAttributes.Public | TypeAttributes.Class);
            screen.DefineField("_selectedCount", typeof(int), FieldAttributes.Private);

            var confirm = screen.DefineMethod("ConfirmSelection", MethodAttributes.Public, typeof(void), new[] { nButton });
            confirm.DefineParameter(1, ParameterAttributes.None, "_");
            confirm.GetILGenerator().Emit(OpCodes.Ret);

            var compute = screen.DefineMethod("ComputeScore", MethodAttributes.Public, typeof(int), new[] { typeof(int) });
            compute.DefineParameter(1, ParameterAttributes.None, "count");
            var cil = compute.GetILGenerator();
            cil.Emit(OpCodes.Ldarg_1);
            cil.Emit(OpCodes.Ret);

            var staticHelper = screen.DefineMethod("StaticUtility", MethodAttributes.Public | MethodAttributes.Static, typeof(void), new[] { typeof(string) });
            staticHelper.DefineParameter(1, ParameterAttributes.None, "label");
            staticHelper.GetILGenerator().Emit(OpCodes.Ret);

            var ov1 = screen.DefineMethod("Overloaded", MethodAttributes.Public, typeof(void), new[] { typeof(int) });
            ov1.DefineParameter(1, ParameterAttributes.None, "x");
            ov1.GetILGenerator().Emit(OpCodes.Ret);

            var ov2 = screen.DefineMethod("Overloaded", MethodAttributes.Public, typeof(void), new[] { typeof(string) });
            ov2.DefineParameter(1, ParameterAttributes.None, "s");
            ov2.GetILGenerator().Emit(OpCodes.Ret);

            screen.CreateType();
            ab.Save(path);
        }

        public void Dispose()
        {
            try { Directory.Delete(Dir, recursive: true); } catch { }
        }
    }

    private static void EmitDirectPatchCall(
        ILGenerator il,
        Type targetType,
        string targetMethod,
        Type[]? explicitSig,
        Type hookOwner,
        string? prefixName,
        string? postfixName,
        string? finalizerName,
        MethodInfo hPatch,
        MethodInfo atMethod2,
        MethodInfo atMethod3,
        ConstructorInfo hmCtor)
    {
        MethodInfo getTypeFromHandle = typeof(Type).GetMethod(nameof(Type.GetTypeFromHandle), new[] { typeof(RuntimeTypeHandle) })!;
        MethodInfo getMethodFlags = typeof(Type).GetMethod(nameof(Type.GetMethod), new[] { typeof(string), typeof(BindingFlags) })!;

        // Harmony instance placeholder on stack (null is fine for static IL audit!)
        il.Emit(OpCodes.Ldnull);

        // target = AccessTools.Method(typeof(targetType), targetMethod[, sig])
        il.Emit(OpCodes.Ldtoken, targetType);
        il.Emit(OpCodes.Call, getTypeFromHandle);
        il.Emit(OpCodes.Ldstr, targetMethod);
        if (explicitSig != null)
        {
            il.Emit(OpCodes.Ldc_I4, explicitSig.Length);
            il.Emit(OpCodes.Newarr, typeof(Type));
            for (int i = 0; i < explicitSig.Length; i++)
            {
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Ldc_I4, i);
                il.Emit(OpCodes.Ldtoken, explicitSig[i]);
                il.Emit(OpCodes.Call, getTypeFromHandle);
                il.Emit(OpCodes.Stelem_Ref);
            }
            il.Emit(OpCodes.Call, atMethod3);
        }
        else
        {
            il.Emit(OpCodes.Call, atMethod2);
        }

        void PushHook(string? name)
        {
            if (name == null) { il.Emit(OpCodes.Ldnull); return; }
            il.Emit(OpCodes.Ldtoken, hookOwner);
            il.Emit(OpCodes.Call, getTypeFromHandle);
            il.Emit(OpCodes.Ldstr, name);
            il.Emit(OpCodes.Ldc_I4, (int)(BindingFlags.NonPublic | BindingFlags.Static));
            il.Emit(OpCodes.Callvirt, getMethodFlags);
            il.Emit(OpCodes.Newobj, hmCtor);
        }

        PushHook(prefixName);
        PushHook(postfixName);
        il.Emit(OpCodes.Ldnull); // transpiler
        PushHook(finalizerName);
        il.Emit(OpCodes.Callvirt, hPatch);
    }

    [Fact]
    public void NegativeSelfTest_CatchesMismatchedParamName_LikeGolfMulliganBug()
    {
        using var sb = new SyntheticSandbox();
        var res = sb.BuildAndAuditMod((modType, defineStub, hPatch, _, hmCtor, atMethod2, atMethod3, _) =>
        {
            var screen = defineStub("MegaCrit.Sts2.Core.Nodes.Screens.NDeckSelectScreen");
            var nButton = defineStub("MegaCrit.Sts2.Core.Nodes.GodotExtensions.NButton");

            // Buggy prefix: `button` does NOT match target param `_`!
            var pre = modType.DefineMethod("BadPrefix", MethodAttributes.Private | MethodAttributes.Static, typeof(bool), new[] { screen, nButton });
            pre.DefineParameter(1, ParameterAttributes.None, "__instance");
            pre.DefineParameter(2, ParameterAttributes.None, "button");
            var pil = pre.GetILGenerator();
            pil.Emit(OpCodes.Ldc_I4_1);
            pil.Emit(OpCodes.Ret);

            var inst = modType.DefineMethod("Install", MethodAttributes.Public | MethodAttributes.Static, typeof(void), Type.EmptyTypes);
            var il = inst.GetILGenerator();
            EmitDirectPatchCall(il, screen, "ConfirmSelection", null, modType, "BadPrefix", null, null, hPatch, atMethod2, atMethod3, hmCtor);
            il.Emit(OpCodes.Ret);
        });

        Assert.Equal(1, res.HarmonyPatchCount);
        Assert.Contains(res.Findings, f => f.Contains("button") && f.Contains("does NOT match any parameter name"));
    }

    [Fact]
    public void NegativeSelfTest_CatchesMissingInjectedTripleUnderscoreField()
    {
        using var sb = new SyntheticSandbox();
        var res = sb.BuildAndAuditMod((modType, defineStub, hPatch, _, hmCtor, atMethod2, atMethod3, _) =>
        {
            var screen = defineStub("MegaCrit.Sts2.Core.Nodes.Screens.NDeckSelectScreen");

            var pre = modType.DefineMethod("BadFieldPrefix", MethodAttributes.Private | MethodAttributes.Static, typeof(void), new[] { typeof(int) });
            pre.DefineParameter(1, ParameterAttributes.None, "___missingField");
            pre.GetILGenerator().Emit(OpCodes.Ret);

            var inst = modType.DefineMethod("Install", MethodAttributes.Public | MethodAttributes.Static, typeof(void), Type.EmptyTypes);
            var il = inst.GetILGenerator();
            EmitDirectPatchCall(il, screen, "ComputeScore", null, modType, "BadFieldPrefix", null, null, hPatch, atMethod2, atMethod3, hmCtor);
            il.Emit(OpCodes.Ret);
        });

        Assert.Contains(res.Findings, f => f.Contains("___missingField") && f.Contains("does not exist"));
    }

    [Fact]
    public void NegativeSelfTest_CatchesAmbiguousOverload_MissingMethod_AndInvalidInjections()
    {
        using var sb = new SyntheticSandbox();
        var res = sb.BuildAndAuditMod((modType, defineStub, hPatch, _, hmCtor, atMethod2, atMethod3, atField) =>
        {
            var screen = defineStub("MegaCrit.Sts2.Core.Nodes.Screens.NDeckSelectScreen");

            // Ambiguous overload hook
            var noop = modType.DefineMethod("Noop", MethodAttributes.Private | MethodAttributes.Static, typeof(void), Type.EmptyTypes);
            noop.GetILGenerator().Emit(OpCodes.Ret);

            // Bad __instance on static method + bad __exception on prefix + bad return type int
            var badStatic = modType.DefineMethod("BadStaticPrefix", MethodAttributes.Private | MethodAttributes.Static, typeof(int), new[] { screen, typeof(Exception) });
            badStatic.DefineParameter(1, ParameterAttributes.None, "__instance");
            badStatic.DefineParameter(2, ParameterAttributes.None, "__exception");
            var sil = badStatic.GetILGenerator();
            sil.Emit(OpCodes.Ldc_I4_0);
            sil.Emit(OpCodes.Ret);

            // Bad AccessTools.Field lookup
            var inst = modType.DefineMethod("Install", MethodAttributes.Public | MethodAttributes.Static, typeof(void), Type.EmptyTypes);
            var il = inst.GetILGenerator();
            EmitDirectPatchCall(il, screen, "Overloaded", null, modType, "Noop", null, null, hPatch, atMethod2, atMethod3, hmCtor);
            EmitDirectPatchCall(il, screen, "RenamedOrDeleted", null, modType, "Noop", null, null, hPatch, atMethod2, atMethod3, hmCtor);
            EmitDirectPatchCall(il, screen, "StaticUtility", null, modType, "BadStaticPrefix", null, null, hPatch, atMethod2, atMethod3, hmCtor);

            il.Emit(OpCodes.Ldtoken, screen);
            il.Emit(OpCodes.Call, typeof(Type).GetMethod(nameof(Type.GetTypeFromHandle), new[] { typeof(RuntimeTypeHandle) })!);
            il.Emit(OpCodes.Ldstr, "_renamedPrivateField");
            il.Emit(OpCodes.Call, atField);
            il.Emit(OpCodes.Pop);
            il.Emit(OpCodes.Ret);
        });

        Assert.Contains(res.Findings, f => f.Contains("Ambiguous Harmony target") && f.Contains("Overloaded"));
        Assert.Contains(res.Findings, f => f.Contains("Target method not found") && f.Contains("RenamedOrDeleted"));
        Assert.Contains(res.Findings, f => f.Contains("invalid return type") && f.Contains("BadStaticPrefix"));
        Assert.Contains(res.Findings, f => f.Contains("__instance") && f.Contains("static target"));
        Assert.Contains(res.Findings, f => f.Contains("__exception") && f.Contains("only valid in a Harmony finalizer"));
        Assert.Contains(res.Findings, f => f.Contains("Reflection Field missing") && f.Contains("_renamedPrivateField"));
    }

    [Fact]
    public void PositiveSelfTest_ValidHooks_ExplicitOverload_TripleUnderscore_AndObjectArgs_PassCleanly()
    {
        using var sb = new SyntheticSandbox();
        var res = sb.BuildAndAuditMod((modType, defineStub, hPatch, _, hmCtor, atMethod2, atMethod3, atField) =>
        {
            var screen = defineStub("MegaCrit.Sts2.Core.Nodes.Screens.NDeckSelectScreen");

            // Valid prefix using __instance, object[] __args, ref int __result, int ____selectedCount, int count
            var goodPre = modType.DefineMethod(
                "GoodPrefix",
                MethodAttributes.Private | MethodAttributes.Static,
                typeof(bool),
                new[] { screen, typeof(int), typeof(int).MakeByRefType(), typeof(int), typeof(object[]) });
            goodPre.DefineParameter(1, ParameterAttributes.None, "__instance");
            goodPre.DefineParameter(2, ParameterAttributes.None, "count");
            goodPre.DefineParameter(3, ParameterAttributes.None, "__result");
            goodPre.DefineParameter(4, ParameterAttributes.None, "____selectedCount");
            goodPre.DefineParameter(5, ParameterAttributes.None, "__args");
            var pil = goodPre.GetILGenerator();
            pil.Emit(OpCodes.Ldc_I4_1);
            pil.Emit(OpCodes.Ret);

            // Valid finalizer with __exception
            var goodFin = modType.DefineMethod("GoodFinalizer", MethodAttributes.Private | MethodAttributes.Static, typeof(Exception), new[] { typeof(Exception) });
            goodFin.DefineParameter(1, ParameterAttributes.None, "__exception");
            var fil = goodFin.GetILGenerator();
            fil.Emit(OpCodes.Ldarg_0);
            fil.Emit(OpCodes.Ret);

            // Valid explicit-overload hook
            var goodOv = modType.DefineMethod("GoodOverloadPrefix", MethodAttributes.Private | MethodAttributes.Static, typeof(void), new[] { typeof(string) });
            goodOv.DefineParameter(1, ParameterAttributes.None, "s");
            goodOv.GetILGenerator().Emit(OpCodes.Ret);

            var inst = modType.DefineMethod("Install", MethodAttributes.Public | MethodAttributes.Static, typeof(void), Type.EmptyTypes);
            var il = inst.GetILGenerator();
            EmitDirectPatchCall(il, screen, "ComputeScore", null, modType, "GoodPrefix", null, "GoodFinalizer", hPatch, atMethod2, atMethod3, hmCtor);
            EmitDirectPatchCall(il, screen, "Overloaded", new[] { typeof(string) }, modType, "GoodOverloadPrefix", null, null, hPatch, atMethod2, atMethod3, hmCtor);

            // Valid AccessTools.Field lookup
            il.Emit(OpCodes.Ldtoken, screen);
            il.Emit(OpCodes.Call, typeof(Type).GetMethod(nameof(Type.GetTypeFromHandle), new[] { typeof(RuntimeTypeHandle) })!);
            il.Emit(OpCodes.Ldstr, "_selectedCount");
            il.Emit(OpCodes.Call, atField);
            il.Emit(OpCodes.Pop);
            il.Emit(OpCodes.Ret);
        }, minHarmonyPatches: 2);

        Assert.Equal(2, res.HarmonyPatchCount);
        Assert.Equal(3, res.StaticReflectionCount); // ComputeScore + Overloaded(string) + _selectedCount
        Assert.Empty(res.Findings);
    }

    [Fact]
    public void NegativeSelfTest_AntiBypass_RejectsUnresolvableHarmonyPatchTarget()
    {
        using var sb = new SyntheticSandbox();
        var res = sb.BuildAndAuditMod((modType, _, hPatch, _, _, _, _, _) =>
        {
            // Bypass: call Harmony.Patch with an unknown MethodBase returned from an arbitrary helper
            var mystery = modType.DefineMethod("PickTargetDynamically", MethodAttributes.Private | MethodAttributes.Static, typeof(MethodBase), Type.EmptyTypes);
            mystery.GetILGenerator().Emit(OpCodes.Ldnull);
            mystery.GetILGenerator().Emit(OpCodes.Ret);

            var inst = modType.DefineMethod("Install", MethodAttributes.Public | MethodAttributes.Static, typeof(void), Type.EmptyTypes);
            var il = inst.GetILGenerator();
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Call, mystery);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Callvirt, hPatch);
            il.Emit(OpCodes.Ret);
        }, minHarmonyPatches: 0);

        Assert.Equal(1, res.UnresolvedPatchCallCount);
        Assert.Contains(res.Findings, f => f.Contains("Unresolvable Harmony.Patch target"));
    }

    [Fact]
    public void NegativeSelfTest_NonVacuousGuard_RejectsZeroPatchAssembly()
    {
        using var sb = new SyntheticSandbox();
        var res = sb.BuildAndAuditMod((modType, _, _, _, _, _, _, _) =>
        {
            var m = modType.DefineMethod("DoNothing", MethodAttributes.Public | MethodAttributes.Static, typeof(void), Type.EmptyTypes);
            m.GetILGenerator().Emit(OpCodes.Ret);
        }, minHarmonyPatches: 1);

        Assert.Equal(0, res.HarmonyPatchCount);
        Assert.Contains(res.Findings, f => f.Contains("Non-vacuous guard failed"));
    }
}
