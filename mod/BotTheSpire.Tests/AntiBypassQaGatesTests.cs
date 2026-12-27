using System;
using System.Collections.Generic;
using System.Linq;
using BotTheSpire.Driver;
using BotTheSpire.Protocol;
using BotTheSpire.Tutor;
using BotTheSpire.Ui;
using Xunit;

namespace BotTheSpire.Tests;

/// <summary>
/// Permanent Anti-Bypass QA Gates (Post-Mortem Commitments):
/// Guarantees that the 4 classes of friend-playtest misses can NEVER silently regress again:
///   1. SpireNet ↔ Tutor Enum-Completeness Contract (DecisionKind, CardSelectKind, EvalSurface, TutorDecisionKind)
///   2. Full HUD Toggle Round-Trip Contract (ON -&gt; OFF -&gt; ON in Solo, Co-op, &amp; Main Menu return)
///   3. Desktop &amp; Steam Deck Comms + Input Focus Matrix (1920x1080, 2560x1440, 1280x800)
///   4. Wait (ManualHold) Endurance Contract (120,000ms + multi-card human plays without premature expiry)
///   5. Direct Chat Zero-Dead-Air Contract (greetings, questions, praise, insults, interrogation-no-episode × all personalities)
/// </summary>
public sealed class AntiBypassQaGatesTests
{
    private static readonly string[] AllPersonalities =
    {
        "Balanced",
        "HypeMan",
        "Tryhard",
        "Gremlin",
        "Stoic",
        "Clown",
    };

    // =========================================================================
    //  GATE 1: SpireNet ↔ Tutor Enum-Completeness Contract
    // =========================================================================

    [Fact]
    public void EverySpireNetDecisionKind_IsExplicitlyHandledOrExemptWithReason()
    {
        DecisionKind[] allKinds = Enum.GetValues<DecisionKind>();
        Assert.NotEmpty(allKinds);

        foreach (DecisionKind kind in allKinds)
        {
            bool isHandled = TutorDecisionCoverage.HandledDecisions.TryGetValue(kind, out DecisionCoverageEntry? entry);
            bool isExempt = TutorDecisionCoverage.ExemptDecisions.TryGetValue(kind, out ExemptWithReason? exempt);

            // Must be in EXACTLY ONE of HandledDecisions or ExemptDecisions (never neither, never both!)
            Assert.True(
                isHandled ^ isExempt,
                $"SpireNet DecisionKind.{kind} ({(int)kind}) must be EITHER explicitly wired in " +
                $"TutorDecisionCoverage.HandledDecisions OR explicitly listed in ExemptDecisions with a reason " +
                $"(handled={isHandled}, exempt={isExempt}).");

            if (isHandled)
            {
                Assert.NotNull(entry);
                Assert.Equal(kind, entry!.Decision);
                Assert.NotEqual(EvalSurface.None, entry.Surface);
                Assert.NotEmpty(entry.TutorKinds);
                Assert.False(
                    string.IsNullOrWhiteSpace(entry.HandlerNote),
                    $"Handled DecisionKind.{kind} must document its TutorWhatIfController handler.");
                Assert.Equal(entry.Surface, TutorDecisionCoverage.ResolveEvalSurface(kind));
            }
            else
            {
                Assert.NotNull(exempt);
                Assert.False(
                    string.IsNullOrWhiteSpace(exempt!.Reason) || exempt.Reason.Trim().Length < 15,
                    $"Exempt DecisionKind.{kind} must carry a substantive documented reason.");
                Assert.Equal(EvalSurface.None, TutorDecisionCoverage.ResolveEvalSurface(kind));
            }
        }

        // Regression guard: Bundle (Surface 9, NChooseABundleSelectionScreen) MUST stay wired, never exempted!
        Assert.True(TutorDecisionCoverage.HandledDecisions.ContainsKey(DecisionKind.Bundle));
        Assert.Equal(EvalSurface.Bundle, TutorDecisionCoverage.ResolveEvalSurface(DecisionKind.Bundle));
        Assert.Contains(TutorDecisionKind.Bundle, TutorDecisionCoverage.HandledDecisions[DecisionKind.Bundle].TutorKinds);
    }

