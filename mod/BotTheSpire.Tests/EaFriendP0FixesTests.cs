using System;
using System.IO;
using BotTheSpire.Tutor;
using BotTheSpire.Ui;
using Xunit;

namespace BotTheSpire.Tests;

/// <summary>
/// Unit tests for the 3 EA friend-playtest P0/P1 fixes:
///   1. End-Game Recap / Film Room persistent reopen button + safe modal clearance (<see cref="EndGameRecapReopenHelper"/>).
///   2. Loot Screen (<c>NRewardsScreen</c>) probability normalization (<see cref="RewardTutorHelper"/>)
///      and instant mid-screen Tutor toggle refresh (<see cref="TutorScreenRefreshHelper"/>).
///   3. Centralized Tactical Sanity Overrides (<see cref="TacticalSanityOverrides"/>):
///      Weak-only cards (Neutralize, Clothesline, Sucker Punch, Crippling Cloud, Intimidate) NEVER yield
///      AI attacks, true damage-amplifying setups (Vulnerable, Mark, Lock-On, Artifact strip, Block-strip,
///      party Strength/Vigor aura) DO yield, and End-Turn no-op pure-Block forgiveness works through the facade.
/// </summary>
public sealed class EaFriendP0FixesTests
{
    // =========================================================================
    //  FIX #1: End-Game Recap / Film Room Reopen Button & Clearance
    // =========================================================================

    [Fact]
    public void CoopSuperlatives_DismissWhileOnGameOver_ShowsPersistentReopenButtonAndCanReopenRepeatedly()
    {
        var state = new EndGameRecapReopenHelper();

        state.OnShowSuperlatives();
        Assert.True(state.IsModalShowing);
        Assert.False(state.ShouldShowReopenButton);
        Assert.Equal("🏆 Reopen Recap / Film Room", state.ReopenButtonLabel);

        // Dismiss while still on NGameOverScreen -> reopen button appears!
        bool showReopen = state.OnDismiss(inGameOver: true);
        Assert.True(showReopen);
        Assert.False(state.IsModalShowing);
        Assert.True(state.ShouldShowReopenButton);

        // Reopen and dismiss a second time -> still works!
        state.OnShowSuperlatives();
        Assert.True(state.IsModalShowing);
        Assert.False(state.ShouldShowReopenButton);
        Assert.True(state.OnDismiss(inGameOver: true));
        Assert.True(state.ShouldShowReopenButton);

        // Tick while still on Game Over keeps the button alive even if runInProgress is false
        Assert.False(state.ShouldAutoClearOnTick(inGameOver: true, runInProgress: false, onMainMenu: false));
        Assert.True(state.ShouldShowReopenButton);

        // Leaving Game Over (returning to Main Menu) clears modal & reopen button cleanly
        Assert.True(state.ShouldAutoClearOnTick(inGameOver: false, runInProgress: false, onMainMenu: true));
        Assert.False(state.ShouldShowReopenButton);
        Assert.False(state.ReopenEnabled);
    }

    [Fact]
    public void SoloFilmRoom_UsesSoloLabelAndClearsWhenLeavingGameOver()
    {
        var state = new EndGameRecapReopenHelper();
        state.OnShowSoloFilmRoomButton();
        Assert.True(state.ShouldShowReopenButton);
        Assert.Equal("🎬 Film Room & Fumble Cards", state.ReopenButtonLabel);

        state.OnShowFilmRoom(isManualPreview: false);
        Assert.True(state.IsModalShowing);
        Assert.False(state.ShouldShowReopenButton);

        Assert.True(state.OnDismiss(inGameOver: true));
        Assert.True(state.ShouldShowReopenButton);

        Assert.True(state.ShouldAutoClearOnTick(inGameOver: false, runInProgress: false, onMainMenu: false));
        Assert.False(state.ShouldShowReopenButton);
    }

    [Fact]
    public void ManualFilmRoomPreview_DoesNotAutoClearOrLeaveStaleReopenButtonOnMainMenu()
    {
        var state = new EndGameRecapReopenHelper();
        state.OnShowFilmRoom(isManualPreview: true);
        Assert.False(state.ShouldAutoClearOnTick(inGameOver: false, runInProgress: false, onMainMenu: true));
        Assert.False(state.OnDismiss(inGameOver: false));
        Assert.False(state.ShouldShowReopenButton);
    }

