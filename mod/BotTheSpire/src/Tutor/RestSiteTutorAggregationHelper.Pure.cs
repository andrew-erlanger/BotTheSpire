using System;
using System.Collections.Generic;

namespace BotTheSpire.Tutor;

/// <summary>
/// One raw SpireNet legal action at a Campfire (<c>RestSiteRoom</c>) prior to button-level aggregation.
/// Co-op <c>Mend</c> emits one candidate per alive teammate (<c>AuxSeat</c>); all share one UI button
/// (<c>OptionIndex</c>).
/// </summary>
public readonly struct RestSiteOptionCandidate
{
    public int RowIndex { get; init; }
    public int OptionIndex { get; init; }
    public int AuxSeat { get; init; }
    public bool IsProceed { get; init; }
    public float Probability { get; init; }
    public float RowScore { get; init; }
    public bool IsMend { get; init; }
    public bool HasTargetHp { get; init; }
    public int TargetHp { get; init; }
    public int TargetMaxHp { get; init; }
}

/// <summary>
/// Canonical button-level Rest Site ranking entry shared identically by <c>AutopilotProbOverlay</c>
/// (visual badges &amp; Gold <c>★</c>), <c>TutorWhatIfController</c> (<c>[?]</c> Hint, Hover Whisper,
/// Live blunder intercept, Golf grading).
///
/// Uses <c>Max</c> single-target probability (never summed across multiple <c>Mend</c> targets!) so
/// a 3-way split across allies can never falsely beat <c>Smith</c> on the button badge while text
/// advice recommends <c>Smith</c>.
/// </summary>
public readonly struct RankedRestSiteOption
{
    public string GroupKey { get; init; }
    public int OptionIndex { get; init; }
    public bool IsProceed { get; init; }
    public int RepresentativeRow { get; init; }
    public int RepresentativeAuxSeat { get; init; }
    public float DisplayProbability { get; init; }
    public float SummedProbability { get; init; }
    public float BestRowScore { get; init; }
    public bool IsMend { get; init; }
    public bool IsBestTargetFullHp { get; init; }
    public int TargetCount { get; init; }
    public int RankIndex { get; init; }
}

/// <summary>
/// Pure-C# (zero Godot / MegaCrit dependencies) canonical Rest Site aggregation and ranking engine.
/// </summary>
public static class RestSiteTutorAggregationHelper
{
    public const string ProceedGroupKey = "Campfire:PROCEED";

    /// <summary>
    /// Canonical group key for a Rest Site option button so all <c>Mend(ally_s)</c> sub-actions
    /// map to the exact same key on both visual badges and Tutor text ranking.
    /// </summary>
    public static string BuildOptionGroupKey(int optionIndex, bool isProceed = false) =>
        isProceed ? ProceedGroupKey : $"Campfire:OPT:{optionIndex}";

    /// <summary>
    /// Merges a new raw action probability into an existing Rest Site button candidate using
    /// <c>Max</c> (not <c>Sum</c>), matching single-option execution semantics (you can only Mend ONE ally).
    /// </summary>
    public static float MergeDisplayProbability(float existingDisplayProb, float candidateProb)
    {
        float a = float.IsFinite(existingDisplayProb) && existingDisplayProb > 0f ? existingDisplayProb : 0f;
        float b = float.IsFinite(candidateProb) && candidateProb > 0f ? candidateProb : 0f;
        return MathF.Max(a, b);
    }