    [Fact]
    public void EverySpireNetCardSelectKind_IsExplicitlyHandledOrExemptWithReason()
    {
        CardSelectKind[] allSubKinds = Enum.GetValues<CardSelectKind>();
        Assert.NotEmpty(allSubKinds);

        foreach (CardSelectKind subKind in allSubKinds)
        {
            bool isHandled = TutorDecisionCoverage.HandledCardSelectKinds.TryGetValue(subKind, out string? label);
            bool isExempt = TutorDecisionCoverage.ExemptCardSelectKinds.TryGetValue(subKind, out ExemptWithReason? exempt);

            Assert.True(
                isHandled ^ isExempt,
                $"SpireNet CardSelectKind.{subKind} ({(int)subKind}) must be EITHER in " +
                $"HandledCardSelectKinds OR ExemptCardSelectKinds (handled={isHandled}, exempt={isExempt}).");

            if (isHandled)
            {
                Assert.False(string.IsNullOrWhiteSpace(label));
                Assert.Equal(label, TutorDecisionCoverage.FormatCardSelectKindName(subKind));
            }
            else
            {
                Assert.NotNull(exempt);
                Assert.False(string.IsNullOrWhiteSpace(exempt!.Reason));
            }
        }

        // All 12 active CardSelect sub-kinds must be handled
        Assert.Equal(12, TutorDecisionCoverage.HandledCardSelectKinds.Count);
        Assert.True(TutorDecisionCoverage.ExemptCardSelectKinds.ContainsKey(CardSelectKind.Unknown));
    }

    [Fact]
    public void EveryEvalSurfaceAndTutorDecisionKind_HasFullBidirectionalCoverageAndExplanation()
    {
        // 1. Every non-None EvalSurface must be mapped from a handled DecisionKind
        HashSet<EvalSurface> coveredSurfaces = TutorDecisionCoverage.HandledDecisions.Values
            .Select(e => e.Surface)
            .ToHashSet();

        foreach (EvalSurface surface in Enum.GetValues<EvalSurface>())
        {
            if (surface == EvalSurface.None) continue;
            Assert.Contains(surface, coveredSurfaces);
        }

        // 2. Every TutorDecisionKind must be referenced by at least one handled DecisionKind
        HashSet<TutorDecisionKind> coveredTutorKinds = TutorDecisionCoverage.HandledDecisions.Values
            .SelectMany(e => e.TutorKinds)
            .ToHashSet();

        foreach (TutorDecisionKind tutorKind in Enum.GetValues<TutorDecisionKind>())
        {
            Assert.Contains(tutorKind, coveredTutorKinds);

            // 3. Every TutorDecisionKind must produce a non-empty, non-boilerplate explanation
            var ctx = new TutorCritiqueContext
            {
                Kind = tutorKind,
                Act = 1,
                Floor = 4,
                RoundNumber = 1,
                PlayerHp = 62,
                PlayerMaxHp = 80,
                PlayerBlock = 0,
                PlayerEnergy = 3,
                IncomingDamage = 12,
                UnblockedIncomingDamage = 12,
                AliveEnemies = 1,
                HumanActionLabel = "Option A",
                GmActionLabel = "Option B",
                ThirdActionLabel = "Option C",
                HumanProb = 0.14f,
                GmProb = 0.72f,
                ThirdProb = 0.14f,
                HasLogitGap = true,
                LogitGap = 1.8f,
                EstimatedPwinDropPct = 4.2f,
                CalibratedPwin = 0.71f,
                HumanCardTitle = "Strike",
                GmCardTitle = "Bash",
                GmCardCost = 2,
                GmTargetName = "Jaw Worm",
                GmTargetHp = 40,
                CardSelectKindName = "Smith Upgrade",
                HumanBundleCardsSummary = "Strike + Defend + Pommel Strike",
                GmBundleCardsSummary = "Shrug It Off + Bash + Offering",
                HumanBundleCardCount = 3,
                GmBundleCardCount = 3,
                PlayerGold = 150,
                HumanItemCost = 75,
                GmItemCost = 90,
                DeckSize = 12,
                UpgradableCardCount = 6,
            };

            string deep = LocalTacticalExplainer.ExplainDeepParagraph(ctx);
            Assert.False(
                string.IsNullOrWhiteSpace(deep) || deep.Trim().Length < 80,
                $"TutorDecisionKind.{tutorKind} deep explanation too short: '{deep}'");
            Assert.False(
                LocalTacticalExplainer.IsHollowBoilerplate(deep),
                $"TutorDecisionKind.{tutorKind} fell back to hollow boilerplate: '{deep}'");

            string hover = LocalTacticalExplainer.ExplainHover(ctx, HoverWhisperTier.GmPick);
            Assert.False(
                string.IsNullOrWhiteSpace(hover),
                $"TutorDecisionKind.{tutorKind} hover whisper was empty.");
        }
    }

