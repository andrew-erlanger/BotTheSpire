using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using BotTheSpire.PureCs.Runtime;

namespace BotTheSpire.PureCs.Tokenizer;

/// <summary>
/// Single-frame pure-C# tokenizer bit-identical to server/spire_lite/tokenize.py
/// (encode_batch([frame], sort=True) + collate_encoded(enc, 0, 1)).
/// Zero Python, zero native code, zero external NuGet dependencies.
/// </summary>
public sealed class SpireTokenizer
{
    public TokenizerConfig Config { get; }
    public VocabIndex Vocab { get; }
    public int Width { get; } = 32;

    // Embedding layout regions & polymorphic lookup tables
    private readonly int _stCard, _stRelic, _stPotion, _stPower, _stMonster;
    private readonly int[] _creOff = new int[4], _creRows = new int[4];
    private readonly int[] _optKeyOff = new int[9], _optKeyRows = new int[9];
    private readonly int[] _refOff = new int[10], _refRows = new int[10];
    private readonly int _mendKey;
    private readonly int[] _aheadPtIds = new int[6];
    private readonly bool _dropMapInCombat;
    private readonly int _nBaseHdr;
    private readonly int[][] _slotCols;
    private readonly int[] _segTabs;
    private readonly int[] _btTabs;

    private static readonly Dictionary<string, int> ProtocolRows = new()
    {
        ["p:kind"] = 16, ["p:kind_sub"] = 256, ["p:n_seats"] = 5, ["p:view_mode"] = 2,
        ["p:ascension"] = 16, ["p:act_index"] = 4, ["p:seat"] = 5, ["p:pos"] = 33,
        ["p:zone"] = 10, ["p:group"] = 17, ["p:creature_kind"] = 4, ["p:option_kind"] = 9,
        ["p:ref_category"] = 10, ["p:map_state"] = 4, ["p:map_col"] = 9, ["p:grid"] = 12,
        ["p:verb"] = 16, ["p:table"] = 16, ["p:item_zone"] = 3, ["p:treasure_phase"] = 3,
        ["p:intent_idx"] = 9,
    };

    private static readonly string[] BaseRegionKeys =
    {
        "p:kind", "p:kind_sub", "p:n_seats", "p:view_mode", "p:ascension", "enum:GameMode",
        "p:act_index", "act", "enum:RoomType", "encounter", "event", "enum:RoomType#lastwon",
        "enum:CombatSide", "enum:PlayerTurnPhase", "prompt_key", "event_page", "confirm_key",
        "enum:CrystalSphereToolType", "p:seat", "p:treasure_phase", "character", "p:zone",
        "p:pos", "card", "enum:CardCostColor", "enum:CardCostColor#star", "enchantment",
        "enum:EnchantmentStatus", "affliction", "enum:PileType", "p:group", "p:creature_kind",
        "enum:HpDisplay", "slot_name", "p:item_zone", "relic", "enum:RelicStatus", "potion",
        "orb", "enum:ArrowStatus", "p:map_col", "enum:MapPointType", "p:map_state",
        "enum:RoomType#resolved", "p:option_kind", "p:grid", "p:grid#y",
        "enum:CrystalSphereItemType", "power", "enum:PowerStackType", "enum:PowerType",
        "enum:IntentType", "p:intent_idx", "p:ref_category", "var_name", "p:table", "p:verb",
        "monster", "event_option_key", "rest_option", "enum:RewardType", "shop_section",
        "card_reward_alt"
    };

    private static readonly Ent[] TabToEnt =
    {
        Ent.Seat, Ent.Card, Ent.Var, Ent.Creature, Ent.Power, Ent.Intent, Ent.Relic, Ent.Potion,
        Ent.Orb, Ent.Arrow, Ent.MapNode, Ent.Pad, Ent.Option, Ent.Ref, Ent.Cell, Ent.Action,
        Ent.Forecast, Ent.Turn, Ent.Foe, Ent.Route, Ent.Ahead, Ent.StructRef,
        Ent.PubRun, Ent.PubCardMeta, Ent.PubFoePassive, Ent.PubCardRowExtra,
        Ent.PubMapNodeOdds, Ent.PubParentMenu
    };

    public SpireTokenizer(VocabIndex vocab, TokenizerConfig config)
    {
        Vocab = vocab;
        Config = config;
        _dropMapInCombat = string.Equals(config.MapTokens, "no_combat", StringComparison.Ordinal);
        _nBaseHdr = Schema.NTables + (config.Forecast ? 1 : 0) + (config.Calc ? 3 : 0);

        // Compute exact region offsets identically to TokenLayout.__init__
        var regions = new Dictionary<string, (int Off, int Rows)>();
        int n = 1;
        void AddRegion(string key)
        {
            if (regions.ContainsKey(key)) return;
            string stem = key.Split('#')[0];
            int rows = stem.StartsWith("p:", StringComparison.Ordinal) ? ProtocolRows[stem] : vocab.EmbeddingRows(stem);
            regions[key] = (n, rows);
            n += rows;
        }
        foreach (string k in BaseRegionKeys) AddRegion(k);
        if (config.SecondBossTable) AddRegion("encounter#second");

        // Static offsets in STATIC_CATEGORIES order: card(4), relic(1), potion(1), power(1), monster(1)
        _stCard = n; n += vocab.EmbeddingRows("card") * Schema.StaticLevels;
        _stRelic = n; n += vocab.EmbeddingRows("relic");
        _stPotion = n; n += vocab.EmbeddingRows("potion");
        _stPower = n; n += vocab.EmbeddingRows("power");
        _stMonster = n; n += vocab.EmbeddingRows("monster");

        // Polymorphic tables
        SetPoly(_creOff, _creRows, 1, regions["character"]);
        SetPoly(_creOff, _creRows, 2, regions["monster"]);
        SetPoly(_creOff, _creRows, 3, regions["monster"]);

        SetPoly(_optKeyOff, _optKeyRows, 1, regions["event_option_key"]);
        SetPoly(_optKeyOff, _optKeyRows, 2, regions["rest_option"]);
        SetPoly(_optKeyOff, _optKeyRows, 3, regions["enum:RewardType"]);
        SetPoly(_optKeyOff, _optKeyRows, 4, regions["shop_section"]);
        SetPoly(_optKeyOff, _optKeyRows, 5, regions["card_reward_alt"]);
        SetPoly(_optKeyOff, _optKeyRows, 8, regions["confirm_key"]);

        SetPoly(_refOff, _refRows, 1, regions["card"]);
        SetPoly(_refOff, _refRows, 2, regions["relic"]);
        SetPoly(_refOff, _refRows, 3, regions["potion"]);
        SetPoly(_refOff, _refRows, 4, regions["power"]);
        SetPoly(_refOff, _refRows, 5, regions["enchantment"]);
        SetPoly(_refOff, _refRows, 6, regions["affliction"]);
        SetPoly(_refOff, _refRows, 7, regions["orb"]);
        SetPoly(_refOff, _refRows, 8, regions["monster"]);
        SetPoly(_refOff, _refRows, 9, regions["event"]);

        _mendKey = config.MendTarget ? vocab.Id("rest_option", "MEND") : -1;
        if (config.RouteSummary)
        {
            for (int k = 0; k < 6; k++)
                _aheadPtIds[k] = vocab.Id("enum:MapPointType", Schema.AheadTypes[k]);
        }

        _slotCols = BuildSlotCols(config.StructuredObs);
        (_btTabs, _segTabs) = BuildSegments(config);
    }

