using System;
using System.IO;
using System.Text.Json;
using BotTheSpire.Telemetry;
using BotTheSpire.Tutor;
using BotTheSpire.Ui;
using Xunit;

namespace BotTheSpire.Tests;

/// <summary>
/// Unit tests for:
///   1. <see cref="BanterFlightRecorder"/> JSONL serialization, 600-char prompt truncation,
///      startup log rotation (<c>.banter.jsonl</c> -> <c>.banter.prev.jsonl</c>), and 5-slot ring buffer.
///   2. <c>F10</c> (<c>flag_cringe</c>) stamping referencing exact most recent utterance metadata &amp; <c>seconds_ago</c>.
///   3. <see cref="AiCommsInputGate"/> gating of <c>EnableFreeChatBox</c> (OFF default hides Talk &amp; blocks Enter
///      while keeping <c>[G]</c> + <c>▶ Go!</c>; ON restores Talk &amp; Enter even with Button focus).
///   4. <see cref="ConfigMigration"/> v3 -&gt; v4 preserving all existing user settings while defaulting
///      <c>EnableFreeChatBox</c> to <c>false</c> (and preserving explicit opt-in on v4+).
/// </summary>
[Collection("BanterFlightRecorderSerial")]
public class BanterFlightRecorderTests : IDisposable
{
    private readonly string _tempDir;

    public BanterFlightRecorderTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "bts_banter_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        BanterFlightRecorder.Close();
        BanterFlightRecorder.ResetForTest();
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private static BanterFlightContext MakeSampleContext(
        int seat = 1,
        string speaker = "Silent",
        string character = "Silent",
        string personality = "Gremlin",
        string screen = "COMBAT") => new BanterFlightContext
    {
        RunSeed = "SEED42XYZ",
        Act = 2,
        Floor = 21,
        Room = "CombatRoom",
        Round = 3,
        Screen = screen,
        Seat = seat,
        Speaker = speaker,
        Character = character,
        Personality = personality,
        InsanityLevel = 4,
        Hp = 41,
        MaxHp = 70,
        IncomingDmg = 24,
        Gold = 185,
        HawkesIntensity = 0.2456,
        ParetoTier = "TailSpike",
    };

    // =========================================================================
    //  1. JSONL Serialization, Prompt Truncation, Silence & Session Rotation
    // =========================================================================

