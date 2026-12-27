using System;
using System.Collections.Generic;

namespace BotTheSpire.Ui;

/// <summary>Anchor alignment mode for <see cref="AutopilotProbOverlay"/> standard probability pills.</summary>
public enum BadgeAnchorPlacement
{
    TopCenter,
    BelowCenter,
    RightMiddle,
    AboveCenter,
    /// <summary>
    /// Top-right corner of an enemy target box, right-justified past the centered enemy intent zone
    /// so the enemy's intent icon and damage number above the head stay 100% unobstructed.
    /// </summary>
    EnemyTargetTopRight,
}

/// <summary>Result of evaluating whether and how to display the secondary End Turn pill in Combat.</summary>
public readonly struct CombatEndTurnBadgeDecision
{
    public bool ShowBadge { get; init; }
    public bool IsLowWarn { get; init; }
    public int DisplayPct { get; init; }
}

/// <summary>Input row for unified canonical action-group ranking across badges, Hover Whisper, and [?] Hint.</summary>
public readonly struct ActionGroupInput
{
    public int RowIndex { get; init; }
    public string GroupKey { get; init; }
    public float Probability { get; init; }
    public float RowScore { get; init; }
}

/// <summary>Canonical ranked action group (summed across identical copies &amp; multi-target rows for the same move).</summary>
public readonly struct RankedActionGroup
{
    public string GroupKey { get; init; }
    public int RepresentativeRow { get; init; }
    public float TotalProbability { get; init; }
    public float BestRowScore { get; init; }
    public int RankIndex { get; init; }
}

/// <summary>
/// Styling decision for one aimed enemy target pill (<see cref="MoveBadgeVisibility.ClassifyAimedTargetBadge"/>).
/// <see cref="IsTop"/> = Gold <c>★</c> + gold hitbox frame; <see cref="IsLowWarn"/> = Crimson <c>⚠</c> (no frame);
/// neither = Teal runner-up.
/// </summary>
public readonly struct AimedTargetBadgeDecision
{
    public bool ShowBadge { get; init; }
    public bool IsTop { get; init; }
    public bool IsLowWarn { get; init; }
    public int DisplayPct { get; init; }
}

/// <summary>One living enemy target of the currently aimed card / potion.</summary>
public readonly struct AimedTargetInput
{
    /// <summary>Caller-side index of the target (first-appearance order; final tie-break).</summary>
    public int TargetOrder { get; init; }

    /// <summary>Honest UNCONDITIONAL joint probability <c>P(card, target)</c> over all legal moves this turn.</summary>
    public float JointProbability { get; init; }

    /// <summary><c>true</c> iff this <c>(card, target)</c> is (or ties) the global #1 move of the whole turn.</summary>
    public bool IsGlobalBestAction { get; init; }
}

/// <summary>An aimed enemy target after <see cref="MoveBadgeVisibility.RankAimedTargets"/> (best-first).</summary>
public readonly struct RankedAimedTarget
{
    public int TargetOrder { get; init; }
    public int ProbMillionths { get; init; }
    public bool IsGlobalBestAction { get; init; }
    public AimedTargetBadgeDecision Badge { get; init; }
}

/// <summary>
/// Pure-C# (zero-Godot) visibility, threshold, and unified GM-ranking rules shared identically by:
///   1. Hand-painted GM <c>%</c> highlight boxes &amp; pills (<see cref="AutopilotProbOverlay"/>)
///   2. Live Hover Whisper (<see cref="BotTheSpire.Tutor.TutorWhatIfController"/>)
///   3. <c>[?]</c> Grandmaster Hint modal
/// Linked directly into offline Tier-1 xUnit tests to guarantee:
///   - <c>AUTOPILOT_BADGES_LIFECYCLE</c> invariant (<c>Config.ShowTutorMoveBadges</c> defaults to <c>false</c>)
///   - 100% rank agreement between <c>★</c> badge #1, Hover Whisper <c>★ GM Pick</c>, and <c>[?]</c> Hint.
/// </summary>
public static class MoveBadgeVisibility
{
    public const float TopMinDisplayProb = 0.05f;
    public const float RunnerUpMinDisplayProb = 0.12f;

