using System;
using BotTheSpire.Driver;
using BotTheSpire.Driver.Agency;
using BotTheSpire.Ui;
using Xunit;

namespace BotTheSpire.Tests;

public class AiCommsTests
{
    private static readonly string[] AllPersonalities =
    {
        "Balanced",
        "HypeMan",
        "Tryhard",
        "Gremlin",
        "Stoic",
    };

    // =========================================================================
    //  LAYER 1: AiCommsInputGate — Button focus MUST NOT break Enter / G!
    // =========================================================================

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Button")]
    [InlineData("BaseButton")]
    [InlineData("NButton")]
    [InlineData("TextureButton")]
    [InlineData("CheckButton")]
    [InlineData("PanelContainer")]
    public void NonTextControls_DoNotBlockEnterOrG(string? focusedControlType)
    {
        bool anyTextFocus = AiCommsInputGate.IsTextInputControlTypeName(focusedControlType);
        Assert.False(anyTextFocus);

        // When Experimental Free-Text Chat Box is OFF (default), Enter is blocked and Talk button is hidden,
        // while ⚡ [G] Quick-Ping Wheel remains allowed on all non-text controls!
        bool canChatWhenFlagOff = AiCommsInputGate.CanOpenChat(
            inCoopWithBots: true,
            modalOpen: false,
            wheelVisible: false,
            chatVisible: false,
            anyTextInputFocused: anyTextFocus,
            nowMs: 5000UL,
            chatClosedAtMs: 0UL,
            enableFreeChatBox: false);
        Assert.False(canChatWhenFlagOff);
        Assert.False(AiCommsInputGate.ShouldShowTalkButton(enableFreeChatBox: false));

        // When Experimental Free-Text Chat Box is ON, non-text controls (including STS2 Buttons) MUST allow Enter!
        bool canChatWhenFlagOn = AiCommsInputGate.CanOpenChat(
            inCoopWithBots: true,
            modalOpen: false,
            wheelVisible: false,
            chatVisible: false,
            anyTextInputFocused: anyTextFocus,
            nowMs: 5000UL,
            chatClosedAtMs: 0UL,
            enableFreeChatBox: true);
        bool canWheel = AiCommsInputGate.CanToggleWheel(
            inCoopWithBots: true,
            modalOpen: false,
            chatVisible: false,
            anyTextInputFocused: anyTextFocus);

        Assert.True(canChatWhenFlagOn);
        Assert.True(AiCommsInputGate.ShouldShowTalkButton(enableFreeChatBox: true));
        Assert.True(canWheel);
    }

    [Theory]
    [InlineData("LineEdit")]
    [InlineData("TextEdit")]
    [InlineData("CodeEdit")]
    [InlineData("lineedit")]
    public void TextInputControls_BlockEnterAndG(string focusedControlType)
    {
        bool anyTextFocus = AiCommsInputGate.IsTextInputControlTypeName(focusedControlType);
        Assert.True(anyTextFocus);

        bool canChat = AiCommsInputGate.CanOpenChat(
            inCoopWithBots: true,
            modalOpen: false,
            wheelVisible: false,
            chatVisible: false,
            anyTextInputFocused: anyTextFocus,
            nowMs: 5000UL,
            chatClosedAtMs: 0UL,
            enableFreeChatBox: true);
        bool canWheel = AiCommsInputGate.CanToggleWheel(
            inCoopWithBots: true,
            modalOpen: false,
            chatVisible: false,
            anyTextInputFocused: anyTextFocus);

        Assert.False(canChat);
        Assert.False(canWheel);
    }