    // =========================================================================
    //  GATE 2: Full HUD Toggle Round-Trip Contract (ON -> OFF -> ON)
    // =========================================================================

    [Fact]
    public void SoloSpireDojo_OnOffOnToggleRoundTrip_NeverStrandsPlayerAndResetsAtMainMenu()
    {
        var scope = new TutorScopeState();
        const bool globalTutor = false; // Player kept Global Tutor OFF; launched via Spire Dojo

        // Embark Spire Dojo 1P Solo -> Tutor effectively ON, sticky latch armed, bar visible
        scope.StagePendingDojoTutor();
        bool isDojo = scope.OnRunStarted(runSeed: "DOJO_ROUNDTRIP_99", persistedDojoSeed: null, isSoloRun: true);
        Assert.True(isDojo);
        Assert.True(scope.IsEffectivelyEnabled(globalTutor));
        Assert.True(scope.WasTutorActiveInCurrentRun);
        Assert.True(TutorBarVisibility.ShouldShowSoloTutorPill(
            inRun: true,
            statusPillVisible: false,
            tutorEffectivelyEnabled: scope.IsEffectivelyEnabled(globalTutor),
            tutorWasActiveThisRun: scope.WasTutorActiveInCurrentRun));
        Assert.Equal("🎓 Tutor: ON", TutorBarVisibility.FormatSoloTutorToggleLabel(scope.IsEffectivelyEnabled(globalTutor)));

        // Toggle 1: ON -> OFF mid-run -> bar MUST remain visible in muted OFF state!
        scope.SetRunTutorOverride(false);
        Assert.False(scope.IsEffectivelyEnabled(globalTutor));
        Assert.True(scope.WasTutorActiveInCurrentRun);
        Assert.True(TutorBarVisibility.ShouldShowSoloTutorPill(
            inRun: true,
            statusPillVisible: false,
            tutorEffectivelyEnabled: scope.IsEffectivelyEnabled(globalTutor),
            tutorWasActiveThisRun: scope.WasTutorActiveInCurrentRun));
        Assert.Equal("🎓 Tutor: OFF", TutorBarVisibility.FormatSoloTutorToggleLabel(scope.IsEffectivelyEnabled(globalTutor)));

        // Toggle 2: OFF -> ON mid-run -> Tutor restores cleanly, bar stays visible!
        scope.SetRunTutorOverride(true);
        Assert.True(scope.IsEffectivelyEnabled(globalTutor));
        Assert.True(scope.WasTutorActiveInCurrentRun);
        Assert.True(TutorBarVisibility.ShouldShowSoloTutorPill(
            inRun: true,
            statusPillVisible: false,
            tutorEffectivelyEnabled: scope.IsEffectivelyEnabled(globalTutor),
            tutorWasActiveThisRun: scope.WasTutorActiveInCurrentRun));
        Assert.Equal("🎓 Tutor: ON", TutorBarVisibility.FormatSoloTutorToggleLabel(scope.IsEffectivelyEnabled(globalTutor)));

        // Toggle 3: Second ON -> OFF -> ON cycle still holds invariant
        scope.SetRunTutorOverride(false);
        Assert.True(TutorBarVisibility.ShouldShowSoloTutorPill(true, false, false, scope.WasTutorActiveInCurrentRun));
        scope.SetRunTutorOverride(true);
        Assert.True(TutorBarVisibility.ShouldShowSoloTutorPill(true, false, true, scope.WasTutorActiveInCurrentRun));

        // Return to Main Menu -> clears run override & sticky latch
        scope.OnReturnedToMainMenu();
        Assert.False(scope.IsEffectivelyEnabled(globalTutor));
        Assert.False(scope.WasTutorActiveInCurrentRun);
        Assert.False(TutorBarVisibility.ShouldShowSoloTutorPill(
            inRun: false,
            statusPillVisible: false,
            tutorEffectivelyEnabled: scope.IsEffectivelyEnabled(globalTutor),
            tutorWasActiveThisRun: scope.WasTutorActiveInCurrentRun));

        // Next run is a fresh vanilla 1P Solo run (global=false, non-matching seed) -> Tutor stays OFF,
        // while the slim Solo Command Center bar stays reachable (#135)!
        bool isNextDojo = scope.OnRunStarted(runSeed: "VANILLA_SEED_01", persistedDojoSeed: "DOJO_ROUNDTRIP_99", isSoloRun: true);
        Assert.False(isNextDojo);
        Assert.False(scope.WasTutorActiveInCurrentRun);
        Assert.False(scope.IsEffectivelyEnabled(globalTutor));
        Assert.True(TutorBarVisibility.ShouldShowSoloTutorPill(
            inRun: true,
            statusPillVisible: false,
            tutorEffectivelyEnabled: scope.IsEffectivelyEnabled(globalTutor),
            tutorWasActiveThisRun: scope.WasTutorActiveInCurrentRun));
    }