    /// <summary>
    /// Half-width (at 100% UI scale) of the centered intent zone above an enemy hitbox kept strictly
    /// unobstructed by the enemy target <c>%</c> pill.
    /// </summary>
    public const float EnemyIntentClearHalfWidth = 38f;

    /// <summary>
    /// Pure-C# (zero-Godot) pill placement math shared by <see cref="AutopilotProbOverlay"/> and
    /// offline Tier-1 layout unit tests. Computes the clamped viewport-space top-left <c>(X, Y)</c>
    /// of a probability pill relative to its highlight frame rectangle.
    /// </summary>
    public static (float X, float Y) ComputeStandardPillPosition(
        BadgeAnchorPlacement placement,
        float frameX,
        float frameY,
        float frameW,
        float frameH,
        float badgeW,
        float badgeH,
        float viewportW,
        float viewportH,
        float scale,
        float margin)
    {
        float safeScale = float.IsFinite(scale) && scale > 0f ? scale : 1.0f;
        float frameEndX = frameX + frameW;
        float frameEndY = frameY + frameH;

        float x;
        float y;
        switch (placement)
        {
            case BadgeAnchorPlacement.BelowCenter:
                x = frameX + (frameW - badgeW) * 0.5f;
                y = frameEndY + 3f * safeScale;
                break;
            case BadgeAnchorPlacement.RightMiddle:
                x = frameEndX - badgeW - 8f * safeScale;
                y = frameY + (frameH - badgeH) * 0.5f;
                break;
            case BadgeAnchorPlacement.AboveCenter:
                x = frameX + (frameW - badgeW) * 0.5f;
                y = frameY - badgeH - 3f * safeScale;
                break;
            case BadgeAnchorPlacement.EnemyTargetTopRight:
            {
                // Right-justified to the top-right corner of the enemy target highlight frame,
                // guaranteed to clear the centered enemy intent icon + damage number zone.
                float frameCenterX = frameX + frameW * 0.5f;
                float flushRightX = frameEndX - badgeW;
                float clearIntentX = frameCenterX + EnemyIntentClearHalfWidth * safeScale;
                x = MathF.Max(flushRightX, clearIntentX);
                y = frameY - badgeH * 0.55f;
                break;
            }
            default: // TopCenter — pinned cleanly straddling the top edge of the highlight frame
                x = frameX + (frameW - badgeW) * 0.5f;
                y = frameY - badgeH * 0.55f;
                break;
        }

        float safeMargin = float.IsFinite(margin) && margin >= 0f ? margin : 0f;
        float maxX = MathF.Max(safeMargin, viewportW - badgeW - safeMargin);
        float maxY = MathF.Max(safeMargin, viewportH - badgeH - safeMargin);
        x = Math.Clamp(x, safeMargin, maxX);
        y = Math.Clamp(y, safeMargin, maxY);
        return (x, y);
    }