    [Fact]
    public void CanOpenChat_EnforcesRunModalWheelChatAndCooldownGates()
    {
        // Feature flag OFF (default) -> always blocked even when all other gates pass
        Assert.False(AiCommsInputGate.CanOpenChat(true, false, false, false, false, 5000UL, 0UL, enableFreeChatBox: false));
        Assert.False(AiCommsInputGate.CanOpenChat(true, false, false, false, false, 5000UL, 0UL));

        // Outside Co-op run with bots -> blocked
        Assert.False(AiCommsInputGate.CanOpenChat(false, false, false, false, false, 5000UL, 0UL, enableFreeChatBox: true));
        // Modal open -> blocked
        Assert.False(AiCommsInputGate.CanOpenChat(true, true, false, false, false, 5000UL, 0UL, enableFreeChatBox: true));
        // Wheel visible -> blocked
        Assert.False(AiCommsInputGate.CanOpenChat(true, false, true, false, false, 5000UL, 0UL, enableFreeChatBox: true));
        // Chat already open -> blocked
        Assert.False(AiCommsInputGate.CanOpenChat(true, false, false, true, false, 5000UL, 0UL, enableFreeChatBox: true));

        // Immediately after closing chat -> blocked for ChatReopenCooldownMs (160ms)
        Assert.False(AiCommsInputGate.CanOpenChat(true, false, false, false, false, 1050UL, 1000UL, enableFreeChatBox: true));
        Assert.False(AiCommsInputGate.CanOpenChat(true, false, false, false, false, 1159UL, 1000UL, enableFreeChatBox: true));

        // At and after cooldown boundary -> allowed when enableFreeChatBox == true!
        Assert.True(AiCommsInputGate.CanOpenChat(true, false, false, false, false, 1160UL, 1000UL, enableFreeChatBox: true));
        Assert.True(AiCommsInputGate.CanOpenChat(true, false, false, false, false, 2000UL, 1000UL, enableFreeChatBox: true));
    }

    [Fact]
    public void ImmediateEmptyEnterAndOpenFocusGrace_PreventAccidentalBounceClose()
    {
        // Empty enter within 100ms of opening -> ignored
        Assert.True(AiCommsInputGate.ShouldIgnoreImmediateEmptyEnter("", nowMs: 1050UL, chatOpenedAtMs: 1000UL));
        Assert.True(AiCommsInputGate.ShouldIgnoreImmediateEmptyEnter("   ", nowMs: 1099UL, chatOpenedAtMs: 1000UL));
        // Empty enter after grace window -> allowed (closes chat)
        Assert.False(AiCommsInputGate.ShouldIgnoreImmediateEmptyEnter("", nowMs: 1100UL, chatOpenedAtMs: 1000UL));
        // Non-empty text -> NEVER ignored even immediately
        Assert.False(AiCommsInputGate.ShouldIgnoreImmediateEmptyEnter("gg", nowMs: 1010UL, chatOpenedAtMs: 1000UL));

        // Focus-exit grace right after clicking "💬 Talk [Enter]"
        Assert.True(AiCommsInputGate.IsWithinOpenFocusGrace(nowMs: 1050UL, chatOpenedAtMs: 1000UL));
        Assert.False(AiCommsInputGate.IsWithinOpenFocusGrace(nowMs: 1100UL, chatOpenedAtMs: 1000UL));
    }

    // =========================================================================
    //  LAYER 2: Always-Visible Comms Dock (Desktop + Steam Deck)
    // =========================================================================

    [Fact]
    public void ShouldShowCommsDock_VisibleInCoopWhenNoModalOrChat()
    {
        Assert.True(AiCommsInputGate.ShouldShowCommsDock(inCoopWithBots: true, modalOpen: false, chatVisible: false));
        Assert.False(AiCommsInputGate.ShouldShowCommsDock(inCoopWithBots: false, modalOpen: false, chatVisible: false));
        Assert.False(AiCommsInputGate.ShouldShowCommsDock(inCoopWithBots: true, modalOpen: true, chatVisible: false));
        Assert.False(AiCommsInputGate.ShouldShowCommsDock(inCoopWithBots: true, modalOpen: false, chatVisible: true));
    }

    [Fact]
    public void FormatPlayerSentEcho_FormatsAndTruncatesCleanly()
    {
        Assert.Equal("", AiCommsReplyFallback.FormatPlayerSentEcho("   "));
        Assert.Equal("💬 You: “why did you block?”", AiCommsReplyFallback.FormatPlayerSentEcho("  why did you block?  "));

        string longMsg = new string('a', 90);
        string echo = AiCommsReplyFallback.FormatPlayerSentEcho(longMsg, maxChars: 40);
        Assert.StartsWith("💬 You: “", echo);
        Assert.EndsWith("...”", echo);
        Assert.True(echo.Length <= 56);
    }

    // =========================================================================
    //  LAYER 3: 100% Reliable Offline Pure-C# Bot Replies (Zero Dead Air!)
    // =========================================================================