    [Theory]
    [InlineData(1920f, 1080f, 808f, 640f, 1.0f)]
    [InlineData(1280f, 800f, 808f, 520f, 1.0f)]
    public void ModalPosition_LeavesBottomClearanceForMainMenuAndContinueButtons(
        float vpW, float vpH, float cardW, float cardH, float scale)
    {
        (float x, float y) = EndGameRecapReopenHelper.ComputeModalPosition(vpW, vpH, cardW, cardH, scale);
        Assert.True(x >= 16f && x + cardW <= vpW - 16f);
        Assert.True(y >= 14f);
        Assert.True(vpH - (y + cardH) >= 92f, $"Bottom clearance too small: {vpH - (y + cardH)}px");
    }

    [Fact]
    public void ReopenButtonPosition_StaysInTopRightSafeZone()
    {
        (float x, float y) = EndGameRecapReopenHelper.ComputeReopenButtonPosition(1920f, 1080f, 286f, 38f, safeTopY: 64f, uiScale: 1.0f);
        Assert.True(x > 1500f && x + 286f <= 1920f - 16f);
        Assert.True(y >= 64f && y < 200f);
    }

    [Fact]
    public void SuperlativesAndFilmRoomTabs_SwitchBidirectionallyAndStayVisibleWhenSummaryExists()
    {
        var state = new EndGameRecapReopenHelper();

        // Co-op summary open starts on Superlatives with shared tab bar visible
        state.OnShowSuperlatives();
        Assert.Equal(RecapOverlayTab.Superlatives, state.ActiveTab);
        Assert.True(state.ShouldShowTabBar(inGameOver: true));

        // Switch Superlatives -> Film Room -> Superlatives -> Film Room
        Assert.True(state.SwitchTab(RecapOverlayTab.FilmRoom, inGameOver: true));
        Assert.Equal(RecapOverlayTab.FilmRoom, state.ActiveTab);
        Assert.True(state.ShouldShowTabBar(inGameOver: true));

        Assert.True(state.SwitchTab(RecapOverlayTab.Superlatives, inGameOver: true));
        Assert.Equal(RecapOverlayTab.Superlatives, state.ActiveTab);
        Assert.True(state.ShouldShowTabBar(inGameOver: true));

        // Triggering Film Room directly on Game Over (manual preview or quick hotkey) STILL keeps tab bar visible!
        state.OnShowFilmRoom(isManualPreview: true);
        Assert.Equal(RecapOverlayTab.FilmRoom, state.ActiveTab);
        Assert.True(state.ShouldShowTabBar(inGameOver: true));
        Assert.True(state.SwitchTab(RecapOverlayTab.Superlatives, inGameOver: true));
        Assert.Equal(RecapOverlayTab.Superlatives, state.ActiveTab);

        // On Main Menu manual demo preview, stale Co-op Superlatives tab is cleanly hidden
        state.OnShowFilmRoom(isManualPreview: true);
        Assert.False(state.ShouldShowTabBar(inGameOver: false));
        Assert.False(state.SwitchTab(RecapOverlayTab.Superlatives, inGameOver: false));
        Assert.Equal(RecapOverlayTab.FilmRoom, state.ActiveTab);

        // Pure 1P Solo (no Co-op summary) never shows a dead Superlatives tab
        state.OnResetForNewRun();
        state.OnShowSoloFilmRoomButton();
        state.OnShowFilmRoom(isManualPreview: false);
        Assert.False(state.ShouldShowTabBar(inGameOver: true));
        Assert.False(state.SwitchTab(RecapOverlayTab.Superlatives, inGameOver: true));
        Assert.Equal(RecapOverlayTab.FilmRoom, state.ActiveTab);
    }

