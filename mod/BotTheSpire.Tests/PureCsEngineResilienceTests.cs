using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using BotTheSpire.PureCs;
using BotTheSpire.PureCs.Runtime;
using BotTheSpire.PureCs.Tokenizer;
using Xunit;

namespace BotTheSpire.Tests;

public sealed class PureCsEngineResilienceTests : IDisposable
{
    private readonly string _tempDir;

    public PureCsEngineResilienceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"bts_purecs_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private static string WriteMinimalVocabJson(string path)
    {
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
        foreach (string cat in categories)
        {
            dict[cat] = new { entries = new[] { "<PAD>", "<UNK>" } };
        }
        string json = JsonSerializer.Serialize(new { categories = dict });
        File.WriteAllText(path, json, Encoding.UTF8);
        return path;
    }

    private static string WriteMinimalValidBtsm(string path, string metaJson = "{}")
    {
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs, Encoding.UTF8, leaveOpen: false);

        byte[] metaBytes = Encoding.UTF8.GetBytes(metaJson);

        bw.Write(Encoding.ASCII.GetBytes("BTSM"));
        bw.Write(1u); // version
        bw.Write(3u); // numSlots
        bw.Write(0u); // nInputs
        bw.Write(3u); // nOutputs
        bw.Write(3u); // nInits
        bw.Write(0u); // nNodes

        bw.Write((uint)metaBytes.Length);
        bw.Write(metaBytes);

        // Outputs: slot 0 -> logits, slot 1 -> value, slot 2 -> pwin_logit
        WriteOutputSpec(bw, 0, "logits");
        WriteOutputSpec(bw, 1, "value");
        WriteOutputSpec(bw, 2, "pwin_logit");

        // Constant Float32 initializers for each output slot
        WriteFloatInit(bw, 0, new[] { 1, 2 }, new[] { 0.5f, 1.5f });
        WriteFloatInit(bw, 1, new[] { 1 }, new[] { 0.25f });
        WriteFloatInit(bw, 2, new[] { 1 }, new[] { 0.4f });

