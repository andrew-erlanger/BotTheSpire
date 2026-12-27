using System.Linq;
using BotTheSpire;
using BotTheSpire.DevApi;
using BotTheSpire.Driver;
using BotTheSpire.Net;
using BotTheSpire.Tutor;
using BotTheSpire.Ui;
using Xunit;

namespace BotTheSpire.Tests;

/// <summary>
/// Regression suite for Phase 2A (<c>#122</c>):
/// <c>#103</c>, <c>#104</c>, <c>#105</c>, <c>#106</c>, <c>#108</c>, <c>#109</c>, <c>#110</c>, <c>#111</c>, and <c>#113</c>.
/// </summary>
public sealed class Phase2ATutorSemanticsAndFixesTests
{
    // -------------------------------------------------------------------------
    // #103 (BTS-E3CZGY): Non-shared multi-page event progression (SealedDeck -> Specialized)
    // -------------------------------------------------------------------------

    [Fact]
    public void NonSharedEventPageTracker_ReopensAiSeatsForSpecializedPage1_AndPreventsDoubleSend()
    {
        var tracker = new NonSharedEventPageTracker();
        ulong page0Sig = NonSharedEventPageTracker.ComputePageSignature(2, new[] { "SEALED_DECK|Pick|0|0", "SKIP|Skip|1|0" });
        ulong page1Sig = NonSharedEventPageTracker.ComputePageSignature(3, new[] { "SPEC_ATTACK|Attack|0|0", "SPEC_SKILL|Skill|0|0", "SPEC_POWER|Power|0|0" });

        // Seats 2 & 3 answer Page 0 (SealedDeck)
        Assert.True(tracker.NeedsAnswer(2, page0Sig));
        Assert.True(tracker.NeedsAnswer(3, page0Sig));
        tracker.MarkAnswered(2, page0Sig);
        tracker.MarkAnswered(3, page0Sig);

        // Same Page 0 still visible while pending task runs -> must NOT reopen or double-send
        Assert.False(tracker.ShouldReopenSeat(2, page0Sig));
        Assert.False(tracker.NeedsAnswer(2, page0Sig));
        Assert.False(tracker.ShouldReopenSeat(3, page0Sig));

        // SetEventState advances Neow to Page 1 (Specialized) without bumping esync._pageIndex
        Assert.True(tracker.ShouldReopenSeat(2, page1Sig));
        Assert.True(tracker.ShouldReopenSeat(3, page1Sig));
        tracker.MarkAnswered(2, page1Sig);
        tracker.MarkAnswered(3, page1Sig);

        // Same Page 1 stays locked after answering until finished / cleared
        Assert.False(tracker.ShouldReopenSeat(2, page1Sig));
        Assert.False(tracker.ShouldReopenSeat(3, page1Sig));

        tracker.ClearSeat(2);
        tracker.ClearSeat(3);
        Assert.False(tracker.ShouldReopenSeat(2, page1Sig));
        Assert.True(tracker.NeedsAnswer(2, page1Sig));
    }

    // -------------------------------------------------------------------------
    // #104 (BTS-JPQW8J): Control Deck top-bar clamping + 16px button drag deadzone
    // -------------------------------------------------------------------------