    /// <summary>
    /// Masks raw policy probabilities to only currently playable/legal actions and renormalizes their
    /// probability mass to sum to <c>1.0</c>, writing results into <paramref name="destProbs"/>.
    /// Returns the number of surviving legal actions (or <c>0</c> if no valid distribution remains).
    /// Guarantees unplayable/stale cards NEVER steal probability mass from End Turn.
    /// </summary>
    public static int MaskAndRenormalizeLegalProbs(
        IReadOnlyList<float>? rawProbs,
        IReadOnlyList<bool>? legalMask,
        int count,
        float[]? destProbs)
    {
        if (rawProbs == null || legalMask == null || destProbs == null || count <= 0) return 0;
        int n = Math.Min(count, Math.Min(rawProbs.Count, Math.Min(legalMask.Count, destProbs.Length)));
        if (n <= 0) return 0;

        int legalCount = 0;
        int onlyLegalIdx = -1;
        float sum = 0f;
        for (int i = 0; i < n; i++)
        {
            if (!legalMask[i])
            {
                destProbs[i] = 0f;
                continue;
            }
            legalCount++;
            onlyLegalIdx = i;
            float p = rawProbs[i];
            float safeP = (float.IsFinite(p) && p > 0f) ? p : 0f;
            destProbs[i] = safeP;
            sum += safeP;
        }

        if (legalCount == 0) return 0;

        if (sum > 1e-6f)
        {
            float inv = 1f / sum;
            for (int i = 0; i < n; i++)
            {
                if (destProbs[i] > 0f)
                {
                    destProbs[i] *= inv;
                }
            }
            return legalCount;
        }

        // Single surviving legal move (e.g., forced End Turn whose raw pre-mask probability was ~0%):
        // assign 100% probability mass so it can NEVER be misclassified as a 0% / low-% warning!
        if (legalCount == 1 && onlyLegalIdx >= 0)
        {
            destProbs[onlyLegalIdx] = 1f;
            return 1;
        }

        return 0;
    }

    /// <summary>
    /// Returns <c>true</c> when Live Tutor should suppress all move badges because at most one
    /// distinct legal choice exists (e.g., forced End Turn with 0 playable cards and 0 usable potions,
    /// or a single mandatory Continue button).
    /// </summary>
    public static bool ShouldSuppressForcedSingleChoice(bool fromTutor, int distinctLegalChoices) =>
        fromTutor && distinctLegalChoices <= 1;

    /// <summary>
    /// Pure-C# policy deciding whether the dedicated secondary End Turn pill should be displayed in Combat.
    /// Invariants:
    ///   - When End Turn is the ONLY legal move left (<paramref name="otherPlayableActions"/> == 0) —
    ///     0 playable cards and 0 usable potions — NEVER show a low-% / <c>⚠</c> warning pill!
    ///   - Only show a secondary End Turn pill when at least one OTHER playable action is both available
    ///     and visibly highlighted (<paramref name="otherHighlightedActions"/> &gt;= 1) so the player can
    ///     immediately see what alternative move the GM prefers.
    /// </summary>
    public static CombatEndTurnBadgeDecision DecideCombatEndTurnBadge(
        bool fromTutor,
        bool hasEndTurnAction,
        bool endTurnAlreadyInMainSlots,
        float renormalizedEndTurnProb,
        int otherPlayableActions,
        int otherHighlightedActions)
    {
        _ = fromTutor;
        if (!hasEndTurnAction || endTurnAlreadyInMainSlots)
        {
            return default;
        }

        if (otherPlayableActions <= 0 || otherHighlightedActions <= 0)
        {
            return default;
        }

        float p = float.IsFinite(renormalizedEndTurnProb) ? Math.Clamp(renormalizedEndTurnProb, 0f, 1f) : 0f;
        int pct = Math.Clamp((int)MathF.Round(p * 100f), 0, 100);
        bool isLowWarn = p < RunnerUpMinDisplayProb;
        return new CombatEndTurnBadgeDecision
        {
            ShowBadge = true,
            IsLowWarn = isLowWarn,
            DisplayPct = pct,
        };
    }

    /// <summary>
    /// Returns <c>true</c> when hand-painted move highlight boxes &amp; <c>%</c> badges may be displayed:
    ///   - Always <c>true</c> while Seat 0 <c>🤖 BRB</c> AFK Autopilot is active.
    ///   - Otherwise <c>true</c> only when Live Tutor is effectively enabled AND
    ///     <paramref name="showTutorMoveBadges"/> is enabled.
    /// </summary>
    public static bool ShouldShow(bool isAfkAutopilot, bool isTutorEffective, bool showTutorMoveBadges) =>
        isAfkAutopilot || (isTutorEffective && showTutorMoveBadges);

