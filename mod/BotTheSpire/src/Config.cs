using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using BotTheSpire.Net;
using BotTheSpire.Tutor;

namespace BotTheSpire;

public sealed partial class Config
{
    public const int CurrentConfigVersion = ConfigMigration.CurrentConfigVersion;

    public static readonly string[] AllCharacters =
    {
        "IRONCLAD", "SILENT", "DEFECT", "NECROBINDER", "REGENT", "FOOL"
    };

    [JsonPropertyName("config_version")] public int ConfigVersion { get; set; } = 0;
    [JsonPropertyName("party_size")] public int PartySize { get; set; } = 4;
    [JsonPropertyName("human_character")] public string HumanCharacter { get; set; } = "IRONCLAD";
    [JsonPropertyName("ai_characters")] public string[] AiCharacters { get; set; } = { "SILENT", "DEFECT", "NECROBINDER" };
    [JsonPropertyName("ai_archetypes")] public string[] AiArchetypes { get; set; } = { "Auto", "Auto", "Auto" };
    [JsonPropertyName("ai_personalities")] public string[] AiPersonalities { get; set; } = { "Balanced", "Balanced", "Balanced" };
    [JsonPropertyName("seat_quirks")] public string[] SeatQuirks { get; set; } =
    {
        Brain.BotSoul.PickDeterministicQuirk(0),
        Brain.BotSoul.PickDeterministicQuirk(1),
        Brain.BotSoul.PickDeterministicQuirk(2),
    };
    [JsonPropertyName("seat_oceans")] public string[] SeatOceans { get; set; } =
    {
        Brain.BotSoul.CanonicalOceanForPersonality("Balanced"),
        Brain.BotSoul.CanonicalOceanForPersonality("Balanced"),
        Brain.BotSoul.CanonicalOceanForPersonality("Balanced"),
    };
    [JsonPropertyName("ai_names")] public string[] AiNames { get; set; } = { "", "", "" };
    [JsonPropertyName("ascension")] public int Ascension { get; set; } = 0;
    [JsonPropertyName("step_delay_ms")] public int StepDelayMs { get; set; } = 550;
    [JsonPropertyName("brain_mode")] public string BrainMode { get; set; } = "purecs"; // "purecs" | "tcp" | "heuristic" (legacy "local" migrated in v5)
    [JsonPropertyName("model_precision")] public string ModelPrecision { get; set; } = "fp16"; // "fp16" | "int8"
    [JsonPropertyName("server_host")] public string ServerHost { get; set; } = "127.0.0.1";
    [JsonPropertyName("server_port")] public int ServerPort { get; set; } = 47801;
    [JsonPropertyName("bot_temperature")] public float BotTemperature { get; set; } = 0.0f;
    [JsonPropertyName("personality_chaos")] public int PersonalityChaos { get; set; } = Brain.BotSoul.ChaosOff; // Max Regret Cap ε: 0=0% (Argmax), 1=1.5%, 2=5%, 3=15% (30% spike)