    [Fact]
    public void RecordUtteranceAndSilence_WritesAllRequiredFieldsAndTruncatesPromptAt600Chars()
    {
        BanterFlightRecorder.Open(_tempDir);
        string activePath = Path.Combine(_tempDir, BanterFlightRecorder.ActiveFileName);
        Assert.Equal(activePath, BanterFlightRecorder.ActiveFilePath);

        string longPrompt = new string('P', 900);
        string longRaw = "[DOODLE:skull] " + new string('R', 700);
        var t0 = new DateTime(2026, 12, 14, 1, 15, 0, DateTimeKind.Utc);
        var ctx = MakeSampleContext();

        string uid = BanterFlightRecorder.RecordUtterance(
            in ctx,
            trigger: "big_hit",
            source: "spiregpt",
            finalText: "Bro just ate 24 to the face with Defend sitting right there.",
            prompt: longPrompt,
            rawOutput: longRaw,
            latencyMs: 312.456,
            nowUtcOverride: t0);

        Assert.Equal("u_0001", uid);

        BanterFlightRecorder.RecordSilence(
            in ctx,
            trigger: "combat_card",
            source: "spiregpt",
            reason: "neural_silent",
            prompt: "CTX: A2 F21",
            rawOutput: "[SILENT]",
            latencyMs: 88.2,
            nowUtcOverride: t0.AddSeconds(1));

        BanterFlightRecorder.RecordMapChoreography(
            in ctx,
            choreographyMode: "SilentLockIn",
            reasonTag: "low_stakes_quiet",
            detail: "wSilent=0.72",
            nowUtcOverride: t0.AddSeconds(2));

        BanterFlightRecorder.Close();

        string[] lines = File.ReadAllLines(activePath);
        Assert.Equal(3, lines.Length);

        using JsonDocument doc0 = JsonDocument.Parse(lines[0]);
        JsonElement r0 = doc0.RootElement;
        Assert.Equal("2026-12-14T01:15:00.000Z", r0.GetProperty("ts_utc").GetString());
        Assert.Equal("SEED42XYZ", r0.GetProperty("run_seed").GetString());
        Assert.Equal(2, r0.GetProperty("act").GetInt32());
        Assert.Equal(21, r0.GetProperty("floor").GetInt32());
        Assert.Equal("CombatRoom", r0.GetProperty("room").GetString());
        Assert.Equal(3, r0.GetProperty("round").GetInt32());
        Assert.Equal("COMBAT", r0.GetProperty("screen").GetString());
        Assert.Equal("utterance", r0.GetProperty("event_kind").GetString());
        Assert.Equal("u_0001", r0.GetProperty("utterance_id").GetString());
        Assert.Equal(1, r0.GetProperty("seat").GetInt32());
        Assert.Equal("Silent", r0.GetProperty("speaker").GetString());
        Assert.Equal("Silent", r0.GetProperty("character").GetString());
        Assert.Equal("Gremlin", r0.GetProperty("personality").GetString());
        Assert.Equal(4, r0.GetProperty("insanity_level").GetInt32());
        Assert.Equal("big_hit", r0.GetProperty("trigger").GetString());
        Assert.Equal("spiregpt", r0.GetProperty("source").GetString());
        Assert.Equal(600, r0.GetProperty("prompt").GetString()!.Length);
        Assert.EndsWith("…", r0.GetProperty("prompt").GetString());
        Assert.Equal(600, r0.GetProperty("raw_output").GetString()!.Length);
        Assert.Equal("Bro just ate 24 to the face with Defend sitting right there.", r0.GetProperty("final_text").GetString());
        Assert.Equal(312.46, r0.GetProperty("latency_ms").GetDouble(), 2);
        Assert.Equal(41, r0.GetProperty("hp").GetInt32());
        Assert.Equal(70, r0.GetProperty("max_hp").GetInt32());
        Assert.Equal(24, r0.GetProperty("incoming_dmg").GetInt32());
        Assert.Equal(185, r0.GetProperty("gold").GetInt32());
        Assert.Equal(0.2456, r0.GetProperty("hawkes_intensity").GetDouble(), 4);
        Assert.Equal("TailSpike", r0.GetProperty("pareto_tier").GetString());

        using JsonDocument doc1 = JsonDocument.Parse(lines[1]);
        JsonElement r1 = doc1.RootElement;
        Assert.Equal("silence", r1.GetProperty("event_kind").GetString());
        Assert.Equal("neural_silent", r1.GetProperty("reason").GetString());
        Assert.Equal("[SILENT]", r1.GetProperty("raw_output").GetString());

        using JsonDocument doc2 = JsonDocument.Parse(lines[2]);
        JsonElement r2 = doc2.RootElement;
        Assert.Equal("map_choreography", r2.GetProperty("event_kind").GetString());
        Assert.Equal("map_route_planner", r2.GetProperty("source").GetString());
        Assert.Equal("silentlockin", r2.GetProperty("trigger").GetString());
    }

    [Fact]
    public void Open_RotatesPreviousSessionToPrevJsonl()
    {
        BanterFlightRecorder.Open(_tempDir);
        var ctx = MakeSampleContext();
        BanterFlightRecorder.RecordUtterance(in ctx, "idle_banter", "template", "Session 1 line");
        BanterFlightRecorder.Close();

        // Re-opening rotates session 1 into BotTheSpire.banter.prev.jsonl and starts a fresh active file
        BanterFlightRecorder.Open(_tempDir);
        BanterFlightRecorder.RecordUtterance(in ctx, "idle_banter", "template", "Session 2 line");
        BanterFlightRecorder.Close();

        string activePath = Path.Combine(_tempDir, BanterFlightRecorder.ActiveFileName);
        string prevPath = Path.Combine(_tempDir, BanterFlightRecorder.PreviousFileName);
        Assert.True(File.Exists(prevPath));
        Assert.Contains("Session 1 line", File.ReadAllText(prevPath));
        Assert.Contains("Session 2 line", File.ReadAllText(activePath));
        Assert.DoesNotContain("Session 1 line", File.ReadAllText(activePath));
    }

    // =========================================================================
    //  2. Ring Buffer (Last 5 Utterances) & F10 flag_cringe Stamping
    // =========================================================================