    [Fact]
    public void SquadPanelDeckMath_SavedNy0031_AutoClampsBelowTopBarWithZeroOverlap()
    {
        const float topBarY = SquadPanelDeckMath.DefaultTopBarBottomY;
        const float vpW = 1920f;
        const float vpH = 1080f;
        const float deckW = SquadPanelDeckMath.DeckWidthPx;
        const float ribbonH = SquadPanelDeckMath.TitlebarHeightPx;

        // Reproduce BTS-JPQW8J persisted squad_panel_pos_y = 0.031
        DeckPoint resolved = SquadPanelDeckMath.ResolvePosition(
            nx: 0.72f,
            ny: 0.031f,
            homeX: 1500f,
            homeY: 90f,
            w: deckW,
            ribbonH: ribbonH,
            fullH: 240f,
            vpW: vpW,
            vpH: vpH,
            margin: SquadPanelDeckMath.EdgeMarginPx,
            topBarBottomY: topBarY);

        Assert.True(resolved.Y >= topBarY + SquadPanelDeckMath.EdgeMarginPx,
            $"Expected deck Y ({resolved.Y}) >= topBar+margin ({topBarY + SquadPanelDeckMath.EdgeMarginPx})");
        Assert.Equal(0f, resolved.Y < topBarY ? topBarY - resolved.Y : 0f);

        // Drag deadzone on buttons is strictly larger than empty titlebar deadzone
        Assert.Equal(6f, SquadPanelDeckMath.DragThresholdPx);
        Assert.Equal(16f, SquadPanelDeckMath.ButtonDragThresholdPx);
        Assert.False(SquadPanelDeckMath.IsDrag(100f, 100f, 110f, 105f, SquadPanelDeckMath.ButtonDragThresholdPx));
        Assert.True(SquadPanelDeckMath.IsDrag(100f, 100f, 116f, 100f, SquadPanelDeckMath.ButtonDragThresholdPx));
    }

    // -------------------------------------------------------------------------
    // #105 (BTS-L4L59X): Rest Site Mend Teammate triggers Mulligan at configured threshold
    // -------------------------------------------------------------------------

    [Fact]
    public void GolfGrader_RestSiteMendAlly_Delta59Threshold5_GradesBlunderAndInterceptsMulligan()
    {
        var input = new TutorGolfGradeInput
        {
            LegalChoiceCount = 3,
            ChoseGmTop = false,
            ChosenProb = 0.13f,
            BestProb = 0.66f,
            DeltaPwinPp = 5.9f,
            HasCalibratedPwin = true,
            BlunderThresholdPp = 5.0f,
            ChosenLabel = "Mend (Silent)",
            GmLabel = "Smith",
            SurfaceName = "RestSite",
            Floor = 12,
        };

        TutorGolfVerdict verdict = TutorGolfGrader.GradeMove(input);
        Assert.True(verdict.IsRated);
        Assert.Equal(TutorMoveGrade.Blunder, verdict.Grade);
        Assert.True(verdict.IsBlunder);

        MulliganActionKind kind = TutorGolfGrader.ResolveMulliganActionKind("RestSite", optionId: "MEND", actionLabel: "Mend (Silent)");
        Assert.Equal(MulliganActionKind.RestSiteMendAlly, kind);

        Assert.True(TutorGolfGrader.ShouldTriggerMulligan(TutorPlayMode.Golf, mulliganOnBlunder: true, verdict, kind, thresholdPp: 5.0f, alreadyBypassed: false));
        Assert.False(TutorGolfGrader.ShouldTriggerMulligan(TutorPlayMode.Golf, mulliganOnBlunder: false, verdict, kind, thresholdPp: 5.0f, alreadyBypassed: false));
        Assert.False(TutorGolfGrader.ShouldTriggerMulligan(TutorPlayMode.Golf, mulliganOnBlunder: true, verdict, kind, thresholdPp: 5.0f, alreadyBypassed: true));
        Assert.False(TutorGolfGrader.ShouldTriggerMulligan(TutorPlayMode.Golf, mulliganOnBlunder: true, verdict, kind, thresholdPp: 8.0f, alreadyBypassed: false));
    }

    // -------------------------------------------------------------------------
    // #106 (BTS-D6BQYE): Split-target Attack normalizes to [52, 48] (sum 100%) + Gold ★ idx 0
    // -------------------------------------------------------------------------

    [Fact]
    public void TargetNormalization_SplitTargetAttack22And20_SumsTo100WithGoldIndex0()
    {
        TutorSemanticsPolicy.NormalizeAimedTargetProbs(
            new[] { 0.22f, 0.20f },
            out int[] weightsBps,
            out int[] percents,
            out int? goldIndex);

        Assert.Equal(new[] { 2200, 2000 }, weightsBps);
        Assert.Equal(new[] { 52, 48 }, percents);
        Assert.Equal(100, percents.Sum());
        Assert.Equal(0, goldIndex);
    }

    // -------------------------------------------------------------------------
    // #108 & #109: Kufida 3-pick Enchant, Gambler's Brew CombatPileSelect, Prompt Leak Cleanup
    // -------------------------------------------------------------------------