        return path;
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
        bw.Write((byte)0); // flags
        bw.Write((byte)shape.Length);
        foreach (int dim in shape) bw.Write((uint)dim);
        bw.Write((uint)(values.Length * 4));
        foreach (float v in values) bw.Write(v);
    }

    [Fact]
    public void Load_AllCorruptBtsmFiles_ThrowsInvalidDataExceptionCleanly()
    {
        string modelsDir = Path.Combine(_tempDir, "models");
        Directory.CreateDirectory(modelsDir);
        string vocabPath = WriteMinimalVocabJson(Path.Combine(_tempDir, "vocab.json"));

        File.WriteAllBytes(Path.Combine(modelsDir, "IRONCLAD_corrupt.btsm"), new byte[] { 0x00, 0x01, 0x02 });
        File.WriteAllBytes(Path.Combine(modelsDir, "COOP_truncated.btsm"), Encoding.ASCII.GetBytes("BTSM\x01\x00\x00\x00"));

        var logs = new List<string>();
        var ex = Assert.Throws<InvalidDataException>(() => PureCsEngine.Load(modelsDir, vocabPath, threads: 2, log: logs.Add));
        Assert.Contains("failed to load", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, logs.Count);
    }

    [Fact]
    public void Load_MissingOrEmptyModelsDir_HandledCleanly()
    {
        string missingModDir = Path.Combine(_tempDir, "does_not_exist");
        Assert.False(PureCsEngine.HasAssets(missingModDir));
        Assert.False(PureCsEngine.HasAssets(""));

        string vocabPath = WriteMinimalVocabJson(Path.Combine(_tempDir, "vocab.json"));
        Assert.Throws<DirectoryNotFoundException>(() => PureCsEngine.Load(Path.Combine(missingModDir, "models"), vocabPath));

        string emptyModels = Path.Combine(_tempDir, "empty_models");
        Directory.CreateDirectory(emptyModels);
        Assert.Throws<FileNotFoundException>(() => PureCsEngine.Load(emptyModels, vocabPath));
    }

    [Fact]
    public void Load_MixedCorruptAndValidBtsm_SkipsCorruptAndLoadsValidWithPlatt()
    {
        string modelsDir = Path.Combine(_tempDir, "models");
        Directory.CreateDirectory(modelsDir);
        string vocabPath = WriteMinimalVocabJson(Path.Combine(_tempDir, "vocab.json"));

        // Corrupt sibling
        File.WriteAllBytes(Path.Combine(modelsDir, "DEFECT_broken.btsm"), Encoding.ASCII.GetBytes("NOT_A_BTSM_FILE_AT_ALL"));

        // Valid sibling with embedded Platt calibration
        string metaJson = "{\"pwin_platt_a\":0.75,\"pwin_platt_b\":-0.2,\"pwin_platt_c\":0.9,\"pwin_platt_floor_scale\":48.0}";
        WriteMinimalValidBtsm(Path.Combine(modelsDir, "COOP_universal.btsm"), metaJson);

        var logs = new List<string>();
        using var engine = PureCsEngine.Load(modelsDir, vocabPath, threads: 2, log: logs.Add);

        Assert.Equal(1, engine.SkippedCorruptCount);
        Assert.Equal("COOP_universal", engine.PrimaryModelName);
        Assert.True(engine.PrimaryPlatt.Enabled);
        Assert.Equal(0.75f, engine.PrimaryPlatt.A, precision: 4);
        Assert.Equal(-0.2f, engine.PrimaryPlatt.B, precision: 4);
        Assert.Equal(0.9f, engine.PrimaryPlatt.C, precision: 4);
        Assert.Contains(logs, l => l.Contains("Skipping corrupt", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Load_SidecarMetaJsonOverridesEmbeddedPlatt()
    {
        string modelsDir = Path.Combine(_tempDir, "models");
        Directory.CreateDirectory(modelsDir);
        string vocabPath = WriteMinimalVocabJson(Path.Combine(_tempDir, "vocab.json"));

        string modelPath = Path.Combine(modelsDir, "IRONCLAD_v1.btsm");
        WriteMinimalValidBtsm(modelPath, "{\"pwin_platt_a\":0.5,\"pwin_platt_b\":0.0}");
        File.WriteAllText(
            Path.ChangeExtension(modelPath, ".meta.json"),
            "{\"pwin_platt_a\":1.25,\"pwin_platt_b\":-0.35,\"pwin_platt_c\":0.6,\"pwin_platt_floor_scale\":50.0}");

        using var engine = PureCsEngine.Load(modelsDir, vocabPath, threads: 1);
        Assert.True(engine.PrimaryPlatt.Enabled);
        Assert.Equal(1.25f, engine.PrimaryPlatt.A, precision: 4);
        Assert.Equal(-0.35f, engine.PrimaryPlatt.B, precision: 4);
        Assert.Equal(0.6f, engine.PrimaryPlatt.C, precision: 4);
        Assert.Equal(50.0f, engine.PrimaryPlatt.FloorScale, precision: 4);
    }

    [Fact]
    public void BtsmModel_RejectsBadMagicVersionAndTruncatedInitializer()
    {
        using (var ms = new MemoryStream(Encoding.ASCII.GetBytes("NOPE1234")))
            Assert.Throws<InvalidDataException>(() => BtsmModel.Load(ms));

        using (var ms = new MemoryStream())
        {
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                bw.Write(Encoding.ASCII.GetBytes("BTSM"));
                bw.Write(99u); // unsupported version
                bw.Write(1u);
            }
            ms.Position = 0;
            Assert.Throws<InvalidDataException>(() => BtsmModel.Load(ms));
        }

        // Valid header + 1 initializer claiming 64 bytes but truncated to 4 bytes
        using (var ms = new MemoryStream())
        {
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                bw.Write(Encoding.ASCII.GetBytes("BTSM"));
                bw.Write(1u); // version
                bw.Write(1u); // numSlots
                bw.Write(0u); // nInputs
                bw.Write(0u); // nOutputs
                bw.Write(1u); // nInits
                bw.Write(0u); // nNodes
                bw.Write(2u);
                bw.Write(Encoding.UTF8.GetBytes("{}"));
                bw.Write(0u); // slot
                bw.Write((byte)DType.Float32);
                bw.Write((byte)0);
                bw.Write((byte)1);
                bw.Write(16u); // shape [16]
                bw.Write(64u); // claims 64 bytes
                bw.Write(new byte[4]); // only 4 bytes!
            }
            ms.Position = 0;
            Assert.Throws<EndOfStreamException>(() => BtsmModel.Load(ms));
        }
    }

    [Fact]
    public void PwinPlattConfig_ThreeParamFloorAware_MatchesExactSigmoidAndClampsFloor()
    {
        string json = "{\"pwin_platt_a\":0.8,\"pwin_platt_b\":-0.5,\"pwin_platt_c\":1.2,\"pwin_platt_floor_scale\":48.0}";
        var cfg = PwinPlattConfig.TryParse(json);

        Assert.True(cfg.Enabled);
        Assert.Equal(0.8f, cfg.A, precision: 5);
        Assert.Equal(-0.5f, cfg.B, precision: 5);
        Assert.Equal(1.2f, cfg.C, precision: 5);
        Assert.Equal(48.0f, cfg.FloorScale, precision: 5);

        // Floor <= 0 clamps to 1
        float pZero = cfg.Calibrate(0.5f, floor: 0);
        float pNeg = cfg.Calibrate(0.5f, floor: -10);
        float pOne = cfg.Calibrate(0.5f, floor: 1);
        Assert.Equal(pOne, pZero, precision: 6);
        Assert.Equal(pOne, pNeg, precision: 6);

        // Floor > 60 clamps to 60
        float p60 = cfg.Calibrate(0.5f, floor: 60);
        float p999 = cfg.Calibrate(0.5f, floor: 999);
        Assert.Equal(p60, p999, precision: 6);

        // With positive C, higher floor increases calibrated pwin monotonically
        Assert.True(p60 > pOne);

        // Monotonic in logit across [-10, +10] and strictly bounded in (0, 1)
        float prev = -1f;
        for (float logit = -10f; logit <= 10f; logit += 1f)
        {
            float p = cfg.Calibrate(logit, floor: 24);
            Assert.InRange(p, 0f, 1f);
            Assert.True(p > prev, $"Expected monotonic increase at logit={logit}: {p} <= {prev}");
            prev = p;
        }
    }

    [Fact]
    public void PwinPlattConfig_TwoParamLegacyAndFallbackBehavior()
    {
        // Legacy 2-param (no c, no floor_scale)
        var legacy = PwinPlattConfig.TryParse("{\"pwin_platt_a\":1.1,\"pwin_platt_b\":-0.3}");
        Assert.True(legacy.Enabled);
        Assert.Equal(0f, legacy.C);
        Assert.Equal(PwinPlattConfig.DefaultFloorScale, legacy.FloorScale);
        Assert.Equal(legacy.Calibrate(1.0f, 1), legacy.Calibrate(1.0f, 55), precision: 6);

        // Missing / corrupt / non-object meta JSON falls back to Enabled=false (raw sigmoid)
        foreach (string? bad in new[] { null, "", "not json", "[]", "{}", "{\"pwin_platt_b\":0.5}" })
        {
            var fb = PwinPlattConfig.TryParse(bad);
            Assert.False(fb.Enabled);
            Assert.Equal(0.5f, fb.Calibrate(0f, 10), precision: 6);
            Assert.Equal(0.5f, fb.Calibrate(float.NaN, 10), precision: 6);
            Assert.Equal(0.5f, fb.Calibrate(float.PositiveInfinity, 10), precision: 6);
        }
    }

    [Fact]
    public void ExtractTotalFloor_ClampsAndHandlesShortOrNullFrames()
    {
        Assert.Equal(1, PureCsEngine.ExtractTotalFloor(null));
        Assert.Equal(1, PureCsEngine.ExtractTotalFloor(Array.Empty<byte>()));

        int offset = (Schema.GlobalWord0 + Schema.GTotalFloor) * Schema.Word;
        byte[] buf = new byte[offset + Schema.Word];

        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(offset, 4), 0);
        Assert.Equal(1, PureCsEngine.ExtractTotalFloor(buf));

        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(offset, 4), 27);
        Assert.Equal(27, PureCsEngine.ExtractTotalFloor(buf));

        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(offset, 4), 120);
        Assert.Equal(60, PureCsEngine.ExtractTotalFloor(buf));
    }
}