    [Fact]
    public void RingBuffer_RetainsLastFiveUtterances_AndFlagCringeReferencesExactLatest()
    {
        BanterFlightRecorder.Open(_tempDir);
        var baseTime = new DateTime(2026, 12, 14, 2, 0, 0, DateTimeKind.Utc);

        for (int i = 1; i <= 7; i++)
        {
            var ctx = MakeSampleContext(
                seat: (i % 3) + 1,
                speaker: $"Bot{i}",
                personality: i == 7 ? "Clown" : "Balanced");
            BanterFlightRecorder.RecordUtterance(
                in ctx,
                trigger: i == 7 ? "sus_doodle" : "combat_card",
                source: i == 7 ? "sus_doodle" : "template",
                finalText: $"Utterance number {i}!",
                nowUtcOverride: baseTime.AddSeconds(i * 3));
        }

        RecordedUtterance[] recent = BanterFlightRecorder.GetRecentUtterances();
        Assert.Equal(5, recent.Length);
        Assert.Equal("u_0003", recent[0].UtteranceId);
        Assert.Equal("u_0007", recent[4].UtteranceId);
        Assert.Equal("Utterance number 7!", recent[4].FinalText);

        // Press F10 4.5 seconds after utterance #7
        var flagCtx = MakeSampleContext(seat: -1, speaker: "", personality: "");
        FlagCringeResult res = BanterFlightRecorder.RecordFlagCringe(
            in flagCtx,
            nowUtcOverride: baseTime.AddSeconds(21).AddMilliseconds(4500));

        Assert.True(res.HasTarget);
        Assert.Equal("u_0007", res.Target.UtteranceId);
        Assert.Equal("Bot7", res.Target.Speaker);
        Assert.Equal("Clown", res.Target.Personality);
        Assert.Equal("sus_doodle", res.Target.Source);
        Assert.Equal("sus_doodle", res.Target.Trigger);
        Assert.Equal("Utterance number 7!", res.Target.FinalText);
        Assert.Equal(4.5, res.SecondsAgo, 2);

        string toast = BanterFlightRecorder.FormatFlagToastMessage(in res);
        Assert.StartsWith("🚩 Flagged last bot line for review (\"", toast);
        Assert.Contains("Utterance number 7!", toast);

        BanterFlightRecorder.Close();

        string[] lines = File.ReadAllLines(Path.Combine(_tempDir, BanterFlightRecorder.ActiveFileName));
        Assert.Equal(8, lines.Length);

        using JsonDocument flagDoc = JsonDocument.Parse(lines[7]);
        JsonElement f = flagDoc.RootElement;
        Assert.Equal("flag_cringe", f.GetProperty("event_kind").GetString());
        Assert.Equal("u_0007", f.GetProperty("flagged_utterance_id").GetString());
        Assert.Equal("Bot7", f.GetProperty("flagged_speaker").GetString());
        Assert.Equal("Clown", f.GetProperty("flagged_personality").GetString());
        Assert.Equal("sus_doodle", f.GetProperty("flagged_source").GetString());
        Assert.Equal("Utterance number 7!", f.GetProperty("flagged_text").GetString());
        Assert.Equal("sus_doodle", f.GetProperty("flagged_trigger").GetString());
        Assert.Equal(4.5, f.GetProperty("seconds_ago").GetDouble(), 2);
    }

    [Fact]
    public void FlagCringe_WhenNoUtteranceYet_HandlesGracefully()
    {
        BanterFlightRecorder.Open(_tempDir);
        var ctx = MakeSampleContext();
        FlagCringeResult res = BanterFlightRecorder.RecordFlagCringe(in ctx);
        Assert.False(res.HasTarget);
        Assert.Equal("🚩 No recent bot line to flag yet", BanterFlightRecorder.FormatFlagToastMessage(in res));
    }

    [Fact]
    public void FlagCringeHotkeyGate_OnlyFiresInLiveRunWithoutTextFocusOrSmokeTest()
    {
        Assert.True(AiCommsInputGate.CanTriggerFlagCringeHotkey(
            inActiveRun: true, isSmokeTest: false, chatVisible: false, anyTextInputFocused: false, modifierHeld: false));
        Assert.False(AiCommsInputGate.CanTriggerFlagCringeHotkey(
            inActiveRun: false, isSmokeTest: false, chatVisible: false, anyTextInputFocused: false, modifierHeld: false));
        Assert.False(AiCommsInputGate.CanTriggerFlagCringeHotkey(
            inActiveRun: true, isSmokeTest: true, chatVisible: false, anyTextInputFocused: false, modifierHeld: false));
        Assert.False(AiCommsInputGate.CanTriggerFlagCringeHotkey(
            inActiveRun: true, isSmokeTest: false, chatVisible: true, anyTextInputFocused: false, modifierHeld: false));
        Assert.False(AiCommsInputGate.CanTriggerFlagCringeHotkey(
            inActiveRun: true, isSmokeTest: false, chatVisible: false, anyTextInputFocused: true, modifierHeld: false));
        Assert.False(AiCommsInputGate.CanTriggerFlagCringeHotkey(
            inActiveRun: true, isSmokeTest: false, chatVisible: false, anyTextInputFocused: false, modifierHeld: true));
    }

