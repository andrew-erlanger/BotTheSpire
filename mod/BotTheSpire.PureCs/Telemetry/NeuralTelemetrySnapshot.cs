using System;
using System.Threading;

namespace BotTheSpire.PureCs.Telemetry;

/// <summary>What a SpireNet input token represents on the game screen.</summary>
public enum EntityTokenKind : byte
{
    Other = 0,
    Global = 1,
    Decision = 2,
    Seat = 3,
    HandCard = 4,
    Card = 5,
    Enemy = 6,
    PlayerCreature = 7,
    Pet = 8,
    Relic = 9,
    Potion = 10,
    Orb = 11,
    Option = 12,
    MapNode = 13,
}

/// <summary>
/// One attention-sequence token mapped back to its source frame row, using the tokenizer's exact
/// layout: <c>[GLOBAL, DECISION, SEATS…, CARDS…, CREATURES…, RELICS…, POTIONS…, ORBS…, ARROWS…, MAP_NODES…, OPTIONS…, CELLS…]</c>.
/// </summary>
public readonly struct TokenSlot
{
    public EntityTokenKind Kind { get; init; }
    /// <summary>Frame table index (<c>Schema.T*</c>), or -1 for GLOBAL / DECISION.</summary>
    public int Table { get; init; }
    /// <summary>Row inside <see cref="Table"/>.</summary>
    public int Row { get; init; }
    /// <summary>Owning seat (cards, creatures, relics, potions, orbs, seats), or -1.</summary>
    public int Seat { get; init; }
    /// <summary>CARDS.zone / RELICS.zone / POTIONS.zone, or -1.</summary>
    public int Zone { get; init; }
    /// <summary>Position inside its zone (hand index, enemy slot, relic bar index, potion slot), or the row ordinal.</summary>
    public int Pos { get; init; }
    /// <summary>Vocab id of the card / monster / relic / potion / orb (0 if unknown).</summary>
    public int Id { get; init; }

    public bool IsScreenEntity => Kind is EntityTokenKind.HandCard or EntityTokenKind.Enemy
        or EntityTokenKind.PlayerCreature or EntityTokenKind.Pet or EntityTokenKind.Relic
        or EntityTokenKind.Potion or EntityTokenKind.Orb or EntityTokenKind.Seat;
}

/// <summary>Reusable token-slot buffer filled by <c>SpireTokenizer.Tokenize(..., layout)</c> only when telemetry is ON.</summary>
public sealed class TokenSlotLayout
{
    private TokenSlot[] _slots = new TokenSlot[64];

    public int Count { get; private set; }

    public ReadOnlySpan<TokenSlot> Slots => _slots.AsSpan(0, Count);

    public void Reset(int count)
    {
        count = Math.Max(0, count);
        if (_slots.Length < count) _slots = new TokenSlot[Math.Max(count, _slots.Length * 2)];
        Array.Clear(_slots, 0, count);
        Count = count;
    }

    public void Set(int index, in TokenSlot slot)
    {
        if ((uint)index < (uint)Count) _slots[index] = slot;
    }

    public TokenSlot[] ToArray() => Slots.ToArray();

    // Protocol enum values (server/spire_lite/schema.py)
    public const int ZoneHand = 1;
    public const int CreatureKindPlayer = 1;
    public const int CreatureKindPet = 2;
    public const int CreatureKindEnemy = 3;

    public static EntityTokenKind CardKind(int zone) => zone == ZoneHand ? EntityTokenKind.HandCard : EntityTokenKind.Card;

    public static EntityTokenKind CreatureKind(int creatureKind) => creatureKind switch
    {
        CreatureKindEnemy => EntityTokenKind.Enemy,
        CreatureKindPlayer => EntityTokenKind.PlayerCreature,
        CreatureKindPet => EntityTokenKind.Pet,
        _ => EntityTokenKind.Other,
    };
}

/// <summary>One of the policy's top actions with its ACTIONS-table descriptors.</summary>
public readonly struct TopActionTelemetry
{
    public int Row { get; init; }
    public float Prob { get; init; }
    public int Verb { get; init; }
    public int Seat { get; init; }
    public int SrcTable { get; init; }
    public int SrcRow { get; init; }
    public int TgtRow { get; init; }
}

/// <summary>A screen entity the final Transformer layer attended to.</summary>
public readonly struct AttendedEntity
{
    public int Token { get; init; }
    /// <summary>Attention weight renormalized over screen-entity tokens (sums to 1 across all entity tokens).</summary>
    public float Weight { get; init; }
    /// <summary>Raw head-averaged final-layer attention weight from the GLOBAL query.</summary>
    public float RawWeight { get; init; }
    public TokenSlot Slot { get; init; }
}