    [Fact]
    public void SoloGlobalAndCoopHud_OnOffOnToggleRoundTrip_PreservesVisibilityAndScopeIsolation()
    {
        // A. Pure 1P Solo with Global Tutor ON -> ON -> OFF -> ON keeps Solo pill docked
        var soloScope = new TutorScopeState();
        const bool globalOn = true;
        soloScope.OnRunStarted(runSeed: "SOLO_GLOBAL", persistedDojoSeed: null, isSoloRun: true);
        soloScope.MarkTutorActiveInCurrentRun();

        Assert.True(TutorBarVisibility.ShouldShowSoloTutorPill(true, false, soloScope.IsEffectivelyEnabled(globalOn), soloScope.WasTutorActiveInCurrentRun));
        soloScope.SetRunTutorOverride(false);
        Assert.False(soloScope.IsEffectivelyEnabled(globalOn));
        Assert.True(TutorBarVisibility.ShouldShowSoloTutorPill(true, false, soloScope.IsEffectivelyEnabled(globalOn), soloScope.WasTutorActiveInCurrentRun));
        Assert.Equal("🎓 Tutor: OFF", TutorBarVisibility.FormatSoloTutorToggleLabel(soloScope.IsEffectivelyEnabled(globalOn)));

        soloScope.SetRunTutorOverride(true);
        Assert.True(soloScope.IsEffectivelyEnabled(globalOn));
        Assert.True(TutorBarVisibility.ShouldShowSoloTutorPill(true, false, soloScope.IsEffectivelyEnabled(globalOn), soloScope.WasTutorActiveInCurrentRun));
        Assert.Equal("🎓 Tutor: ON", TutorBarVisibility.FormatSoloTutorToggleLabel(soloScope.IsEffectivelyEnabled(globalOn)));

        // B. Co-op run (Squad Crest _statusPill.Visible == true) -> ON -> OFF -> ON flips cleanly
        //    and NEVER double-renders _soloTutorPill on top of Squad Crest!
        var coopScope = new TutorScopeState();
        const bool coopGlobal = false;
        coopScope.OnRunStarted(runSeed: "COOP_RUN_1", persistedDojoSeed: null, isSoloRun: false);

        coopScope.SetRunTutorOverride(true);
        Assert.True(coopScope.IsEffectivelyEnabled(coopGlobal));
        Assert.False(TutorBarVisibility.ShouldShowSoloTutorPill(
            inRun: true,
            statusPillVisible: true,
            tutorEffectivelyEnabled: coopScope.IsEffectivelyEnabled(coopGlobal),
            tutorWasActiveThisRun: coopScope.WasTutorActiveInCurrentRun));

        coopScope.SetRunTutorOverride(false);
        Assert.False(coopScope.IsEffectivelyEnabled(coopGlobal));
        Assert.False(TutorBarVisibility.ShouldShowSoloTutorPill(true, true, false, coopScope.WasTutorActiveInCurrentRun));

        coopScope.SetRunTutorOverride(true);
        Assert.True(coopScope.IsEffectivelyEnabled(coopGlobal));
        Assert.False(TutorBarVisibility.ShouldShowSoloTutorPill(true, true, true, coopScope.WasTutorActiveInCurrentRun));

        // Return to Main Menu resets Co-op run override cleanly
        coopScope.OnReturnedToMainMenu();
        Assert.Null(coopScope.RunTutorOverride);
        Assert.False(coopScope.IsEffectivelyEnabled(coopGlobal));
        Assert.False(coopScope.WasTutorActiveInCurrentRun);
    }

