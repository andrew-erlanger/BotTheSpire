using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace BotTheSpire.PureCs.Tokenizer;

/// <summary>
/// Lightweight loader for vocab.json that computes the exact TokenLayout embedding region offsets,
/// static offsets, and polymorphic lookup tables matching server/spire_lite/tokenize.py TokenLayout 1:1.
/// </summary>
public sealed class VocabIndex
{
    private readonly Dictionary<string, Dictionary<string, int>> _entries = new();
    private readonly Dictionary<string, int> _sizes = new();

    public static VocabIndex Load(string path) => Parse(File.ReadAllText(path));

    public static VocabIndex Parse(string json)
    {
        var v = new VocabIndex();
        using var doc = JsonDocument.Parse(json);
        var cats = doc.RootElement.GetProperty("categories");
        foreach (var prop in cats.EnumerateObject())
        {
            var entriesArr = prop.Value.GetProperty("entries");
            int cnt = entriesArr.GetArrayLength();
            var idx = new Dictionary<string, int>(cnt);
            int i = 0;
            foreach (var item in entriesArr.EnumerateArray())
            {
                idx[item.GetString() ?? ""] = i++;
            }
            v._entries[prop.Name] = idx;
            v._sizes[prop.Name] = cnt;
        }
        return v;
    }

    public int EmbeddingRows(string category)
    {
        int n = _sizes[category];
        return ((n + 128 + 63) / 64) * 64;
    }

    public int Id(string category, string name) =>
        _entries[category].TryGetValue(name, out int id) ? id : 1; // 1 = <UNK>
}

public sealed class TokenizerConfig
{
    public bool PoolChildren { get; set; } = true;
    public int[] TokenBuckets { get; set; } = { 20, 28, 40, 64, 80, 96, 128, 160, 192, 224, 256, 320, 384 };
    public int ActionAlign { get; set; } = 8;
    public int ChildAlign { get; set; } = 64;
    public bool PublicHistory { get; set; }
    public bool CycleBan { get; set; }
    public bool MendTarget { get; set; }
    public bool CoopFeatures { get; set; }
    public bool Forecast { get; set; }
    public bool Calc { get; set; }
    public string MapTokens { get; set; } = "frame";
    public bool RouteSummary { get; set; }
    public bool SecondBossTable { get; set; }
    public bool StructuredObs { get; set; }
    public bool PublicInputsV2 { get; set; }

    public int Bucket(int nTokens)
    {
        foreach (int b in TokenBuckets)
            if (nTokens <= b) return b;
        return ((nTokens + 63) / 64) * 64;
    }

    public static TokenizerConfig FromMetaJson(string metaJson)
    {
        var cfg = new TokenizerConfig();
        using var doc = JsonDocument.Parse(metaJson);
        if (!doc.RootElement.TryGetProperty("tokenizer_config", out var tc))
            return cfg;

        if (tc.TryGetProperty("pool_children", out var v)) cfg.PoolChildren = v.GetBoolean();
        if (tc.TryGetProperty("token_buckets", out v))
            cfg.TokenBuckets = v.EnumerateArray().Select(x => x.GetInt32()).ToArray();
        if (tc.TryGetProperty("action_align", out v)) cfg.ActionAlign = v.GetInt32();
        if (tc.TryGetProperty("child_align", out v)) cfg.ChildAlign = v.GetInt32();
        if (tc.TryGetProperty("public_history", out v)) cfg.PublicHistory = v.GetBoolean();
        if (tc.TryGetProperty("cycle_ban", out v)) cfg.CycleBan = v.GetBoolean();
        if (tc.TryGetProperty("mend_target", out v)) cfg.MendTarget = v.GetBoolean();
        if (tc.TryGetProperty("coop_features", out v)) cfg.CoopFeatures = v.GetBoolean();
        if (tc.TryGetProperty("forecast", out v)) cfg.Forecast = v.GetBoolean();
        if (tc.TryGetProperty("calc", out v)) cfg.Calc = v.GetBoolean();
        if (tc.TryGetProperty("map_tokens", out v)) cfg.MapTokens = v.GetString() ?? "frame";
        if (tc.TryGetProperty("route_summary", out v)) cfg.RouteSummary = v.GetBoolean();
        if (tc.TryGetProperty("second_boss_table", out v)) cfg.SecondBossTable = v.GetBoolean();
        if (tc.TryGetProperty("structured_obs", out v)) cfg.StructuredObs = v.GetBoolean();
        if (tc.TryGetProperty("public_inputs_v2", out v)) cfg.PublicInputsV2 = v.GetBoolean();
        return cfg;
    }
}