/// <summary>Raw intermediate-tensor captures harvested from one <see cref="Runtime.MiniOnnxRunner"/> forward pass.</summary>
public sealed class NeuralTapResult
{
    public int Layers { get; init; }
    public int Heads { get; init; }
    public int Tokens { get; init; }
    public int ValidTokens { get; init; }
    public float EmbedResidualNorm { get; init; } = float.NaN;
    public float[] ResidualNorms { get; init; } = Array.Empty<float>();
    public float[] HeadEntropyBits { get; init; } = Array.Empty<float>();
    public float[] HeadFocus { get; init; } = Array.Empty<float>();
    public float[] FinalGlobalAttention { get; init; } = Array.Empty<float>();
    public float[] FinalQueryMeanAttention { get; init; } = Array.Empty<float>();
    public float[] ValueProbs { get; init; } = Array.Empty<float>();
    public float[] ValueCenters { get; init; } = Array.Empty<float>();
    public bool ValueCentersFromGraph { get; init; }
    public int ExpertSlot { get; init; } = -1;
    public int ExpertCount { get; init; }
    public double CaptureMs { get; init; }
}

/// <summary>
/// Immutable read of how SpireNet saw one decision frame, assembled from the live forward pass
/// with zero extra <c>.btsm</c> exports. Produced only when <c>PureCsEngine.CaptureTelemetry</c> is ON.
/// </summary>
public sealed class NeuralTelemetrySnapshot
{
    private static long _seq;

    public const int MaxTopActions = 5;
    public const int MaxTopEntities = 8;

    /// <summary>Telemetry produced by the live in-process Pure C# brain (full glass-box tap).</summary>
    public const string SourcePureCs = "purecs";
    /// <summary>Full glass-box tap from the Shinigami shadow <c>.btsm</c> engine mirroring a Local ONNX / TCP decision.</summary>
    public const string SourceShadow = "shadow";
    /// <summary>Policy-only read (P(Win), H(π), top actions) built from a Local ONNX / TCP brain reply.</summary>
    public const string SourceOnnx = "onnx";

    public long Sequence { get; init; }
    /// <summary>Which producer built this snapshot (<see cref="SourcePureCs"/>, <see cref="SourceShadow"/>, <see cref="SourceOnnx"/>).</summary>
    public string Source { get; init; } = SourcePureCs;
    public long CapturedAtMs { get; init; }
    public string Model { get; init; } = "";
    public string Character { get; init; } = "";
    public int Seat { get; init; } = -1;
    public int ActionRow { get; init; } = -1;
    public int NumActions { get; init; }
    public double InferMs { get; init; }
    public double CaptureMs { get; init; }

    // ---- 1. Value distribution & policy uncertainty
    public float[] ValueProbs { get; init; } = Array.Empty<float>();
    public float[] ValueCenters { get; init; } = Array.Empty<float>();
    public bool ValueCentersFromGraph { get; init; }
    public HlGaussSummary ValueSummary { get; init; } = HlGaussSummary.Empty;
    public float Value { get; init; } = float.NaN;
    public float Pwin { get; init; } = float.NaN;
    public bool PwinCalibrated { get; init; }
    /// <summary>E[floors left] from an <c>aux_floors</c> graph output, or NaN when the head was pruned at export.</summary>
    public float AuxFloors { get; init; } = float.NaN;
    /// <summary><c>aux_hp</c> graph output, or NaN when absent.</summary>
    public float AuxHp { get; init; } = float.NaN;
    public float PolicyEntropyBits { get; init; }
    public float PolicyEntropyNormalized { get; init; }
    public int LegalActions { get; init; }
    public float ChosenProb { get; init; } = float.NaN;
    /// <summary>−log2 π(a_chosen): how surprising the chosen move is under the bot's own policy.</summary>
    public float SurprisalBits { get; init; } = float.NaN;
    public TopActionTelemetry[] TopActions { get; init; } = Array.Empty<TopActionTelemetry>();

    // ---- 2. Transformer layer × head pulse
    public int NumLayers { get; init; }
    public int NumHeads { get; init; }
    public float EmbedResidualNorm { get; init; } = float.NaN;
    public float[] LayerResidualNorms { get; init; } = Array.Empty<float>();
    public float[] HeadEntropyBits { get; init; } = Array.Empty<float>();
    public float[] HeadFocus { get; init; } = Array.Empty<float>();
    public int ExpertSlot { get; init; } = -1;
    public int ExpertCount { get; init; }