    /// <summary>
    /// Normalized Max Regret Cap level (<c>ε</c>, 0..3) seen by the engine, independent of <see cref="BotTemperature"/>.
    /// When <c>ε == 0%</c> (<see cref="Brain.BotSoul.ChaosOff"/>), <c>EffectiveTemperature</c> &amp; <c>TcpBrain</c>
    /// strictly enforce pure argmax regardless of <see cref="BotTemperature"/>.
    /// </summary>
    [JsonIgnore]
    public int EffectivePersonalityChaos => Driver.BotPersonalityDisplay.EffectivePlayChaos(BotTemperature, PersonalityChaos);
#if !WORKSHOP_BUILD
    [JsonPropertyName("custom_voice_url")] public string CustomVoiceUrl { get; set; } = "";
    [JsonPropertyName("custom_voice_model")] public string CustomVoiceModel { get; set; } = "";
    [JsonPropertyName("dev_api_enabled")] public bool DevApiEnabled { get; set; } = false;
    [JsonPropertyName("dev_api_port")] public int DevApiPort { get; set; } = 47805;
#endif
    [JsonPropertyName("speech_bubbles")] public bool SpeechBubbles { get; set; } = true;
    [JsonPropertyName("enable_free_chat_box")] public bool EnableFreeChatBox { get; set; } = false;
    [JsonPropertyName("bot_insanity_level")] public int BotInsanityLevel { get; set; } = BotInsanityDefault; // 1=Quiet, 2=Chill, 3=Lively (Default), 4=Rowdy, 5=Full Insanity
    [JsonPropertyName("dialog_duration_scale")] public float DialogDurationScale { get; set; } = 3.0f; // 1.0 Fast, 2.0 Medium, 3.0 Long (default), 4.0 Extra Long
    [JsonPropertyName("trash_talk_level")] public int TrashTalkLevel { get; set; } = 0; // 0 = OFF, 1 = Mild, 2 = Spicy
    [JsonPropertyName("roast_duration_sec")] public double RoastDurationSec { get; set; } = 14.0;
    [JsonPropertyName("hold_wait_seconds")] public int HoldWaitSeconds { get; set; } = 16; // 0 = Until ▶ Go, else seconds (10/16/25)
    [JsonPropertyName("smart_human_yield")] public bool SmartHumanYield { get; set; } = true;
    [JsonPropertyName("bot_chemistry_enabled")] public bool BotChemistryEnabled { get; set; } = true;
    [JsonPropertyName("emergent_moments_enabled")] public bool EmergentMomentsEnabled { get; set; } = true;
    [JsonPropertyName("show_activity_toasts")] public bool ShowActivityToasts { get; set; } = true;
    [JsonPropertyName("low_spec_mode")] public bool LowSpecMode { get; set; } = false;
    [JsonPropertyName("seen_yield_tip")] public bool SeenYieldTip { get; set; } = false;
    [JsonPropertyName("auto_launch_on_menu")] public bool AutoLaunchOnMenu { get; set; } = false;
    [JsonPropertyName("auto_continue_on_menu")] public bool AutoContinueOnMenu { get; set; } = false;
    [JsonPropertyName("auto_test_native_host")] public bool AutoTestNativeHost { get; set; } = false;
    [JsonPropertyName("auto_test_native_resume")] public bool AutoTestNativeResume { get; set; } = false;
    [JsonPropertyName("toggle_key")] public string ToggleKey { get; set; } = "F5";
    [JsonPropertyName("follow_human_map_vote")] public bool FollowHumanMapVote { get; set; } = true;
    [JsonPropertyName("bot_map_drawing")] public bool BotMapDrawing { get; set; } = true;
    [JsonPropertyName("idle_map_doodling")] public bool IdleMapDoodling { get; set; } = true;
    [JsonPropertyName("sketch_wait_seconds")] public int SketchWaitSeconds { get; set; } = 5; // presets: 2s / 5s (Default) / 8s, clamped [1, 15]
    [JsonPropertyName("show_map_color_legend")] public bool ShowMapColorLegend { get; set; } = true;
    [JsonPropertyName("show_squad_superlatives")] public bool ShowSquadSuperlatives { get; set; } = true;
    [JsonPropertyName("tutor_what_if_mode")] public bool TutorWhatIfMode { get; set; } = false;
    [JsonPropertyName("tutor_play_mode")]
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public TutorPlayMode TutorPlayMode { get; set; } = TutorPlayMode.Live;
    [JsonPropertyName("golf_mulligan_on_blunder")] public bool GolfMulliganOnBlunder { get; set; } = false;
    [JsonPropertyName("tutor_blunder_threshold_pct")] public float TutorBlunderThresholdPct { get; set; } = 5.0f;
    [JsonPropertyName("show_tutor_move_badges")] public bool ShowTutorMoveBadges { get; set; } = true;
    [JsonPropertyName("shinigami_mode")] public bool ShinigamiMode { get; set; } = false; // 👁 Shinigami Eyes neural glass-box HUD (F7); OFF = zero telemetry capture
    [JsonPropertyName("ui_scale_override")] public float UiScaleOverride { get; set; } = 0.0f; // 0 = Auto, else 0.85 / 1.00 / 1.15 / 1.30 / 1.50
    [JsonPropertyName("bug_report_endpoint_url")] public string BugReportEndpointUrl { get; set; } = ""; // Optional override for user-initiated Bug Report cloud upload