    [Theory]
    [InlineData(1280f, 720f, 1.19f, 608f)]   // Defeat Continue high on 720p (112px from bottom)
    [InlineData(1280f, 800f, 1.19f, 668f)]   // Defeat Continue on 800p (132px from bottom)
    [InlineData(1920f, 1080f, 1.40f, 904f)]  // Defeat Continue on 1080p Auto (176px from bottom)
    [InlineData(2560f, 1440f, 1.61f, 1218f)] // Defeat Continue on 1440p Auto (222px from bottom)
    [InlineData(1920f, 1080f, 2.10f, 904f)]  // Extreme 1.50x user scale override on 1080p
    public void DefeatModalClearance_GuaranteesAtLeast16PxAboveLiveContinueButton(
        float vpW, float vpH, float scale, float continueTopY)
    {
        float reserve = EndGameRecapReopenHelper.ComputeBottomReserve(vpH, scale, continueTopY);
        float floorExpected = MathF.Ceiling(Math.Max(112f, 112f * scale));
        Assert.True(reserve >= floorExpected, $"reserve={reserve} < floor={floorExpected}");

        foreach (bool expanded in new[] { false, true })
        {
            foreach (bool onSuperlatives in new[] { false, true })
            {
                OverlayGraphBudget budget = InteractiveWinGraphMath.ComputeOverlayLayoutBudget(
                    vpW, vpH, scale, expanded, onSuperlatives, gameOverButtonsTopY: continueTopY);
                float maxCardH = budget.ModalMaxHeight;
                (float _, float y) = EndGameRecapReopenHelper.ComputeModalPosition(
                    vpW, vpH, budget.ModalWidth, maxCardH, scale, gameOverButtonsTopY: continueTopY);
                float gapAboveContinue = continueTopY - (y + maxCardH);
                Assert.True(
                    gapAboveContinue >= 16f,
                    $"vp={vpW}x{vpH} s={scale} expanded={expanded} sup={onSuperlatives}: gap={gapAboveContinue:0.0}px < 16px");
            }
        }

        // Frame-1 bogus topY=0 never explodes bottom reserve past 45% of viewport
        float saneReserve = EndGameRecapReopenHelper.ComputeBottomReserve(vpH, scale, gameOverButtonsTopY: 0f);
        Assert.Equal(floorExpected, saneReserve);
    }

    [Theory]
    [InlineData(1280f, 720f, 1.19f, 892f, 64f, 376f, 44f)]    // Collapsed Deck tab ribbon on 720p
    [InlineData(1280f, 800f, 1.19f, 892f, 68f, 376f, 46f)]    // Collapsed Deck tab ribbon on 800p (Shot #3)
    [InlineData(1920f, 1080f, 1.40f, 1450f, 76f, 450f, 52f)]  // Collapsed Deck tab ribbon on 1080p
    [InlineData(1920f, 1080f, 1.40f, 1450f, 76f, 450f, 520f)] // Tall expanded Deck on 1080p
    [InlineData(1280f, 720f, 1.19f, 880f, 64f, 384f, 560f)]   // Very tall expanded Deck on 720p (parks left!)
    public void ReopenButtonPosition_HasZeroOverlapWithOpenControlDeck(
        float vpW, float vpH, float scale, float deckX, float deckY, float deckW, float deckH)
    {
        var deck = new UiRectBounds(deckX, deckY, deckW, deckH);
        const float btnW = 286f;
        const float btnH = 38f;
        float safeTop = deckY;
        float continueTopY = vpH - 130f;

        (float x, float y) = EndGameRecapReopenHelper.ComputeReopenButtonPosition(
            vpW, vpH, btnW, btnH, safeTop, scale, deckRect: deck, gameOverButtonsTopY: continueTopY);
        var btn = new UiRectBounds(x, y, btnW, btnH);

        Assert.Equal(0f, btn.OverlapArea(deck));
        Assert.True(x >= 16f && btn.Right <= vpW - 16f, $"Button X out of viewport: [{x}, {btn.Right}]");
        Assert.True(y >= 16f && btn.Bottom <= continueTopY - 16f, $"Button Y collides with bottom bar: bottom={btn.Bottom}, continueTop={continueTopY}");
    }

    // =========================================================================
    //  FIX #2A: Loot Screen (NRewardsScreen) Live Tutor Badges
    // =========================================================================

    [Fact]
    public void RewardProbs_ZeroesProceedWhileClaimableLootExists_AndRenormalizesModelMass()
    {
        var kinds = new[]
        {
            RewardItemKind.Gold,
            RewardItemKind.Potion,
            RewardItemKind.Relic,
            RewardItemKind.CardReward,
            RewardItemKind.Proceed,
        };
        float[] modelProbs = { 0.15f, 0.10f, 0.25f, 0.10f, 0.40f };
        float[] outProbs = new float[kinds.Length];

        int positive = TacticalSanityOverrides.NormalizeRewardProbs(kinds, modelProbs, outProbs);
        Assert.Equal(4, positive);
        Assert.Equal(0f, outProbs[4]); // Proceed MUST be 0 while free loot exists!
        Assert.InRange(outProbs[0] + outProbs[1] + outProbs[2] + outProbs[3], 0.999f, 1.001f);
        Assert.True(outProbs[2] > outProbs[0]); // Relic (0.25/0.60) > Gold (0.15/0.60)
    }

