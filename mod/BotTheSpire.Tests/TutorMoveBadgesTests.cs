using BotTheSpire.Ui;
using Xunit;

namespace BotTheSpire.Tests;

public sealed class TutorMoveBadgesTests
{
    [Theory]
    // BRB AFK Autopilot: ALWAYS ON regardless of Tutor state or ShowTutorMoveBadges
    [InlineData(true, false, false, true)]
    [InlineData(true, false, true, true)]
    [InlineData(true, true, false, true)]
    [InlineData(true, true, true, true)]
    // Non-BRB, non-Tutor: ALWAYS OFF even if ShowTutorMoveBadges is true (the new v2 default!)
    [InlineData(false, false, false, false)]
    [InlineData(false, false, true, false)]
    // Non-BRB, Live Tutor active: strictly respects ShowTutorMoveBadges (default true in v2, user can toggle OFF)
    [InlineData(false, true, false, false)]
    [InlineData(false, true, true, true)]
    public void ShouldShow_AllEightTruthTableCombinations(
        bool isAfkAutopilot,
        bool isTutorEffective,
        bool showTutorMoveBadges,
        bool expectedVisible)
    {
        Assert.Equal(
            expectedVisible,
            MoveBadgeVisibility.ShouldShow(isAfkAutopilot, isTutorEffective, showTutorMoveBadges));
    }

    [Theory]
    [InlineData(true, false, false, false)]
    [InlineData(true, false, true, false)]
    [InlineData(true, true, false, false)]
    [InlineData(true, true, true, false)]
    [InlineData(false, false, false, false)]
    [InlineData(false, false, true, false)]
    [InlineData(false, true, false, false)]
    [InlineData(false, true, true, true)]
    public void ShouldFeedFromTutor_OnlyWhenNotAfkAndTutorActiveAndOptedIn(
        bool isAfkAutopilot,
        bool isTutorEffective,
        bool showTutorMoveBadges,
        bool expectedFeed)
    {
        Assert.Equal(
            expectedFeed,
            MoveBadgeVisibility.ShouldFeedFromTutor(isAfkAutopilot, isTutorEffective, showTutorMoveBadges));
    }

    [Fact]
    public void DefaultConfigTrue_StaysOffInNonTutorRunsAndActiveInTutorRuns()
    {
        const bool defaultShowTutorMoveBadges = true;

        // Non-Tutor run: while BRB is ON -> badges show; as soon as BRB toggles OFF -> badges MUST immediately clear
        Assert.True(MoveBadgeVisibility.ShouldShow(
            isAfkAutopilot: true,
            isTutorEffective: false,
            showTutorMoveBadges: defaultShowTutorMoveBadges));
        Assert.False(MoveBadgeVisibility.ShouldShow(
            isAfkAutopilot: false,
            isTutorEffective: false,
            showTutorMoveBadges: defaultShowTutorMoveBadges));

        // Live Tutor active run: badges ON by default, and immediately clear when user toggles % OFF
        Assert.True(MoveBadgeVisibility.ShouldShow(
            isAfkAutopilot: false,
            isTutorEffective: true,
            showTutorMoveBadges: defaultShowTutorMoveBadges));
        Assert.False(MoveBadgeVisibility.ShouldShow(
            isAfkAutopilot: false,
            isTutorEffective: true,
            showTutorMoveBadges: false));
    }

    [Theory]
    // Rank #1 (GM Pick): >= 5%
    [InlineData(0, 0.85f, true)]
    [InlineData(0, 0.05f, true)]
    [InlineData(0, 0.049f, false)]
    [InlineData(0, 0.0f, false)]
    [InlineData(0, float.NaN, false)]
    // Rank #2 & #3: >= 12%
    [InlineData(1, 0.35f, true)]
    [InlineData(1, 0.12f, true)]
    [InlineData(1, 0.119f, false)]
    [InlineData(2, 0.15f, true)]
    [InlineData(2, 0.12f, true)]
    [InlineData(2, 0.10f, false)]
    // Out-of-range ranks: never shown
    [InlineData(3, 0.50f, false)]
    [InlineData(-1, 0.50f, false)]
    public void MeetsDisplayThreshold_EnforcesRankThresholds(int rankIndex, float prob, bool expected)
    {
        Assert.Equal(expected, MoveBadgeVisibility.MeetsDisplayThreshold(rankIndex, prob));
    }