    [Theory]
    [InlineData("hey", CommsReplyCategory.Greeting)]
    [InlineData("yo squad", CommsReplyCategory.Greeting)]
    [InlineData("lol", CommsReplyCategory.Laughter)]
    [InlineData("haha that was wild", CommsReplyCategory.Laughter)]
    [InlineData("nice", CommsReplyCategory.Praise)]
    [InlineData("gg wp", CommsReplyCategory.Praise)]
    [InlineData("what do you think?", CommsReplyCategory.Question)]
    [InlineData("focus boss", CommsReplyCategory.General)]
    public void ClassifyChatCategory_RecognizesCommonPlayerMessages(string message, CommsReplyCategory expected)
    {
        Assert.Equal(expected, AiCommsReplyFallback.ClassifyChatCategory(message));
    }

    [Theory]
    [InlineData("hey")]
    [InlineData("lol")]
    [InlineData("nice")]
    [InlineData("what do you think?")]
    [InlineData("let's go team")]
    public void GeneralChat_AlwaysProducesNonEmptyReply_EvenWhenNeuralIsSilentOrMissing(string userMessage)
    {
        foreach (string personality in AllPersonalities)
        {
            // 1. Neural unavailable / still loading (null)
            string rNull = AiCommsReplyFallback.ResolveVisibleChatReply(
                neuralReplyText: null,
                neuralIsSilent: false,
                userMessage: userMessage,
                personality: personality,
                humanName: "Andrew",
                seed: 3);
            Assert.False(string.IsNullOrWhiteSpace(rNull));

            // 2. Neural returned [SILENT]
            string rSilent = AiCommsReplyFallback.ResolveVisibleChatReply(
                neuralReplyText: "[SILENT]",
                neuralIsSilent: true,
                userMessage: userMessage,
                personality: personality,
                humanName: "Andrew",
                seed: 7);
            Assert.False(string.IsNullOrWhiteSpace(rSilent));
            Assert.DoesNotContain("[SILENT]", rSilent, StringComparison.OrdinalIgnoreCase);

            // 3. Neural returned raw control tags that scrub to empty
            string rTagsOnly = AiCommsReplyFallback.ResolveVisibleChatReply(
                neuralReplyText: "[CMD:NONE] <|im_end|>",
                neuralIsSilent: false,
                userMessage: userMessage,
                personality: personality,
                humanName: "Andrew",
                seed: 11);
            Assert.False(string.IsNullOrWhiteSpace(rTagsOnly));
        }
    }

    [Fact]
    public void ResolveVisibleChatReply_UsesCleanNeuralReplyWhenPresent()
    {
        string reply = AiCommsReplyFallback.ResolveVisibleChatReply(
            neuralReplyText: "I've got lethal on the Cultist next turn!",
            neuralIsSilent: false,
            userMessage: "what do you think?",
            personality: "Tryhard",
            humanName: "Andrew");

        Assert.Equal("I've got lethal on the Cultist next turn!", reply);
    }

    [Theory]
    [InlineData("why did you block?")]
    [InlineData("wtf")]
    [InlineData("why didn't you attack?")]
    [InlineData("?")]
    public void InterrogationQueries_GuaranteeNonEmptyReply_WithAndWithoutEpisode(string query)
    {
        Assert.True(ActionEpisodeBuffer.IsInterrogationQuery(query));

        // Case 1: With a recorded combat episode -> grounded causal defense reply
        var buf = new ActionEpisodeBuffer();
        buf.Record(new ActionEpisode
        {
            Act = 1,
            Floor = 3,
            Turn = 2,
            SeatIndex = 1,
            BotName = "Silent",
            PlayedSummary = "Defend (block)",
            SkippedAlternative = "Strike",
            CauseCode = ActionCauseCode.SelfPreservation,
            Hp = 28,
            MaxHp = 70,
            IncomingDmg = 14,
            DeltaPwinPp = 2.4f,
            TimestampMs = 10_000UL,
            Screen = "COMBAT",
            CauseDetail = "14 incoming",
        });

        ActionEpisode? found = buf.RetrieveMostRelevantEpisode(1, query, nowMs: 12_000UL);
        Assert.True(found.HasValue);
        foreach (string personality in AllPersonalities)
        {
            string grounded = ActionEpisodeBuffer.BuildGroundedDefenseReply(found.Value, personality, quirk: "");
            Assert.False(string.IsNullOrWhiteSpace(grounded));
        }

        // Case 2: No episode logged yet (e.g. Turn 1 before bots act) -> STILL non-empty, zero dead air!
        foreach (string personality in AllPersonalities)
        {
            string fallback = AiCommsReplyFallback.ResolveVisibleChatReply(
                neuralReplyText: null,
                neuralIsSilent: true,
                userMessage: query,
                personality: personality,
                humanName: "Andrew",
                isInterrogationWithoutEpisode: true);
            Assert.False(string.IsNullOrWhiteSpace(fallback));
        }
    }