    private static void SetPoly(int[] off, int[] rows, int idx, (int Off, int Rows) r)
    {
        off[idx] = r.Off;
        rows[idx] = r.Rows;
    }

    private static int[][] BuildSlotCols(bool structuredObs)
    {
        var sc = new int[32][];
        sc[(int)Ent.Global] = new[] { 0, 2, 3, 6, 7, 8, 9, 15, 16, 17, 18, 47, 10, 11, 12, 13, 14, 19, 20, 43, 44, 45, 46, 48 };
        sc[(int)Ent.Decision] = new[] { 0, 21, 22, 24, 31, 32, 40, 42, 5, 37, 27, 28, 29, 30, 33, 34, 35, 36, 38, 39, 41 };
        sc[(int)Ent.Seat] = new[] { 0, 1, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31 };
        sc[(int)Ent.Card] = new[] { 0, 1, 2, 4, 8, 10, 12, 14, 15, 3, 5, 6, 7, 9, 11, 13, 16, 17, 18, 19, 24 };
        sc[(int)Ent.Creature] = new[] { 0, 1, 2, 6, 10, 4, 5, 7, 8, 9, 15, 12, 14 };
        sc[(int)Ent.Relic] = new[] { 0, 1, 3, 5, 2, 4, 6 };
        sc[(int)Ent.Potion] = new[] { 0, 1, 2, 3, 4 };
        sc[(int)Ent.Orb] = new[] { 0, 1, 2, 3, 4 };
        sc[(int)Ent.Arrow] = new[] { 0, 1, 2 };
        sc[(int)Ent.MapNode] = new[] { 1, 2, 3, 4, 0, 5 };
        sc[(int)Ent.Option] = new[] { 0, 1, 2, 9, 4, 5, 6, 7 };
        sc[(int)Ent.Cell] = new[] { 0, 1, 3, 5, 2, 4 };
        sc[(int)Ent.Power] = new[] { 1, 3, 4, 2, 6, 9, 5 };
        sc[(int)Ent.Intent] = new[] { 2, 1, 3, 4, 5, 6, 7, 8, 9 };
        sc[(int)Ent.Ref] = new[] { 2, 4 };
        sc[(int)Ent.Var] = new[] { 3, 0, 4, 6, 5, 7, 2 };
        sc[(int)Ent.Action] = new[] { 0, 1, 5, 3, 4 };
        sc[(int)Ent.Forecast] = structuredObs
            ? new[] { 2, 1, 3, 4, 5, 6, 7, 8, 9, 10, 13, 14, 12, 11, 15, 16 }
            : new[] { 2, 1, 3, 4, 5, 6, 7, 8, 9, 10, 13, 14, 12 };
        sc[(int)Ent.Turn] = new[] { 7, 9, 3, 2, 8, 4, 5, 6, 1, 10 };
        sc[(int)Ent.Foe] = new[] { 1, 2, 3, 4 };
        sc[(int)Ent.Route] = new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11 };
        sc[(int)Ent.Ahead] = Enumerable.Range(0, 30).ToArray();
        sc[(int)Ent.StructRef] = new[] { 2, 3, 4, 5, 6 };
        sc[(int)Ent.PubRun] = Enumerable.Range(0, 12).ToArray();
        sc[(int)Ent.PubCardMeta] = new[] { 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 };
        sc[(int)Ent.PubFoePassive] = new[] { 1, 2, 3, 4 };
        sc[(int)Ent.PubCardRowExtra] = new[] { 1, 2, 3, 4, 5 };
        sc[(int)Ent.PubMapNodeOdds] = new[] { 1, 2, 3, 4, 5, 6 };
        sc[(int)Ent.PubParentMenu] = Enumerable.Range(0, 8).ToArray();
        return sc;
    }

    private static (int[] BtTabs, int[] SegTabs) BuildSegments(TokenizerConfig cfg)
    {
        var bt = new List<int>
        {
            // Tokens (10 tables)
            Schema.TSeats, Schema.TCards, Schema.TCreatures, Schema.TRelics, Schema.TPotions,
            Schema.TOrbs, Schema.TArrows, Schema.TMapNodes, Schema.TOptions, Schema.TCells,
            // Kids (base 3)
            Schema.TPowers, Schema.TIntents, Schema.TRefs,
        };
        if (cfg.PublicInputsV2)
        {
            bt.AddRange(new[]
            {
                Schema.SlotForecast, Schema.SlotTurn, Schema.SlotFoe, Schema.SlotRoute,
                Schema.SlotAhead, Schema.SlotStructRef,
                Schema.SlotPubRun, Schema.SlotPubCardMeta, Schema.SlotPubFoePassive,
                Schema.SlotPubCardRowExtra, Schema.SlotPubMapNodeOdds, Schema.SlotPubParentMenu
            });
        }
        else if (cfg.StructuredObs)
        {
            bt.AddRange(new[] { Schema.SlotForecast, Schema.SlotTurn, Schema.SlotFoe, Schema.SlotRoute, Schema.SlotAhead, Schema.SlotStructRef });
        }
        else if (cfg.RouteSummary)
        {
            bt.AddRange(new[] { Schema.SlotForecast, Schema.SlotTurn, Schema.SlotFoe, Schema.SlotRoute, Schema.SlotAhead });
        }
        else if (cfg.Calc)
        {
            bt.AddRange(new[] { Schema.SlotForecast, Schema.SlotTurn, Schema.SlotFoe, Schema.SlotRoute });
        }
        else if (cfg.Forecast)
        {
            bt.Add(Schema.SlotForecast);
        }

        var seg = new List<int>(bt) { Schema.TVars, Schema.TActions };
        return (bt.ToArray(), seg.ToArray());
    }

    /// <summary>
    /// Slices optional appended STRUCT_REF / PUB_V2 trailer tables down to what this tokenizer expects
    /// (identical to server/onnx_brain_server.py::_project_frame_for_tokenizer).
    /// </summary>
    public byte[] ProjectFrame(byte[] frameBytes)
    {
        int nTab = BinaryPrimitives.ReadInt32LittleEndian(frameBytes.AsSpan(Schema.HNTables * 4, 4));
        if ((Config.StructuredObs && Config.PublicInputsV2) || nTab <= 20)
            return frameBytes;

        int x = Schema.DataWord0 * 4;
        for (int t = 0; t < Schema.NTables; t++)
        {
            int nr = BinaryPrimitives.ReadInt32LittleEndian(frameBytes.AsSpan((Schema.DirWord0 + t * Schema.DirStride + 1) * 4, 4));
            if (nr > 0) x += nr * Schema.BaseNCols[t] * 4;
        }
        int n = frameBytes.Length;
        int kept = Schema.NTables;
        const int dirSz = Schema.DirStride * 4;

        if (x + dirSz <= n && BinaryPrimitives.ReadInt32LittleEndian(frameBytes.AsSpan(x, 4)) == Schema.ForecastTable)
        {
            int nr = BinaryPrimitives.ReadInt32LittleEndian(frameBytes.AsSpan(x + 4, 4));
            int off = BinaryPrimitives.ReadInt32LittleEndian(frameBytes.AsSpan(x + 12, 4));
            x = off + nr * Schema.ForecastNCols * 4;
            kept++;
        }
        if (x + dirSz <= n && BinaryPrimitives.ReadInt32LittleEndian(frameBytes.AsSpan(x, 4)) == Schema.TurnTable)
        {
            int[] cCols = { Schema.TurnNCols, Schema.FoeNCols, Schema.RouteNCols };
            for (int k = 0; k < 3; k++)
            {
                int nr = BinaryPrimitives.ReadInt32LittleEndian(frameBytes.AsSpan(x + 4, 4));
                int off = BinaryPrimitives.ReadInt32LittleEndian(frameBytes.AsSpan(x + 12, 4));
                x = off + nr * cCols[k] * 4;
                kept++;
            }
        }

        int cutPos = x;
        int cutTabs = kept;

        if (x + dirSz <= n && BinaryPrimitives.ReadInt32LittleEndian(frameBytes.AsSpan(x, 4)) == Schema.StructRefWireTable)
        {
            int nr = BinaryPrimitives.ReadInt32LittleEndian(frameBytes.AsSpan(x + 4, 4));
            int off = BinaryPrimitives.ReadInt32LittleEndian(frameBytes.AsSpan(x + 12, 4));
            x = off + nr * Schema.StructRefNCols * 4;
            kept++;
            if (Config.StructuredObs)
            {
                cutPos = x;
                cutTabs = kept;
            }
        }
        if (cutTabs == nTab && cutPos == n) return frameBytes;

        var outBytes = new byte[cutPos];
        Buffer.BlockCopy(frameBytes, 0, outBytes, 0, cutPos);
        BinaryPrimitives.WriteInt32LittleEndian(outBytes.AsSpan(Schema.HFrameBytes * 4, 4), cutPos);
        BinaryPrimitives.WriteInt32LittleEndian(outBytes.AsSpan(Schema.HNTables * 4, 4), cutTabs);
        return outBytes;
    }

    /// <summary>
    /// Tokenizes one raw SpireHost OBS/TERMINAL frame into the exact 11 model input tensors.
    /// Also returns nActions and the ACTIONS table row-major int32 slice (for seat/ban filtering).
    /// </summary>
    public Dictionary<string, Tensor> Tokenize(byte[] frameBytes, out int nActions, out int[] actionsTable)
        => Tokenize(frameBytes, out nActions, out actionsTable, layout: null);

    /// <summary>
    /// Same as <see cref="Tokenize(byte[], out int, out int[])"/>; when <paramref name="layout"/> is non-null
    /// (Shinigami Eyes ON) it also records which frame entity each attention-sequence token represents.
    /// Model inputs are identical either way.
    /// </summary>
    public Dictionary<string, Tensor> Tokenize(byte[] frameBytes, out int nActions, out int[] actionsTable, Telemetry.TokenSlotLayout? layout)
    {
        byte[] proj = ProjectFrame(frameBytes);
        int nWords = proj.Length >> 2;
        var w = new int[nWords];
        Buffer.BlockCopy(proj, 0, w, 0, nWords * 4);

        int nTabsHdr = w[Schema.HNTables];
        nActions = w[Schema.HNActions];

        // Directory: counts C[t] and word offsets A[t] across up to 28 internal table slots
        var C = new int[Schema.MaxInternalTables];
        var A = new int[Schema.MaxInternalTables];

        int xWord = Schema.DataWord0;
        for (int t = 0; t < Schema.NTables; t++)
        {
            int d = Schema.DirWord0 + t * Schema.DirStride;
            C[t] = w[d + 1];
            A[t] = w[d + 3] >> 2;
            if (C[t] > 0) xWord += C[t] * Schema.BaseNCols[t];
        }

        // Copy ACTIONS table for caller convenience (seat/verb filtering)
        int actCnt = C[Schema.TActions];
        actionsTable = new int[actCnt * 7];
        if (actCnt > 0)
            Array.Copy(w, A[Schema.TActions], actionsTable, 0, actionsTable.Length);

        // Parse trailer chain: [FORECAST] [TURN FOE ROUTE] [STRUCT_REF] [PUB_V2 (4 or 6)]
        if (Config.Forecast)
        {
            C[Schema.SlotForecast] = w[xWord + 1];
            A[Schema.SlotForecast] = w[xWord + 3] >> 2;
            xWord = A[Schema.SlotForecast] + C[Schema.SlotForecast] * Schema.ForecastNCols;
        }
        if (Config.Calc)
        {
            int[] slots = { Schema.SlotTurn, Schema.SlotFoe, Schema.SlotRoute };
            int[] cols = { Schema.TurnNCols, Schema.FoeNCols, Schema.RouteNCols };
            for (int k = 0; k < 3; k++)
            {
                C[slots[k]] = w[xWord + 1];
                A[slots[k]] = w[xWord + 3] >> 2;
                xWord = A[slots[k]] + C[slots[k]] * cols[k];
            }
        }

        int diff = nTabsHdr - _nBaseHdr;
        bool hasSr = diff == 1 || diff == 5 || diff == 7;
        bool hasPv2_6 = diff == 6 || diff == 7;
        bool hasPv2 = diff == 4 || diff == 5 || hasPv2_6;

        if (hasSr && Config.StructuredObs)
        {
            C[Schema.SlotStructRef] = w[xWord + 1];
            A[Schema.SlotStructRef] = w[xWord + 3] >> 2;
            xWord = A[Schema.SlotStructRef] + C[Schema.SlotStructRef] * Schema.StructRefNCols;
        }
        if (hasPv2 && Config.PublicInputsV2)
        {
            int nPv = hasPv2_6 ? 6 : 4;
            for (int k = 0; k < nPv; k++)
            {
                int slot = Schema.SlotPubRun + k;
                C[slot] = w[xWord + 1];
                A[slot] = w[xWord + 3] >> 2;
                xWord = A[slot] + C[slot] * Schema.PubV2NCols[k];
            }
        }

        // Compute AHEAD row (30 int32s) BEFORE the DROP rule!
        int[]? aheadRow = null;
        if (Config.RouteSummary)
        {
            aheadRow = ComputeAhead(w, C, A);
            C[Schema.SlotAhead] = 1;
        }

        // DROP rule: map_tokens == "no_combat" and IN_COMBAT == 1 and KIND != MAP
        int glOff = Schema.GlobalWord0;
        if (_dropMapInCombat && w[glOff + Schema.GInCombat] == 1 && w[glOff + Schema.GKind] != Schema.KindMap)
        {
            C[Schema.TMapNodes] = 0;
            C[Schema.TMapEdges] = 0;
            if (Config.Calc) C[Schema.SlotRoute] = 0;
            if (Config.PublicInputsV2) C[Schema.SlotPubMapNodeOdds] = 0;
        }

        // Per-target VARS -> ACTIONS matching (exact first-match semantics of stable argsort + searchsorted)
        int nv = C[Schema.TVars];
        int na = C[Schema.TActions];
        var varAct = new int[nv];
        Array.Fill(varAct, -1);
        if (nv > 0 && na > 0)
        {
            Dictionary<long, int>? actMap = null;
            int aOff = A[Schema.TActions];
            for (int v = 0; v < nv; v++)
            {
                int vw = A[Schema.TVars] + v * 8;
                int vt = w[vw + Schema.VarTargetRow];
                if (vt < 0) continue;
                if (actMap == null)
                {
                    actMap = new Dictionary<long, int>(na);
                    for (int a = 0; a < na; a++)
                    {
                        int aw = aOff + a * 7;
                        int st = w[aw + Schema.ActSrcTable];
                        int tg = w[aw + Schema.ActTgtRow];
                        if (st >= 0 && tg >= 0)
                        {
                            long key = ((long)st * 4096 + w[aw + Schema.ActSrcRow]) * 64 + tg;
                            actMap.TryAdd(key, a); // first action row wins (matches stable sort + searchsorted)
                        }
                    }
                }
                long vkey = ((long)w[vw + Schema.VarOwnerTable] * 4096 + w[vw + Schema.VarOwnerRow]) * 64 + vt;
                if (actMap.TryGetValue(vkey, out int hit))
                    varAct[v] = hit;
            }
        }

        // Segment layout: [GLOBAL, DECISION, segTabs...]
        int nSeg = 2 + _segTabs.Length;
        var segStart = new int[nSeg];
        var segCount = new int[nSeg];
        segCount[0] = 1;
        segCount[1] = 1;
        for (int i = 0; i < _segTabs.Length; i++)
            segCount[2 + i] = C[_segTabs[i]];
        int totalRows = 0;
        for (int i = 0; i < nSeg; i++)
        {
            segStart[i] = totalRows;
            totalRows += segCount[i];
        }

        var bt = new int[Schema.MaxInternalTables];
        Array.Fill(bt, -1);
        for (int i = 0; i < _btTabs.Length; i++)
            bt[_btTabs[i]] = segStart[2 + i];

        int nt = segStart[2 + 10]; // GLOBAL + DECISION + 10 token tables
        int nk = segStart[2 + _btTabs.Length] - nt;
        int actBase = segStart[nSeg - 1];

        if (layout != null)
            FillTokenLayout(layout, w, C, A, segStart, nt);

        var types = new long[totalRows];
        var raw = new long[totalRows * Width];
        var rel = new int[totalRows * 3];
        Array.Fill(rel, -1);

        int RefRow(int tab, int row)
        {
            if (tab < 0 || tab >= Schema.NTables) return -1;
            int b = bt[tab];
            return b >= 0 ? b + row : -1;
        }

        // ---- GLOBAL (row 0) & DECISION (row 1)
        types[0] = (long)Ent.Global;
        {
            var cols = _slotCols[(int)Ent.Global];
            for (int k = 0; k < cols.Length; k++)
                raw[k] = ClampI16(w[glOff + cols[k]]);
            int ks = w[glOff + Schema.GKind] * 16 + Math.Clamp(w[glOff + Schema.GKindSub], 0, 15);
            raw[24] = ClampI16(ks);
        }

        types[1] = (long)Ent.Decision;
        {
            int rowBase = Width;
            var cols = _slotCols[(int)Ent.Decision];
            for (int k = 0; k < cols.Length; k++)
                raw[rowBase + k] = ClampI16(w[glOff + cols[k]]);
            int cat = w[glOff + Schema.GPromptSourceCat];
            int sid = w[glOff + Schema.GPromptSourceId];
            int ps = (cat > 0 && cat < _refOff.Length && _refRows[cat] > 0 && sid > 0) ? (_refOff[cat] + sid) : 0;
            raw[rowBase + 21] = ClampI16(ps);
        }

        // Precompute which seats have legal actions
        bool[]? seatActs = null;
        if (C[Schema.TSeats] > 0)
        {
            seatActs = new bool[C[Schema.TSeats]];
            int aOff = A[Schema.TActions];
            for (int a = 0; a < na; a++)
            {
                int s = w[aOff + a * 7 + Schema.ActSeat];
                if ((uint)s < (uint)seatActs.Length) seatActs[s] = true;
            }
        }

        // ---- Populate every table segment
        for (int si = 0; si < _segTabs.Length; si++)
        {
            int t = _segTabs[si];
            int cnt = C[t];
            if (cnt == 0) continue;

            Ent ent = TabToEnt[t];
            var cols = _slotCols[(int)ent];
            int nc = Schema.AllNCols[t];
            int rStart = segStart[2 + si];
            int tWord = A[t];

            for (int i = 0; i < cnt; i++)
            {
                int r = rStart + i;
                types[r] = (long)ent;
                int rawOff = r * Width;
                int relOff = r * 3;
                int rw = tWord + i * nc;

                if (t == Schema.SlotAhead)
                {
                    for (int k = 0; k < 30; k++)
                        raw[rawOff + k] = ClampI16(aheadRow![k]);
                    rel[relOff] = 0; // GLOBAL token
                    continue;
                }

                for (int k = 0; k < cols.Length; k++)
                    raw[rawOff + k] = ClampI16(w[rw + cols[k]]);

                switch (t)
                {
                    case Schema.TSeats:
                    {
                        int actsVal = seatActs![i] ? 1 : 0;
                        if (Config.CoopFeatures)
                        {
                            int sid = w[rw + Schema.SeatSeat];
                            actsVal |= (w[glOff + Schema.GSeatScreen0 + sid] << 1)
                                     | (w[glOff + Schema.GSeatStatus0 + sid] << 5);
                        }
                        raw[rawOff + 31] = ClampI16(actsVal);
                        int crow = w[rw + Schema.SeatCreatureRow];
                        rel[relOff + 1] = crow >= 0 ? bt[Schema.TCreatures] + crow : -1;
                        break;
                    }
                    case Schema.TCards:
                    {
                        int zone = w[rw + Schema.CardZone];
                        int aux = w[rw + Schema.CardAux];
                        int cid = w[rw + Schema.CardId];
                        int up = Math.Min(w[rw + Schema.CardUpgrade], Schema.StaticLevels - 1);
                        raw[rawOff + 21] = ClampI16(_stCard + cid * Schema.StaticLevels + up);
                        raw[rawOff + 22] = ClampI16(zone == Schema.ZoneChoice ? aux : 0);
                        raw[rawOff + 23] = ClampI16(zone == Schema.ZoneOffer ? aux : -1);
                        int lr = w[rw + Schema.CardLinkRow];
                        rel[relOff + 1] = lr >= 0 ? bt[Schema.TCards] + lr : -1;
                        break;
                    }
                    case Schema.TCreatures:
                    {
                        int kind = w[rw + Schema.CreKind];
                        int mid = w[rw + Schema.CreModelId];
                        int hp = w[rw + Schema.CreHp];
                        int poison = w[rw + Schema.CrePoisonNext];
                        bool lethal = poison > 0 && poison >= hp && hp > 0;
                        raw[rawOff + 13] = ClampI16(ResolvePoly(_creOff, _creRows, kind, mid));
                        raw[rawOff + 14] = ClampI16(kind == Schema.CreaturePlayer ? 0 : _stMonster + mid);
                        raw[rawOff + 15] = lethal ? 1 : 0;
                        break;
                    }
                    case Schema.TRelics:
                        raw[rawOff + 7] = ClampI16(_stRelic + w[rw + Schema.RelId]);
                        break;
                    case Schema.TPotions:
                        raw[rawOff + 5] = ClampI16(_stPotion + w[rw + Schema.PotId]);
                        break;
                    case Schema.TMapNodes:
                        raw[rawOff + 6] = ClampI16(w[rw + Schema.MapNodeRow] - w[glOff + Schema.GCurRow]);
                        break;
                    case Schema.TOptions:
                    {
                        raw[rawOff + 8] = ClampI16(ResolvePoly(_optKeyOff, _optKeyRows, w[rw + Schema.OptKind], w[rw + Schema.OptKeyId]));
                        rel[relOff + 1] = RefRow(w[rw + Schema.OptRefTable], w[rw + Schema.OptRefRow]);
                        if (Config.CoopFeatures)
                        {
                            int votes = (w[rw + Schema.OptFlags] >> 7) & 15;
                            int vc = (votes & 1) + ((votes >> 1) & 1) + ((votes >> 2) & 1) + ((votes >> 3) & 1);
                            raw[rawOff + 9] = ClampI16(vc);
                        }
                        break;
                    }
                    case Schema.TPowers:
                    {
                        int app = w[rw + Schema.PowApplierRow];
                        bool hasApp = app >= 0;
                        int ak = 0;
                        if (hasApp && C[Schema.TCreatures] > 0)
                        {
                            int ci = Math.Clamp(app, 0, C[Schema.TCreatures] - 1);
                            ak = w[A[Schema.TCreatures] + ci * 16 + Schema.CreKind];
                        }
                        raw[rawOff + 7] = ClampI16(_stPower + w[rw + Schema.PowId]);
                        raw[rawOff + 8] = ClampI16(ak);
                        int bc = bt[Schema.TCreatures];
                        rel[relOff] = bc + w[rw + Schema.PowOwnerRow];
                        rel[relOff + 1] = hasApp ? bc + app : -1;
                        break;
                    }
                    case Schema.TIntents:
                        rel[relOff] = bt[Schema.TCreatures] + w[rw + Schema.IntOwnerRow];
                        break;
                    case Schema.TRefs:
                        raw[rawOff + 2] = ClampI16(ResolvePoly(_refOff, _refRows, w[rw + Schema.RefCategory], w[rw + Schema.RefVocabId]));
                        rel[relOff] = RefRow(w[rw + Schema.RefOwnerTable], w[rw + Schema.RefOwnerRow]);
                        rel[relOff + 1] = RefRow(w[rw + Schema.RefEntTable], w[rw + Schema.RefEntRow]);
                        break;
                    case Schema.SlotForecast:
                        rel[relOff] = bt[Schema.TCreatures] + w[rw + Schema.ForecastOwnerRow];
                        break;
                    case Schema.SlotTurn:
                        rel[relOff] = bt[Schema.TCreatures] + w[rw + Schema.TurnOwnerRow];
                        break;
                    case Schema.SlotFoe:
                        rel[relOff] = bt[Schema.TCreatures] + w[rw + Schema.FoeOwnerRow];
                        break;
                    case Schema.SlotRoute:
                        rel[relOff] = bt[Schema.TMapNodes] + w[rw + Schema.RouteOwnerRow];
                        break;
                    case Schema.SlotStructRef:
                    {
                        int ot = w[rw + Schema.StructRefOwnerTable];
                        int orow = w[rw + Schema.StructRefOwnerRow];
                        rel[relOff] = (ot >= 0 && ot < Schema.NTables && bt[ot] >= 0 && orow >= 0 && orow < C[ot])
                            ? bt[ot] + orow : -1;
                        break;
                    }
                    case Schema.SlotPubRun:
                    case Schema.SlotPubParentMenu:
                        rel[relOff] = 0;
                        break;
                    case Schema.SlotPubCardMeta:
                    {
                        int ot = w[rw + Schema.PubCardMetaOwnerTable];
                        int orow = w[rw + Schema.PubCardMetaOwnerRow];
                        rel[relOff] = (ot >= 0 && ot < Schema.NTables && bt[ot] >= 0 && orow >= 0 && orow < C[ot])
                            ? bt[ot] + orow : -1;
                        break;
                    }
                    case Schema.SlotPubFoePassive:
                    {
                        int orow = w[rw + Schema.PubFoePassiveOwnerRow];
                        rel[relOff] = (orow >= 0 && orow < C[Schema.TCreatures]) ? bt[Schema.TCreatures] + orow : -1;
                        break;
                    }
                    case Schema.SlotPubCardRowExtra:
                    {
                        int orow = w[rw + Schema.PubCardRowExtraOwnerCardRow];
                        rel[relOff] = (orow >= 0 && orow < C[Schema.TCards]) ? bt[Schema.TCards] + orow : -1;
                        break;
                    }
                    case Schema.SlotPubMapNodeOdds:
                    {
                        int orow = w[rw + Schema.PubMapNodeOddsOwnerMapNodeRow];
                        rel[relOff] = (orow >= 0 && orow < C[Schema.TMapNodes]) ? bt[Schema.TMapNodes] + orow : -1;
                        break;
                    }
                    case Schema.TVars:
                    {
                        int own = RefRow(w[rw + Schema.VarOwnerTable], w[rw + Schema.VarOwnerRow]);
                        rel[relOff] = varAct[i] >= 0 ? actBase + varAct[i] : own;
                        if (Config.StructuredObs)
                        {
                            int vt = w[rw + Schema.VarTargetRow];
                            bool aoe = varAct[i] < 0 && w[rw + Schema.VarOwnerTable] == Schema.TCards
                                       && vt >= 0 && vt < C[Schema.TCreatures];
                            rel[relOff + 1] = aoe ? bt[Schema.TCreatures] + vt : -1;
                        }
                        break;
                    }
                    case Schema.TActions:
                    {
                        int srcT = w[rw + Schema.ActSrcTable];
                        int srcR = w[rw + Schema.ActSrcRow];
                        int tg = w[rw + Schema.ActTgtRow];
                        int seat = w[rw + Schema.ActSeat];
                        rel[relOff] = RefRow(srcT, srcR);
                        rel[relOff + 1] = tg >= 0 ? bt[Schema.TCreatures] + tg : -1;
                        rel[relOff + 2] = seat < C[Schema.TSeats] ? bt[Schema.TSeats] + seat : -1;
                        if (Config.MendTarget && srcT == Schema.TOptions && srcR >= 0 && srcR < C[Schema.TOptions])
                        {
                            int optW = A[Schema.TOptions] + srcR * 14;
                            if (w[optW + Schema.OptKind] == Schema.OptionRest && w[optW + Schema.OptKeyId] == _mendKey)
                            {
                                int targetSeat = w[rw + Schema.ActAux];
                                rel[relOff + 1] = bt[Schema.TSeats] + targetSeat;
                            }
                        }
                        break;
                    }
                }
            }
        }

        // ---- Collate B = 1 into the exact 11 ONNX tensors!
        int T = Config.Bucket(nt);
        int A_pad = Align(na, Config.ActionAlign);
        int Nk = Align(nk, Config.ChildAlign);
        int Nv = Align(nv, Config.ChildAlign);
        int ne = C[Schema.TMapEdges];
        int Ne = Align(2 * ne, Config.ChildAlign);
        int N = T + Nk + Nv + A_pad;

        // dest[totalRows]: tokens -> 0..nt-1, kids -> T..T+nk-1, vars -> T+Nk..T+Nk+nv-1, acts -> T+Nk+Nv..T+Nk+Nv+na-1
        var dest = new long[totalRows];
        int p = 0;
        for (int i = 0; i < nt; i++) dest[p++] = i;
        for (int i = 0; i < nk; i++) dest[p++] = T + i;
        for (int i = 0; i < nv; i++) dest[p++] = T + Nk + i;
        for (int i = 0; i < na; i++) dest[p++] = T + Nk + Nv + i;

        // rel_out[totalRows, 3]: -1 -> N, else dest[rel]
        var relOut = new long[totalRows * 3];
        for (int i = 0; i < rel.Length; i++)
            relOut[i] = rel[i] >= 0 ? dest[rel[i]] : N;

        // edges[Ne, 3]
        var edgesOut = new long[Ne * 3];
        for (int i = 0; i < Ne; i++)
        {
            edgesOut[i * 3] = N;
            edgesOut[i * 3 + 1] = N;
            edgesOut[i * 3 + 2] = 0;
        }
        if (ne > 0)
        {
            int bn = bt[Schema.TMapNodes];
            int eOff = A[Schema.TMapEdges];
            for (int i = 0; i < ne; i++)
            {
                long aNode = dest[bn + w[eOff + i * 2 + Schema.MapEdgeFrom]];
                long bNode = dest[bn + w[eOff + i * 2 + Schema.MapEdgeTo]];
                edgesOut[i * 3] = aNode;
                edgesOut[i * 3 + 1] = bNode;
                edgesOut[i * 3 + 2] = 0;
                int inIdx = (ne + i) * 3;
                edgesOut[inIdx] = bNode;
                edgesOut[inIdx + 1] = aNode;
                edgesOut[inIdx + 2] = 1;
            }
        }

        // cond[1, 6]
        var condOut = new long[6];
        condOut[0] = ClampI16(w[glOff + Schema.GAscension]);
        condOut[1] = ClampI16(w[glOff + Schema.GNSeats]);
        int nSeats = Math.Min(4, C[Schema.TSeats]);
        for (int s = 0; s < nSeats; s++)
            condOut[2 + s] = ClampI16(w[A[Schema.TSeats] + s * 32 + Schema.SeatCharId]);

        // Masks
        var tokMask = new bool[T];
        for (int i = 0; i < nt; i++) tokMask[i] = true;
        var actMask = new bool[A_pad];
        for (int i = 0; i < na; i++) actMask[i] = true;
        var kidMask = new bool[Nk];
        for (int i = 0; i < nk; i++) kidMask[i] = true;
        var varMask = new bool[Nv];
        for (int i = 0; i < nv; i++) varMask[i] = true;

        int histW = Schema.HistoryWidth(Width);
        var historyOut = new long[histW]; // zeros

        return new Dictionary<string, Tensor>(11)
        {
            ["types"] = new Tensor(DType.Int64, new[] { totalRows }, i: types),
            ["raw"] = new Tensor(DType.Int16, new[] { totalRows, Width }, i: raw),
            ["rel"] = new Tensor(DType.Int64, new[] { totalRows, 3 }, i: relOut),
            ["dest"] = new Tensor(DType.Int64, new[] { totalRows }, i: dest),
            ["edges"] = new Tensor(DType.Int64, new[] { Ne, 3 }, i: edgesOut),
            ["tok_mask"] = new Tensor(DType.Bool, new[] { 1, T }, b: tokMask),
            ["act_mask"] = new Tensor(DType.Bool, new[] { 1, A_pad }, b: actMask),
            ["kid_mask"] = new Tensor(DType.Bool, new[] { Nk }, b: kidMask),
            ["var_mask"] = new Tensor(DType.Bool, new[] { Nv }, b: varMask),
            ["cond"] = new Tensor(DType.Int64, new[] { 1, 6 }, i: condOut),
            ["history"] = new Tensor(DType.Int16, new[] { 1, histW }, i: historyOut),
        };
    }

    /// <summary>
    /// Maps token indices 0..nt-1 back to frame rows: 0 = GLOBAL, 1 = DECISION, then the first 10 segments
    /// (SEATS, CARDS, CREATURES, RELICS, POTIONS, ORBS, ARROWS, MAP_NODES, OPTIONS, CELLS) in row order.
    /// </summary>
    private void FillTokenLayout(Telemetry.TokenSlotLayout layout, int[] w, int[] C, int[] A, int[] segStart, int nt)
    {
        layout.Reset(nt);
        if (nt > 0) layout.Set(0, new Telemetry.TokenSlot { Kind = Telemetry.EntityTokenKind.Global, Table = -1, Row = 0, Seat = -1, Zone = -1, Pos = 0 });
        if (nt > 1) layout.Set(1, new Telemetry.TokenSlot { Kind = Telemetry.EntityTokenKind.Decision, Table = -1, Row = 0, Seat = -1, Zone = -1, Pos = 0 });

        int nTok = Math.Min(10, _segTabs.Length);
        for (int si = 0; si < nTok; si++)
        {
            int t = _segTabs[si];
            int cnt = C[t];
            if (cnt <= 0 || t < 0 || t >= Schema.AllNCols.Length) continue;
            int nc = Schema.AllNCols[t];
            int rStart = segStart[2 + si];
            for (int i = 0; i < cnt; i++)
            {
                int tok = rStart + i;
                if (tok >= nt) break;
                int rw = A[t] + i * nc;
                if (rw < 0 || rw + nc > w.Length) break;
                Telemetry.TokenSlot slot;
                switch (t)
                {
                    case Schema.TSeats:
                        slot = new Telemetry.TokenSlot { Kind = Telemetry.EntityTokenKind.Seat, Seat = w[rw + Schema.SeatSeat], Zone = -1, Pos = w[rw + Schema.SeatSeat], Id = w[rw + Schema.SeatCharId] };
                        break;
                    case Schema.TCards:
                    {
                        int zone = w[rw + Schema.CardZone];
                        slot = new Telemetry.TokenSlot { Kind = Telemetry.TokenSlotLayout.CardKind(zone), Seat = w[rw + Schema.CardSeat], Zone = zone, Pos = w[rw + Schema.CardPos], Id = w[rw + Schema.CardId] };
                        break;
                    }
                    case Schema.TCreatures:
                        // CREATURES: KIND=0, SEAT=1, POS=2, MODEL_ID=3
                        slot = new Telemetry.TokenSlot { Kind = Telemetry.TokenSlotLayout.CreatureKind(w[rw + Schema.CreKind]), Seat = w[rw + 1], Zone = -1, Pos = w[rw + 2], Id = w[rw + Schema.CreModelId] };
                        break;
                    case Schema.TRelics:
                        // RELICS: SEAT=0, ZONE=1, POS=2, RELIC_ID=3
                        slot = new Telemetry.TokenSlot { Kind = Telemetry.EntityTokenKind.Relic, Seat = w[rw + 0], Zone = w[rw + 1], Pos = w[rw + 2], Id = w[rw + Schema.RelId] };
                        break;
                    case Schema.TPotions:
                        // POTIONS: SEAT=0, ZONE=1, SLOT=2, POTION_ID=3
                        slot = new Telemetry.TokenSlot { Kind = Telemetry.EntityTokenKind.Potion, Seat = w[rw + 0], Zone = w[rw + 1], Pos = w[rw + 2], Id = w[rw + Schema.PotId] };
                        break;
                    case Schema.TOrbs:
                        // ORBS: SEAT=0, POS=1, ORB_ID=2
                        slot = new Telemetry.TokenSlot { Kind = Telemetry.EntityTokenKind.Orb, Seat = w[rw + 0], Zone = -1, Pos = w[rw + 1], Id = w[rw + 2] };
                        break;
                    case Schema.TOptions:
                        slot = new Telemetry.TokenSlot { Kind = Telemetry.EntityTokenKind.Option, Seat = -1, Zone = -1, Pos = i };
                        break;
                    case Schema.TMapNodes:
                        slot = new Telemetry.TokenSlot { Kind = Telemetry.EntityTokenKind.MapNode, Seat = -1, Zone = -1, Pos = i };
                        break;
                    default:
                        slot = new Telemetry.TokenSlot { Kind = Telemetry.EntityTokenKind.Other, Seat = -1, Zone = -1, Pos = i };
                        break;
                }
                layout.Set(tok, slot with { Table = t, Row = i });
            }
        }
    }

    private int[] ComputeAhead(int[] w, int[] C, int[] A)
    {
        var outArr = new int[Schema.AheadSlots];
        for (int k = 8; k < 29; k++) outArr[k] = -1;
        int n = C[Schema.SlotRoute];
        if (n == 0) return outArr;

        outArr[0] = n;
        int rOff = A[Schema.SlotRoute];
        int mnOff = A[Schema.TMapNodes];

        int minBoss = int.MaxValue;
        var mins = new int[10];
        var maxs = new int[10];
        var anyNeg = new bool[10];
        Array.Fill(mins, int.MaxValue);
        Array.Fill(maxs, int.MinValue);

        for (int i = 0; i < n; i++)
        {
            int rw = rOff + i * Schema.RouteNCols;
            int nodeRow = w[rw + Schema.RouteOwnerRow];
            int nw = mnOff + nodeRow * 6;
            int ty = w[nw + Schema.MapNodePointType];
            int fl = w[nw + Schema.MapNodeFlags];

            for (int k = 0; k < 6; k++)
                if (ty == _aheadPtIds[k]) outArr[1 + k]++;
            if ((fl & Schema.MapFlagBoss) != 0) outArr[7]++;
            if ((fl & Schema.MapFlagQuest) != 0) outArr[29]++;

            int toBoss = w[rw + Schema.RouteRowsToBoss];
            if (toBoss >= 0 && toBoss < minBoss) minBoss = toBoss;

            for (int k = 0; k < 10; k++)
            {
                int v = w[rw + Schema.AheadPairs[k]];
                if (v >= 0 && v < mins[k]) mins[k] = v;
                if (v == -1) anyNeg[k] = true;
                if (v > maxs[k]) maxs[k] = v;
            }
        }

        outArr[8] = minBoss == int.MaxValue ? -1 : minBoss;
        for (int k = 0; k < 10; k++)
        {
            outArr[9 + 2 * k] = mins[k] == int.MaxValue ? -1 : mins[k];
            outArr[10 + 2 * k] = anyNeg[k] ? -1 : maxs[k];
        }
        return outArr;
    }

    private static int ResolvePoly(int[] off, int[] rows, int disc, int id)
    {
        int d = Math.Clamp(disc, 0, off.Length - 1);
        return (rows[d] > 0 && id > 0) ? (off[d] + id) : 0;
    }

    private static short ClampI16(int v) =>
        (short)Math.Clamp(v, short.MinValue, short.MaxValue);

    private static int Align(int n, int a) =>
        Math.Max(a, ((n + a - 1) / a) * a);
}