    [Fact]
    public void BadgeAndToggleFontSizes_MeetMinReadableFontSloAt100PctScale()
    {
        Assert.True(UiScaleMath.ScaledFont(15, 1.0f) >= 13);
        Assert.True(UiScaleMath.ScaledFont(13, 1.0f) >= 13);
        Assert.True(UiScaleMath.ScaledFont(13, 1.30f) > UiScaleMath.ScaledFont(13, 1.0f));
    }

    [Fact]
    public void RankActionGroups_Strike51VsVenerate47_ZeroDisagreementBetweenBadgeAndWhisper()
    {
        // Exact live playtest case: Strike split across 2 targets/copies (26% + 25% = 51%) vs Venerate (47%) + End Turn (2%)
        var inputs = new[]
        {
            new ActionGroupInput { RowIndex = 0, GroupKey = "CARD:STRIKE_REGENT:0:1", Probability = 0.26f, RowScore = 1.10f },
            new ActionGroupInput { RowIndex = 1, GroupKey = "CARD:STRIKE_REGENT:0:1", Probability = 0.25f, RowScore = 1.05f },
            new ActionGroupInput { RowIndex = 2, GroupKey = "CARD:VENERATE:0:1", Probability = 0.47f, RowScore = 1.68f },
            new ActionGroupInput { RowIndex = 3, GroupKey = "END_TURN", Probability = 0.02f, RowScore = -1.50f },
        };

        List<RankedActionGroup> ranked = MoveBadgeVisibility.RankActionGroups(inputs);

        Assert.Equal(3, ranked.Count);
        // Badge #1 (★ 51%) is Strike with representative row 0 (highest-scoring Strike target)
        Assert.Equal("CARD:STRIKE_REGENT:0:1", ranked[0].GroupKey);
        Assert.Equal(0, ranked[0].RankIndex);
        Assert.Equal(0, ranked[0].RepresentativeRow);
        Assert.Equal(0.51f, ranked[0].TotalProbability, precision: 3);

        // Badge #2 (47%) is Venerate
        Assert.Equal("CARD:VENERATE:0:1", ranked[1].GroupKey);
        Assert.Equal(1, ranked[1].RankIndex);
        Assert.Equal(2, ranked[1].RepresentativeRow);
        Assert.Equal(0.47f, ranked[1].TotalProbability, precision: 3);

        // Hover Whisper GM Pick check MUST match Badge #1 identically (Strike = GM Pick, Venerate = Close 2nd, NEVER both!)
        Assert.True(MoveBadgeVisibility.IsGroupGmPick(ranked, "CARD:STRIKE_REGENT:0:1", out RankedActionGroup strikeGrp));
        Assert.Equal(0, strikeGrp.RankIndex);
        Assert.Equal(51, (int)MathF.Round(strikeGrp.TotalProbability * 100f));

        Assert.False(MoveBadgeVisibility.IsGroupGmPick(ranked, "CARD:VENERATE:0:1", out RankedActionGroup venGrp));
        Assert.Equal(1, venGrp.RankIndex);
        Assert.Equal(47, (int)MathF.Round(venGrp.TotalProbability * 100f));
    }

    [Fact]
    public void RankActionGroups_ThreeIdenticalStrikesAggregateAboveDefend()
    {
        var inputs = new[]
        {
            new ActionGroupInput { RowIndex = 0, GroupKey = "CARD:STRIKE_IRONCLAD:0:1", Probability = 0.20f, RowScore = 0.80f },
            new ActionGroupInput { RowIndex = 1, GroupKey = "CARD:STRIKE_IRONCLAD:0:1", Probability = 0.20f, RowScore = 0.85f },
            new ActionGroupInput { RowIndex = 2, GroupKey = "CARD:STRIKE_IRONCLAD:0:1", Probability = 0.18f, RowScore = 0.72f },
            new ActionGroupInput { RowIndex = 3, GroupKey = "CARD:DEFEND_IRONCLAD:0:1", Probability = 0.42f, RowScore = 1.55f },
        };

        List<RankedActionGroup> ranked = MoveBadgeVisibility.RankActionGroups(inputs);

        Assert.Equal(2, ranked.Count);
        Assert.Equal("CARD:STRIKE_IRONCLAD:0:1", ranked[0].GroupKey);
        Assert.Equal(1, ranked[0].RepresentativeRow); // Highest RowScore (0.85f) among identical copies
        Assert.Equal(0.58f, ranked[0].TotalProbability, precision: 3);
        Assert.True(MoveBadgeVisibility.IsGroupGmPick(ranked, "CARD:STRIKE_IRONCLAD:0:1", out _));
        Assert.False(MoveBadgeVisibility.IsGroupGmPick(ranked, "CARD:DEFEND_IRONCLAD:0:1", out _));
    }