    [Fact]
    public void RewardProbs_ModelPuts100PctOnProceed_FallsBackToClaimableLootOrder()
    {
        var kinds = new[] { RewardItemKind.Gold, RewardItemKind.Relic, RewardItemKind.Potion, RewardItemKind.CardReward, RewardItemKind.Proceed };
        float[] badModel = { 0f, 0f, 0f, 0f, 1.0f };
        float[] outProbs = new float[kinds.Length];

        int positive = TacticalSanityOverrides.NormalizeRewardProbs(kinds, badModel, outProbs);
        Assert.Equal(4, positive);
        Assert.Equal(0f, outProbs[4]);
        Assert.True(outProbs[1] > outProbs[0]); // Relic > Gold
        Assert.True(outProbs[0] > outProbs[2]); // Gold > Potion
        Assert.True(outProbs[2] > outProbs[3]); // Potion > CardReward
    }

    [Fact]
    public void RewardProbs_NoClaimableLootLeft_HighlightsProceedAt100Pct()
    {
        var kinds = new[] { RewardItemKind.Proceed };
        float[] outProbs = new float[1];

        int positive = TacticalSanityOverrides.NormalizeRewardProbs(kinds, null, outProbs);
        Assert.Equal(1, positive);
        Assert.Equal(1f, outProbs[0]);
    }

    // =========================================================================
    //  FIX #2B: Instant Mid-Screen Tutor Toggle Refresh
    // =========================================================================

    [Fact]
    public void TutorToggleRefresh_OffToOn_ForcesImmediatePollAndResyncEvenWithSameBoardSig()
    {
        Assert.True(TutorScreenRefreshHelper.ShouldForceImmediateRefresh(
            prevTutorEnabled: false, nextTutorEnabled: true,
            prevGolfMode: false, nextGolfMode: false,
            prevShowBadges: true, nextShowBadges: true));

        // Even if lastPollMs was 1ms ago (well under 160ms), forceImmediateRefresh bypasses throttle!
        Assert.True(TutorScreenRefreshHelper.ShouldAllowPoll(lastPollMs: 1000UL, nowMs: 1001UL, intervalMs: 160UL, forceImmediateRefresh: true));
        Assert.False(TutorScreenRefreshHelper.ShouldAllowPoll(lastPollMs: 1000UL, nowMs: 1050UL, intervalMs: 160UL, forceImmediateRefresh: false));
        Assert.True(TutorScreenRefreshHelper.ShouldAllowPoll(lastPollMs: 0UL, nowMs: 10UL, intervalMs: 160UL, forceImmediateRefresh: false));

        // Even when BoardSig is unchanged and cache exists, forceImmediateRefresh triggers immediate resync!
        Assert.True(TutorScreenRefreshHelper.ShouldResyncSameSig(
            forceImmediateRefresh: true,
            hasMatchingCachedEval: true,
            overlayShowingMatchingSnapshot: true));
    }

    [Fact]
    public void TutorToggleRefresh_GolfToLive_AndBadgesOffToOn_ForceImmediateRefresh()
    {
        Assert.True(TutorScreenRefreshHelper.ShouldForceImmediateRefresh(
            prevTutorEnabled: true, nextTutorEnabled: true,
            prevGolfMode: true, nextGolfMode: false,
            prevShowBadges: true, nextShowBadges: true));

        Assert.True(TutorScreenRefreshHelper.ShouldForceImmediateRefresh(
            prevTutorEnabled: true, nextTutorEnabled: true,
            prevGolfMode: false, nextGolfMode: false,
            prevShowBadges: false, nextShowBadges: true));

        Assert.False(TutorScreenRefreshHelper.ShouldForceImmediateRefresh(
            prevTutorEnabled: true, nextTutorEnabled: false,
            prevGolfMode: false, nextGolfMode: false,
            prevShowBadges: true, nextShowBadges: true));

        Assert.False(TutorScreenRefreshHelper.ShouldForceImmediateRefresh(
            prevTutorEnabled: true, nextTutorEnabled: true,
            prevGolfMode: false, nextGolfMode: true,
            prevShowBadges: true, nextShowBadges: true));
    }

