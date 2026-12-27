using System;
using System.IO;
using BotTheSpire.Brain;
using BotTheSpire.Brain.Dynamics;
using BotTheSpire.Driver;
using BotTheSpire.Driver.Agency;
using BotTheSpire.Tutor;
using BotTheSpire.Ui;
using Xunit;

namespace BotTheSpire.Tests;

public sealed class SpireDojoAndClownTests
{
    // =========================================================================
    //  1. 🤡 Clown Personality: OCEAN Dynamics, Safe-Mode Zero-Violation, Voice
    // =========================================================================

    [Fact]
    public void ClownSoul_HasMaxExtraversionAndOpenness_LowConscientiousness_HighAgreeableness()
    {
        string ocean = BotSoul.CanonicalOceanForPersonality("Clown");
        Assert.Equal("O:high C:low E:high A:high N:low", ocean);
        Assert.Equal(ocean, BotSoul.CanonicalOceanForPersonality("Jester"));
        Assert.Equal(ocean, BotSoul.CanonicalOceanForPersonality("Circus"));

        var soul = new BotSoul("Clown", "", "draws ducks when bored on map");
        var seat = new SeatHumanDynamics(seat: 1, soul: soul, seed: 4242);

        Assert.True(seat.IsClown);
        Assert.Equal(+1, seat.Traits.O);
        Assert.Equal(-1, seat.Traits.C);
        Assert.Equal(+1, seat.Traits.E);
        Assert.Equal(+1, seat.Traits.A);
        Assert.Equal(-1, seat.Traits.N);

        Assert.Equal(0.90f, seat.ExtraversionScore, precision: 3);
        Assert.Equal(0.85f, seat.OpennessScore, precision: 3);
        Assert.Equal(-0.75f, seat.ConscientiousnessScore, precision: 3);
        Assert.True(seat.AgreeablenessScore >= 0.70f);
        Assert.True(seat.HawkesExcitationGain > 1.50f);
    }

    [Fact]
    public void ClownParetoImpulses_ExpressTailSpikes_AndStrictlyRespectSafeModeRegretCeiling()
    {
        var clownSeat = new SeatHumanDynamics(1, new BotSoul("Clown", "", ""), seed: 777);
        var stoicSeat = new SeatHumanDynamics(2, new BotSoul("Stoic", "", ""), seed: 777);

        int clownSpikes = 0;
        int stoicSpikes = 0;
        var rng = new Random(1337);

        ReadOnlySpan<float> rawLogits = stackalloc float[] { 3.2f, 3.05f, 2.2f, 0.8f, -1.5f };
        ReadOnlySpan<float> exactPwins = stackalloc float[] { 0.800f, 0.790f, 0.760f, 0.680f, 0.450f };
        Span<float> probs = stackalloc float[5];
        Span<float> aggressiveClownTilt = stackalloc float[5];

        for (int i = 0; i < 1200; i++)
        {
            ImpulseSample cSample = clownSeat.SampleImpulse(BotSoul.ChaosSubtle);
            ImpulseSample sSample = stoicSeat.SampleImpulse(BotSoul.ChaosSubtle);
            if (cSample.IsSpike) clownSpikes++;
            if (sSample.IsSpike) stoicSpikes++;

            // Apply massive theatrical tilt toward a losing action (index 4, -35pp) and a borderline action (index 1, -1.0pp)
            float mag = MathF.Max(1.0f, cSample.Magnitude * 3.0f);
            aggressiveClownTilt[0] = 0f;
            aggressiveClownTilt[1] = 1.2f * mag;
            aggressiveClownTilt[2] = 4.0f * mag;
            aggressiveClownTilt[3] = 8.0f * mag;
            aggressiveClownTilt[4] = 15.0f * mag;

            ProjectionResult proj = SafeRegretProjector.ProjectWithExactPwin(
                rawLogits,
                exactPwins,
                aggressiveClownTilt,
                personalityChaos: BotSoul.ChaosSubtle,
                temperature: 0.38f,
                impulseTier: cSample.Tier,
                rng: rng,
                outProbs: probs);

            // HARD INVARIANT: Safe Mode NEVER violates Δpwin <= 1.5pp (0.015), even on Clown tail spikes!
            Assert.True(proj.EstimatedRegret <= SafeRegretProjector.SafeSubtleBudget + 1e-5f,
                $"Safe Mode violated on iter {i}: regret={proj.EstimatedRegret:F4} > {SafeRegretProjector.SafeSubtleBudget:F4}");
            Assert.True(proj.ChosenIndex == 0 || proj.ChosenIndex == 1,
                $"Clown picked unsafe action {proj.ChosenIndex} with exact regret {exactPwins[0] - exactPwins[proj.ChosenIndex]:F4}");
        }

        // Clown must produce meaningfully more Pareto tail spikes than Stoic!
        Assert.True(clownSpikes > stoicSpikes, $"Expected Clown spikes ({clownSpikes}) > Stoic spikes ({stoicSpikes})");
        Assert.True(clownSpikes >= 30, $"Expected lively Clown tail spikes, got {clownSpikes}");
    }