    /// <summary>
    /// Aggregates and ranks Rest Site options descending by <c>DisplayProbability</c> (<c>Max</c>
    /// single-target probability per button), tie-breaking by <c>BestRowScore</c> (raw logit),
    /// then <c>OptionIndex</c>, then <c>RepresentativeRow</c>.
    /// </summary>
    public static List<RankedRestSiteOption> RankOptions(IReadOnlyList<RestSiteOptionCandidate>? candidates)
    {
        var result = new List<RankedRestSiteOption>();
        if (candidates == null || candidates.Count == 0) return result;

        var byKey = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < candidates.Count; i++)
        {
            RestSiteOptionCandidate c = candidates[i];
            float p = float.IsFinite(c.Probability) && c.Probability > 0f ? c.Probability : 0f;
            float score = float.IsFinite(c.RowScore) ? c.RowScore : p;
            if (p <= 0f) continue;

            string key = BuildOptionGroupKey(c.OptionIndex, c.IsProceed);
            bool isFullHp = c.IsMend && c.HasTargetHp && c.TargetMaxHp > 0 && c.TargetHp >= c.TargetMaxHp;

            if (byKey.TryGetValue(key, out int idx))
            {
                RankedRestSiteOption cur = result[idx];
                bool replaceRep = p > cur.DisplayProbability
                    || (MathF.Abs(p - cur.DisplayProbability) < 1e-6f
                        && (score > cur.BestRowScore
                            || (MathF.Abs(score - cur.BestRowScore) < 1e-6f && c.RowIndex < cur.RepresentativeRow)));
                result[idx] = new RankedRestSiteOption
                {
                    GroupKey = cur.GroupKey,
                    OptionIndex = cur.OptionIndex,
                    IsProceed = cur.IsProceed,
                    RepresentativeRow = replaceRep ? c.RowIndex : cur.RepresentativeRow,
                    RepresentativeAuxSeat = replaceRep ? c.AuxSeat : cur.RepresentativeAuxSeat,
                    DisplayProbability = MergeDisplayProbability(cur.DisplayProbability, p),
                    SummedProbability = Math.Clamp(cur.SummedProbability + p, 0f, 1f),
                    BestRowScore = replaceRep ? score : cur.BestRowScore,
                    IsMend = cur.IsMend || c.IsMend,
                    IsBestTargetFullHp = replaceRep ? isFullHp : cur.IsBestTargetFullHp,
                    TargetCount = cur.TargetCount + 1,
                };
            }
            else
            {
                byKey[key] = result.Count;
                result.Add(new RankedRestSiteOption
                {
                    GroupKey = key,
                    OptionIndex = c.OptionIndex,
                    IsProceed = c.IsProceed,
                    RepresentativeRow = c.RowIndex,
                    RepresentativeAuxSeat = c.AuxSeat,
                    DisplayProbability = p,
                    SummedProbability = Math.Clamp(p, 0f, 1f),
                    BestRowScore = score,
                    IsMend = c.IsMend,
                    IsBestTargetFullHp = isFullHp,
                    TargetCount = 1,
                });
            }
        }

        result.Sort((a, b) =>
        {
            int cmp = b.DisplayProbability.CompareTo(a.DisplayProbability);
            if (cmp != 0 && MathF.Abs(b.DisplayProbability - a.DisplayProbability) >= 1e-6f) return cmp;
            cmp = b.BestRowScore.CompareTo(a.BestRowScore);
            if (cmp != 0 && MathF.Abs(b.BestRowScore - a.BestRowScore) >= 1e-6f) return cmp;
            cmp = a.OptionIndex.CompareTo(b.OptionIndex);
            if (cmp != 0) return cmp;
            return a.RepresentativeRow.CompareTo(b.RepresentativeRow);
        });

        for (int i = 0; i < result.Count; i++)
        {
            RankedRestSiteOption cur = result[i];
            result[i] = new RankedRestSiteOption
            {
                GroupKey = cur.GroupKey,
                OptionIndex = cur.OptionIndex,
                IsProceed = cur.IsProceed,
                RepresentativeRow = cur.RepresentativeRow,
                RepresentativeAuxSeat = cur.RepresentativeAuxSeat,
                DisplayProbability = cur.DisplayProbability,
                SummedProbability = cur.SummedProbability,
                BestRowScore = cur.BestRowScore,
                IsMend = cur.IsMend,
                IsBestTargetFullHp = cur.IsBestTargetFullHp,
                TargetCount = cur.TargetCount,
                RankIndex = i,
            };
        }

        return result;
    }

    /// <summary>
    /// Looks up the canonical <c>DisplayProbability</c> for <paramref name="groupKey"/> in <paramref name="ranked"/>.
    /// Returns <c>0f</c> if absent.
    /// </summary>
    public static float LookupDisplayProbability(IReadOnlyList<RankedRestSiteOption>? ranked, string groupKey)
    {
        if (ranked == null || string.IsNullOrEmpty(groupKey)) return 0f;
        for (int i = 0; i < ranked.Count; i++)
        {
            if (string.Equals(ranked[i].GroupKey, groupKey, StringComparison.Ordinal))
            {
                return ranked[i].DisplayProbability;
            }
        }
        return 0f;
    }
}