    /// <summary>
    /// Returns <c>true</c> when <see cref="AutopilotProbOverlay"/> should receive Live Tutor policy
    /// distributions (i.e. NOT in BRB Autopilot, Live Tutor is effectively enabled, and
    /// <paramref name="showTutorMoveBadges"/> is enabled).
    /// </summary>
    public static bool ShouldFeedFromTutor(bool isAfkAutopilot, bool isTutorEffective, bool showTutorMoveBadges) =>
        !isAfkAutopilot && isTutorEffective && showTutorMoveBadges;

    /// <summary>
    /// Probability gate for showing a ranked move box &amp; badge:
    /// Rank #1 (GM pick, <paramref name="rankIndex"/> == 0) requires <c>&gt;= 5%</c>;
    /// Rank #2 / #3 runner-ups require <c>&gt;= 12%</c> to keep the board uncluttered.
    /// </summary>
    public static bool MeetsDisplayThreshold(int rankIndex, float probability)
    {
        if (!float.IsFinite(probability) || probability <= 0f) return false;
        if (rankIndex == 0) return probability >= TopMinDisplayProb;
        if (rankIndex == 1 || rankIndex == 2) return probability >= RunnerUpMinDisplayProb;
        return false;
    }

    /// <summary>
    /// Fixed-point resolution of <see cref="RankActionGroups"/>: probabilities and row scores are quantized
    /// to integer micro-units (<c>1e-6</c>) exactly once, so every later sum and comparison is exact integer
    /// arithmetic (associative, transitive, and independent of input order).
    /// </summary>
    public const double RankQuantUnitsPerOne = 1_000_000.0;

    private const long RankQuantClamp = 1_000_000_000_000_000L;

    /// <summary>
    /// Deterministic round-half-away-from-zero quantization of <paramref name="value"/> to micro-units,
    /// clamped to <c>±1e15</c>. Non-finite inputs map to <c>0</c>.
    /// </summary>
    public static long QuantizeForRanking(float value)
    {
        if (!float.IsFinite(value)) return 0L;
        double q = Math.Round((double)value * RankQuantUnitsPerOne, MidpointRounding.AwayFromZero);
        if (q >= RankQuantClamp) return RankQuantClamp;
        if (q <= -RankQuantClamp) return -RankQuantClamp;
        return (long)q;
    }

    private struct GroupAccum
    {
        public string Key;
        public int FirstOrder;
        public int BestRow;
        public long SumQ;
        public long BestScoreQ;
        public long BestRowProbQ;
        public float BestScore;
    }