    [Theory]
    [InlineData(ActionCauseCode.SelfPreservation)]
    [InlineData(ActionCauseCode.HubrisSpike)]
    [InlineData(ActionCauseCode.LethalChase)]
    [InlineData(ActionCauseCode.PotionHoard)]
    [InlineData(ActionCauseCode.QuirkObsession)]
    [InlineData(ActionCauseCode.TeamSynergy)]
    [InlineData(ActionCauseCode.OptimalPlay)]
    public void ClownInterrogationDefenses_AreNonEmptyAndDeadpanJester(ActionCauseCode cause)
    {
        var ep = new ActionEpisode
        {
            SeatIndex = 1,
            BotName = "JesterBot",
            PlayedSummary = "Claw",
            SkippedAlternative = "Defend",
            CauseCode = cause,
            Hp = 38,
            MaxHp = 75,
            IncomingDmg = 18,
            TimestampMs = 1000UL,
        };

        string reply = ActionEpisodeBuffer.BuildGroundedDefenseReply(ep, "Clown", "trusts claw over actual math");
        Assert.False(string.IsNullOrWhiteSpace(reply));
        Assert.DoesNotContain("sorry", reply, StringComparison.OrdinalIgnoreCase);
        Assert.True(
            reply.Contains("trust the circus", StringComparison.OrdinalIgnoreCase)
            || reply.Contains("calculated. do not check the math", StringComparison.OrdinalIgnoreCase)
            || reply.Contains("honk. next question", StringComparison.OrdinalIgnoreCase)
            || reply.Contains("the bit required it", StringComparison.OrdinalIgnoreCase),
            $"Unexpected Clown interrogation defense for {cause}: '{reply}'");
    }

