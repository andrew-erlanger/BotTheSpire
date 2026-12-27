using System.Text;
using System.Text.Json;
using BotTheSpire.PureCs;
using BotTheSpire.PureCs.Runtime;
using BotTheSpire.PureCs.Tokenizer;
using Xunit;

namespace BotTheSpire.Tests;

/// <summary>
/// Exp 5 party-size routing: SOLO-UNIVERSAL-exp5.btsm serves every 1P Solo request (all 6 classes) and
/// IRONCLAD-COOP-exp3-v869.btsm serves every 2P–4P co-op seat, with zero "IRONCLAD" prefix collision and the
/// selected model's own Platt calibration.
/// </summary>
public sealed class Exp5ModelRoutingTests : IDisposable
{
    private const string Solo = "SOLO-UNIVERSAL-exp5";
    private const string Coop = "IRONCLAD-COOP-exp3-v869";

    // Distinct Platt params per model so a cross-wired calibration is detectable.
    private const string SoloMeta = "{\"pwin_platt_a\":1.10,\"pwin_platt_b\":-0.20,\"pwin_platt_c\":0.70,\"pwin_platt_floor_scale\":48.0}";
    private const string CoopMeta = "{\"pwin_platt_a\":0.60,\"pwin_platt_b\":0.30,\"pwin_platt_c\":1.40,\"pwin_platt_floor_scale\":48.0}";

    public static readonly TheoryData<string> AllClasses = new()
    {
        "IRONCLAD", "SILENT", "DEFECT", "REGENT", "NECROBINDER", "FOOL",
    };

    public static TheoryData<string, int> AllClassesTimesCoopParty()
    {
        var d = new TheoryData<string, int>();
        foreach (string ch in new[] { "IRONCLAD", "SILENT", "DEFECT", "REGENT", "NECROBINDER", "FOOL" })
            foreach (int p in new[] { 2, 3, 4 })
                d.Add(ch, p);
        return d;
    }

    private readonly string _tempDir;

    public Exp5ModelRoutingTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"bts_exp5_routing_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    // ----------------------------------------------------------------------------------------------------------
    // Fixtures
    // ----------------------------------------------------------------------------------------------------------

    private string NewModelsDir(params (string Stem, string? SidecarMeta)[] models)
    {
        string dir = Path.Combine(_tempDir, $"models_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        foreach (var (stem, meta) in models)
        {
            string path = Path.Combine(dir, stem + ".btsm");
            WriteConstantBtsm(path);
            if (meta != null) File.WriteAllText(Path.ChangeExtension(path, ".meta.json"), meta);
        }
        return dir;
    }

    private PureCsEngine LoadEngine(string modelsDir, List<string>? logs = null) =>
        PureCsEngine.Load(modelsDir, WriteMinimalVocab(), threads: 1, log: logs != null ? logs.Add : null);

    private string WriteMinimalVocab()
    {
        string path = Path.Combine(_tempDir, "vocab.json");
        if (File.Exists(path)) return path;
        string[] categories =
        {
            "enum:GameMode", "act", "enum:RoomType", "encounter", "event",
            "enum:CombatSide", "enum:PlayerTurnPhase", "prompt_key", "event_page",
            "confirm_key", "enum:CrystalSphereToolType", "character", "card",
            "enum:CardCostColor", "enchantment", "enum:EnchantmentStatus", "affliction",
            "enum:PileType", "enum:HpDisplay", "slot_name", "relic", "enum:RelicStatus",
            "potion", "orb", "enum:ArrowStatus", "enum:MapPointType",
            "enum:CrystalSphereItemType", "power", "enum:PowerStackType", "enum:PowerType",
            "enum:IntentType", "var_name", "monster", "event_option_key", "rest_option",
            "enum:RewardType", "shop_section", "card_reward_alt",
        };
        var dict = new Dictionary<string, object>();
        foreach (string cat in categories) dict[cat] = new { entries = new[] { "<PAD>", "<UNK>" } };
        File.WriteAllText(path, JsonSerializer.Serialize(new { categories = dict }), Encoding.UTF8);
        return path;
    }

    private static readonly (string Char, string Stem)[] AllSixSpecialists =
    {
        ("IRONCLAD", "SOLO-IRONCLAD-S49-v41954"),
        ("DEFECT", "SOLO-DEFECT-S48-v31332"),
        ("SILENT", "SOLO-SILENT-S35v3-v133333"),
        ("REGENT", "SOLO-REGENT-S58-v8515"),
        ("NECROBINDER", "SOLO-NECROBINDER-S50-v43692"),
        ("FOOL", "SOLO-FOOL-S44f-v186154"),
    };

    private const string SpecMeta = "{\"pwin_platt_a\":0.92,\"pwin_platt_b\":-0.11,\"pwin_platt_c\":0.55,\"pwin_platt_floor_scale\":48.0}";

    /// <summary>Graph-free .btsm whose outputs are constants: logits[1,3], value=0.25, pwin_logit=0.4.</summary>
    private static void WriteConstantBtsm(string path, string metaJson = "{}")
    {
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs, Encoding.UTF8, leaveOpen: false);
        byte[] meta = Encoding.UTF8.GetBytes(metaJson);
        bw.Write(Encoding.ASCII.GetBytes("BTSM"));
        bw.Write(1u); // version
        bw.Write(3u); // numSlots
        bw.Write(0u); // nInputs
        bw.Write(3u); // nOutputs
        bw.Write(3u); // nInits
        bw.Write(0u); // nNodes
        bw.Write((uint)meta.Length);
        bw.Write(meta);
        WriteOutputSpec(bw, 0, "logits");
        WriteOutputSpec(bw, 1, "value");
        WriteOutputSpec(bw, 2, "pwin_logit");
        WriteFloatInit(bw, 0, new[] { 1, 3 }, new[] { 0.5f, 1.5f, -0.5f });
        WriteFloatInit(bw, 1, new[] { 1 }, new[] { 0.25f });
        WriteFloatInit(bw, 2, new[] { 1 }, new[] { 0.4f });
    }