    [JsonIgnore]
    public float UiScale
    {
        get => UiScaleOverride;
        set => UiScaleOverride = NormalizeUiScaleOverride(value);
    }

    public static readonly float[] UiScalePresets = Ui.UiScaleMath.Presets;

    [JsonIgnore]
    public int RoastDurationSeconds
    {
        get => (int)Math.Round(Math.Clamp(RoastDurationSec, 4.0, 30.0));
        set => RoastDurationSec = Math.Clamp(value, 4.0, 30.0);
    }

    public const int BotInsanityMin = 1;
    public const int BotInsanityMax = 5;
    public const int BotInsanityDefault = 3;

    public int EffectiveBotInsanityLevel => NormalizeBotInsanityLevel(BotInsanityLevel);

    public int EffectiveStepDelayMs => LowSpecMode ? Math.Max(650, StepDelayMs) : StepDelayMs;
    public string EffectiveModelPrecision => LowSpecMode || string.Equals(ModelPrecision, "int8", StringComparison.OrdinalIgnoreCase) ? "int8" : "fp16";
    public int EffectiveLocalThreads => LowSpecMode ? 2 : Math.Clamp(System.Environment.ProcessorCount / 2, 4, 6);
    public ulong EffectiveRoastDurationMs => (ulong)Math.Round(Math.Clamp(RoastDurationSec, 4.0, 30.0) * 1000.0);

    public int MaxVoiceChainDepth => EffectiveBotInsanityLevel switch
    {
        1 => 1,
        2 => 2,
        3 => 3,
        4 => 4,
        _ => 5,
    };

    public int MaxPileOnResponders => EffectiveBotInsanityLevel switch
    {
        1 => 1,
        2 => 1,
        3 => 2,
        4 => 3,
        _ => 3,
    };

    public ulong EffectiveChemistryCooldownMs => EffectiveBotInsanityLevel switch
    {
        1 => 20_000UL,
        2 => 14_000UL,
        3 => 10_000UL,
        4 => 6_000UL,
        _ => 3_500UL,
    };

    public ulong EffectiveBanterCooldownMs => EffectiveBotInsanityLevel switch
    {
        1 => 20_000UL,
        2 => 14_000UL,
        3 => 9_000UL,
        4 => 5_000UL,
        _ => 3_500UL,
    };

    public ulong EffectiveBanterImmediateCooldownMs => EffectiveBotInsanityLevel switch
    {
        1 => 8_000UL,
        2 => 6_000UL,
        3 => 4_500UL,
        4 => 3_000UL,
        _ => 2_000UL,
    };

    public ulong EffectiveBanterHypeCooldownMs => EffectiveBotInsanityLevel switch
    {
        1 => 22_000UL,
        2 => 16_000UL,
        3 => 11_000UL,
        4 => 6_500UL,
        _ => 4_000UL,
    };

    public static int NormalizeBotInsanityLevel(int lvl) => Math.Clamp(lvl, BotInsanityMin, BotInsanityMax);

    public static string FormatBotInsanityShortLabel(int lvl) => NormalizeBotInsanityLevel(lvl) switch
    {
        1 => "Quiet",
        2 => "Chill",
        3 => "Lively",
        4 => "Rowdy",
        _ => "2AM",
    };