    // ---- 3. Final-layer entity attention
    public int NumTokens { get; init; }
    public int ValidTokens { get; init; }
    public float[] FinalAttention { get; init; } = Array.Empty<float>();
    public float[] FinalAttentionQueryMean { get; init; } = Array.Empty<float>();
    public TokenSlot[] Tokens { get; init; } = Array.Empty<TokenSlot>();
    public AttendedEntity[] TopEntities { get; init; } = Array.Empty<AttendedEntity>();

    public bool HasValueDistribution => ValueProbs.Length > 0;
    public bool HasAttention => NumLayers > 0 && NumHeads > 0;
    public bool HasLifespan => float.IsFinite(AuxFloors);
    /// <summary>True when the snapshot carries any Transformer internals (attention pulse or HL-Gauss value bins),
    /// i.e. it came from a real forward-pass tap rather than a policy-only brain reply.</summary>
    public bool IsGlassBox => HasAttention || HasValueDistribution;

    public float GetHeadFocus(int layer, int head)
    {
        int i = layer * NumHeads + head;
        return (uint)layer < (uint)NumLayers && (uint)head < (uint)NumHeads && (uint)i < (uint)HeadFocus.Length ? HeadFocus[i] : 0f;
    }

    public float GetHeadEntropyBits(int layer, int head)
    {
        int i = layer * NumHeads + head;
        return (uint)layer < (uint)NumLayers && (uint)head < (uint)NumHeads && (uint)i < (uint)HeadEntropyBits.Length ? HeadEntropyBits[i] : 0f;
    }

    /// <summary>
    /// Assembles a snapshot from tap captures plus the engine's already-computed masked policy.
    /// Pure function: never throws on empty / NaN / mismatched inputs.
    /// </summary>
    public static NeuralTelemetrySnapshot Build(
        NeuralTapResult? tap,
        TokenSlotLayout? layout,
        ReadOnlySpan<float> probs,
        ReadOnlySpan<int> actionsTable,
        int actionRow,
        string model,
        string character,
        int seat,
        float value,
        float pwin,
        bool pwinCalibrated,
        float auxFloors,
        float auxHp,
        double inferMs,
        string source = SourcePureCs)
    {
        int nAct = probs.Length;
        int legal = 0;
        for (int i = 0; i < nAct; i++) if (ShinigamiTelemetryMath.SanitizeMass(probs[i]) > 0f) legal++;

        Span<int> topIdx = stackalloc int[MaxTopActions];
        Span<float> topW = stackalloc float[MaxTopActions];
        int nTop = ShinigamiTelemetryMath.TopKNormalized(probs, ReadOnlySpan<bool>.Empty, MaxTopActions, topIdx, topW);
        int actRows = actionsTable.Length / 7;
        var top = new TopActionTelemetry[nTop];
        for (int i = 0; i < nTop; i++)
        {
            int r = topIdx[i];
            bool hasRow = r < actRows;
            top[i] = new TopActionTelemetry
            {
                Row = r,
                Prob = topW[i],
                Verb = hasRow ? actionsTable[r * 7 + 0] : -1,
                Seat = hasRow ? actionsTable[r * 7 + 1] : -1,
                SrcTable = hasRow ? actionsTable[r * 7 + 2] : -1,
                SrcRow = hasRow ? actionsTable[r * 7 + 3] : -1,
                TgtRow = hasRow ? actionsTable[r * 7 + 4] : -1,
            };
        }

        float chosen = (uint)actionRow < (uint)nAct ? probs[actionRow] : float.NaN;

        float[] vProbs = tap?.ValueProbs ?? Array.Empty<float>();
        float[] vCenters = tap?.ValueCenters ?? Array.Empty<float>();
        if (vProbs.Length > 0 && vCenters.Length != vProbs.Length)
            vCenters = ShinigamiTelemetryMath.LinearCenters(vProbs.Length);

        TokenSlot[] tokens = layout != null ? layout.ToArray() : Array.Empty<TokenSlot>();
        float[] finalAttn = tap?.FinalGlobalAttention ?? Array.Empty<float>();
        AttendedEntity[] entities = RankEntities(finalAttn, tokens, MaxTopEntities);

        return new NeuralTelemetrySnapshot
        {
            Sequence = Interlocked.Increment(ref _seq),
            Source = string.IsNullOrEmpty(source) ? SourcePureCs : source,
            CapturedAtMs = Environment.TickCount64,
            Model = model ?? "",
            Character = character ?? "",
            Seat = seat,
            ActionRow = actionRow,
            NumActions = nAct,
            InferMs = inferMs,
            CaptureMs = tap?.CaptureMs ?? 0.0,
            ValueProbs = vProbs,
            ValueCenters = vCenters,
            ValueCentersFromGraph = tap?.ValueCentersFromGraph ?? false,
            ValueSummary = ShinigamiTelemetryMath.SummarizeHlGauss(vProbs, vCenters),
            Value = value,
            Pwin = pwin,
            PwinCalibrated = pwinCalibrated,
            AuxFloors = auxFloors,
            AuxHp = auxHp,
            PolicyEntropyBits = ShinigamiTelemetryMath.ShannonEntropyBits(probs),
            PolicyEntropyNormalized = ShinigamiTelemetryMath.NormalizedEntropy(probs),
            LegalActions = legal,
            ChosenProb = chosen,
            SurprisalBits = ShinigamiTelemetryMath.SurprisalBits(chosen),
            TopActions = top,
            NumLayers = tap?.Layers ?? 0,
            NumHeads = tap?.Heads ?? 0,
            EmbedResidualNorm = tap?.EmbedResidualNorm ?? float.NaN,
            LayerResidualNorms = tap?.ResidualNorms ?? Array.Empty<float>(),
            HeadEntropyBits = tap?.HeadEntropyBits ?? Array.Empty<float>(),
            HeadFocus = tap?.HeadFocus ?? Array.Empty<float>(),
            ExpertSlot = tap?.ExpertSlot ?? -1,
            ExpertCount = tap?.ExpertCount ?? 0,
            NumTokens = tap?.Tokens ?? 0,
            ValidTokens = tap?.ValidTokens ?? 0,
            FinalAttention = finalAttn,
            FinalAttentionQueryMean = tap?.FinalQueryMeanAttention ?? Array.Empty<float>(),
            Tokens = tokens,
            TopEntities = entities,
        };
    }