    /// <summary>
    /// Aggregates action rows by <see cref="ActionGroupInput.GroupKey"/>, renormalizes probability mass,
    /// picks each group's highest-scoring representative row, and sorts by the strict total order of
    /// <see cref="IsStrictlyBetterGroup"/>: summed probability (desc), then representative row score (desc),
    /// then lowest representative row index, then first appearance. All comparisons run on quantized
    /// integers (<see cref="QuantizeForRanking"/>), so the order is transitive and — for inputs with
    /// distinct <see cref="ActionGroupInput.RowIndex"/> values — independent of input row order.
    /// Guarantees 100% agreement between badge <c>★</c>, Hover Whisper <c>★ GM Pick</c>, and <c>[?]</c> Hint.
    /// Formalized in <c>formal/lean/BotTheSpireSpec/MoveBadges.lean</c> (<c>rankActionGroups</c>).
    /// </summary>
    public static List<RankedActionGroup> RankActionGroups(IReadOnlyList<ActionGroupInput>? inputs)
    {
        var result = new List<RankedActionGroup>();
        if (inputs == null || inputs.Count == 0) return result;

        var accum = new List<GroupAccum>(inputs.Count);
        long totalQ = 0L;

        for (int i = 0; i < inputs.Count; i++)
        {
            ActionGroupInput row = inputs[i];
            if (string.IsNullOrEmpty(row.GroupKey)) continue;
            long pQ = float.IsFinite(row.Probability) && row.Probability > 0f ? QuantizeForRanking(row.Probability) : 0L;
            bool scoreFinite = float.IsFinite(row.RowScore);
            long scQ = scoreFinite ? QuantizeForRanking(row.RowScore) : pQ;
            float sc = scoreFinite ? row.RowScore : (float)(pQ / RankQuantUnitsPerOne);
            totalQ += pQ;

            int idx = -1;
            for (int j = 0; j < accum.Count; j++)
            {
                if (string.Equals(accum[j].Key, row.GroupKey, StringComparison.Ordinal))
                {
                    idx = j;
                    break;
                }
            }

            if (idx >= 0)
            {
                GroupAccum cur = accum[idx];
                cur.SumQ += pQ;
                // Representative row: max by (score, probability, -RowIndex) — exact integer lexicographic order.
                bool betterRep = scQ > cur.BestScoreQ
                    || (scQ == cur.BestScoreQ && (pQ > cur.BestRowProbQ || (pQ == cur.BestRowProbQ && row.RowIndex < cur.BestRow)));
                if (betterRep)
                {
                    cur.BestRow = row.RowIndex;
                    cur.BestScoreQ = scQ;
                    cur.BestRowProbQ = pQ;
                    cur.BestScore = sc;
                }
                accum[idx] = cur;
            }
            else
            {
                accum.Add(new GroupAccum
                {
                    Key = row.GroupKey,
                    FirstOrder = accum.Count,
                    BestRow = row.RowIndex,
                    SumQ = pQ,
                    BestScoreQ = scQ,
                    BestRowProbQ = pQ,
                    BestScore = sc,
                });
            }
        }

        // `sum > 1e-6` guard, exactly: at least 2 micro-units of legal mass.
        if (accum.Count == 0 || totalQ <= 1L) return result;

        // Deterministic insertion sort under a strict total order (see IsStrictlyBetterGroup).
        for (int i = 1; i < accum.Count; i++)
        {
            GroupAccum key = accum[i];
            int j = i - 1;
            while (j >= 0 && IsStrictlyBetterGroup(in key, accum[j]))
            {
                accum[j + 1] = accum[j];
                j--;
            }
            accum[j + 1] = key;
        }

        double invTotal = 1.0 / totalQ;
        for (int i = 0; i < accum.Count; i++)
        {
            GroupAccum g = accum[i];
            result.Add(new RankedActionGroup
            {
                GroupKey = g.Key,
                RepresentativeRow = g.BestRow,
                TotalProbability = Math.Clamp((float)(g.SumQ * invTotal), 0f, 1f),
                BestRowScore = g.BestScore,
                RankIndex = i,
            });
        }
        return result;
    }

    /// <summary>
    /// Returns <c>true</c> iff <paramref name="groupKey"/> is Rank #0 (<c>★ GM Pick</c>) in <paramref name="ranked"/>,
    /// while also returning the matched group entry (if present) so Whisper and badges display the exact same %.
    /// </summary>
    public static bool IsGroupGmPick(
        IReadOnlyList<RankedActionGroup>? ranked,
        string? groupKey,
        out RankedActionGroup matched)
    {
        matched = default;
        if (ranked == null || ranked.Count == 0 || string.IsNullOrEmpty(groupKey)) return false;
        for (int i = 0; i < ranked.Count; i++)
        {
            if (string.Equals(ranked[i].GroupKey, groupKey, StringComparison.Ordinal))
            {
                matched = ranked[i];
                return ranked[i].RankIndex == 0;
            }
        }
        return false;
    }

    /// <summary>
    /// Strict total order on aggregated groups (lexicographic on exact integers, so it is irreflexive,
    /// transitive, and total on distinct <c>FirstOrder</c>): higher summed mass, then higher representative
    /// score, then lower representative row, then earlier first appearance. Replaces the former
    /// <c>|Δ| &gt; 1e-5</c> tolerance comparator, which was non-transitive near ties (it admits 3-cycles;
    /// see <c>legacy_comparator_has_cycle</c> in <c>MoveBadges.lean</c>).
    /// </summary>
    private static bool IsStrictlyBetterGroup(in GroupAccum a, in GroupAccum b)
    {
        if (a.SumQ != b.SumQ) return a.SumQ > b.SumQ;
        if (a.BestScoreQ != b.BestScoreQ) return a.BestScoreQ > b.BestScoreQ;
        if (a.BestRow != b.BestRow) return a.BestRow < b.BestRow;
        return a.FirstOrder < b.FirstOrder;
    }