    public static string FormatBotInsanityLabel(int lvl) => NormalizeBotInsanityLevel(lvl) switch
    {
        1 => "1 · Quiet",
        2 => "2 · Chill",
        3 => "3 · Lively (Default)",
        4 => "4 · Rowdy",
        _ => "5 · 2AM",
    };

    public static string FormatBotInsanityTooltip(int lvl) => NormalizeBotInsanityLevel(lvl) switch
    {
        1 => "Talk & map doodles only — never changes gameplay skill. (1 Quiet: 1 responder max, long 20s cooldowns, 0 idle map doodles.)",
        2 => "Talk & map doodles only — never changes gameplay skill. (2 Chill: 1 responder, 14s cooldowns, max 2 idle map doodle beats.)",
        3 => "Talk & map doodles only — never changes gameplay skill. (3 Lively: up to 2 bots pile on, 9-10s cooldowns, up to 4 idle map beats.)",
        4 => "Talk & map doodles only — never changes gameplay skill. (4 Rowdy: up to 3 bots pile on in staggered chains, 5-6s cooldowns, up to 8 idle map beats.)",
        _ => "Talk & map doodles only — never changes gameplay skill. (5 2AM: all 3 bots pile on drawings, chat & blunders in 1.4-2.0s chains + up to 14 idle map beats!)",
    };

    public ulong ScalePassiveDialogDurationMs(ulong baseDurationMs)
    {
        float scale = Math.Clamp(DialogDurationScale, 0.5f, 5.0f);
        double scaledMs = baseDurationMs * (double)scale;
        return (ulong)Math.Round(Math.Clamp(scaledMs, 2500.0, 28000.0));
    }

    public static float NextDialogDurationScale(float cur) => cur switch
    {
        < 1.5f => 2.0f,
        < 2.5f => 3.0f,
        < 3.5f => 4.0f,
        _ => 1.0f,
    };

    public static string FormatDialogDurationScaleLabel(float scale)
    {
        float s = Math.Clamp(scale, 0.5f, 5.0f);
        return s switch
        {
            <= 1.25f => "1× · Fast (~4s)",
            <= 2.25f => "2× · Medium (~8s)",
            <= 3.25f => "3× · Long (~12s)",
            >= 3.75f => "4× · Extra Long (~16s)",
            _ => $"{s:0.#}×",
        };
    }

    public static double NextRoastDurationSec(double cur) => cur switch
    {
        < 11.0 => 14.0,
        < 17.0 => 20.0,
        < 24.0 => 28.0,
        _ => 8.0,
    };

    public static string FormatRoastDurationLabel(double sec) => $"{Math.Clamp(sec, 4.0, 30.0):0}s";

    public static float NextTutorBlunderThresholdPct(float cur) => cur switch
    {
        < 4.0f => 5.0f,
        < 6.5f => 8.0f,
        _ => 3.0f,
    };

    public static string FormatTutorBlunderThresholdLabel(float pct) => $"{Math.Clamp(pct, 1.0f, 25.0f):0.#}%";

    public static float NormalizeUiScaleOverride(float val) =>
        Ui.UiScaleMath.NormalizeOverride(val);

    public static float NextUiScaleOverride(float cur) => cur switch
    {
        <= 0.01f => 0.85f,
        < 0.92f => 1.00f,
        < 1.08f => 1.15f,
        < 1.22f => 1.30f,
        < 1.40f => 1.50f,
        _ => 0.85f,
    };

    public static string FormatUiScaleOverrideLabel(float val) =>
        val <= 0.01f ? "Auto" : $"{Math.Round(Math.Clamp(val, Ui.UiScaleMath.MinScale, Ui.UiScaleMath.MaxScale) * 100f):0}%";