    /// <summary>
    /// Lightweight policy-only snapshot from a brain that exposes no Transformer internals (Local ONNX sidecar /
    /// remote TCP server): P(Win), V̂, H(π), legal count, top actions and surprisal of the chosen row.
    /// <paramref name="pwin"/> &lt; 0 (the wire's "absent" sentinel) or non-finite maps to NaN.
    /// When <paramref name="probs"/> is missing but <paramref name="chosenProb"/> is known, a two-mass stand-in
    /// (<c>[p, 1-p]</c>) keeps the entropy gauge and surprisal meaningful. Pure; never throws.
    /// </summary>
    public static NeuralTelemetrySnapshot BuildFromPolicy(
        float[]? probs,
        int actionRow,
        float chosenProb,
        string model,
        string character,
        int seat,
        float value,
        float pwin,
        double inferMs)
    {
        float pw = float.IsFinite(pwin) && pwin >= 0f ? Math.Clamp(pwin, 0f, 1f) : float.NaN;
        ReadOnlySpan<float> p = probs;
        int row = actionRow;
        if (p.IsEmpty && float.IsFinite(chosenProb) && chosenProb > 0f)
        {
            float c = Math.Clamp(chosenProb, 0f, 1f);
            p = c >= 1f ? new[] { 1f } : new[] { c, 1f - c };
            row = 0;
        }
        return Build(
            tap: null,
            layout: null,
            p,
            ReadOnlySpan<int>.Empty,
            row,
            model ?? "",
            character ?? "",
            seat,
            value,
            pw,
            pwinCalibrated: float.IsFinite(pw),
            auxFloors: float.NaN,
            auxHp: float.NaN,
            inferMs,
            SourceOnnx);
    }

    /// <summary>Top-K screen-entity tokens by final-layer attention, renormalized over all entity tokens.</summary>
    public static AttendedEntity[] RankEntities(ReadOnlySpan<float> attention, ReadOnlySpan<TokenSlot> tokens, int k)
    {
        int n = Math.Min(attention.Length, tokens.Length);
        if (n == 0 || k <= 0) return Array.Empty<AttendedEntity>();
        bool[] eligible = new bool[n];
        for (int i = 0; i < n; i++) eligible[i] = tokens[i].IsScreenEntity;

        int cap = Math.Min(k, n);
        Span<int> idx = cap <= 32 ? stackalloc int[cap] : new int[cap];
        Span<float> w = cap <= 32 ? stackalloc float[cap] : new float[cap];
        int got = ShinigamiTelemetryMath.TopKNormalized(attention.Slice(0, n), eligible, cap, idx, w);
        var res = new AttendedEntity[got];
        for (int i = 0; i < got; i++)
        {
            int t = idx[i];
            res[i] = new AttendedEntity
            {
                Token = t,
                Weight = w[i],
                RawWeight = ShinigamiTelemetryMath.SanitizeMass(attention[t]),
                Slot = tokens[t],
            };
        }
        return res;
    }
}