    // -------------------------------------------------------------------------
    // Aimed enemy target pills (card / potion being dragged onto an enemy)
    // -------------------------------------------------------------------------

    /// <summary>Probabilities are classified on exact integer parts-per-million (<c>1 = 1e-6</c>).</summary>
    public const int ProbMillionthsPerOne = 1_000_000;

    /// <summary><see cref="RunnerUpMinDisplayProb"/> (<c>12%</c>) in millionths.</summary>
    public const int RunnerUpMinDisplayMillionths = 120_000;

    /// <summary>
    /// A Crimson <c>⚠</c> aimed target that is NOT the aimed card's best target is shown only at <c>&gt;= 1%</c>.
    /// </summary>
    public const int AimedTargetCrimsonMinMillionths = 10_000;

    /// <summary>
    /// Quantizes a probability to integer millionths clamped to <c>[0, 1_000_000]</c>
    /// (non-finite / negative → <c>0</c>), using <see cref="QuantizeForRanking"/>.
    /// </summary>
    public static int ToProbMillionths(float probability) =>
        (int)Math.Clamp(QuantizeForRanking(probability), 0L, ProbMillionthsPerOne);

    /// <summary>
    /// <c>MathF.Round(p * 100f)</c> (banker's rounding, <c>MidpointRounding.ToEven</c>) computed exactly on
    /// integer millionths, clamped to <c>[0, 100]</c>.
    /// </summary>
    public static int RoundPctHalfEvenFromMillionths(int probMillionths)
    {
        int p = Math.Clamp(probMillionths, 0, ProbMillionthsPerOne);
        int q = p / 10_000;
        int r = p % 10_000;
        int pct = r > 5_000 ? q + 1 : (r < 5_000 ? q : (q % 2 == 0 ? q : q + 1));
        return Math.Min(pct, 100);
    }

    /// <summary>
    /// Earned-Gold styling of an aimed enemy target pill, from the HONEST unconditional joint probability
    /// <c>P(card, target)</c> (never renormalized conditional on the aimed card — a 2% blunder Strike against
    /// a lone enemy is <c>⚠ 2%</c>, not <c>★ 100%</c>):
    /// <list type="bullet">
    ///   <item>Gold <c>★</c> (<c>IsTop</c>) ONLY when <paramref name="isGlobalBestAction"/> — this
    ///         <c>(card, target)</c> is the global #1 move of the whole turn.</item>
    ///   <item>Teal runner-up when not global #1 and <c>p &gt;= 12%</c>.</item>
    ///   <item>Crimson <c>⚠</c> (<c>IsLowWarn</c>) when not global #1 and <c>p &lt; 12%</c>; shown when it is the
    ///         aimed card's best target (<paramref name="isBestTargetForCard"/>, so a blunder card always tells
    ///         the player so) or <c>p &gt;= 1%</c>. Its percentage may be <c>0</c> (<c>⚠ 0%</c>, never a fake 1%).</item>
    /// </list>
    /// Formalized in <c>formal/lean/BotTheSpireSpec/MoveBadges.lean</c> (<c>classifyAimedTargetBadge</c>).
    /// </summary>
    public static AimedTargetBadgeDecision ClassifyAimedTargetBadge(
        int targetProbMillionths,
        bool isGlobalBestAction,
        bool isBestTargetForCard)
    {
        int p = Math.Clamp(targetProbMillionths, 0, ProbMillionthsPerOne);
        int pct = RoundPctHalfEvenFromMillionths(p);

        if (isGlobalBestAction)
        {
            return new AimedTargetBadgeDecision { ShowBadge = true, IsTop = true, IsLowWarn = false, DisplayPct = Math.Max(pct, 1) };
        }

        if (p >= RunnerUpMinDisplayMillionths)
        {
            return new AimedTargetBadgeDecision { ShowBadge = true, IsTop = false, IsLowWarn = false, DisplayPct = Math.Max(pct, 1) };
        }

        return new AimedTargetBadgeDecision
        {
            ShowBadge = isBestTargetForCard || p >= AimedTargetCrimsonMinMillionths,
            IsTop = false,
            IsLowWarn = true,
            DisplayPct = pct,
        };
    }