    [Theory]
    // Narrow, medium, large, and boss enemy hitboxes at 100% and 130% UI scale
    [InlineData(1100f, 380f, 110f, 160f, 76f, 28f, 1.0f)]
    [InlineData(1100f, 380f, 180f, 200f, 76f, 28f, 1.0f)]
    [InlineData(1100f, 360f, 280f, 240f, 76f, 28f, 1.0f)]
    [InlineData(1050f, 300f, 380f, 300f, 76f, 28f, 1.0f)]
    [InlineData(1100f, 380f, 180f, 200f, 52f, 24f, 1.0f)]
    [InlineData(1100f, 380f, 220f, 220f, 96f, 36f, 1.3f)]
    public void EnemyTargetTopRight_RightJustifiedAndLeavesTopCenterIntentZoneClear(
        float frameX,
        float frameY,
        float frameW,
        float frameH,
        float badgeW,
        float badgeH,
        float scale)
    {
        const float vpW = 1920f;
        const float vpH = 1080f;
        float margin = 6f * scale;

        (float pillX, float pillY) = MoveBadgeVisibility.ComputeStandardPillPosition(
            BadgeAnchorPlacement.EnemyTargetTopRight,
            frameX, frameY, frameW, frameH,
            badgeW, badgeH,
            vpW, vpH,
            scale, margin);

        float frameCenterX = frameX + frameW * 0.5f;
        float intentZoneRight = frameCenterX + MoveBadgeVisibility.EnemyIntentClearHalfWidth * scale;

        // Pill MUST be strictly to the right of the centered enemy intent zone (zero intent overlap!)
        Assert.True(pillX >= intentZoneRight - 1e-3f,
            $"Enemy target pill left edge ({pillX:F1}) must clear centered intent zone right edge ({intentZoneRight:F1}).");

        // On wide enemies where flush-right already clears the intent zone, pill MUST sit flush to the right frame edge
        float flushRightX = frameX + frameW - badgeW;
        if (flushRightX >= intentZoneRight)
        {
            Assert.Equal(frameX + frameW, pillX + badgeW, precision: 2);
        }

        // Vertically pinned straddling the top-right corner of the enemy highlight frame
        Assert.Equal(frameY - badgeH * 0.55f, pillY, precision: 2);

        // Strictly inside viewport bounds
        Assert.InRange(pillX, margin, vpW - badgeW - margin);
        Assert.InRange(pillY, margin, vpH - badgeH - margin);
    }

    [Fact]
    public void EnemyTargetTopRight_ClampsCleanlyInsideViewportAtScreenEdges()
    {
        const float vpW = 1920f;
        const float vpH = 1080f;
        const float margin = 6f;
        const float badgeW = 76f;
        const float badgeH = 28f;

        // Enemy hugging the far right + top edge of the viewport
        (float pillX, float pillY) = MoveBadgeVisibility.ComputeStandardPillPosition(
            BadgeAnchorPlacement.EnemyTargetTopRight,
            frameX: 1760f, frameY: 10f, frameW: 150f, frameH: 180f,
            badgeW: badgeW, badgeH: badgeH,
            viewportW: vpW, viewportH: vpH,
            scale: 1.0f, margin: margin);

        Assert.Equal(vpW - badgeW - margin, pillX, precision: 2);
        Assert.Equal(margin, pillY, precision: 2);
    }