    [Theory]
    [InlineData(DirectiveKind.UsePotions, "")]
    [InlineData(DirectiveKind.SavePotions, "")]
    [InlineData(DirectiveKind.PlaySafe, "")]
    [InlineData(DirectiveKind.GoAggressive, "")]
    [InlineData(DirectiveKind.FocusTarget, "Slime Boss")]
    public void Directives_AlwaysProduceNonEmptyNegotiationReply(DirectiveKind kind, string target)
    {
        var gate = new NegotiationGate();
        var rng = new Random(42);
        foreach (string personality in AllPersonalities)
        {
            var req = new NegotiationRequest
            {
                SeatIndex = 1,
                DirectiveKind = kind,
                BotName = "Ironclad",
                Personality = personality,
                OceanTag = "",
                Quirk = "",
                RelationshipScore = 0,
                Urgency = 0.5f,
                ChaosLevel = 1,
                SafeMode = false,
                ForceComply = false,
                BotHp = 50,
                BotMaxHp = 80,
                HumanHp = 55,
                HumanMaxHp = 80,
                TargetContext = target,
                NowMs = 50_000UL,
            };
            NegotiationDecision decision = gate.Evaluate(in req, rng);
            Assert.False(string.IsNullOrWhiteSpace(decision.ReplyLine));
        }
    }

    // =========================================================================
    //  MANUAL HOLD CONTRACT: Wait means ACTUALLY WAIT!
    // =========================================================================