    [Fact]
    public void MultiPick_KufidaEnchant3Steps_RemainsActiveUntilDone_AndCombatPileHandled()
    {
        Assert.Equal(SurfaceLookupResult.Handled(DecisionSurface.DeckEnchant),
            TutorSemanticsPolicy.LookupDecisionSurface("NDeckEnchantSelectScreen"));
        Assert.Equal(SurfaceLookupResult.Handled(DecisionSurface.CombatPileSelect),
            TutorSemanticsPolicy.LookupDecisionSurface("NCombatPileCardSelectScreen"));

        var st = new MultiPickState
        {
            Surface = DecisionSurface.DeckEnchant,
            RemainingPicks = 3,
            LegalRemaining = 6,
            TutorEnabled = true,
            SurfaceEnabled = true,
        };

        Assert.Equal(6, TutorSemanticsPolicy.ExpectedSuggestionCount(st));
        st = TutorSemanticsPolicy.StepMultiPick(st); // after pick 1 of 3
        Assert.Equal(2, st.RemainingPicks);
        Assert.Equal(5, TutorSemanticsPolicy.ExpectedSuggestionCount(st));
        st = TutorSemanticsPolicy.StepMultiPick(st); // after pick 2 of 3
        Assert.Equal(1, st.RemainingPicks);
        Assert.Equal(4, TutorSemanticsPolicy.ExpectedSuggestionCount(st));
        st = TutorSemanticsPolicy.StepMultiPick(st); // after pick 3 of 3
        Assert.Equal(0, st.RemainingPicks);
        Assert.Equal(0, TutorSemanticsPolicy.ExpectedSuggestionCount(st));
    }

    [Fact]
    public void SelectionCaptureTracker_ClearLocalAndPruneStaleLocal_NeverLeakAcrossRooms()
    {
        var tracker = new SelectionCaptureTracker<string>();
        tracker.RegisterOpen("stale_enchant", isLocal: true, _ => true);
        tracker.RegisterOpen("ai_prompt", isLocal: false, _ => true);

        Assert.Equal(1, tracker.LocalOpenCount);
        Assert.Equal(1, tracker.OpenCount);

        int pruned = tracker.PruneStaleLocal(_ => false);
        Assert.Equal(1, pruned);
        Assert.Equal(0, tracker.LocalOpenCount);
        Assert.Equal(1, tracker.OpenCount);

        tracker.RegisterOpen("room_prompt", isLocal: true, _ => true);
        tracker.ClearLocal();
        Assert.Equal(0, tracker.LocalOpenCount);
        Assert.Equal(1, tracker.OpenCount);
    }

    // -------------------------------------------------------------------------
    // #110: Act 2 Ancient (Tez) renders "Act 2" and NEVER "Act 1"
    // -------------------------------------------------------------------------

    [Fact]
    public void DisplayActNumber_Act2Tez_RendersAct2NeverAct1()
    {
        int displayAct = TutorSemanticsPolicy.DisplayActNumber(zeroBasedActIndex: 1);
        Assert.Equal(2, displayAct);

        var ctx = new TutorCritiqueContext
        {
            Kind = TutorDecisionKind.Event,
            Act = displayAct,
            Floor = 18,
            IsNeowEvent = true, // even if an Ancient event were flagged, text must still use ctx.Act!
            EventTitle = "Tezcatara",
            HumanActionLabel = "Option B",
            GmActionLabel = "Option A",
            HumanProb = 0.25f,
            GmProb = 0.65f,
            PlayerHp = 60,
            PlayerMaxHp = 75,
            PlayerGold = 180,
            DeckSize = 18,
        };

        string hover = LocalTacticalExplainer.ExplainHover(ctx, HoverWhisperTier.GmPick);
        string deep = LocalTacticalExplainer.ExplainDeepParagraph(ctx);

        Assert.Contains("Act 2", hover);
        Assert.DoesNotContain("Act 1", hover);
        Assert.Contains("Act 2", deep);
        Assert.DoesNotContain("Act 1", deep);
    }