    // =========================================================================
    //  GATE 3: Desktop & Steam Deck Comms + Input Focus Matrix
    // =========================================================================

    [Theory]
    [InlineData(1920f, 1080f)] // Standard 1080p Desktop
    [InlineData(2560f, 1440f)] // QHD 1440p Desktop
    [InlineData(1280f, 800f)]  // Steam Deck 16:10
    public void CommsDockAndHotkeys_WorkAcrossAllResolutionsAndFocusOwners(float vpWidth, float vpHeight)
    {
        // 1. Comms Dock MUST be visible on EVERY resolution (Desktop 1080p/1440p + Steam Deck 800p)
        Assert.True(AiCommsInputGate.ShouldShowCommsDock(
            inCoopWithBots: true,
            modalOpen: false,
            chatVisible: false));

        // 2. Comms Dock computed position MUST remain strictly on-screen and above Draw Pile/Energy Orb
        //    across every user UI scale preset (85%..150%)!
        foreach (float scaleOverride in UiScaleMath.Presets)
        {
            float effScale = UiScaleMath.ComputeEffectiveScale(vpHeight, scaleOverride);
            float dockW = UiScaleMath.ScaledPx(204f, effScale);
            float dockH = UiScaleMath.ScaledPx(40f, effScale);
            float safeTopY = Math.Max(78f, vpHeight * 0.068f) + 12f;

            var (x, y) = AiCommsInputGate.ComputeCommsDockPosition(vpWidth, vpHeight, dockW, dockH, safeTopY);

            Assert.True(x >= 0f, $"Dock X negative ({x}) at {vpWidth}x{vpHeight} scale={scaleOverride}");
            Assert.True(x + dockW <= vpWidth, $"Dock right edge ({x + dockW}) clipped at {vpWidth}x{vpHeight} scale={scaleOverride}");
            Assert.True(y >= 110f, $"Dock Y ({y}) overlaps top bar at {vpWidth}x{vpHeight} scale={scaleOverride}");
            Assert.True(y + dockH <= vpHeight - 169f, $"Dock bottom ({y + dockH}) overlaps Draw Pile/Energy at {vpWidth}x{vpHeight} scale={scaleOverride}");
        }

        // 3. Non-text focus owners (STS2 Buttons, combat cards, panels, null) MUST allow Enter & G!
        string?[] nonTextFocusOwners =
        {
            null,
            "",
            "Button",
            "BaseButton",
            "NButton",
            "NEndTurnButton",
            "NHandCardHolder",
            "NCardHolder",
            "TextureButton",
            "CheckButton",
            "PanelContainer",
        };
        foreach (string? focusType in nonTextFocusOwners)
        {
            bool textFocused = AiCommsInputGate.IsTextInputControlTypeName(focusType);
            Assert.False(textFocused, $"Control '{focusType}' must NOT be treated as a text input.");
            // Default OFF flag: Enter MUST be blocked and Talk button hidden, while [G] Wheel stays active!
            Assert.False(AiCommsInputGate.ShouldShowTalkButton(enableFreeChatBox: false));
            Assert.False(AiCommsInputGate.CanOpenChat(
                inCoopWithBots: true,
                modalOpen: false,
                wheelVisible: false,
                chatVisible: false,
                anyTextInputFocused: textFocused,
                nowMs: 10_000UL,
                chatClosedAtMs: 0UL,
                enableFreeChatBox: false));
            // Explicit ON flag: Talk button visible and Enter allowed even when an STS2 Button has focus!
            Assert.True(AiCommsInputGate.ShouldShowTalkButton(enableFreeChatBox: true));
            Assert.True(AiCommsInputGate.CanOpenChat(
                inCoopWithBots: true,
                modalOpen: false,
                wheelVisible: false,
                chatVisible: false,
                anyTextInputFocused: textFocused,
                nowMs: 10_000UL,
                chatClosedAtMs: 0UL,
                enableFreeChatBox: true));
            Assert.True(AiCommsInputGate.CanToggleWheel(
                inCoopWithBots: true,
                modalOpen: false,
                chatVisible: false,
                anyTextInputFocused: textFocused));
        }

        // 4. Active text inputs (LineEdit / TextEdit / CodeEdit) MUST block Enter & G even when flag is ON!
        string[] textFocusOwners = { "LineEdit", "TextEdit", "CodeEdit" };
        foreach (string focusType in textFocusOwners)
        {
            bool textFocused = AiCommsInputGate.IsTextInputControlTypeName(focusType);
            Assert.True(textFocused, $"Control '{focusType}' MUST be treated as a text input.");
            Assert.False(AiCommsInputGate.CanOpenChat(
                inCoopWithBots: true,
                modalOpen: false,
                wheelVisible: false,
                chatVisible: false,
                anyTextInputFocused: textFocused,
                nowMs: 10_000UL,
                chatClosedAtMs: 0UL,
                enableFreeChatBox: true));
            Assert.False(AiCommsInputGate.CanToggleWheel(
                inCoopWithBots: true,
                modalOpen: false,
                chatVisible: false,
                anyTextInputFocused: textFocused));
        }
    }