    [Fact]
    public void StandardPlacements_PreserveCenteredAndSideAnchors()
    {
        (float acX, float acY) = MoveBadgeVisibility.ComputeStandardPillPosition(
            BadgeAnchorPlacement.AboveCenter, 400f, 500f, 160f, 60f, 60f, 24f, 1920f, 1080f, 1.0f, 6f);
        Assert.Equal(450f, acX, precision: 2);
        Assert.Equal(473f, acY, precision: 2);

        (float tcX, float tcY) = MoveBadgeVisibility.ComputeStandardPillPosition(
            BadgeAnchorPlacement.TopCenter, 400f, 500f, 160f, 220f, 60f, 24f, 1920f, 1080f, 1.0f, 6f);
        Assert.Equal(450f, tcX, precision: 2);
        Assert.Equal(500f - 24f * 0.55f, tcY, precision: 2);

        (float bcX, float bcY) = MoveBadgeVisibility.ComputeStandardPillPosition(
            BadgeAnchorPlacement.BelowCenter, 400f, 50f, 48f, 48f, 48f, 22f, 1920f, 1080f, 1.0f, 6f);
        Assert.Equal(400f, bcX, precision: 2);
        Assert.Equal(101f, bcY, precision: 2);

        (float rmX, float rmY) = MoveBadgeVisibility.ComputeStandardPillPosition(
            BadgeAnchorPlacement.RightMiddle, 200f, 300f, 400f, 60f, 60f, 24f, 1920f, 1080f, 1.0f, 6f);
        Assert.Equal(532f, rmX, precision: 2);
        Assert.Equal(318f, rmY, precision: 2);
    }

    [Fact]
    public void MaskAndRenormalizeLegalProbs_UnplayableCardsZeroed_ForcedEndTurnRenormalizesTo100Pct()
    {
        // Playtest repro: Strike held 96% pre-play mass, End Turn held 4%. Once Strike is unplayable,
        // masking + renormalization MUST give End Turn 100% (never 4%!).
        float[] raw = { 0.96f, 0.04f };
        bool[] legal = { false, true };
        float[] masked = new float[2];

        int legalCount = MoveBadgeVisibility.MaskAndRenormalizeLegalProbs(raw, legal, 2, masked);

        Assert.Equal(1, legalCount);
        Assert.Equal(0f, masked[0], precision: 4);
        Assert.Equal(1f, masked[1], precision: 4);

        // Even if End Turn had 0% raw pre-mask mass, when it is the ONLY legal action left it MUST get 100%
        float[] zeroRaw = { 1.0f, 0.0f };
        float[] maskedZero = new float[2];
        int legalCountZero = MoveBadgeVisibility.MaskAndRenormalizeLegalProbs(zeroRaw, legal, 2, maskedZero);

        Assert.Equal(1, legalCountZero);
        Assert.Equal(0f, maskedZero[0], precision: 4);
        Assert.Equal(1f, maskedZero[1], precision: 4);

        // Partial masking: 1 unplayable card (50%) dropped; remaining playable card (30%) + End Turn (20%) -> 60% / 40%
        float[] partialRaw = { 0.50f, 0.30f, 0.20f };
        bool[] partialLegal = { false, true, true };
        float[] partialMasked = new float[3];
        int partialCount = MoveBadgeVisibility.MaskAndRenormalizeLegalProbs(partialRaw, partialLegal, 3, partialMasked);

        Assert.Equal(2, partialCount);
        Assert.Equal(0f, partialMasked[0], precision: 4);
        Assert.Equal(0.60f, partialMasked[1], precision: 4);
        Assert.Equal(0.40f, partialMasked[2], precision: 4);
    }

    [Fact]
    public void ForcedEndTurn_ZeroPlayableCardsAndZeroPotions_NeverShowsLowPctOrWarningPill()
    {
        // Live Tutor with 0 playable cards and 0 usable potions (only End Turn = 1 distinct choice):
        // MUST suppress all badges so forced End Turn NEVER shows a low-% / ⚠ warning pill!
        Assert.True(MoveBadgeVisibility.ShouldSuppressForcedSingleChoice(fromTutor: true, distinctLegalChoices: 1));
        Assert.True(MoveBadgeVisibility.ShouldSuppressForcedSingleChoice(fromTutor: true, distinctLegalChoices: 0));
        Assert.False(MoveBadgeVisibility.ShouldSuppressForcedSingleChoice(fromTutor: true, distinctLegalChoices: 2));
        // BRB AFK Autopilot may still highlight its forced End Turn (at 100% Gold, never ⚠)
        Assert.False(MoveBadgeVisibility.ShouldSuppressForcedSingleChoice(fromTutor: false, distinctLegalChoices: 1));

        // Secondary End Turn badge policy: 0 other playable actions -> NEVER show warning pill (even if given 4%)
        CombatEndTurnBadgeDecision forcedTutor = MoveBadgeVisibility.DecideCombatEndTurnBadge(
            fromTutor: true,
            hasEndTurnAction: true,
            endTurnAlreadyInMainSlots: false,
            renormalizedEndTurnProb: 0.04f,
            otherPlayableActions: 0,
            otherHighlightedActions: 0);
        Assert.False(forcedTutor.ShowBadge);
        Assert.False(forcedTutor.IsLowWarn);

        // Even if another action existed in the snapshot but is NOT visibly highlighted on screen,
        // NEVER show an orphaned ⚠ End Turn warning pill that confuses the player!
        CombatEndTurnBadgeDecision unhighlightedAlt = MoveBadgeVisibility.DecideCombatEndTurnBadge(
            fromTutor: true,
            hasEndTurnAction: true,
            endTurnAlreadyInMainSlots: false,
            renormalizedEndTurnProb: 0.04f,
            otherPlayableActions: 1,
            otherHighlightedActions: 0);
        Assert.False(unhighlightedAlt.ShowBadge);
        Assert.False(unhighlightedAlt.IsLowWarn);
    }