    public void ResetOptionsToDefaults()
    {
        StepDelayMs = 550;
        BrainMode = "purecs";
        ModelPrecision = "fp16";
        BotTemperature = 0.0f;
        PersonalityChaos = Brain.BotSoul.ChaosOff;
#if !WORKSHOP_BUILD
        CustomVoiceUrl = "";
        CustomVoiceModel = "";
#endif
        SpeechBubbles = true;
        EnableFreeChatBox = false;
        BotInsanityLevel = BotInsanityDefault;
        DialogDurationScale = 3.0f;
        TrashTalkLevel = 0;
        RoastDurationSec = 14.0;
        HoldWaitSeconds = 16;
        SmartHumanYield = true;
        BotChemistryEnabled = true;
        EmergentMomentsEnabled = true;
        ShowActivityToasts = true;
        LowSpecMode = false;
        FollowHumanMapVote = true;
        BotMapDrawing = true;
        IdleMapDoodling = true;
        SketchWaitSeconds = 5;
        ShowMapColorLegend = true;
        ShowSquadSuperlatives = true;
        TutorWhatIfMode = false;
        TutorPlayMode = TutorPlayMode.Live;
        GolfMulliganOnBlunder = false;
        TutorBlunderThresholdPct = 5.0f;
        TutorToggleHotkey = Ui.HotkeyPolicy.DefaultTutorHotkey;
        GolfToggleHotkey = Ui.HotkeyPolicy.DefaultGolfHotkey;
        ShinigamiToggleHotkey = Ui.HotkeyPolicy.DefaultShinigamiHotkey;
        ShowTutorMoveBadges = true;
        SetAllTutorSurfaces(true);
        ShinigamiMode = false;
        SquadPanelOpenOnStart = DefaultSquadPanelOpenOnStart;
        ResetSquadPanelPosition();
        UiScaleOverride = 0.0f;
        ConfigVersion = CurrentConfigVersion;
    }

    public static string FormatTutorPlayModeLabel(TutorPlayMode mode) =>
        mode == TutorPlayMode.Golf ? "⛳ Golf" : "Live";

    public static Config CreateDefault() => new Config
    {
        ConfigVersion = CurrentConfigVersion,
        BrainMode = "purecs",
        TutorPlayMode = TutorPlayMode.Live,
        GolfMulliganOnBlunder = false,
        ShowTutorMoveBadges = true,
        EnableFreeChatBox = false,
    };

    public bool MigrateIfNeeded()
    {
        bool showBadges = ShowTutorMoveBadges;
        TutorPlayMode playMode = TutorPlayMode;
        bool mulligan = GolfMulliganOnBlunder;
        bool enableFreeChatBox = EnableFreeChatBox;
        string brainMode = BrainMode ?? "";
        string tutorToggleHotkey = TutorToggleHotkey ?? "";
        if (!ConfigMigration.Apply(
            ConfigVersion,
            ref showBadges,
            ref playMode,
            ref mulligan,
            ref enableFreeChatBox,
            ref brainMode,
            ref tutorToggleHotkey,
            out int newVersion))
        {
            return false;
        }
        ShowTutorMoveBadges = showBadges;
        TutorPlayMode = playMode;
        GolfMulliganOnBlunder = mulligan;
        EnableFreeChatBox = enableFreeChatBox;
        BrainMode = brainMode;
        TutorToggleHotkey = tutorToggleHotkey;
        ConfigVersion = newVersion;
        return true;
    }