    // =========================================================================
    //  GATE 4: Wait (ManualHold) Endurance Contract (120,000ms + multi-card plays)
    // =========================================================================

    [Fact]
    public void ManualHold_Endures120SecondsAndMultipleHumanCardPlays_ReleasesOnlyOnExplicitExit()
    {
        const ulong holdStartMs = 50_000UL;
        const ulong enduranceMs = 120_000UL; // 2 full minutes!
        const ulong staleLegacyDeadlineMs = holdStartMs + 12_000UL;

        // Tick across the full 120,000ms window while human plays 6 separate cards (t = 5s, 15s, 30s, 60s, 90s, 115s)
        int humanCardPlays = 0;
        for (ulong elapsed = 0UL; elapsed <= enduranceMs; elapsed += 5_000UL)
        {
            ulong now = holdStartMs + elapsed;
            if (elapsed is 5_000UL or 15_000UL or 30_000UL or 60_000UL or 90_000UL or 115_000UL)
            {
                humanCardPlays++;
            }
            bool humanPlayedCards = humanCardPlays > 0;

            bool released = ManualHoldPolicy.ShouldReleaseHoldOnTick(
                manualHoldRequested: true,
                isTelegraph: false,
                inCombat: true,
                anyHumanStillActing: true,
                humanActedSinceHold: humanPlayedCards,
                nowMs: now,
                holdUntilMs: staleLegacyDeadlineMs);

            bool botsBlocked = ManualHoldPolicy.ShouldBlockAllBotCombatActions(
                manualHoldRequested: true,
                isTelegraph: false,
                inCombat: true,
                anyHumanStillActing: true,
                humanActedSinceHold: humanPlayedCards,
                nowMs: now,
                holdUntilMs: staleLegacyDeadlineMs);

            Assert.False(released, $"ManualHold prematurely released at +{elapsed}ms after {humanCardPlays} human card plays!");
            Assert.True(botsBlocked, $"Bots stopped respecting ManualHold at +{elapsed}ms after {humanCardPlays} human card plays!");
        }
        Assert.Equal(6, humanCardPlays);

        // Exit 1: Explicit Go / Resume clears ManualHoldRequested -> bots unblock immediately
        foreach (string resumeCmd in new[] { "go", "resume", "unpause", "go ahead", "play", "continue", "your turn" })
        {
            Assert.True(ManualHoldPolicy.IsResumeChatCommand(resumeCmd), $"Resume command '{resumeCmd}' not recognized.");
        }
        Assert.False(ManualHoldPolicy.ShouldBlockAllBotCombatActions(
            manualHoldRequested: false,
            isTelegraph: false,
            inCombat: true,
            anyHumanStillActing: true,
            humanActedSinceHold: true,
            nowMs: holdStartMs + enduranceMs,
            holdUntilMs: 0UL));

        // Exit 2: Human clicks End Turn (anyHumanStillActing = false) -> releases cleanly (zero deadlock)
        Assert.True(ManualHoldPolicy.ShouldReleaseHoldOnTick(
            manualHoldRequested: true,
            isTelegraph: false,
            inCombat: true,
            anyHumanStillActing: false,
            humanActedSinceHold: true,
            nowMs: holdStartMs + enduranceMs,
            holdUntilMs: 0UL));

        // Exit 3: Combat ends (inCombat = false) -> releases cleanly
        Assert.True(ManualHoldPolicy.ShouldReleaseHoldOnTick(
            manualHoldRequested: true,
            isTelegraph: false,
            inCombat: false,
            anyHumanStillActing: true,
            humanActedSinceHold: true,
            nowMs: holdStartMs + enduranceMs,
            holdUntilMs: 0UL));
    }