    // =========================================================================
    //  FIX #3: Centralized TacticalSanityOverrides (Neutralize/Weak + No-Op EndTurn)
    // =========================================================================

    [Theory]
    [InlineData("NEUTRALIZE", "AnyEnemy", new[] { "Damage", "Weak" }, "deal 3 damage. apply 1 weak.")]
    [InlineData("CLOTHESLINE", "AnyEnemy", new[] { "Damage", "Weak" }, "deal 12 damage. apply 2 weak.")]
    [InlineData("SUCKER_PUNCH", "AnyEnemy", new[] { "Damage", "Weak" }, "deal 7 damage. apply 1 weak.")]
    [InlineData("CRIPPLING_CLOUD", "AllEnemies", new[] { "Poison", "Weak" }, "apply 4 poison and 2 weak to all enemies.")]
    [InlineData("INTIMIDATE", "AllEnemies", new[] { "Weak" }, "apply 1 weak to all enemies.")]
    [InlineData("BLIND", "AnyEnemy", new[] { "Weak" }, "apply 2 weak.")]
    [InlineData("GO_FOR_THE_EYES", "AnyEnemy", new[] { "Damage", "Weak" }, "deal 3 damage. if the enemy intends to attack, apply 1 weak.")]
    [InlineData("DEADLY_POISON", "AnyEnemy", new[] { "Poison" }, "apply 5 poison.")]
    [InlineData("DISARM", "AnyEnemy", new[] { "StrengthLoss" }, "enemy loses 2 strength.")]
    [InlineData("TRIPLE_SLASH", "AnyEnemy", new[] { "Damage" }, "deal 4 damage 3 times.")]
    public void WeakOnlyOrNonAmplifyingCards_NeverYieldAiAttack_WhenNoArtifact(
        string cardId, string targetType, string[] vars, string desc)
    {
        var facts = new AttackSetupCardFacts
        {
            CardId = cardId,
            TargetType = targetType,
            DynamicVarKeys = vars,
            DescriptionLower = desc,
            EnemyHasArtifact = false,
        };
        Assert.False(TacticalSanityOverrides.IsTrueAttackSetupCard(in facts, out string reason),
            $"{cardId} should NOT yield AI attacks (got reason={reason})");
    }

    [Theory]
    [InlineData("BASH", "AnyEnemy", new[] { "Damage", "Vulnerable" }, "deal 8 damage. apply 2 vulnerable.")]
    [InlineData("TERROR", "AnyEnemy", new[] { "Vulnerable" }, "apply 99 vulnerable.")]
    [InlineData("BEAM_CELL", "AnyEnemy", new[] { "Damage", "Vulnerable" }, "deal 3 damage. apply 1 vulnerable.")]
    [InlineData("TRIP", "AnyEnemy", new[] { "Vulnerable" }, "apply 2 vulnerable.")]
    [InlineData("SHOCKWAVE", "AllEnemies", new[] { "Weak", "Vulnerable" }, "apply 3 weak and 3 vulnerable to all enemies.")]
    [InlineData("UPPERCUT", "AnyEnemy", new[] { "Damage", "Weak", "Vulnerable" }, "deal 13 damage. apply 1 weak. apply 1 vulnerable.")]
    [InlineData("BULLSEYE", "AnyEnemy", new[] { "Damage", "LockOn" }, "deal 8 damage. apply 2 lock-on.")]
    [InlineData("CUSTOM_MARK", "AnyEnemy", new[] { "Mark" }, "apply 8 mark.")]
    [InlineData("MELTER", "AnyEnemy", new[] { "Damage" }, "remove all block from the enemy. deal 10 damage.")]
    [InlineData("TALK_TO_THE_HAND", "AnyEnemy", new[] { "Damage", "Block" }, "deal 5 damage. whenever you attack this enemy, gain 2 block.")]
    [InlineData("RALLY_CRY", "Self", new[] { "Strength" }, "all allies gain 2 strength.")]
    public void TrueDamageAmplifyingSetupCards_DoYieldAiAttack(
        string cardId, string targetType, string[] vars, string desc)
    {
        var facts = new AttackSetupCardFacts
        {
            CardId = cardId,
            TargetType = targetType,
            DynamicVarKeys = vars,
            DescriptionLower = desc,
            EnemyHasArtifact = false,
        };
        Assert.True(TacticalSanityOverrides.IsTrueAttackSetupCard(in facts, out string reason),
            $"{cardId} SHOULD yield AI attacks (got reason={reason})");
    }