    public void EnsureSeatSoulArrays()
    {
        if (AiPersonalities == null || AiPersonalities.Length < 3)
        {
            AiPersonalities = new[] { Driver.BotPersonality.Balanced, Driver.BotPersonality.Balanced, Driver.BotPersonality.Balanced };
        }
        if (SeatQuirks == null || SeatQuirks.Length < 3)
        {
            string[] padded = new string[3];
            for (int i = 0; i < 3; i++)
            {
                string raw = (SeatQuirks != null && i < SeatQuirks.Length) ? SeatQuirks[i] : "";
                string clean = Brain.BotSoul.SanitizeQuirk(raw);
                padded[i] = string.IsNullOrEmpty(clean) ? Brain.BotSoul.PickDeterministicQuirk(i) : clean;
            }
            SeatQuirks = padded;
        }
        else
        {
            for (int i = 0; i < SeatQuirks.Length; i++)
            {
                string clean = Brain.BotSoul.SanitizeQuirk(SeatQuirks[i]);
                SeatQuirks[i] = string.IsNullOrEmpty(clean) ? Brain.BotSoul.PickDeterministicQuirk(i) : clean;
            }
        }

        if (SeatOceans == null || SeatOceans.Length < 3)
        {
            string[] padded = new string[3];
            for (int i = 0; i < 3; i++)
            {
                string raw = (SeatOceans != null && i < SeatOceans.Length) ? SeatOceans[i] : "";
                string pers = i < AiPersonalities.Length ? AiPersonalities[i] : Driver.BotPersonality.Balanced;
                padded[i] = Brain.BotSoul.NormalizeOcean(raw, pers);
            }
            SeatOceans = padded;
        }
        else
        {
            for (int i = 0; i < SeatOceans.Length; i++)
            {
                string pers = i < AiPersonalities.Length ? AiPersonalities[i] : Driver.BotPersonality.Balanced;
                SeatOceans[i] = Brain.BotSoul.NormalizeOcean(SeatOceans[i], pers);
            }
        }
    }

    public string GetSeatQuirk(int slotIdx)
    {
        EnsureSeatSoulArrays();
        if (slotIdx >= 0 && slotIdx < SeatQuirks.Length && !string.IsNullOrWhiteSpace(SeatQuirks[slotIdx]))
        {
            return SeatQuirks[slotIdx];
        }
        return Brain.BotSoul.PickDeterministicQuirk(slotIdx);
    }

    public string GetSeatOcean(int slotIdx, string? personalityOverride = null)
    {
        EnsureSeatSoulArrays();
        string pers = !string.IsNullOrWhiteSpace(personalityOverride)
            ? Driver.BotPersonality.Normalize(personalityOverride)
            : (slotIdx >= 0 && slotIdx < AiPersonalities.Length
                ? Driver.BotPersonality.Normalize(AiPersonalities[slotIdx])
                : Driver.BotPersonality.Balanced);
        if (slotIdx >= 0 && slotIdx < SeatOceans.Length && !string.IsNullOrWhiteSpace(SeatOceans[slotIdx]))
        {
            return Brain.BotSoul.NormalizeOcean(SeatOceans[slotIdx], pers);
        }
        return Brain.BotSoul.CanonicalOceanForPersonality(pers);
    }

    public static string FormatTrashTalkLabel(int lvl) => lvl switch
    {
        1 => "Mild (Playful)",
        2 => "Spicy (Roast Mode)",
        _ => "OFF",
    };

    public static int NormalizeHoldWaitSeconds(int sec) => sec <= 0 ? 0 : Math.Clamp(sec, 5, 120);

    public static int NextHoldWaitSeconds(int cur) => cur switch
    {
        <= 0 => 10,
        <= 12 => 16,
        <= 20 => 25,
        _ => 0,
    };

    public static string FormatHoldWaitLabel(int sec) => sec <= 0 ? "Until ▶ Go" : $"{sec}s";

    public static int NormalizeSketchWaitSeconds(int sec) => Math.Clamp(sec, 1, 15);

    public static string FormatSketchWaitLabel(int sec)
    {
        int norm = NormalizeSketchWaitSeconds(sec);
        return norm == 5 ? "5s (Default)" : $"{norm}s";
    }

    public static float NormalizeTutorThresholdPct(float pct) =>
        float.IsFinite(pct) ? Math.Clamp(pct, 1.0f, 20.0f) : 5.0f;

    public static float NextTutorThresholdPct(float cur) => cur switch
    {
        <= 3.5f => 5.0f,
        <= 6.5f => 8.0f,
        _ => 3.0f,
    };