    [Fact]
    public void CombatEndTurn_AlternativeMoveHighlighted_ShowsWarnOnlyWhenRealMoveExists()
    {
        // A playable card or usable potion IS highlighted (e.g., Fire Potion ★ 96%) and End Turn is 4%:
        // showing ⚠ 4% on End Turn is valid and helpful because the player sees the highlighted alternative!
        CombatEndTurnBadgeDecision lowWarn = MoveBadgeVisibility.DecideCombatEndTurnBadge(
            fromTutor: true,
            hasEndTurnAction: true,
            endTurnAlreadyInMainSlots: false,
            renormalizedEndTurnProb: 0.04f,
            otherPlayableActions: 1,
            otherHighlightedActions: 1);
        Assert.True(lowWarn.ShowBadge);
        Assert.True(lowWarn.IsLowWarn);
        Assert.Equal(4, lowWarn.DisplayPct);

        // When SpireNet prefers End Turn over a usable potion (End Turn already won Rank #1 Gold slot):
        // secondary _endTurnSlot MUST stay off so there is no duplicate badge!
        CombatEndTurnBadgeDecision alreadyGold = MoveBadgeVisibility.DecideCombatEndTurnBadge(
            fromTutor: true,
            hasEndTurnAction: true,
            endTurnAlreadyInMainSlots: true,
            renormalizedEndTurnProb: 0.92f,
            otherPlayableActions: 1,
            otherHighlightedActions: 0);
        Assert.False(alreadyGold.ShowBadge);
    }

    // -------------------------------------------------------------------------
    // Aimed enemy target pills: honest joint P(card, target), earned Gold ★
    // -------------------------------------------------------------------------

    private const int NoTarget = -1;

    /// <summary>
    /// Mirrors the <c>AutopilotProbOverlay</c> pipeline end-to-end on pure helpers: mask + renormalize the whole
    /// turn's legal distribution, find the global #1 row, aggregate the aimed card's rows per living enemy
    /// (unconditional joint mass, NO per-card renormalization), then rank + classify.
    /// </summary>
    private static List<RankedAimedTarget> AimCard(string aimedCard, params (string Card, int Target, float Prob)[] rows)
    {
        int n = rows.Length;
        float[] raw = rows.Select(r => r.Prob).ToArray();
        bool[] legal = Enumerable.Repeat(true, n).ToArray();
        float[] probs = new float[n];
        Assert.True(MoveBadgeVisibility.MaskAndRenormalizeLegalProbs(raw, legal, n, probs) > 0);

        int bestRow = -1;
        float bestProb = -1f;
        for (int i = 0; i < n; i++)
        {
            if (probs[i] > bestProb)
            {
                bestProb = probs[i];
                bestRow = i;
            }
        }
        int bestPpm = MoveBadgeVisibility.ToProbMillionths(bestProb);

        var targets = new List<(int Target, float Prob, bool HasBestRow)>();
        for (int i = 0; i < n; i++)
        {
            if (rows[i].Card != aimedCard || rows[i].Target == NoTarget) continue;
            int idx = targets.FindIndex(t => t.Target == rows[i].Target);
            if (idx >= 0)
            {
                targets[idx] = (targets[idx].Target, targets[idx].Prob + probs[i], targets[idx].HasBestRow || i == bestRow);
            }
            else
            {
                targets.Add((rows[i].Target, probs[i], i == bestRow));
            }
        }

        var inputs = targets.Select(t => new AimedTargetInput
        {
            TargetOrder = t.Target,
            JointProbability = t.Prob,
            IsGlobalBestAction = MoveBadgeVisibility.IsAimedTargetGlobalBest(t.HasBestRow, t.Prob, bestPpm),
        }).ToList();
        var ranked = new List<RankedAimedTarget>();
        MoveBadgeVisibility.RankAimedTargets(inputs, ranked);
        return ranked;
    }