    /// <summary>Valid header (passes PeekMetaJson) with a truncated initializer payload (fails lazy load).</summary>
    private static void WriteTruncatedBodyBtsm(string path, string metaJson = "{}")
    {
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs, Encoding.UTF8, leaveOpen: false);
        byte[] meta = Encoding.UTF8.GetBytes(metaJson);
        bw.Write(Encoding.ASCII.GetBytes("BTSM"));
        bw.Write(1u);
        bw.Write(3u);
        bw.Write(0u);
        bw.Write(3u);
        bw.Write(1u);
        bw.Write(0u);
        bw.Write((uint)meta.Length);
        bw.Write(meta);
        WriteOutputSpec(bw, 0, "logits");
        WriteOutputSpec(bw, 1, "value");
        WriteOutputSpec(bw, 2, "pwin_logit");
        bw.Write(0u);
        bw.Write((byte)DType.Float32);
        bw.Write((byte)0);
        bw.Write((byte)1);
        bw.Write(16u);
        bw.Write(64u);
        bw.Write(new byte[4]);
    }

    private static void WriteOutputSpec(BinaryWriter bw, uint slot, string name)
    {
        bw.Write(slot);
        byte[] nb = Encoding.UTF8.GetBytes(name);
        bw.Write((uint)nb.Length);
        bw.Write(nb);
    }

    private static void WriteFloatInit(BinaryWriter bw, uint slot, int[] shape, float[] values)
    {
        bw.Write(slot);
        bw.Write((byte)DType.Float32);
        bw.Write((byte)0);
        bw.Write((byte)shape.Length);
        foreach (int dim in shape) bw.Write((uint)dim);
        bw.Write((uint)(values.Length * 4));
        foreach (float v in values) bw.Write(v);
    }

    /// <summary>Minimal valid 27-table SPOB combat frame (3 actions) with global <c>n_seats</c> = <paramref name="nSeats"/>.</summary>
    private static byte[] BuildCombatFrame(int nSeats)
    {
        int seats = Math.Max(1, nSeats);
        int[] baseRows = new int[Schema.NTables];
        baseRows[Schema.TSeats] = seats;
        baseRows[Schema.TCards] = 2;
        baseRows[Schema.TCreatures] = seats + 1;
        baseRows[Schema.TActions] = 3;

        int dataWords = 0;
        for (int t = 0; t < Schema.NTables; t++) dataWords += baseRows[t] * Schema.BaseNCols[t];
        const int nTrailers = 11;
        int totalWords = Schema.DataWord0 + dataWords + nTrailers * Schema.DirStride;
        var w = new int[totalWords];

        w[Schema.HMagic] = Schema.FrameMagic;
        w[Schema.HMsgType] = 1;
        w[Schema.HStepId] = 1;
        w[Schema.HFrameBytes] = totalWords * Schema.Word;
        w[Schema.HNTables] = Schema.NTables + nTrailers;
        w[Schema.HFlags] = 15131;
        w[Schema.HNActions] = 3;

        int g = Schema.GlobalWord0;
        w[g + Schema.GKind] = 2; // COMBAT
        w[g + Schema.GNSeats] = nSeats;
        w[g + Schema.GActFloor] = 4;
        w[g + Schema.GTotalFloor] = 4;
        w[g + Schema.GInCombat] = 1;
        w[g + Schema.GCombatRound] = 1;
        w[g + Schema.GPlayersAlive] = seats;

        int cur = Schema.DataWord0;
        int[] off = new int[Schema.NTables];
        for (int t = 0; t < Schema.NTables; t++)
        {
            int d = Schema.DirWord0 + t * Schema.DirStride;
            off[t] = cur;
            w[d + 0] = t;
            w[d + 1] = baseRows[t];
            w[d + 2] = Schema.BaseNCols[t];
            w[d + 3] = cur * Schema.Word;
            cur += baseRows[t] * Schema.BaseNCols[t];
        }
        for (int s = 0; s < seats; s++)
        {
            int r = off[Schema.TSeats] + s * Schema.BaseNCols[Schema.TSeats];
            w[r + Schema.SeatSeat] = s;
            w[r + Schema.SeatCharId] = 1;
            w[r + Schema.SeatCreatureRow] = s;
        }
        for (int c = 0; c < 2; c++)
        {
            int r = off[Schema.TCards] + c * Schema.BaseNCols[Schema.TCards];
            w[r + Schema.CardZone] = 1;
            w[r + Schema.CardPos] = c;
            w[r + Schema.CardCount] = 1;
            w[r + Schema.CardId] = c + 1;
        }
        for (int cr = 0; cr < seats + 1; cr++)
        {
            int r = off[Schema.TCreatures] + cr * Schema.BaseNCols[Schema.TCreatures];
            w[r + Schema.CreKind] = cr < seats ? Schema.CreaturePlayer : 2;
            w[r + Schema.CreModelId] = 1;
            w[r + Schema.CreHp] = cr < seats ? 72 : 42;
        }
        int enemyRow = seats;
        int a0 = off[Schema.TActions];
        w[a0 + Schema.ActVerb] = 1; w[a0 + Schema.ActSrcTable] = Schema.TCards; w[a0 + Schema.ActTgtRow] = enemyRow;
        int a1 = a0 + 7;
        w[a1 + Schema.ActVerb] = 1; w[a1 + Schema.ActSrcTable] = Schema.TCards; w[a1 + Schema.ActSrcRow] = 1; w[a1 + Schema.ActTgtRow] = -1;
        int a2 = a0 + 14;
        w[a2 + Schema.ActVerb] = 2; w[a2 + Schema.ActSrcTable] = -1; w[a2 + Schema.ActSrcRow] = -1; w[a2 + Schema.ActTgtRow] = -1;

        int[] trailerIds = { 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26 };
        int[] trailerCols =
        {
            Schema.ForecastNCols, Schema.TurnNCols, Schema.FoeNCols, Schema.RouteNCols,
            Schema.StructRefNCols, 12, 13, 5, 6, 7, 8,
        };
        for (int k = 0; k < nTrailers; k++)
        {
            w[cur + 0] = trailerIds[k];
            w[cur + 2] = trailerCols[k];
            w[cur + 3] = (cur + Schema.DirStride) * Schema.Word;
            cur += Schema.DirStride;
        }
        var bytes = new byte[totalWords * Schema.Word];
        Buffer.BlockCopy(w, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    private static void AssertPlatt(string expectedMeta, PwinPlattConfig actual)
    {
        var expected = PwinPlattConfig.TryParse(expectedMeta);
        Assert.True(actual.Enabled);
        Assert.Equal(expected.A, actual.A, precision: 5);
        Assert.Equal(expected.B, actual.B, precision: 5);
        Assert.Equal(expected.C, actual.C, precision: 5);
    }

    // ----------------------------------------------------------------------------------------------------------
    // Pure classifier
    // ----------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("SOLO-UNIVERSAL-exp5", ModelFileRole.SoloUniversal, null)]
    [InlineData("solo_universal_exp5_v2", ModelFileRole.SoloUniversal, null)]
    [InlineData("IRONCLAD-COOP-exp3-v869", ModelFileRole.Coop, "IRONCLAD")]
    [InlineData("SILENT_COOP_v1", ModelFileRole.Coop, "SILENT")]
    [InlineData("COOP_universal", ModelFileRole.Coop, null)]
    [InlineData("IRONCLAD-S49", ModelFileRole.SoloSpecialist, "IRONCLAD")]
    [InlineData("SOLO-DEFECT-exp5", ModelFileRole.SoloSpecialist, "DEFECT")]
    [InlineData("NECROBINDER_v3", ModelFileRole.SoloSpecialist, "NECROBINDER")]
    [InlineData("spirenet-v869", ModelFileRole.Generic, null)]
    [InlineData("spirenet-cooperative", ModelFileRole.Generic, null)]
    public void Classify_SeparatesSoloUniversalCoopAndSpecialists(string stem, ModelFileRole role, string? character)
    {
        ModelFileClass c = ModelRoutingSelector.Classify(stem);
        Assert.Equal(role, c.Role);
        Assert.Equal(character, c.Character);
    }

    [Fact]
    public void Classify_CoopStemWithClassPrefixIsNeverASoloSpecialist()
    {
        // The pre-fix engine keyed IRONCLAD-COOP-* under "IRONCLAD", shadowing a 1P Ironclad route.
        Assert.NotEqual(ModelFileRole.SoloSpecialist, ModelRoutingSelector.Classify(Coop).Role);
        Assert.Equal(ModelFileRole.SoloUniversal, ModelRoutingSelector.Classify(Solo).Role);
        Assert.True(ModelRoutingSelector.IsSoloUniversalStem(Solo));
        Assert.False(ModelRoutingSelector.IsSoloUniversalStem(Coop));
    }

    // ----------------------------------------------------------------------------------------------------------
    // Engine: both models installed (the shipping Exp 5 configuration)
    // ----------------------------------------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(AllClasses))]
    public void Solo1P_AllSixClasses_RouteToSoloUniversal_EvenWithIroncladCoopLoaded(string character)
    {
        using var eng = LoadEngine(NewModelsDir((Coop, CoopMeta), (Solo, SoloMeta)));
        ModelRouteInfo r = eng.ResolveRoute(character, partySize: 1);
        Assert.True(r.Ok);
        Assert.Equal(Solo, r.ModelName);
        Assert.Equal(ModelRouteSlot.SoloUniversal, r.Slot);
        AssertPlatt(SoloMeta, r.Platt);
    }

    [Theory]
    [MemberData(nameof(AllClassesTimesCoopParty))]
    public void Coop2To4P_AllSixClasses_RouteToIroncladCoop_NeverSoloUniversal(string character, int partySize)
    {
        using var eng = LoadEngine(NewModelsDir((Coop, CoopMeta), (Solo, SoloMeta)));
        ModelRouteInfo r = eng.ResolveRoute(character, partySize);
        Assert.True(r.Ok);
        Assert.Equal(Coop, r.ModelName);
        Assert.NotEqual(Solo, r.ModelName);
        AssertPlatt(CoopMeta, r.Platt);
    }

    [Theory]
    [MemberData(nameof(AllClassesTimesCoopParty))]
    public void Coop2To4P_NeverRoutesToSoloSpecialists(string character, int partySize)
    {
        using var eng = LoadEngine(NewModelsDir(
            (Coop, CoopMeta), (Solo, SoloMeta),
            ("IRONCLAD-S49", null), ("SILENT-S49", null), ("DEFECT-S49", null),
            ("REGENT-S49", null), ("NECROBINDER-S49", null), ("FOOL-S49", null)));
        ModelRouteInfo r = eng.ResolveRoute(character, partySize);
        Assert.Equal(Coop, r.ModelName);
        Assert.False(eng.HasDistinctSeatModel(character, partySize));
    }

    [Theory]
    [MemberData(nameof(AllClasses))]
    public void Solo1P_SoloSpecialistBeatsSoloUniversal(string character)
    {
        using var eng = LoadEngine(NewModelsDir((Coop, CoopMeta), (Solo, SoloMeta), ($"{character}-S49", SpecMeta)));
        ModelRouteInfo r = eng.ResolveRoute(character, 1);
        Assert.True(r.Ok);
        Assert.Equal($"{character}-S49", r.ModelName);
        Assert.Equal(ModelRouteSlot.SoloSpecialist, r.Slot);
        AssertPlatt(SpecMeta, r.Platt);
    }

    [Fact]
    public void Solo1P_MissingSpecialist_FallsBackToSoloUniversal()
    {
        using var eng = LoadEngine(NewModelsDir(
            (Coop, CoopMeta), (Solo, SoloMeta),
            ("SOLO-IRONCLAD-S49-v41954", SpecMeta),
            ("SOLO-SILENT-S35v3-v133333", SpecMeta)));
        Assert.Equal("SOLO-IRONCLAD-S49-v41954", eng.ResolveRoute("IRONCLAD", 1).ModelName);
        Assert.Equal("SOLO-SILENT-S35v3-v133333", eng.ResolveRoute("SILENT", 1).ModelName);
        foreach (string missing in new[] { "DEFECT", "REGENT", "NECROBINDER", "FOOL" })
        {
            ModelRouteInfo r = eng.ResolveRoute(missing, 1);
            Assert.Equal(Solo, r.ModelName);
            Assert.Equal(ModelRouteSlot.SoloUniversal, r.Slot);
            AssertPlatt(SoloMeta, r.Platt);
        }
    }

    [Fact]
    public void LazySoloSpecialists_CatalogAtStartup_LoadOnFirstUse_EvictOnSwitch_ThreadSafe()
    {
        var entries = new List<(string Stem, string? SidecarMeta)> { (Coop, CoopMeta), (Solo, SoloMeta) };
        foreach (var (_, stem) in AllSixSpecialists)
            entries.Add((stem, SpecMeta));
        string modelsDir = NewModelsDir(entries.ToArray());
        // Add embedded Platt into one specialist without a sidecar to verify PeekMetaJson reads Platt without weight load.
        string silentNoSidecar = Path.Combine(modelsDir, "SOLO-SILENT-S35v3-v133333");
        File.Delete(silentNoSidecar + ".meta.json");
        WriteConstantBtsm(silentNoSidecar + ".btsm", SpecMeta);

        var logs = new List<string>();
        using var eng = LoadEngine(modelsDir, logs);

        // Startup: all 6 specialists cataloged, 0 resident in RAM (only Coop + SoloUniversal loaded).
        Assert.Equal(6, eng.CatalogedSoloSpecialists.Count);
        Assert.Equal("", eng.ActiveLazySoloModelName);
        Assert.Equal(2, eng.LoadedCharacters.Count);

        // ResolveRoute inspects metadata/Platt WITHOUT triggering lazy weight load.
        ModelRouteInfo silentRoute = eng.ResolveRoute("SILENT", partySize: 1);
        Assert.True(silentRoute.Ok);
        Assert.Equal("SOLO-SILENT-S35v3-v133333", silentRoute.ModelName);
        Assert.Equal(ModelRouteSlot.SoloSpecialist, silentRoute.Slot);
        AssertPlatt(SpecMeta, silentRoute.Platt);
        Assert.Equal("", eng.ActiveLazySoloModelName);

        // 2P-4P co-op NEVER routes to nor loads any solo specialist.
        foreach (int p in new[] { 2, 3, 4 })
        {
            PureCsReply coopRep = eng.Infer(BuildCombatFrame(p), "SILENT", seat: 0, floor: 4);
            Assert.True(coopRep.Ok, coopRep.Error);
            Assert.Equal(Coop, coopRep.Model);
            Assert.False(eng.HasDistinctSeatModel("SILENT", p));
        }
        Assert.Equal("", eng.ActiveLazySoloModelName);

        // First 1P SILENT Infer lazily loads SOLO-SILENT-S35v3-v133333; second call reuses it.
        PureCsReply s1 = eng.Infer(BuildCombatFrame(1), "SILENT", seat: 0, floor: 4);
        Assert.True(s1.Ok, s1.Error);
        Assert.Equal("SOLO-SILENT-S35v3-v133333", s1.Model);
        AssertPlatt(SpecMeta, eng.ResolveRoute("SILENT", 1).Platt);
        Assert.Equal(PwinPlattConfig.TryParse(SpecMeta).Calibrate(0.4f, 4), s1.Pwin, precision: 5);
        Assert.Equal("SOLO-SILENT-S35v3-v133333", eng.ActiveLazySoloModelName);
        Assert.Equal(3, eng.LoadedCharacters.Count);

        PureCsReply s2 = eng.Infer(BuildCombatFrame(1), "SILENT", seat: 0, floor: 4);
        Assert.True(s2.Ok, s2.Error);
        Assert.Equal("SOLO-SILENT-S35v3-v133333", s2.Model);
        Assert.Single(logs, l => l.Contains("Lazy-loaded solo specialist 'SOLO-SILENT-S35v3-v133333'", StringComparison.Ordinal));

        // Switching to 1P DEFECT evicts SILENT so RAM stays capped at 1 active solo specialist.
        PureCsReply d1 = eng.Infer(BuildCombatFrame(1), "DEFECT", seat: 0, floor: 4);
        Assert.True(d1.Ok, d1.Error);
        Assert.Equal("SOLO-DEFECT-S48-v31332", d1.Model);
        Assert.Equal("SOLO-DEFECT-S48-v31332", eng.ActiveLazySoloModelName);
        Assert.Equal(3, eng.LoadedCharacters.Count);
        Assert.Contains("SOLO-DEFECT-S48-v31332", eng.LoadedCharacters);
        Assert.DoesNotContain("SOLO-SILENT-S35v3-v133333", eng.LoadedCharacters);
        Assert.Contains(logs, l => l.Contains("evicted 'SOLO-SILENT-S35v3-v133333'", StringComparison.Ordinal));

        // Thread safety: concurrent 1P switches across all 6 classes never throw and cap resident solo slots at 1.
        byte[] soloFrame = BuildCombatFrame(1);
        Task[] tasks = Enumerable.Range(0, 12).Select(i => Task.Run(() =>
        {
            var (ch, expectedStem) = AllSixSpecialists[i % AllSixSpecialists.Length];
            PureCsReply rep = eng.Infer(soloFrame, ch, seat: 0, floor: 4);
            Assert.True(rep.Ok, rep.Error);
            Assert.Equal(expectedStem, rep.Model);
        })).ToArray();
        Task.WaitAll(tasks);
        Assert.Equal(3, eng.LoadedCharacters.Count); // Coop + SoloUniversal + at most 1 lazy solo specialist
    }

    [Fact]
    public void LazySoloSpecialist_CorruptBody_FallsBackToSoloUniversal()
    {
        string modelsDir = NewModelsDir((Coop, CoopMeta), (Solo, SoloMeta));
        WriteTruncatedBodyBtsm(Path.Combine(modelsDir, "SOLO-FOOL-S44f-v186154.btsm"), SpecMeta);
        var logs = new List<string>();
        using var eng = LoadEngine(modelsDir, logs);
        Assert.Single(eng.CatalogedSoloSpecialists);

        PureCsReply rep = eng.Infer(BuildCombatFrame(1), "FOOL", seat: 0, floor: 4);
        Assert.True(rep.Ok, rep.Error);
        Assert.Equal(Solo, rep.Model);
        Assert.Empty(eng.CatalogedSoloSpecialists);
        Assert.Equal("", eng.ActiveLazySoloModelName);
        Assert.Contains(logs, l => l.Contains("Failed to lazy-load solo specialist 'SOLO-FOOL-S44f-v186154'", StringComparison.Ordinal));
    }

    [Fact]
    public void SoloLane_WithOnlySixLazySpecialists_LoadsLazilyAndRefusesCoop()
    {
        string modelsDir = NewModelsDir(AllSixSpecialists.Select(x => (x.Stem, (string?)SpecMeta)).ToArray());
        using var lane = PureCsEngine.Load(modelsDir, WriteMinimalVocab(), threads: 1, includeStem: ModelRoutingSelector.IsSoloStem);
        Assert.Equal(6, lane.CatalogedSoloSpecialists.Count);
        Assert.Empty(lane.LoadedCharacters);
        Assert.Equal("", lane.ActiveLazySoloModelName);
        Assert.StartsWith("SOLO-", lane.PrimaryModelName, StringComparison.Ordinal);

        PureCsReply r1 = lane.Infer(BuildCombatFrame(1), "NECROBINDER", seat: 0, floor: 4);
        Assert.True(r1.Ok, r1.Error);
        Assert.Equal("SOLO-NECROBINDER-S50-v43692", r1.Model);
        Assert.Single(lane.LoadedCharacters);

        PureCsReply r2 = lane.Infer(BuildCombatFrame(2), "NECROBINDER", seat: 0, floor: 4);
        Assert.False(r2.Ok);
        Assert.Contains("co-op", r2.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SiblingWorkshopPackAndExtraEnvDirs_AutoDiscovered_PrimaryWins_NonSoloIgnored()
    {
        string modsRoot = Path.Combine(_tempDir, $"mods_{Guid.NewGuid():N}");
        string primaryMod = Path.Combine(modsRoot, "BotTheSpire");
        string siblingPack = Path.Combine(modsRoot, "BotTheSpire-SoloSpecialists");
        string unrelatedMod = Path.Combine(modsRoot, "SomeOtherMod");
        string extraDir = Path.Combine(_tempDir, $"extra_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(primaryMod, "models"));
        Directory.CreateDirectory(Path.Combine(primaryMod, "vocab"));
        Directory.CreateDirectory(Path.Combine(siblingPack, "models"));
        Directory.CreateDirectory(Path.Combine(unrelatedMod, "models"));
        Directory.CreateDirectory(extraDir);
        File.Copy(WriteMinimalVocab(), Path.Combine(primaryMod, "vocab", "vocab.json"));

        WriteConstantBtsm(Path.Combine(primaryMod, "models", Coop + ".btsm"), CoopMeta);
        WriteConstantBtsm(Path.Combine(primaryMod, "models", "SOLO-IRONCLAD-S49-v41954.btsm"), SoloMeta);
        // Sibling pack has specialists + a duplicate IRONCLAD (primary must win!) + a stray COOP backup (must be ignored!).
        WriteConstantBtsm(Path.Combine(siblingPack, "models", "SOLO-IRONCLAD-S49-v41954.btsm"), SpecMeta);
        WriteConstantBtsm(Path.Combine(siblingPack, "models", "SOLO-REGENT-S58-v8515.btsm"), SpecMeta);
        WriteConstantBtsm(Path.Combine(siblingPack, "models", "SILENT-COOP-backup.btsm"), SpecMeta);
        WriteConstantBtsm(Path.Combine(unrelatedMod, "models", "SOLO-FOOL-S44f-v186154.btsm"), SpecMeta);
        WriteConstantBtsm(Path.Combine(extraDir, "SOLO-FOOL-S44f-v186154.btsm"), SpecMeta);

        // Pure discovery helper (without mutating global process env var).
        IReadOnlyList<string> discovered = PureCsEngine.DiscoverModelDirs(primaryMod, extraDir);
        Assert.Equal(3, discovered.Count);
        Assert.Equal(Path.GetFullPath(Path.Combine(primaryMod, "models")), discovered[0]);
        Assert.Equal(Path.GetFullPath(Path.Combine(siblingPack, "models")), discovered[1]);
        Assert.Equal(Path.GetFullPath(extraDir), discovered[2]);

        Assert.True(PureCsEngine.HasSoloAssets(primaryMod));
        Assert.True(ModelRoutingSelector.IsSoloStem("SOLO-REGENT-S58-v8515"));
        Assert.True(ModelRoutingSelector.IsSoloStem(Solo));
        Assert.False(ModelRoutingSelector.IsSoloStem(Coop));
        Assert.True(ModelRoutingSelector.IsSoloPackStem("SOLO-REGENT-S58-v8515"));
        Assert.True(ModelRoutingSelector.IsSoloPackStem(Solo));
        Assert.False(ModelRoutingSelector.IsSoloPackStem("SILENT-COOP-backup"));
        Assert.False(ModelRoutingSelector.IsSoloPackStem("IRONCLAD-v1"));

        // End-to-end LoadFromModDir discovers sibling BotTheSpire-SoloSpecialists/models/, ignores unrelated + COOP backup, primary wins duplicate.
        using var eng = PureCsEngine.LoadFromModDir(primaryMod, threads: 1);
        Assert.Equal(2, eng.CatalogedSoloSpecialists.Count);
        Assert.Contains("SOLO-IRONCLAD-S49-v41954", eng.CatalogedSoloSpecialists);
        Assert.Contains("SOLO-REGENT-S58-v8515", eng.CatalogedSoloSpecialists);
        Assert.Equal(Coop, eng.ResolveRoute("SILENT", 2).ModelName);
        Assert.Equal(ModelRouteSlot.CoopPrimary, eng.ResolveRoute("SILENT", 2).Slot);
        AssertPlatt(SoloMeta, eng.ResolveRoute("IRONCLAD", 1).Platt); // primary IRONCLAD wins over sibling SpecMeta
        AssertPlatt(SpecMeta, eng.ResolveRoute("REGENT", 1).Platt);
        Assert.Equal("SOLO-REGENT-S58-v8515", eng.Infer(BuildCombatFrame(1), "REGENT", seat: 0, floor: 4).Model);
    }

    [Fact]
    public void BothInstalled_PrimaryStaysCoop_AndRoleNamesAreExposed()
    {
        var logs = new List<string>();
        using var eng = LoadEngine(NewModelsDir((Coop, CoopMeta), (Solo, SoloMeta)), logs);
        Assert.Equal(Coop, eng.PrimaryModelName);
        AssertPlatt(CoopMeta, eng.PrimaryPlatt);
        Assert.Equal(Solo, eng.SoloUniversalModelName);
        Assert.Equal(Coop, eng.CoopModelName);
        Assert.True(eng.HasSoloUniversal);
        Assert.Equal(2, eng.LoadedCharacters.Count);
        Assert.Contains(logs, l => l.Contains("1P=" + Solo, StringComparison.Ordinal) && l.Contains("co-op(2P-4P)=" + Coop, StringComparison.Ordinal));
    }

    [Fact]
    public void FileOrderDoesNotMatter_SoloSortedAfterCoopStillOwnsOnly1P()
    {
        // "IRONCLAD-COOP…" < "SOLO-UNIVERSAL…" ordinally; the old loader let later files steal earlier keys.
        using var eng = LoadEngine(NewModelsDir((Solo, SoloMeta), (Coop, CoopMeta), ("AAA-spirenet-legacy", null)));
        Assert.Equal(Solo, eng.ResolveRoute("IRONCLAD", 1).ModelName);
        Assert.Equal(Coop, eng.ResolveRoute("IRONCLAD", 2).ModelName);
        Assert.Equal(Coop, eng.PrimaryModelName);
    }

    // ----------------------------------------------------------------------------------------------------------
    // Graceful fallback: only one model installed
    // ----------------------------------------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(AllClasses))]
    public void SoloOnlyInstall_1PUsesSolo_CoopSeatsRefuseInsteadOfMisrouting(string character)
    {
        using var eng = LoadEngine(NewModelsDir((Solo, SoloMeta)));
        ModelRouteInfo r1 = eng.ResolveRoute(character, 1);
        Assert.True(r1.Ok);
        Assert.Equal(Solo, r1.ModelName);
        AssertPlatt(SoloMeta, r1.Platt);
        foreach (int p in new[] { 2, 3, 4 })
        {
            ModelRouteInfo rc = eng.ResolveRoute(character, p);
            Assert.False(rc.Ok);
            Assert.Equal(ModelRouteSlot.None, rc.Slot);
        }
        // Primary (UI summary) still names the only model; engine never throws.
        Assert.Equal(Solo, eng.PrimaryModelName);
    }

    [Theory]
    [MemberData(nameof(AllClasses))]
    public void CoopOnlyInstall_EveryPartySizeFallsBackToCoop(string character)
    {
        using var eng = LoadEngine(NewModelsDir((Coop, CoopMeta)));
        foreach (int p in new[] { 1, 2, 3, 4 })
        {
            ModelRouteInfo r = eng.ResolveRoute(character, p);
            Assert.True(r.Ok);
            Assert.Equal(Coop, r.ModelName);
            AssertPlatt(CoopMeta, r.Platt);
        }
        Assert.False(eng.HasSoloUniversal);
        Assert.Equal("", eng.SoloUniversalModelName);
    }

    [Fact]
    public void NoSoloUniversal_1PUsesPerClassSoloSpecialist_ElseCoop()
    {
        using var eng = LoadEngine(NewModelsDir((Coop, CoopMeta), ("SILENT-S49", SoloMeta)));
        Assert.Equal("SILENT-S49", eng.ResolveRoute("SILENT", 1).ModelName);
        AssertPlatt(SoloMeta, eng.ResolveRoute("SILENT", 1).Platt);
        Assert.Equal(Coop, eng.ResolveRoute("DEFECT", 1).ModelName);
        Assert.Equal(Coop, eng.ResolveRoute("SILENT", 2).ModelName);
    }

    [Fact]
    public void UnknownPartySize_KeepsLegacyCoopFirstOrdering()
    {
        using var eng = LoadEngine(NewModelsDir((Coop, CoopMeta), (Solo, SoloMeta)));
        Assert.Equal(Coop, eng.ResolveRoute("IRONCLAD", 0).ModelName);
        using var soloOnly = LoadEngine(NewModelsDir((Solo, SoloMeta)));
        Assert.Equal(Solo, soloOnly.ResolveRoute("FOOL", 0).ModelName); // never fails a frame it used to serve
    }

    // ----------------------------------------------------------------------------------------------------------
    // End-to-end Infer: party size from the frame's n_seats or explicit, Platt applied per selected model
    // ----------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(1, Solo)]
    [InlineData(2, Coop)]
    [InlineData(3, Coop)]
    [InlineData(4, Coop)]
    public void Infer_DerivesPartySizeFromFrame_AndCalibratesWithSelectedModelsPlatt(int nSeats, string expectedModel)
    {
        using var eng = LoadEngine(NewModelsDir((Coop, CoopMeta), (Solo, SoloMeta)));
        byte[] frame = BuildCombatFrame(nSeats);
        Assert.Equal(nSeats, PureCsEngine.ExtractPartySize(frame));

        PureCsReply rep = eng.Infer(frame, "SILENT", seat: 0, floor: 4);
        Assert.True(rep.Ok, rep.Error);
        Assert.Equal(expectedModel, rep.Model);
        Assert.True(rep.PwinCalibrated);
        var platt = PwinPlattConfig.TryParse(expectedModel == Solo ? SoloMeta : CoopMeta);
        Assert.Equal(platt.Calibrate(0.4f, 4), rep.Pwin, precision: 5);
    }

    [Fact]
    public void Infer_ExplicitPartySizeOverridesFrame()
    {
        using var eng = LoadEngine(NewModelsDir((Coop, CoopMeta), (Solo, SoloMeta)));
        Assert.Equal(Coop, eng.Infer(BuildCombatFrame(1), "REGENT", seat: 0, partySize: 4).Model);
        Assert.Equal(Solo, eng.Infer(BuildCombatFrame(4), "REGENT", seat: 0, partySize: 1).Model);
    }

    [Fact]
    public void Infer_SoloOnlyInstall_CoopFrameFailsCleanly()
    {
        using var eng = LoadEngine(NewModelsDir((Solo, SoloMeta)));
        PureCsReply rep = eng.Infer(BuildCombatFrame(3), "DEFECT", seat: 1);
        Assert.False(rep.Ok);
        Assert.Contains("co-op", rep.Error, StringComparison.OrdinalIgnoreCase);
        Assert.True(eng.Infer(BuildCombatFrame(1), "DEFECT", seat: 0).Ok);
    }

    [Fact]
    public void LoadFilter_SoloLaneLoadsOnlySoloUniversal()
    {
        using var lane = PureCsEngine.Load(
            NewModelsDir((Coop, CoopMeta), (Solo, SoloMeta)), WriteMinimalVocab(), threads: 1,
            includeStem: ModelRoutingSelector.IsSoloUniversalStem);
        Assert.Single(lane.LoadedCharacters);
        Assert.Equal(Solo, lane.PrimaryModelName);
        Assert.Equal(Solo, lane.ResolveRoute("IRONCLAD", 1).ModelName);
        Assert.False(lane.ResolveRoute("IRONCLAD", 2).Ok);
    }

    [Fact]
    public void HasSoloUniversalAssets_DetectsInstalledSoloModel()
    {
        string modDir = Path.Combine(_tempDir, "mod");
        Directory.CreateDirectory(Path.Combine(modDir, "models"));
        Directory.CreateDirectory(Path.Combine(modDir, "vocab"));
        File.Copy(WriteMinimalVocab(), Path.Combine(modDir, "vocab", "vocab.json"));
        WriteConstantBtsm(Path.Combine(modDir, "models", Coop + ".btsm"));
        Assert.True(PureCsEngine.HasAssets(modDir));
        Assert.False(PureCsEngine.HasSoloUniversalAssets(modDir));
        WriteConstantBtsm(Path.Combine(modDir, "models", Solo + ".btsm"));
        Assert.True(PureCsEngine.HasSoloUniversalAssets(modDir));
    }

    // ----------------------------------------------------------------------------------------------------------
    // Pure selector: party size plumbing + TcpBrain / Local ONNX decisions
    // ----------------------------------------------------------------------------------------------------------

    [Fact]
    public void PartySize_ExplicitWinsElseFrameElseUnknown()
    {
        Assert.Equal(1, ModelRoutingSelector.ResolvePartySize(0, BuildCombatFrame(1)));
        Assert.Equal(4, ModelRoutingSelector.ResolvePartySize(-1, BuildCombatFrame(4)));
        Assert.Equal(2, ModelRoutingSelector.ResolvePartySize(2, BuildCombatFrame(1)));
        Assert.Equal(4, ModelRoutingSelector.ResolvePartySize(7, null));
        Assert.Equal(0, ModelRoutingSelector.ResolvePartySize(0, null));
        Assert.Equal(0, ModelRoutingSelector.ReadPartySizeFromFrame(new byte[8]));
        byte[] noMagic = BuildCombatFrame(1);
        noMagic[0] ^= 0xFF;
        Assert.Equal(0, ModelRoutingSelector.ReadPartySizeFromFrame(noMagic));
    }

    [Fact]
    public void SeatSpecialistRequery_OnlyForClassSpecificCoopModelsInCoop()
    {
        var inv = new ModelInventory
        {
            HasSoloUniversal = true,
            HasCoopPrimary = true,
            SoloSpecialistCharacters = new[] { "SILENT", "DEFECT" },
            CoopCharacters = new[] { "IRONCLAD", "REGENT" },
        };
        foreach (int p in new[] { 2, 3, 4 })
        {
            Assert.False(ModelRoutingSelector.HasDistinctSeatModel(p, "SILENT", inv)); // 1P specialist never hijacks co-op
            Assert.False(ModelRoutingSelector.HasDistinctSeatModel(p, "IRONCLAD", inv));
            Assert.True(ModelRoutingSelector.HasDistinctSeatModel(p, "REGENT", inv));    // REGENT-COOP is a real co-op model
            Assert.Equal(ModelRouteSlot.CoopPrimary, ModelRoutingSelector.Select(p, "DEFECT", inv));
        }
        Assert.Equal(ModelRouteSlot.SoloUniversal, ModelRoutingSelector.Select(1, "REGENT", inv));
    }

    [Fact]
    public void TcpServerSpecialist_NeverHijacksCoopSeats()
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "IRONCLAD", "SILENT", "DEFECT", "REGENT", "NECROBINDER", "FOOL" };
        foreach (int p in new[] { 0, 2, 3, 4 })
            foreach (string ch in keys)
                Assert.False(ModelRoutingSelector.ServerHasSoloSpecialist(p, ch, keys));
        Assert.True(ModelRoutingSelector.ServerHasSoloSpecialist(1, "SILENT", keys));
        Assert.False(ModelRoutingSelector.ServerHasSoloSpecialist(1, "SILENT", new HashSet<string> { "SILENT" })); // single model = no specialist
    }

    [Theory]
    [InlineData(1, true, false, true)]   // 1P Dojo on Local ONNX with SOLO-UNIVERSAL .btsm ready → in-process solo lane
    [InlineData(1, false, false, false)] // lane still loading → sidecar serves until ready
    [InlineData(1, true, true, false)]   // sidecar already has its own SOLO-UNIVERSAL → keep sidecar
    [InlineData(2, true, false, false)]  // co-op never leaves the sidecar
    [InlineData(3, true, false, false)]
    [InlineData(4, true, false, false)]
    [InlineData(0, true, false, false)]  // unknown party → legacy sidecar path
    public void LocalOnnxSoloLane_OnlyFor1P(int partySize, bool laneReady, bool serverHasSolo, bool expected)
    {
        Assert.Equal(expected, ModelRoutingSelector.ShouldUseInProcessSoloLane(partySize, laneReady, serverHasSolo));
    }
}