    public static string FormatTutorThresholdLabel(float pct) => pct switch
    {
        <= 3.5f => "3% (Strict)",
        <= 6.5f => "5% (Balanced)",
        <= 8.5f => "8% (Relaxed)",
        _ => $"{pct:0.#}%",
    };

    public static string FormatCharTitle(string? c)
    {
        string norm = NormalizeChar(c);
        return norm switch
        {
            "IRONCLAD" => "Ironclad",
            "SILENT" => "Silent",
            "DEFECT" => "Defect",
            "NECROBINDER" => "Necrobinder",
            "REGENT" => "Regent",
            "FOOL" => "The Fool",
            _ => norm,
        };
    }

    public string[] BuildLineup()
    {
        int n = Math.Clamp(PartySize, 2, 4);
        string[] res = new string[n];
        res[0] = NormalizeChar(HumanCharacter);
        for (int i = 1; i < n; i++)
        {
            string raw = (AiCharacters != null && i - 1 < AiCharacters.Length) ? AiCharacters[i - 1] : "IRONCLAD";
            res[i] = NormalizeChar(raw);
        }
        return res;
    }

    public static string NormalizeChar(string? c)
    {
        if (string.IsNullOrWhiteSpace(c)) return "IRONCLAD";
        string u = c.Trim().ToUpperInvariant();
        foreach (string ok in AllCharacters)
        {
            if (ok == u) return ok;
        }
        return "IRONCLAD";
    }