    // =========================================================================
    //  GATE 5: Direct Chat Zero-Dead-Air Contract (All Categories × All Personalities)
    // =========================================================================

    [Fact]
    public void DirectChat_NeverReturnsEmptyOrSilent_AcrossAllPromptClassesAndPersonalities()
    {
        var promptMatrix = new (string Label, string Message, bool InterrogationNoEpisode)[]
        {
            // Greetings
            ("Greeting-hey", "hey", false),
            ("Greeting-hello", "hello squad", false),
            ("Greeting-whats-up", "what's up team", false),
            // Questions
            ("Question-think", "what do you think?", false),
            ("Question-block", "should we block this turn?", false),
            ("Question-how", "how are we looking on HP?", false),
            // Praise
            ("Praise-nice", "nice play!", false),
            ("Praise-gg", "gg wp clutch", false),
            ("Praise-thanks", "thanks for the block", false),
            // Insults / hostile banter
            ("Insult-throwing", "bro you're throwing", false),
            ("Insult-terrible", "terrible play lol", false),
            ("Insult-trash", "trash bot stop trolling", false),
            ("Insult-dumb", "what a dumb line", false),
            // Interrogation without recorded episode (Turn 1 before bots act)
            ("InterrogationNoEp-why-block", "why did you block?", true),
            ("InterrogationNoEp-wtf", "wtf was that?", true),
            ("InterrogationNoEp-qmark", "?", true),
        };

        var failureModes = new (string Mode, string? NeuralText, bool IsSilent)[]
        {
            ("NeuralNull", null, false),
            ("NeuralSilentFlag", "[SILENT]", true),
            ("NeuralEmpty", "   ", false),
            ("NeuralRawTagsOnly", "[CMD:NONE] [DOODLE:ARROW] <|im_end|>", false),
        };

        string[] personalitiesToTest = AllPersonalities.Concat(new[] { "", "UnknownPersonality" }).ToArray();

        foreach (string personality in personalitiesToTest)
        {
            foreach (var (label, msg, noEp) in promptMatrix)
            {
                foreach (var (mode, neuralText, isSilent) in failureModes)
                {
                    string reply = AiCommsReplyFallback.ResolveVisibleChatReply(
                        neuralReplyText: neuralText,
                        neuralIsSilent: isSilent,
                        userMessage: msg,
                        personality: personality,
                        humanName: "Andrew",
                        allowPwinJargon: false,
                        isInterrogationWithoutEpisode: noEp,
                        seed: Math.Abs(HashCode.Combine(personality, label, mode)));

                    Assert.False(
                        string.IsNullOrWhiteSpace(reply),
                        $"Dead air! personality='{personality}', prompt={label}, mode={mode}");
                    Assert.DoesNotContain("[SILENT]", reply, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain("[CMD:", reply, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain("<|", reply, StringComparison.Ordinal);
                }
            }
        }
    }
}