    [Theory]
    [InlineData(NegotiationOutcome.Comply)]
    [InlineData(NegotiationOutcome.GrumbledComply)]
    [InlineData(NegotiationOutcome.CounterMend)]
    [InlineData(NegotiationOutcome.Refuse)]
    public void ClownNegotiationReplies_AreNonEmptyAndInCharacter(NegotiationOutcome outcome)
    {
        var req = new NegotiationRequest
        {
            SeatIndex = 1,
            DirectiveKind = DirectiveKind.PlaySafe,
            BotName = "JesterBot",
            Personality = "Clown",
            OceanTag = BotSoul.CanonicalOceanForPersonality("Clown"),
            TargetContext = "Gremlin Nob",
        };

        string reply = NegotiationGate.BuildNegotiationReply(req, outcome, escalationStep: 1);
        Assert.False(string.IsNullOrWhiteSpace(reply));
        Assert.DoesNotContain("sorry", reply, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("hey squad")]
    [InlineData("lmao what was that")]
    [InlineData("gg nice play")]
    [InlineData("should we fight the elite?")]
    [InlineData("focus the slaver")]
    public void ClownChatFallbacks_AreNonEmptyAndDistinctFromBalanced(string userMsg)
    {
        string clownReply = AiCommsReplyFallback.BuildDeterministicReply(userMsg, "Clown", "Andrew", isInterrogationWithoutEpisode: false, seed: 0);
        string balancedReply = AiCommsReplyFallback.BuildDeterministicReply(userMsg, "Balanced", "Andrew", isInterrogationWithoutEpisode: false, seed: 0);

        Assert.False(string.IsNullOrWhiteSpace(clownReply));
        Assert.NotEqual(balancedReply, clownReply);
    }

    [Fact]
    public void ClownSusDoodleReactionPlanner_PicksClownForEagerCoDoodle()
    {
        var alive = new (int Seat, string Personality)[]
        {
            (1, "Stoic"),
            (2, "Clown"),
            (3, "Balanced"),
        };

        SusDoodleReactionPlan plan = SusDoodleReactionPlanner.BuildPlan(
            alive,
            floor: 5,
            act: 1,
            minSquadHpFrac: 0.80f,
            hasUpcomingCampfire: false,
            rng: new Random(99));

        Assert.True(plan.Beats.Count >= 2);
        Assert.Equal("Clown", plan.Beats[1].Personality);
        Assert.Equal(2, plan.CoDoodleSeat);
        Assert.False(string.IsNullOrWhiteSpace(plan.Beats[1].Line));
    }

    // =========================================================================
    //  2. Bot Insanity / Chaos HUD Badge Formatting & Clamping
    // =========================================================================

    [Theory]
    [InlineData(-5, "🧊 L1 Quiet")]
    [InlineData(0, "🧊 L1 Quiet")]
    [InlineData(1, "🧊 L1 Quiet")]
    [InlineData(2, "🙂 L2 Chill")]
    [InlineData(3, "💬 L3 Lively")]
    [InlineData(4, "🌶 L4 Rowdy")]
    [InlineData(5, "🔥 L5 2AM")]
    [InlineData(6, "🔥 L5 2AM")]
    [InlineData(99, "🔥 L5 2AM")]
    public void BotInsanityDisplay_FormatBadge_ClampsAndFormatsExactLabels(int rawLevel, string expected)
    {
        Assert.Equal(expected, BotInsanityDisplay.FormatBadge(rawLevel));
        string tip = BotInsanityDisplay.FormatTooltip(rawLevel);
        Assert.False(string.IsNullOrWhiteSpace(tip));
        Assert.Contains("never changes gameplay skill", tip, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("chaos", tip, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BotInsanityDisplay_CyclesCleanlyFromL1ToL5AndWraps()
    {
        Assert.Equal(2, BotInsanityDisplay.NextLevel(1));
        Assert.Equal(3, BotInsanityDisplay.NextLevel(2));
        Assert.Equal(4, BotInsanityDisplay.NextLevel(3));
        Assert.Equal(5, BotInsanityDisplay.NextLevel(4));
        Assert.Equal(1, BotInsanityDisplay.NextLevel(5));

        // Distinct accent colors for every level 1..5
        var colors = new System.Collections.Generic.HashSet<(float, float, float)>();
        for (int lvl = 1; lvl <= 5; lvl++)
        {
            colors.Add(BotInsanityDisplay.GetAccentRgb(lvl));
        }
        Assert.Equal(5, colors.Count);
    }

    // =========================================================================
    //  3. Isolated saved_dojo_run.json Path Policy (NEVER Touches Vanilla 1P!)
    // =========================================================================

    [Fact]
    public void DojoSavePolicy_IsolatesDojoSaveFromVanillaSingleplayerAndCoopAi()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "bts_dojo_policy_test_" + Guid.NewGuid().ToString("N"));
        string dataDir = Path.Combine(tempRoot, "BotTheSpire");
        string vanillaSave = Path.Combine(tempRoot, "SlayTheSpire2", "profile1", "current_run.save");

        string dojoPath = DojoSavePolicy.GetSavedDojoRunPath(dataDir);
        string aiPath = DojoSavePolicy.GetSavedAiRunPath(dataDir);

        Assert.EndsWith("saved_dojo_run.json", dojoPath, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("saved_ai_run.json", aiPath, StringComparison.OrdinalIgnoreCase);
        Assert.True(DojoSavePolicy.IsDojoSaveIsolated(dojoPath, vanillaSave, aiPath));
        Assert.False(DojoSavePolicy.IsDojoSaveIsolated(vanillaSave, vanillaSave, aiPath));
        Assert.False(DojoSavePolicy.IsDojoSaveIsolated(aiPath, vanillaSave, aiPath));

        // Active Spire Dojo redirects native SaveManager saves & blocks Vanilla 1P save deletion
        Assert.True(DojoSavePolicy.ShouldRedirectNativeSingleplayerSaveToDojo(isSpireDojoActive: true));
        Assert.False(DojoSavePolicy.ShouldAllowNativeSingleplayerSaveDeletion(isSpireDojoActive: true));

        // Non-Dojo runs leave native SaveManager 100% untouched
        Assert.False(DojoSavePolicy.ShouldRedirectNativeSingleplayerSaveToDojo(isSpireDojoActive: false));
        Assert.True(DojoSavePolicy.ShouldAllowNativeSingleplayerSaveDeletion(isSpireDojoActive: false));

        // 4-slot 1-to-1 save split verification
        Assert.Equal(RunSaveSlot.VanillaSingleplayer, DojoSavePolicy.ResolveActiveSaveSlot(false, false, false));
        Assert.Equal(RunSaveSlot.VanillaOrHybridMultiplayer, DojoSavePolicy.ResolveActiveSaveSlot(false, false, true));
        Assert.Equal(RunSaveSlot.CoopAiSquad, DojoSavePolicy.ResolveActiveSaveSlot(false, true, false));
        Assert.Equal(RunSaveSlot.SpireDojo, DojoSavePolicy.ResolveActiveSaveSlot(true, false, false));
    }

    [Fact]
    public void DojoSavePolicy_ReadsLegacyFightClubSeedGracefully_AndPrefersNewDojoSeed()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "bts_dojo_seed_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            // Only legacy fight_club_seed.txt exists -> read cleanly for backwards compatibility
            File.WriteAllText(DojoSavePolicy.GetLegacyFightClubSeedPath(tempDir), " LEGACY99 ");
            Assert.Equal("LEGACY99", DojoSavePolicy.ReadPersistedDojoSeedWithLegacyFallback(tempDir));

            // Once dojo_seed.txt exists -> takes precedence
            File.WriteAllText(DojoSavePolicy.GetDojoSeedPath(tempDir), "DOJO2026");
            Assert.Equal("DOJO2026", DojoSavePolicy.ReadPersistedDojoSeedWithLegacyFallback(tempDir));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // =========================================================================
    //  4. True Global Live Tutor in Vanilla Singleplayer (With 0 Bots!)
    // =========================================================================

    [Fact]
    public void GlobalLiveTutorOn_EnablesLiveTutorInVanillaSingleplayer_WhileBotsStayZero()
    {
        bool globalLiveTutor = true;
        var scope = new TutorScopeState();

        // Player enters native STS2 Vanilla Singleplayer (LobbyEntryMode.None, 0 bots)
        Assert.False(LobbyEntryPolicy.ShouldShowBotPanel(LobbyEntryMode.None, isMpLoadWithBots: false));
        Assert.False(LobbyEntryPolicy.ShouldShowDojoBadge(LobbyEntryMode.None));

        // Run starts in Vanilla Singleplayer -> NOT a Dojo run, inherits Global Live Tutor = ON!
        bool isDojo = scope.OnRunStarted(runSeed: "VANILLA1P", persistedDojoSeed: null, isSoloRun: true);
        Assert.False(isDojo);
        Assert.Null(scope.RunTutorOverride);
        Assert.True(scope.IsEffectivelyEnabled(globalLiveTutor));

        // Solo Tutor HUD pill MUST show in Vanilla Singleplayer when Global Live Tutor is ON (with 0 bots / statusPillVisible=false)!
        scope.MarkTutorActiveInCurrentRun();
        Assert.True(TutorBarVisibility.ShouldShowSoloTutorPill(
            inRun: true,
            statusPillVisible: false,
            tutorEffectivelyEnabled: scope.IsEffectivelyEnabled(globalLiveTutor),
            tutorWasActiveThisRun: scope.WasTutorActiveInCurrentRun));

        // And turning Global Live Tutor OFF keeps Tutor OFF in Vanilla Singleplayer while keeping the slim Solo Command Center bar reachable (#135)!
        scope.OnReturnedToMainMenu();
        scope.OnRunStarted(runSeed: "VANILLA1P_OFF", persistedDojoSeed: null, isSoloRun: true);
        Assert.False(scope.IsEffectivelyEnabled(globalTutorWhatIfMode: false));
        Assert.True(TutorBarVisibility.ShouldShowSoloTutorPill(
            inRun: true,
            statusPillVisible: false,
            tutorEffectivelyEnabled: scope.IsEffectivelyEnabled(false),
            tutorWasActiveThisRun: scope.WasTutorActiveInCurrentRun));
    }
}