    public static Config Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                string json = File.ReadAllText(path);
                Config? cfg = JsonSerializer.Deserialize<Config>(json);
                if (cfg != null)
                {
                    cfg.PartySize = Math.Clamp(cfg.PartySize, 2, 4);
                    cfg.Ascension = Math.Clamp(cfg.Ascension, 0, 10);
                    cfg.StepDelayMs = Math.Clamp(cfg.StepDelayMs, 150, 2000);
                    cfg.BotTemperature = Math.Clamp(cfg.BotTemperature, 0.0f, 2.0f);
                    cfg.PersonalityChaos = Brain.BotSoul.NormalizePersonalityChaos(cfg.PersonalityChaos);
                    cfg.BotInsanityLevel = NormalizeBotInsanityLevel(cfg.BotInsanityLevel);
#if !WORKSHOP_BUILD
                    cfg.CustomVoiceUrl = (cfg.CustomVoiceUrl ?? "").Trim();
                    cfg.CustomVoiceModel = (cfg.CustomVoiceModel ?? "").Trim();
                    if (cfg.DevApiPort < 0 || cfg.DevApiPort > 65535 || (cfg.DevApiPort > 0 && cfg.DevApiPort < 1024))
                    {
                        cfg.DevApiPort = 47805;
                    }
#endif
                    cfg.DialogDurationScale = float.IsFinite(cfg.DialogDurationScale)
                        ? Math.Clamp(cfg.DialogDurationScale, 0.5f, 5.0f)
                        : 3.0f;
                    cfg.TrashTalkLevel = Math.Clamp(cfg.TrashTalkLevel, 0, 2);
                    cfg.RoastDurationSec = double.IsFinite(cfg.RoastDurationSec)
                        ? Math.Clamp(cfg.RoastDurationSec, 4.0, 30.0)
                        : 14.0;
                    cfg.HoldWaitSeconds = NormalizeHoldWaitSeconds(cfg.HoldWaitSeconds);
                    cfg.SketchWaitSeconds = NormalizeSketchWaitSeconds(cfg.SketchWaitSeconds);
                    cfg.TutorBlunderThresholdPct = NormalizeTutorThresholdPct(cfg.TutorBlunderThresholdPct);
                    cfg.TutorPlayMode = TutorGolfGrader.NormalizePlayMode(cfg.TutorPlayMode);
                    cfg.NormalizeTutorSurfaces();
                    cfg.UiScaleOverride = float.IsFinite(cfg.UiScaleOverride)
                        ? NormalizeUiScaleOverride(cfg.UiScaleOverride)
                        : 0.0f;
                    if (cfg.ServerPort == 47800) cfg.ServerPort = 47801; // migrate MVP default port to dedicated 6-char brain server
                    if (cfg.AiCharacters == null || cfg.AiCharacters.Length < 3)
                    {
                        cfg.AiCharacters = new[] { "SILENT", "DEFECT", "NECROBINDER" };
                    }
                    if (cfg.AiArchetypes == null || cfg.AiArchetypes.Length < 3)
                    {
                        string[] padded = new[] { "Auto", "Auto", "Auto" };
                        if (cfg.AiArchetypes != null)
                        {
                            for (int i = 0; i < Math.Min(cfg.AiArchetypes.Length, 3); i++)
                            {
                                padded[i] = string.IsNullOrWhiteSpace(cfg.AiArchetypes[i]) ? "Auto" : cfg.AiArchetypes[i];
                            }
                        }
                        cfg.AiArchetypes = padded;
                    }
                    for (int i = 0; i < 3; i++)
                    {
                        cfg.AiArchetypes[i] = Brain.ArchetypeTilt.NormalizeArchetype(cfg.AiCharacters[i], cfg.AiArchetypes[i]);
                    }
                    if (cfg.AiPersonalities == null || cfg.AiPersonalities.Length < 3)
                    {
                        string[] paddedPers = new[] { Driver.BotPersonality.Balanced, Driver.BotPersonality.Balanced, Driver.BotPersonality.Balanced };
                        if (cfg.AiPersonalities != null)
                        {
                            for (int i = 0; i < Math.Min(cfg.AiPersonalities.Length, 3); i++)
                            {
                                paddedPers[i] = Driver.BotPersonality.Normalize(cfg.AiPersonalities[i]);
                            }
                        }
                        cfg.AiPersonalities = paddedPers;
                    }
                    else
                    {
                        for (int i = 0; i < cfg.AiPersonalities.Length; i++)
                        {
                            cfg.AiPersonalities[i] = Driver.BotPersonality.Normalize(cfg.AiPersonalities[i]);
                        }
                    }
                    if (cfg.AiNames == null || cfg.AiNames.Length < 3)
                    {
                        string[] normalizedNames = { "", "", "" };
                        if (cfg.AiNames != null)
                        {
                            for (int i = 0; i < Math.Min(cfg.AiNames.Length, 3); i++)
                            {
                                normalizedNames[i] = BotNameGenerator.Sanitize(cfg.AiNames[i]);
                            }
                        }
                        cfg.AiNames = normalizedNames;
                    }
                    else
                    {
                        for (int i = 0; i < cfg.AiNames.Length; i++)
                        {
                            cfg.AiNames[i] = BotNameGenerator.Sanitize(cfg.AiNames[i]);
                        }
                    }
                    cfg.EnsureSeatSoulArrays();
                    if (string.IsNullOrWhiteSpace(cfg.BrainMode))
                    {
                        cfg.BrainMode = "purecs";
                    }
                    if (cfg.MigrateIfNeeded())
                    {
                        cfg.Save(path);
                    }
                    return cfg;
                }
            }
        }
        catch (Exception e)
        {
            Log.Warn($"Config load failed ({path}): {e.Message}");
        }
        return CreateDefault();
    }

    public void Save(string path)
    {
        try
        {
            if (ConfigVersion < CurrentConfigVersion)
            {
                ConfigVersion = CurrentConfigVersion;
            }
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            string tmpPath = path + ".tmp";
            File.WriteAllText(tmpPath, json);
            File.Move(tmpPath, path, overwrite: true);
        }
        catch (Exception e)
        {
            Log.Warn($"Config save failed ({path}): {e.Message}");
        }
    }
}