    // -------------------------------------------------------------------------
    // #111 (BTS-4UHPE5): Map vote policy-only estimate never fabricates -30.5pp
    // -------------------------------------------------------------------------

    [Fact]
    public void PolicyOnlyMapDrop_HugeLogitSkew_NeverFabricates30ppCrash()
    {
        float drop = TutorSemanticsPolicy.EstimatePolicyOnlyMapDropPct(chosenProb: 0.0001f, bestProb: 0.99f);
        Assert.InRange(drop, 0f, TutorSemanticsPolicy.MaxPolicyOnlyMapDropPct);
        Assert.True(drop <= 8.5f, $"Map policy-only drop must stay bounded <= 8.5pp, got {drop:F2}pp");

        Assert.Equal(0f, TutorSemanticsPolicy.EstimatePolicyOnlyMapDropPct(chosenProb: 0.60f, bestProb: 0.60f));
    }

    // -------------------------------------------------------------------------
    // #113 / #145: Tutor hotkey defaults to T, Golf to G, Shinigami unbound
    // -------------------------------------------------------------------------

    [Fact]
    public void Config_TutorToggleHotkey_DefaultsToTAndCyclesCleanly()
    {
        var cfg = new Config();
        Assert.Equal("T", cfg.TutorToggleHotkey);
        Assert.Equal("G", cfg.GolfToggleHotkey);
        Assert.Equal("", cfg.ShinigamiToggleHotkey);
        Assert.Equal("F6", Config.NextTutorToggleHotkey("T"));
        Assert.Equal("F4", Config.NextTutorToggleHotkey("F6"));
        Assert.Equal("NONE", Config.NextTutorToggleHotkey("F4"));
        Assert.Equal("T", Config.NextTutorToggleHotkey("NONE"));
        Assert.Equal("T", Config.NormalizeTutorToggleHotkey("invalid_key"));
        Assert.Equal("OFF", Config.FormatTutorToggleHotkeyLabel("NONE"));
        Assert.Equal("F6", Config.NextGolfToggleHotkey("G"));
        Assert.Equal("G", Config.NextGolfToggleHotkey("NONE"));
    }

    // -------------------------------------------------------------------------
    // #142: NCrystalSphereScreen shape discriminator distinguishes cell/tool/proceed steps
    // -------------------------------------------------------------------------

    [Fact]
    public void CrystalSphereShapeDiscriminator_ChangesOnCellClickToolAndProceed_RepeatsWhenFrozen()
    {
        string d0 = DevLifecycleAndTelemetryHelper.BuildCrystalSphereShapeDiscriminator(
            divinationsLeft: 3, isFinished: false, tool: "Big", width: 11, height: 11,
            proceedEnabled: false, hiddenCoords: new[] { "0,0", "1,0", "2,0" });
        string d0Repeat = DevLifecycleAndTelemetryHelper.BuildCrystalSphereShapeDiscriminator(
            divinationsLeft: 3, isFinished: false, tool: "Big", width: 11, height: 11,
            proceedEnabled: false, hiddenCoords: new[] { "2,0", "0,0", "1,0" });
        string dAfterCell = DevLifecycleAndTelemetryHelper.BuildCrystalSphereShapeDiscriminator(
            divinationsLeft: 2, isFinished: false, tool: "Big", width: 11, height: 11,
            proceedEnabled: false, hiddenCoords: new[] { "1,0", "2,0" });
        string dAfterTool = DevLifecycleAndTelemetryHelper.BuildCrystalSphereShapeDiscriminator(
            divinationsLeft: 2, isFinished: false, tool: "Small", width: 11, height: 11,
            proceedEnabled: false, hiddenCoords: new[] { "1,0", "2,0" });
        string dProceed = DevLifecycleAndTelemetryHelper.BuildCrystalSphereShapeDiscriminator(
            divinationsLeft: 0, isFinished: true, tool: "Small", width: 11, height: 11,
            proceedEnabled: true, hiddenCoords: new[] { "1,0", "2,0" });

        Assert.Equal(d0, d0Repeat);
        Assert.NotEqual(d0, dAfterCell);
        Assert.NotEqual(dAfterCell, dAfterTool);
        Assert.NotEqual(dAfterTool, dProceed);
    }
}