    private static void AssertCrimson(RankedAimedTarget r, int target, int pct)
    {
        Assert.Equal(target, r.TargetOrder);
        Assert.True(r.Badge.ShowBadge, $"target {target} must be shown");
        Assert.False(r.Badge.IsTop, $"target {target} must NOT be Gold ★");
        Assert.True(r.Badge.IsLowWarn, $"target {target} must be Crimson ⚠");
        Assert.Equal(pct, r.Badge.DisplayPct);
    }

    [Fact]
    public void AimedTarget_SingleEnemy_2PctBlunderStrike_IsCrimson2Pct_NotGold100Pct()
    {
        // Live playtest bug: Strike (2%) aimed at the lone enemy rendered Gold ★ 100% because the target
        // share was renormalized conditional on the aimed card (2% / 2% = 100%).
        List<RankedAimedTarget> r = AimCard("STRIKE",
            ("STRIKE", 0, 0.02f),
            ("DEFEND", NoTarget, 0.98f));

        Assert.Single(r);
        AssertCrimson(r[0], target: 0, pct: 2);
        Assert.NotEqual(100, r[0].Badge.DisplayPct);
    }

    [Fact]
    public void AimedTarget_TwoEnemies_Blunder3And1_WhileDefend96_BothCrimson_LeastBadFirst()
    {
        List<RankedAimedTarget> r = AimCard("STRIKE",
            ("STRIKE", 0, 0.03f),
            ("STRIKE", 1, 0.01f),
            ("DEFEND", NoTarget, 0.96f));

        Assert.Equal(2, r.Count);
        AssertCrimson(r[0], target: 0, pct: 3);
        AssertCrimson(r[1], target: 1, pct: 1);

        // Least-bad enemy listed first regardless of enemy order.
        List<RankedAimedTarget> swapped = AimCard("STRIKE",
            ("STRIKE", 0, 0.01f),
            ("STRIKE", 1, 0.03f),
            ("DEFEND", NoTarget, 0.96f));
        AssertCrimson(swapped[0], target: 1, pct: 3);
        AssertCrimson(swapped[1], target: 0, pct: 1);
    }

    [Fact]
    public void AimedTarget_GlobalBestStrike60On_A_IsGold60_AndBIsNotGold()
    {
        List<RankedAimedTarget> r = AimCard("STRIKE",
            ("STRIKE", 0, 0.60f),
            ("STRIKE", 1, 0.10f),
            ("DEFEND", NoTarget, 0.30f));

        Assert.Equal(2, r.Count);
        Assert.Equal(0, r[0].TargetOrder);
        Assert.True(r[0].Badge.ShowBadge);
        Assert.True(r[0].Badge.IsTop);
        Assert.False(r[0].Badge.IsLowWarn);
        Assert.Equal(60, r[0].Badge.DisplayPct);

        // 10% < 12% runner-up threshold -> Crimson ⚠ 10% (never a second Gold).
        AssertCrimson(r[1], target: 1, pct: 10);
        Assert.Single(r, x => x.Badge.IsTop);

        // With B at 20% (>= 12%) it is a Teal runner-up instead.
        List<RankedAimedTarget> teal = AimCard("STRIKE",
            ("STRIKE", 0, 0.60f),
            ("STRIKE", 1, 0.20f),
            ("DEFEND", NoTarget, 0.20f));
        Assert.True(teal[0].Badge.IsTop);
        Assert.False(teal[1].Badge.IsTop);
        Assert.False(teal[1].Badge.IsLowWarn);
        Assert.Equal(20, teal[1].Badge.DisplayPct);
    }