    /// <summary>
    /// <c>true</c> iff an aimed <c>(card, target)</c> is the global #1 move of the turn: it contains the global
    /// best action row, or its joint probability ties / reaches the global max (identical card copies).
    /// </summary>
    public static bool IsAimedTargetGlobalBest(bool containsGlobalBestRow, float jointProbability, int globalBestActionMillionths) =>
        containsGlobalBestRow || ToProbMillionths(jointProbability) >= globalBestActionMillionths;

    /// <summary>
    /// Strict total order on aimed targets (exact integers, same discipline as <see cref="IsStrictlyBetterGroup"/>):
    /// higher joint probability (millionths), then the global-best move first, then lower <c>TargetOrder</c>.
    /// </summary>
    public static bool IsStrictlyBetterAimedTarget(
        int probMillionthsA, bool isGlobalBestA, int orderA,
        int probMillionthsB, bool isGlobalBestB, int orderB)
    {
        int pa = Math.Clamp(probMillionthsA, 0, ProbMillionthsPerOne);
        int pb = Math.Clamp(probMillionthsB, 0, ProbMillionthsPerOne);
        if (pa != pb) return pa > pb;
        if (isGlobalBestA != isGlobalBestB) return isGlobalBestA;
        return orderA < orderB;
    }

    /// <summary>
    /// Sorts aimed targets best-first under <see cref="IsStrictlyBetterAimedTarget"/> and classifies each with
    /// <see cref="ClassifyAimedTargetBadge"/>, where the aimed card's best target(s) are those tying the head's
    /// joint probability (so a card with <c>0</c> total mass shows <c>⚠ 0%</c> on every living target).
    /// Writes into <paramref name="dest"/> (cleared first; zero allocations once its capacity suffices).
    /// Hidden targets are kept with <c>Badge.ShowBadge == false</c>.
    /// Formalized in <c>formal/lean/BotTheSpireSpec/MoveBadges.lean</c> (<c>rankAimedTargets</c>).
    /// </summary>
    public static void RankAimedTargets(IReadOnlyList<AimedTargetInput>? inputs, List<RankedAimedTarget> dest)
    {
        if (dest == null) return;
        dest.Clear();
        if (inputs == null || inputs.Count == 0) return;

        for (int i = 0; i < inputs.Count; i++)
        {
            AimedTargetInput t = inputs[i];
            var key = new RankedAimedTarget
            {
                TargetOrder = t.TargetOrder,
                ProbMillionths = ToProbMillionths(t.JointProbability),
                IsGlobalBestAction = t.IsGlobalBestAction,
            };
            // Insertion sort (zero allocations) under the strict total order.
            dest.Add(key);
            int j = dest.Count - 2;
            while (j >= 0 && IsStrictlyBetterAimedTarget(
                key.ProbMillionths, key.IsGlobalBestAction, key.TargetOrder,
                dest[j].ProbMillionths, dest[j].IsGlobalBestAction, dest[j].TargetOrder))
            {
                dest[j + 1] = dest[j];
                j--;
            }
            dest[j + 1] = key;
        }

        int bestForCard = dest[0].ProbMillionths;
        for (int i = 0; i < dest.Count; i++)
        {
            RankedAimedTarget r = dest[i];
            dest[i] = new RankedAimedTarget
            {
                TargetOrder = r.TargetOrder,
                ProbMillionths = r.ProbMillionths,
                IsGlobalBestAction = r.IsGlobalBestAction,
                Badge = ClassifyAimedTargetBadge(r.ProbMillionths, r.IsGlobalBestAction, r.ProbMillionths == bestForCard),
            };
        }
    }
}