    [Fact]
    public void Neutralize_WhenEnemyHasArtifact_YieldsToStripArtifact()
    {
        var facts = new AttackSetupCardFacts
        {
            CardId = "NEUTRALIZE",
            TargetType = "AnyEnemy",
            DynamicVarKeys = new[] { "Damage", "Weak" },
            DescriptionLower = "deal 3 damage. apply 1 weak.",
            EnemyHasArtifact = true,
        };
        Assert.True(TacticalSanityOverrides.IsTrueAttackSetupCard(in facts, out string reason));
        Assert.Equal("strip_artifact", reason);
    }

    [Fact]
    public void TacticalSanityOverrides_UnifiedNoOpEndTurnFacade_ForgivesUselessDefend()
    {
        var moves = new[]
        {
            new NoOpEndTurnMove
            {
                Row = 0,
                Probability = 0.72f,
                Label = "Defend",
                Kind = NoOpEndTurnMoveKind.PlayCard,
                CardId = "DEFEND_IRONCLAD",
                CardType = "Skill",
                TargetType = "Self",
                DynamicVarKeys = new[] { "Block" },
            },
            new NoOpEndTurnMove
            {
                Row = 1,
                Probability = 0.28f,
                Label = "End Turn",
                Kind = NoOpEndTurnMoveKind.EndTurn,
            },
        };
        var board = new NoOpEndTurnBoard
        {
            IncomingAttackDamage = 0,
            PlayerBlock = 0,
        };

        NoOpEndTurnDecision decision = TacticalSanityOverrides.EvaluateNoOpEndTurn(moves, board);
        Assert.True(decision.IsForgiven);

        var input = new TutorGolfGradeInput
        {
            ChoseGmTop = false,
            ChosenProb = 0.28f,
            BestProb = 0.72f,
            DeltaPwinPp = 2.0f,
            ChosenLabel = "End Turn",
            GmLabel = "Defend",
        };
        TutorGolfGradeInput mapped = TacticalSanityOverrides.ApplyEndTurnForgiveness(input, decision);
        Assert.True(mapped.ChoseGmTop);
        Assert.Equal(0f, mapped.DeltaPwinPp);
        Assert.Contains("Free skip", TacticalSanityOverrides.BuildEndTurnForgiveExplanation(decision, board), StringComparison.Ordinal);
        Assert.Contains("Forgave End Turn", TacticalSanityOverrides.FormatEndTurnForgiveLogLine(decision, board, "Golf"), StringComparison.Ordinal);
    }

    [Fact]
    public void NewPureFiles_AreGameFreeAndAvoidPolicyGateScopeStateSuffixes()
    {
        string[] files =
        {
            Path.Combine("mod", "BotTheSpire", "src", "Tutor", "TacticalSanityOverrides.Pure.cs"),
            Path.Combine("mod", "BotTheSpire", "src", "Tutor", "RewardTutorHelper.Pure.cs"),
            Path.Combine("mod", "BotTheSpire", "src", "Tutor", "TutorScreenRefreshHelper.Pure.cs"),
            Path.Combine("mod", "BotTheSpire", "src", "Ui", "EndGameRecapReopenHelper.Pure.cs"),
        };

        string root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "mod", "BotTheSpire", "BotTheSpire.csproj")))
        {
            string? parent = Directory.GetParent(root)?.FullName;
            Assert.False(string.IsNullOrEmpty(parent), "Could not locate repo root.");
            root = parent!;
        }

        foreach (string rel in files)
        {
            string full = Path.Combine(root, rel);
            Assert.True(File.Exists(full), $"Missing {rel}");
            string name = Path.GetFileName(full);
            Assert.DoesNotContain("Policy.cs", name, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Gate.cs", name, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ScopeState.cs", name, StringComparison.OrdinalIgnoreCase);
            string src = File.ReadAllText(full);
            Assert.DoesNotContain("using Godot", src, StringComparison.Ordinal);
            Assert.DoesNotContain("using MegaCrit", src, StringComparison.Ordinal);
        }
    }
}