    [Fact]
    public void AimedTarget_ZeroPctBlunderCard_ShowsCrimson0Pct_NotHidden_NotGold100()
    {
        List<RankedAimedTarget> single = AimCard("CLUMSY_STRIKE",
            ("CLUMSY_STRIKE", 0, 0f),
            ("DEFEND", NoTarget, 1.0f));
        Assert.Single(single);
        AssertCrimson(single[0], target: 0, pct: 0);

        // Zero mass on every target: ALL living targets show ⚠ 0%.
        List<RankedAimedTarget> three = AimCard("CLUMSY_STRIKE",
            ("CLUMSY_STRIKE", 0, 0f),
            ("CLUMSY_STRIKE", 1, 0f),
            ("CLUMSY_STRIKE", 2, 0f),
            ("DEFEND", NoTarget, 1.0f));
        Assert.Equal(3, three.Count);
        for (int i = 0; i < 3; i++) AssertCrimson(three[i], target: i, pct: 0);

        // A 0.1% blunder reads ⚠ 0%, never a fake ⚠ 1%.
        List<RankedAimedTarget> tiny = AimCard("STRIKE",
            ("STRIKE", 0, 0.001f),
            ("DEFEND", NoTarget, 0.999f));
        AssertCrimson(tiny[0], target: 0, pct: 0);
    }

    [Fact]
    public void AimedTarget_RunnerUpCard25_WhileOtherCard70_IsTeal25_NotGoldNotCrimson()
    {
        List<RankedAimedTarget> r = AimCard("STRIKE",
            ("STRIKE", 0, 0.25f),
            ("BASH", 0, 0.70f),
            ("END_TURN", NoTarget, 0.05f));

        Assert.Single(r);
        Assert.True(r[0].Badge.ShowBadge);
        Assert.False(r[0].Badge.IsTop);
        Assert.False(r[0].Badge.IsLowWarn);
        Assert.Equal(25, r[0].Badge.DisplayPct);
    }

    [Fact]
    public void AimedTarget_TiedCopiesOfGlobalBest_AreGold_AndLowSecondaryTargetHidden()
    {
        // Two identical copies tie at the global max: whichever copy is aimed earns Gold.
        List<RankedAimedTarget> r = AimCard("STRIKE_B",
            ("STRIKE_A", 0, 0.40f),
            ("STRIKE_B", 0, 0.40f),
            ("STRIKE_B", 1, 0.005f),
            ("DEFEND", NoTarget, 0.195f));
        Assert.True(r[0].Badge.IsTop);
        Assert.Equal(40, r[0].Badge.DisplayPct);
        // 0.5% (< 1%, not the card's best target) is kept but hidden.
        Assert.False(r[1].Badge.ShowBadge);
        Assert.False(r[1].Badge.IsTop);
    }

    [Fact]
    public void AimedTarget_ThresholdConstantsAgreeWithFloatThresholds()
    {
        Assert.Equal(MoveBadgeVisibility.RunnerUpMinDisplayMillionths,
            MoveBadgeVisibility.ToProbMillionths(MoveBadgeVisibility.RunnerUpMinDisplayProb));
        Assert.Equal(0, MoveBadgeVisibility.ToProbMillionths(float.NaN));
        Assert.Equal(0, MoveBadgeVisibility.ToProbMillionths(-0.5f));
        Assert.Equal(1_000_000, MoveBadgeVisibility.ToProbMillionths(3f));
    }

    [Fact]
    public void ClassifyAimedTargetBadge_GoldIffGlobalBest_AndLowNonOptimalAlwaysWarns_Sweep()
    {
        for (int ppm = -1000; ppm <= 1_001_000; ppm += 250)
        {
            foreach (bool bestForCard in new[] { false, true })
            {
                AimedTargetBadgeDecision gold = MoveBadgeVisibility.ClassifyAimedTargetBadge(ppm, true, bestForCard);
                Assert.True(gold.ShowBadge && gold.IsTop && !gold.IsLowWarn && gold.DisplayPct >= 1);

                AimedTargetBadgeDecision sub = MoveBadgeVisibility.ClassifyAimedTargetBadge(ppm, false, bestForCard);
                Assert.False(sub.IsTop);
                Assert.InRange(sub.DisplayPct, 0, 100);
                if (ppm < MoveBadgeVisibility.RunnerUpMinDisplayMillionths)
                {
                    Assert.True(sub.IsLowWarn);
                    Assert.True(sub.DisplayPct <= 12);
                }
                else
                {
                    Assert.True(sub.ShowBadge && !sub.IsLowWarn);
                }
                if (bestForCard) Assert.True(sub.ShowBadge);
            }
        }
    }
}