    [Fact]
    public void ManualHold_NeverAutoExpires_AndSurvivesHumanCardPlays_ReleasesOnlyOnGoOrEndTurn()
    {
        const ulong holdStartMs = 10_000UL;
        const ulong fiveMinutesLaterMs = holdStartMs + 300_000UL;

        // 1. Even 5 minutes later (300,000 ms >> old 12,000 ms timeout) AND after the human plays multiple cards,
        //    user ManualHold MUST NOT release and MUST keep blocking ALL AI combat actions!
        Assert.False(ManualHoldPolicy.ShouldReleaseHoldOnTick(
            manualHoldRequested: true,
            isTelegraph: false,
            inCombat: true,
            anyHumanStillActing: true,
            humanActedSinceHold: false,
            nowMs: fiveMinutesLaterMs,
            holdUntilMs: 0UL));
        Assert.True(ManualHoldPolicy.ShouldBlockAllBotCombatActions(
            manualHoldRequested: true,
            isTelegraph: false,
            inCombat: true,
            anyHumanStillActing: true,
            humanActedSinceHold: false,
            nowMs: fiveMinutesLaterMs,
            holdUntilMs: 0UL));

        // 2. Human plays cards / drinks potions (humanActedSinceHold = true) -> STILL HELD!
        Assert.False(ManualHoldPolicy.ShouldReleaseHoldOnTick(
            manualHoldRequested: true,
            isTelegraph: false,
            inCombat: true,
            anyHumanStillActing: true,
            humanActedSinceHold: true,
            nowMs: fiveMinutesLaterMs,
            holdUntilMs: 0UL));
        Assert.True(ManualHoldPolicy.ShouldBlockAllBotCombatActions(
            manualHoldRequested: true,
            isTelegraph: false,
            inCombat: true,
            anyHumanStillActing: true,
            humanActedSinceHold: true,
            nowMs: fiveMinutesLaterMs,
            holdUntilMs: 0UL));

        // 3. Even if a stale non-zero holdUntilMs were somehow present on a non-telegraph hold, it STILL never auto-expires!
        Assert.False(ManualHoldPolicy.ShouldReleaseHoldOnTick(
            manualHoldRequested: true,
            isTelegraph: false,
            inCombat: true,
            anyHumanStillActing: true,
            humanActedSinceHold: true,
            nowMs: fiveMinutesLaterMs,
            holdUntilMs: holdStartMs + 12_000UL));

        // 4. Human ends their turn (anyHumanStillActing = false) -> releases cleanly so combat never deadlocks!
        Assert.True(ManualHoldPolicy.ShouldReleaseHoldOnTick(
            manualHoldRequested: true,
            isTelegraph: false,
            inCombat: true,
            anyHumanStillActing: false,
            humanActedSinceHold: false,
            nowMs: holdStartMs + 500UL,
            holdUntilMs: 0UL));
        Assert.False(ManualHoldPolicy.ShouldBlockAllBotCombatActions(
            manualHoldRequested: true,
            isTelegraph: false,
            inCombat: true,
            anyHumanStillActing: false,
            humanActedSinceHold: false,
            nowMs: holdStartMs + 500UL,
            holdUntilMs: 0UL));

        // 5. Combat ends (inCombat = false) -> releases cleanly!
        Assert.True(ManualHoldPolicy.ShouldReleaseHoldOnTick(
            manualHoldRequested: true,
            isTelegraph: false,
            inCombat: false,
            anyHumanStillActing: true,
            humanActedSinceHold: false,
            nowMs: holdStartMs + 500UL,
            holdUntilMs: 0UL));

        // 6. Explicit Go/Resume clears manualHoldRequested = false -> bots resume immediately!
        Assert.False(ManualHoldPolicy.ShouldBlockAllBotCombatActions(
            manualHoldRequested: false,
            isTelegraph: false,
            inCombat: true,
            anyHumanStillActing: true,
            humanActedSinceHold: false,
            nowMs: holdStartMs + 500UL,
            holdUntilMs: 0UL));
    }

    [Fact]
    public void Beat1TelegraphWindow_StillExpiresAfterWindowOrHumanAction()
    {
        const ulong startMs = 20_000UL;
        const ulong untilMs = startMs + 1_500UL;

        // During the 1.5s window with no human action -> stays held
        Assert.False(ManualHoldPolicy.ShouldReleaseHoldOnTick(
            manualHoldRequested: true,
            isTelegraph: true,
            inCombat: true,
            anyHumanStillActing: true,
            humanActedSinceHold: false,
            nowMs: startMs + 800UL,
            holdUntilMs: untilMs));

        // After 1.5s window -> expires so bot commits move
        Assert.True(ManualHoldPolicy.ShouldReleaseHoldOnTick(
            manualHoldRequested: true,
            isTelegraph: true,
            inCombat: true,
            anyHumanStillActing: true,
            humanActedSinceHold: false,
            nowMs: untilMs,
            holdUntilMs: untilMs));

        // Human plays card during telegraph window -> releases telegraph
        Assert.True(ManualHoldPolicy.ShouldReleaseHoldOnTick(
            manualHoldRequested: true,
            isTelegraph: true,
            inCombat: true,
            anyHumanStillActing: true,
            humanActedSinceHold: true,
            nowMs: startMs + 400UL,
            holdUntilMs: untilMs));
    }

    [Theory]
    [InlineData("wait", true, false)]
    [InlineData("hold", true, false)]
    [InlineData("stop", true, false)]
    [InlineData("pause", true, false)]
    [InlineData("wait a sec", true, false)]
    [InlineData("hold on", true, false)]
    [InlineData("go", false, true)]
    [InlineData("resume", false, true)]
    [InlineData("unpause", false, true)]
    [InlineData("go ahead", false, true)]
    [InlineData("play", false, true)]
    [InlineData("your turn", false, true)]
    [InlineData("nice", false, false)]
    public void WaitAndResumeChatCommands_ClassifiedCleanly(string text, bool expectWait, bool expectResume)
    {
        Assert.Equal(expectWait, ManualHoldPolicy.IsWaitChatCommand(text));
        Assert.Equal(expectResume, ManualHoldPolicy.IsResumeChatCommand(text));
    }
}