    // =========================================================================
    //  3. EnableFreeChatBox Feature Flag (OFF Default vs ON)
    // =========================================================================

    [Fact]
    public void FreeChatFeatureFlag_OffByDefaultBlocksEnterAndHidesTalk_WhileKeepingQuickPingAndGo()
    {
        // OFF (default): Talk button hidden, Enter blocked, but Comms Dock ([G] + ▶ Go!) stays visible & active!
        Assert.False(AiCommsInputGate.ShouldShowTalkButton(enableFreeChatBox: false));
        Assert.True(AiCommsInputGate.ShouldShowCommsDock(inCoopWithBots: true, modalOpen: false, chatVisible: false));
        Assert.True(AiCommsInputGate.CanToggleWheel(inCoopWithBots: true, modalOpen: false, chatVisible: false, anyTextInputFocused: false));
        Assert.False(AiCommsInputGate.CanOpenChat(
            inCoopWithBots: true, modalOpen: false, wheelVisible: false, chatVisible: false,
            anyTextInputFocused: false, nowMs: 10_000UL, chatClosedAtMs: 0UL, enableFreeChatBox: false));

        // ON (opt-in): Talk button visible AND Enter opens chat even when an STS2 Button holds focus!
        Assert.True(AiCommsInputGate.ShouldShowTalkButton(enableFreeChatBox: true));
        Assert.False(AiCommsInputGate.IsTextInputControlTypeName("Button"));
        Assert.True(AiCommsInputGate.CanOpenChat(
            inCoopWithBots: true, modalOpen: false, wheelVisible: false, chatVisible: false,
            anyTextInputFocused: false, nowMs: 10_000UL, chatClosedAtMs: 0UL, enableFreeChatBox: true));
    }

    // =========================================================================
    //  4. ConfigMigration v3 -> v4 (Preserves User Settings, Defaults Flag OFF)
    // =========================================================================

    [Fact]
    public void ConfigMigration_V3ToV4_PreservesAllPriorSettingsAndDefaultsFreeChatOff()
    {
        bool showBadges = false;
        TutorPlayMode playMode = TutorPlayMode.Golf;
        bool mulligan = true;
        bool enableFreeChatBox = true; // pre-v4 stale/default value -> reset cleanly to OFF

        bool migrated = ConfigMigration.Apply(
            existingVersion: 3,
            ref showBadges,
            ref playMode,
            ref mulligan,
            ref enableFreeChatBox,
            out int newVersion);

        Assert.True(migrated);
        Assert.Equal(6, ConfigMigration.CurrentConfigVersion);
        Assert.Equal(ConfigMigration.CurrentConfigVersion, newVersion);
        // Existing user choices from v2 & v3 are 100% preserved!
        Assert.False(showBadges);
        Assert.Equal(TutorPlayMode.Golf, playMode);
        Assert.True(mulligan);
        // New v4 feature flag defaults safely to OFF!
        Assert.False(enableFreeChatBox);
    }

    [Fact]
    public void ConfigMigration_V4RoundTrip_PreservesExplicitFreeChatOptIn()
    {
        bool showBadges = true;
        TutorPlayMode playMode = TutorPlayMode.Golf;
        bool mulligan = true;
        bool enableFreeChatBox = true; // User explicitly opted ON in v4!

        bool migrated = ConfigMigration.Apply(
            existingVersion: ConfigMigration.CurrentConfigVersion,
            ref showBadges,
            ref playMode,
            ref mulligan,
            ref enableFreeChatBox,
            out int newVersion);

        Assert.False(migrated);
        Assert.Equal(ConfigMigration.CurrentConfigVersion, newVersion);
        Assert.True(enableFreeChatBox);
        Assert.Equal(TutorPlayMode.Golf, playMode);
        Assert.True(mulligan);
    }
}
