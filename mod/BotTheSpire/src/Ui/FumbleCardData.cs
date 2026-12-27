using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace BotTheSpire.Ui;

/// <summary>
/// The five shareable PNG card templates rendered by <see cref="FumbleCardRenderer"/>:
/// <list type="bullet">
///   <item><see cref="ConceptA_FomoReceipt"/> — 900x1200 Dark-Parchment FOMO Fumble Receipt</item>
///   <item><see cref="ConceptB_CurseCard"/> — 900x1200 Collectible STS2 Curse Card Plaque</item>
///   <item><see cref="ConceptC_BotReceipt"/> — 900x1200 Co-op Bot Crime Receipt (Co-op only)</item>
///   <item><see cref="ConceptD_WideAutopsy"/> — 1280x720 3-Act Run Autopsy &amp; WPA / Solo Turn Quality</item>
///   <item><see cref="ConceptE_CarryTrophy"/> — 900x1200 Victory Flex / Carried The Chaos Trophy</item>
/// </list>
/// </summary>
public enum FumbleCardTemplate
{
    ConceptA_FomoReceipt = 0,
    ConceptB_CurseCard = 1,
    ConceptC_BotReceipt = 2,
    ConceptD_WideAutopsy = 3,
    ConceptE_CarryTrophy = 4,
}

/// <summary>
/// Semantic sign/color polarity for win-probability deltas (<c>ΔP(win)</c>) and WPA values:
/// positive gains are green/sage, negative losses are red/crimson, and flat/clip snapshots are neutral.
/// </summary>
public enum FumbleDeltaTone
{
    Negative = 0,
    Neutral = 1,
    Positive = 2,
}

/// <summary>Single floor sample along a run's win-probability trajectory sparkline.</summary>
public sealed class FumbleSparkPoint
{
    public int Floor { get; set; }
    public int Act { get; set; } = 1;
    public float WinProb { get; set; } = 0.5f;
    public float DeltaPwin { get; set; }
    public int ActorSeat { get; set; } = -1;
    public string Tag { get; set; } = "";
    public string CalloutLabel { get; set; } = "";

    public FumbleSparkPoint() { }

    public FumbleSparkPoint(
        int floor,
        int act,
        float winProb,
        float deltaPwin = 0f,
        int actorSeat = -1,
        string tag = "",
        string calloutLabel = "")
    {
        Floor = floor;
        Act = act;
        WinProb = Clamp01(winProb);
        DeltaPwin = deltaPwin;
        ActorSeat = actorSeat;
        Tag = tag ?? "";
        CalloutLabel = calloutLabel ?? "";
    }

    private static float Clamp01(float v) => v < 0f ? 0f : (v > 1f ? 1f : v);
}

/// <summary>Per-seat Win Probability Added (WPA) summary used by Concept D (Co-op) and Concept E.</summary>
public sealed class FumbleWpaBar
{
    public int Seat { get; set; }
    public string DisplayName { get; set; } = "";
    public string CharacterId { get; set; } = "IRONCLAD";
    public bool IsAi { get; set; }
    public float WpaDelta { get; set; }
    public float GmAgreement { get; set; }
    public string RoleSubtitle { get; set; } = "";
    public string SoulTag { get; set; } = "";
    public string WorstCrimeQuote { get; set; } = "";
}

/// <summary>Single verbatim chat bubble shown on Concept C (Co-op Bot Crime Receipt).</summary>
public sealed class FumbleChatEntry
{
    public string Speaker { get; set; } = "";
    public string Timestamp { get; set; } = "";
    public string Text { get; set; } = "";
    public bool IsBot { get; set; }

    public FumbleChatEntry() { }

    public FumbleChatEntry(string speaker, string timestamp, string text, bool isBot)
    {
        Speaker = speaker ?? "";
        Timestamp = timestamp ?? "";
        Text = text ?? "";
        IsBot = isBot;
    }
}

/// <summary>Solo-only turn quality counters for Concept D's 1P Solo adaptive bottom-left panel.</summary>
public sealed class FumbleTurnQualityBreakdown
{
    public int ClutchCount { get; set; }
    public int GmBestCount { get; set; }
    public int InaccuracyCount { get; set; }
    public int FumbleCount { get; set; }
    public string MvpCardOrRelic { get; set; } = "";
    public int LowestHpSurvived { get; set; }
}

/// <summary>
/// A captured turning-point moment (biggest fumble, clutch save, bot crime, or manual F9 clip).
/// Pure C# — optional <see cref="CapturedImageHandle"/> holds a Godot Image/Texture2D at runtime
/// without coupling this DTO file to GodotSharp.
/// </summary>
public sealed class FumbleMomentCard
{
    public string MomentKind { get; set; } = "Fumble";
    public int Act { get; set; } = 1;
    public int Floor { get; set; } = 1;
    public int Turn { get; set; } = 1;
    public string EncounterName { get; set; } = "";
    public int Hp { get; set; } = 50;
    public int MaxHp { get; set; } = 75;
    public int IncomingDamage { get; set; }
    public int EnergyLeft { get; set; }
    public float WinProbBefore { get; set; } = 0.5f;
    public float WinProbAfter { get; set; } = 0.5f;
    public float DeltaPwin => WinProbAfter - WinProbBefore;
    public string PlayedSummary { get; set; } = "";
    public string PlayedDetail { get; set; } = "";
    public string GmPickSummary { get; set; } = "";
    public string GmPickDetail { get; set; } = "";
    public float GmConfidence { get; set; } = 0.85f;
    public string GroundedWhy { get; set; } = "";
    public string CurseFlavorQuote { get; set; } = "";
    public string? OffendingBotName { get; set; }
    public string? OffendingBotCharacterId { get; set; }
    public string? OffendingBotSoul { get; set; }
    public int? BotTiltPercent { get; set; }
    public string BotStampLabel { get; set; } = "CERTIFIED THROW";
    public List<FumbleChatEntry> RecentChat { get; set; } = new List<FumbleChatEntry>();

    /// <summary>
    /// Optional runtime image handle (e.g., <c>Godot.Image</c> or <c>Godot.Texture2D</c>) captured from
    /// the Film Room ring buffer. Kept typed as <c>object?</c> so this file stays 100% pure C#.
    /// </summary>
    public object? CapturedImageHandle { get; set; }

    public bool IsManualClip =>
        string.Equals(MomentKind, "ManualClip", StringComparison.OrdinalIgnoreCase);

    public bool IsBotReceiptMoment =>
        !string.IsNullOrWhiteSpace(OffendingBotName)
        || string.Equals(MomentKind, "BotCrime", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Self-contained run payload powering all 5 Film Room card templates.
/// Designed for a 1-to-1 bridge from <c>FilmRoomTracker.BuildSummary()</c> as well as
/// standalone demo rendering and xUnit verification.
/// </summary>
public sealed class FumbleCardPayload
{
    public string Seed { get; set; } = "4K9M-8XP2-Q7T1";
    public bool IsSolo { get; set; } = true;
    public bool IsVictory { get; set; }
    public int Ascension { get; set; }
    public int Act { get; set; } = 1;
    public int FinalFloor { get; set; } = 1;
    public string RunDurationText { get; set; } = "42m 10s";
    public string HostDisplayName { get; set; } = "You";
    public string HostCharacterId { get; set; } = "IRONCLAD";
    public int SquadSize { get; set; } = 1;
    public float HostGmAgreement { get; set; } = 0.764f;
    public float PeakWinProb { get; set; } = 0.846f;
    public int ClutchTurnCount { get; set; }
    public int MajorFumbleCount { get; set; }
    public float CumulativeBotThrowOvercome { get; set; }
    public string CarryGrade { get; set; } = "S+";
    public List<FumbleSparkPoint> Trajectory { get; set; } = new List<FumbleSparkPoint>();
    public List<FumbleWpaBar> SeatWpas { get; set; } = new List<FumbleWpaBar>();
    public FumbleTurnQualityBreakdown SoloTurnQuality { get; set; } = new FumbleTurnQualityBreakdown();
    public List<FumbleMomentCard> Moments { get; set; } = new List<FumbleMomentCard>();

    /// <summary>
    /// True only in Co-op runs that actually contain at least one bot-attributed moment or AI seat WPA.
    /// Always <c>false</c> in 1P Solo runs so Solo cards never show bot clutter.
    /// </summary>
    public bool HasBotReceipts =>
        !IsSolo && (
            Moments.Any(m => m != null && m.IsBotReceiptMoment)
            || SeatWpas.Any(w => w != null && w.IsAi));

    /// <summary>
    /// Returns the ordered list of moments eligible for preview and <c>◀ Prev / Next ▶</c> switching
    /// on <paramref name="template"/>. All <c>ManualClip</c> (<c>F9</c>) moments ALWAYS appear cleanly
    /// on BOTH Solo and Co-op templates so clicking <c>Next ▶</c> flips cleanly across every saved clip.
    /// </summary>
    public List<FumbleMomentCard> SelectMomentsForTemplate(FumbleCardTemplate template)
    {
        var all = new List<FumbleMomentCard>(Moments.Count);
        for (int i = 0; i < Moments.Count; i++)
        {
            if (Moments[i] != null)
            {
                all.Add(Moments[i]);
            }
        }
        if (all.Count == 0) return all;

        if (template == FumbleCardTemplate.ConceptC_BotReceipt)
        {
            var preferred = new List<FumbleMomentCard>(all.Count);
            for (int i = 0; i < all.Count; i++)
            {
                if (all[i].IsBotReceiptMoment || all[i].IsManualClip)
                {
                    preferred.Add(all[i]);
                }
            }
            if (preferred.Count > 0) return preferred;
        }

        return all;
    }

    /// <summary>Selects a safe moment at <paramref name="momentIndex"/>, preferring bot &amp; manual clip moments when rendering Concept C.</summary>
    public FumbleMomentCard ResolveMoment(FumbleCardTemplate template, int momentIndex)
    {
        List<FumbleMomentCard> candidates = SelectMomentsForTemplate(template);
        if (candidates.Count == 0)
        {
            return new FumbleMomentCard
            {
                Act = Math.Max(1, Act),
                Floor = Math.Max(1, FinalFloor),
                Turn = 1,
                EncounterName = "The Spire",
                PlayedSummary = "End Turn",
                GmPickSummary = "Defend",
                GroundedWhy = "No turning-point moments were captured on this run.",
            };
        }

        int clamped = Math.Clamp(momentIndex, 0, candidates.Count - 1);
        return candidates[clamped];
    }

    /// <summary>
    /// Creates a rich, faithful demo payload for standalone previews, UI iteration, and unit tests.
    /// Strictly enforces zero bot mentions/data when <paramref name="isSolo"/> is <c>true</c>.
    /// </summary>
    public static FumbleCardPayload CreateDemoPayload(bool isSolo, bool isVictory = false)
    {
        if (isSolo)
        {
            return CreateSoloDemoPayload(isVictory);
        }
        return CreateCoopDemoPayload(isVictory);
    }

    private static FumbleCardPayload CreateSoloDemoPayload(bool isVictory)
    {
        var trajectory = isVictory
            ? new List<FumbleSparkPoint>
            {
                new FumbleSparkPoint(1, 1, 0.52f),
                new FumbleSparkPoint(6, 1, 0.59f),
                new FumbleSparkPoint(11, 1, 0.54f),
                new FumbleSparkPoint(14, 1, 0.78f, +0.24f, 0, "clutch", "CLUTCH +24% (F14)"),
                new FumbleSparkPoint(19, 2, 0.71f),
                new FumbleSparkPoint(24, 2, 0.42f, -0.29f, 0, "fumble", "CLOSE CALL -29% (F24)"),
                new FumbleSparkPoint(31, 2, 0.64f, +0.19f, 0, "clutch", "CLUTCH +19% (F31)"),
                new FumbleSparkPoint(38, 3, 0.76f),
                new FumbleSparkPoint(44, 3, 0.61f, -0.15f, 0, "fumble", "-15%"),
                new FumbleSparkPoint(48, 3, 0.88f, +0.17f, 0, "clutch", "CLUTCH +17% (F48)"),
                new FumbleSparkPoint(51, 3, 1.00f, +0.12f, 0, "victory", "100% VICTORY"),
            }
            : new List<FumbleSparkPoint>
            {
                new FumbleSparkPoint(1, 1, 0.52f),
                new FumbleSparkPoint(5, 1, 0.57f),
                new FumbleSparkPoint(9, 1, 0.51f),
                new FumbleSparkPoint(13, 1, 0.63f),
                new FumbleSparkPoint(17, 1, 0.846f, +0.216f, 0, "clutch", "CLUTCH PEAK · 84.6%"),
                new FumbleSparkPoint(21, 2, 0.78f),
                new FumbleSparkPoint(23, 2, 0.742f),
                new FumbleSparkPoint(24, 2, 0.324f, -0.418f, 0, "fumble", "FATAL -41.8% (F24)"),
                new FumbleSparkPoint(30, 2, 0.34f),
                new FumbleSparkPoint(36, 3, 0.29f),
                new FumbleSparkPoint(42, 3, 0.21f),
                new FumbleSparkPoint(48, 3, 0.00f, -0.21f, 0, "defeat", "DEFEAT"),
            };

        var primaryFumble = new FumbleMomentCard
        {
            MomentKind = "Fumble",
            Act = 2,
            Floor = 24,
            Turn = 2,
            EncounterName = "Nibbit",
            Hp = 29,
            MaxHp = 75,
            IncomingDamage = 18,
            EnergyLeft = 2,
            WinProbBefore = 0.742f,
            WinProbAfter = 0.324f,
            PlayedSummary = "Strike → Nibbit",
            PlayedDetail = "Dealt 6 dmg · Left 18 incoming damage unblocked with Defend sitting in hand.",
            GmPickSummary = "Defend + Bash",
            GmPickDetail = "Blocked 11 dmg & applied 2 Vulnerable · Preserved HP above Turn-3 lethal range.",
            GmConfidence = 0.88f,
            GroundedWhy = "Taking 18 unblocked damage at 29/75 HP dropped you below Nibbit's Turn-3 multi-hit lethal threshold, forcing panic blocks on every remaining Act II floor. Playing Defend + Bash saved 11 HP immediately and locked in a guaranteed 2-turn kill through Vulnerable.",
            CurseFlavorQuote = "\"You had Defend in hand.\nYou chose violence.\"",
            OffendingBotName = null,
            OffendingBotCharacterId = null,
            OffendingBotSoul = null,
            BotTiltPercent = null,
            RecentChat = new List<FumbleChatEntry>(),
        };

        var clutchMoment = new FumbleMomentCard
        {
            MomentKind = "Clutch",
            Act = 1,
            Floor = 17,
            Turn = 4,
            EncounterName = "Act I Boss",
            Hp = 14,
            MaxHp = 75,
            IncomingDamage = 24,
            EnergyLeft = 0,
            WinProbBefore = 0.630f,
            WinProbAfter = 0.846f,
            PlayedSummary = "Shrug It Off+ → Impervious",
            PlayedDetail = "Full-blocked 24 lethal damage and drew into Bash for next-turn lethal.",
            GmPickSummary = "Shrug It Off+ → Impervious",
            GmPickDetail = "Exact Grandmaster line — maximized block while preserving draw cycle.",
            GmConfidence = 0.94f,
            GroundedWhy = "Holding Impervious for the multi-hit turn preserved 14 HP and set up exact lethal on Turn 5 without spending a potion.",
            CurseFlavorQuote = "\"Exact lethal math.\nNot even close.\"",
            OffendingBotName = null,
            OffendingBotCharacterId = null,
            OffendingBotSoul = null,
            BotTiltPercent = null,
            RecentChat = new List<FumbleChatEntry>(),
        };

        return new FumbleCardPayload
        {
            Seed = "4K9M-8XP2-Q7T1",
            IsSolo = true,
            IsVictory = isVictory,
            Ascension = 10,
            Act = 3,
            FinalFloor = isVictory ? 51 : 48,
            RunDurationText = isVictory ? "44m 22s" : "39m 14s",
            HostDisplayName = "You",
            HostCharacterId = "IRONCLAD",
            SquadSize = 1,
            HostGmAgreement = isVictory ? 0.914f : 0.764f,
            PeakWinProb = isVictory ? 1.00f : 0.846f,
            ClutchTurnCount = isVictory ? 6 : 4,
            MajorFumbleCount = isVictory ? 1 : 2,
            CumulativeBotThrowOvercome = 0f,
            CarryGrade = isVictory ? "S" : "B+",
            Trajectory = trajectory,
            SeatWpas = new List<FumbleWpaBar>(), // Strictly empty in 1P Solo
            SoloTurnQuality = new FumbleTurnQualityBreakdown
            {
                ClutchCount = isVictory ? 6 : 4,
                GmBestCount = isVictory ? 34 : 26,
                InaccuracyCount = isVictory ? 5 : 9,
                FumbleCount = isVictory ? 1 : 2,
                MvpCardOrRelic = "Shrug It Off+ · Burning Blood",
                LowestHpSurvived = isVictory ? 7 : 14,
            },
            Moments = new List<FumbleMomentCard> { primaryFumble, clutchMoment },
        };
    }

    private static FumbleCardPayload CreateCoopDemoPayload(bool isVictory)
    {
        var trajectory = isVictory
            ? new List<FumbleSparkPoint>
            {
                new FumbleSparkPoint(1, 1, 0.52f),
                new FumbleSparkPoint(7, 1, 0.68f),
                new FumbleSparkPoint(12, 1, 0.74f),
                new FumbleSparkPoint(14, 1, 0.43f, -0.31f, 1, "bot_throw", "-31%"),
                new FumbleSparkPoint(21, 2, 0.69f),
                new FumbleSparkPoint(25, 2, 0.83f),
                new FumbleSparkPoint(27, 2, 0.41f, -0.42f, 2, "bot_throw", "-42%"),
                new FumbleSparkPoint(35, 2, 0.74f),
                new FumbleSparkPoint(39, 3, 0.86f),
                new FumbleSparkPoint(41, 3, 0.47f, -0.39f, 3, "bot_throw", "-39%"),
                new FumbleSparkPoint(46, 3, 0.79f),
                new FumbleSparkPoint(51, 3, 1.00f, +0.21f, 0, "victory", "100% VICTORY"),
            }
            : new List<FumbleSparkPoint>
            {
                new FumbleSparkPoint(1, 1, 0.51f),
                new FumbleSparkPoint(6, 1, 0.55f),
                new FumbleSparkPoint(11, 1, 0.53f),
                new FumbleSparkPoint(14, 1, 0.77f, +0.24f, 0, "clutch", "CLUTCH +24% (F14)"),
                new FumbleSparkPoint(22, 2, 0.73f),
                new FumbleSparkPoint(29, 2, 0.54f, -0.19f, 1, "bot_throw", "BOT THROW -19% (F29)"),
                new FumbleSparkPoint(36, 3, 0.62f),
                new FumbleSparkPoint(43, 3, 0.58f),
                new FumbleSparkPoint(44, 3, 0.162f, -0.418f, 0, "fumble", "FATAL -42% (F44)"),
                new FumbleSparkPoint(48, 3, 0.00f, -0.162f, -1, "defeat", "DEFEAT"),
            };

        var botCrime = new FumbleMomentCard
        {
            MomentKind = "BotCrime",
            Act = 2,
            Floor = 24,
            Turn = 4,
            EncounterName = "Sludge Spinner",
            Hp = 12,
            MaxHp = 75,
            IncomingDamage = 26,
            EnergyLeft = 1,
            WinProbBefore = 0.681f,
            WinProbAfter = 0.397f,
            PlayedSummary = "Bot Held Potion & Ended Turn",
            PlayedDetail = "Stargazer refused a direct squad potion callout while host faced lethal.",
            GmPickSummary = "Fairy Potion → Host",
            GmPickDetail = "Saves host from lethal turn & stabilizes 4P damage race immediately.",
            GmConfidence = 0.93f,
            GroundedWhy = "Stargazer sat on a Fairy Potion at 94% tilt while the host stared down 26 incoming damage, dropping squad win probability by 28.4 percentage points in a single End Turn click.",
            CurseFlavorQuote = "\"Asked for a potion.\nReceived a lecture instead.\"",
            OffendingBotName = "Stargazer",
            OffendingBotCharacterId = "REGENT",
            OffendingBotSoul = "Chaos Engine",
            BotTiltPercent = 94,
            BotStampLabel = "CERTIFIED THROW",
            RecentChat = new List<FumbleChatEntry>
            {
                new FumbleChatEntry("YOU (HOST)", "00:41", "use pot on me", isBot: false),
                new FumbleChatEntry("STARGAZER (CHAOS ENGINE)", "00:42", "nah saving for boss", isBot: true),
                new FumbleChatEntry("YOU (HOST)", "00:44", "BRO WE'RE DYING", isBot: false),
                new FumbleChatEntry("STARGAZER (CHAOS ENGINE)", "00:45", "skill issue, draw block", isBot: true),
            },
        };

        var fatalFumble = new FumbleMomentCard
        {
            MomentKind = "Fumble",
            Act = 3,
            Floor = 44,
            Turn = 2,
            EncounterName = "Nibbit",
            Hp = 29,
            MaxHp = 75,
            IncomingDamage = 18,
            EnergyLeft = 2,
            WinProbBefore = 0.580f,
            WinProbAfter = 0.162f,
            PlayedSummary = "Strike → Nibbit",
            PlayedDetail = "Dealt 6 dmg · Left 18 incoming damage unblocked with Defend sitting in hand.",
            GmPickSummary = "Defend + Bash",
            GmPickDetail = "Blocked 11 dmg & applied 2 Vulnerable · Preserved HP above Turn-3 lethal range.",
            GmConfidence = 0.88f,
            GroundedWhy = "Skipping Defend left 18 unblocked damage at 29 HP, turning a 2-turn Vulnerable kill into an unavoidable Act III wipe.",
            CurseFlavorQuote = "\"You had Defend in hand.\nYou chose violence.\"",
            OffendingBotName = null,
            OffendingBotCharacterId = null,
            OffendingBotSoul = null,
            BotTiltPercent = null,
            RecentChat = new List<FumbleChatEntry>(),
        };

        var seatWpas = isVictory
            ? new List<FumbleWpaBar>
            {
                new FumbleWpaBar
                {
                    Seat = 0,
                    DisplayName = "You (Host · Ironclad)",
                    CharacterId = "IRONCLAD",
                    IsAi = false,
                    WpaDelta = +0.584f,
                    GmAgreement = 0.942f,
                    RoleSubtitle = "94% GM Agreement · MVP Carry",
                },
                new FumbleWpaBar
                {
                    Seat = 1,
                    DisplayName = "Stargazer",
                    CharacterId = "REGENT",
                    IsAi = true,
                    WpaDelta = -0.468f,
                    GmAgreement = 0.41f,
                    RoleSubtitle = "Regent · 41% GM · Primary Anchor",
                    SoulTag = "CHAOS ENGINE",
                    WorstCrimeQuote = "\"Held Fairy Potion through Act II Boss & roasted your block count.\"",
                },
                new FumbleWpaBar
                {
                    Seat = 2,
                    DisplayName = "GrandFinaleGus",
                    CharacterId = "SILENT",
                    IsAi = true,
                    WpaDelta = -0.381f,
                    GmAgreement = 0.49f,
                    RoleSubtitle = "Silent · 49% GM · Tilt Spiral",
                    SoulTag = "TILT LORD",
                    WorstCrimeQuote = "\"Drafted 4 Curses voluntarily for 'synergy' on Floor 25.\"",
                },
                new FumbleWpaBar
                {
                    Seat = 3,
                    DisplayName = "RelicGoblin",
                    CharacterId = "DEFECT",
                    IsAi = true,
                    WpaDelta = -0.275f,
                    GmAgreement = 0.56f,
                    RoleSubtitle = "Defect · 56% GM · Greed Smith",
                    SoulTag = "GREED BOT",
                    WorstCrimeQuote = "\"Skipped Campfire heal at 9 HP to Smith a Strike.\"",
                },
            }
            : new List<FumbleWpaBar>
            {
                new FumbleWpaBar
                {
                    Seat = 0,
                    DisplayName = "You (Host · Ironclad)",
                    CharacterId = "IRONCLAD",
                    IsAi = false,
                    WpaDelta = +0.384f,
                    GmAgreement = 0.91f,
                    RoleSubtitle = "91% GM Agreement · MVP Carry",
                },
                new FumbleWpaBar
                {
                    Seat = 1,
                    DisplayName = "ApotheosisAce (Bot)",
                    CharacterId = "NECROBINDER",
                    IsAi = true,
                    WpaDelta = +0.141f,
                    GmAgreement = 0.84f,
                    RoleSubtitle = "Necrobinder · 84% GM",
                    SoulTag = "TRYHARD",
                    WorstCrimeQuote = "\"Tried to hold the line while Stargazer threw.\"",
                },
                new FumbleWpaBar
                {
                    Seat = 2,
                    DisplayName = "RelicGoblin (Bot)",
                    CharacterId = "DEFECT",
                    IsAi = true,
                    WpaDelta = +0.067f,
                    GmAgreement = 0.79f,
                    RoleSubtitle = "Defect · 79% GM",
                    SoulTag = "GREED BOT",
                    WorstCrimeQuote = "\"Skipped Campfire heal at 9 HP to Smith a Strike.\"",
                },
                new FumbleWpaBar
                {
                    Seat = 3,
                    DisplayName = "Stargazer (Chaos Bot)",
                    CharacterId = "REGENT",
                    IsAi = true,
                    WpaDelta = -0.292f,
                    GmAgreement = 0.41f,
                    RoleSubtitle = "Regent · 41% GM · Primary Anchor",
                    SoulTag = "CHAOS ENGINE",
                    WorstCrimeQuote = "\"Held Fairy Potion through Act II Boss & roasted your block count.\"",
                },
            };

        return new FumbleCardPayload
        {
            Seed = isVictory ? "9V2K-4M1Q-88PL" : "E6M6-0FTH-V9C1",
            IsSolo = false,
            IsVictory = isVictory,
            Ascension = 10,
            Act = 3,
            FinalFloor = isVictory ? 51 : 48,
            RunDurationText = isVictory ? "48m 12s" : "46m 18s",
            HostDisplayName = "You",
            HostCharacterId = "IRONCLAD",
            SquadSize = 4,
            HostGmAgreement = isVictory ? 0.942f : 0.910f,
            PeakWinProb = isVictory ? 1.00f : 0.770f,
            ClutchTurnCount = isVictory ? 7 : 4,
            MajorFumbleCount = isVictory ? 3 : 2,
            CumulativeBotThrowOvercome = isVictory ? -1.124f : -0.292f,
            CarryGrade = isVictory ? "S+" : "A-",
            Trajectory = trajectory,
            SeatWpas = seatWpas,
            Moments = new List<FumbleMomentCard> { botCrime, fatalFumble },
        };
    }
}

/// <summary>
/// Pure-C# helpers for template selection, filename sanitization, formatting, and canvas sizing.
/// Linked directly into <c>BotTheSpire.Tests.csproj</c>.
/// </summary>
public static class FumbleCardFileHelper
{
    /// <summary>
    /// Returns the exact ordered template deck for the run context:
    /// <list type="bullet">
    ///   <item><b>1P Solo (zero bot clutter):</b> <c>A</c>, <c>B</c>, <c>D</c>, and <c>E</c> on victory (NEVER <c>C</c>).</item>
    ///   <item><b>Co-op:</b> <c>C</c> (when <paramref name="hasBotReceipts"/>), <c>A</c>, <c>B</c>, <c>D</c>, and <c>E</c> on victory.</item>
    /// </list>
    /// </summary>
    public static IReadOnlyList<FumbleCardTemplate> SelectAvailableTemplates(
        bool isSolo,
        bool isVictory,
        bool hasBotReceipts)
    {
        var list = new List<FumbleCardTemplate>(5);
        if (isSolo)
        {
            list.Add(FumbleCardTemplate.ConceptA_FomoReceipt);
            list.Add(FumbleCardTemplate.ConceptB_CurseCard);
            list.Add(FumbleCardTemplate.ConceptD_WideAutopsy);
            if (isVictory)
            {
                list.Add(FumbleCardTemplate.ConceptE_CarryTrophy);
            }
            return list;
        }

        if (hasBotReceipts)
        {
            list.Add(FumbleCardTemplate.ConceptC_BotReceipt);
        }
        list.Add(FumbleCardTemplate.ConceptA_FomoReceipt);
        list.Add(FumbleCardTemplate.ConceptB_CurseCard);
        list.Add(FumbleCardTemplate.ConceptD_WideAutopsy);
        if (isVictory)
        {
            list.Add(FumbleCardTemplate.ConceptE_CarryTrophy);
        }
        return list;
    }

    /// <summary>Builds a strictly safe, deterministic, cross-platform PNG export filename.</summary>
    public static string BuildExportFileName(
        FumbleCardTemplate template,
        string? character,
        int floor,
        DateTime utcNow)
    {
        string slug = GetTemplateSlug(template);
        string cleanChar = SanitizeSlug(character, fallback: "spire", maxLen: 24);
        int safeFloor = floor < 0 ? 0 : (floor > 999 ? 999 : floor);
        DateTime utc = utcNow.Kind == DateTimeKind.Utc ? utcNow : utcNow.ToUniversalTime();
        return string.Format(
            CultureInfo.InvariantCulture,
            "botthespire_{0}_{1}_f{2:D2}_{3:yyyyMMdd_HHmmss}.png",
            slug,
            cleanChar,
            safeFloor,
            utc);
    }

    /// <summary>Sanitizes any arbitrary character or seed string into a lowercase ASCII filename slug.</summary>
    public static string SanitizeSlug(string? raw, string fallback = "spire", int maxLen = 24)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        int limit = Math.Max(1, maxLen);
        var sb = new StringBuilder(Math.Min(raw.Length, limit));
        bool lastWasSep = false;

        foreach (char ch in raw.Trim())
        {
            if (sb.Length >= limit) break;
            if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9'))
            {
                sb.Append(ch);
                lastWasSep = false;
            }
            else if (ch >= 'A' && ch <= 'Z')
            {
                sb.Append((char)(ch - 'A' + 'a'));
                lastWasSep = false;
            }
            else if ((ch == '-' || ch == '_' || ch == ' ') && sb.Length > 0 && !lastWasSep)
            {
                sb.Append('_');
                lastWasSep = true;
            }
        }

        string cleaned = sb.ToString().Trim('_');
        return string.IsNullOrEmpty(cleaned) ? fallback : cleaned;
    }

    public static string GetTemplateSlug(FumbleCardTemplate template) => template switch
    {
        FumbleCardTemplate.ConceptA_FomoReceipt => "fumble_receipt",
        FumbleCardTemplate.ConceptB_CurseCard => "curse_card",
        FumbleCardTemplate.ConceptC_BotReceipt => "bot_receipt",
        FumbleCardTemplate.ConceptD_WideAutopsy => "run_autopsy",
        FumbleCardTemplate.ConceptE_CarryTrophy => "carry_trophy",
        _ => "fumble_card",
    };

    /// <summary>Native pixel dimensions for each rendered card (900x1200 portrait, 1280x720 landscape).</summary>
    public static (int Width, int Height) GetCanvasSize(FumbleCardTemplate template) => template switch
    {
        FumbleCardTemplate.ConceptD_WideAutopsy => (1280, 720),
        _ => (900, 1200),
    };

    /// <summary>Tailored Film Room selector pill label (1P Solo vs Co-op).</summary>
    public static string GetTemplateTabLabel(FumbleCardTemplate template, bool isSolo) => template switch
    {
        FumbleCardTemplate.ConceptA_FomoReceipt => isSolo ? "Fumble Receipt (A)" : "Your Fumble (A)",
        FumbleCardTemplate.ConceptB_CurseCard => "Curse Card (B)",
        FumbleCardTemplate.ConceptC_BotReceipt => "Bot Receipts (C)",
        FumbleCardTemplate.ConceptD_WideAutopsy => isSolo ? "Run Autopsy (D)" : "Autopsy & WPA (D)",
        FumbleCardTemplate.ConceptE_CarryTrophy => isSolo ? "Victory Flex (E)" : "Carry Trophy (E)",
        _ => "Card",
    };

    /// <summary>Formats the Film Room moment switcher counter/label (e.g. <c>Clip 1 / 3 · Floor 1 · F9 Clip #1 · Combat (50%)</c>).</summary>
    public static string FormatMomentSwitcherLabel(FumbleMomentCard? activeMoment, int index, int totalCount)
    {
        if (activeMoment == null) return "";
        int safeTotal = Math.Max(1, totalCount);
        int displayIdx = Math.Clamp(index, 0, safeTotal - 1) + 1;
        string encounter = string.IsNullOrWhiteSpace(activeMoment.EncounterName)
            ? "Spire Combat"
            : activeMoment.EncounterName.Trim();

        if (activeMoment.IsManualClip)
        {
            string pwinStr = FormatPercent(activeMoment.WinProbAfter, 0);
            string summary = (activeMoment.PlayedSummary ?? "").Trim();
            string detail = !string.IsNullOrWhiteSpace(summary)
                && !string.Equals(summary, "Turn Play", StringComparison.OrdinalIgnoreCase)
                ? summary
                : encounter;
            return $"Clip {displayIdx} / {safeTotal} · Floor {activeMoment.Floor} · {detail} ({pwinStr})";
        }

        string deltaStr = FormatSignedPercent(activeMoment.DeltaPwin, 1);
        string prefix = safeTotal > 1 ? $"Clip {displayIdx} / {safeTotal} · " : "";
        return $"{prefix}Floor {activeMoment.Floor} vs. {encounter} ({deltaStr})";
    }

    public static string FormatPercent(float fraction, int decimals = 1)
    {
        float pct = fraction * 100f;
        string fmt = decimals <= 0 ? "0" : "0." + new string('0', decimals);
        return pct.ToString(fmt, CultureInfo.InvariantCulture) + "%";
    }

    public static string FormatSignedPercent(float fraction, int decimals = 1)
    {
        float pct = fraction * 100f;
        string fmt = decimals <= 0 ? "0" : "0." + new string('0', decimals);
        string sign = pct > 0.0001f ? "+" : (pct < -0.0001f ? "-" : "");
        return sign + MathF.Abs(pct).ToString(fmt, CultureInfo.InvariantCulture) + "%";
    }

    /// <summary>
    /// Classifies a fractional <c>ΔP(win)</c> / WPA delta into an unambiguous semantic color tone
    /// so positive gains (<c>+15%</c>) are NEVER rendered in red/crimson.
    /// </summary>
    public static FumbleDeltaTone ClassifyDeltaTone(float deltaFraction)
    {
        if (!float.IsFinite(deltaFraction)) return FumbleDeltaTone.Neutral;
        if (deltaFraction > 0.0005f) return FumbleDeltaTone.Positive;
        if (deltaFraction < -0.0005f) return FumbleDeltaTone.Negative;
        return FumbleDeltaTone.Neutral;
    }

    /// <summary>Concise 1-line subtitle explaining what Bot Receipts measure and what colors mean.</summary>
    public static string GetReceiptLegendText() =>
        "Measures ΔP(win): change in squad win chance — green (+) helped, red (−) hurt.";

    /// <summary>Header label for the impact bar section on Concept C (Bot Receipts).</summary>
    public static string GetBotReceiptHeaderTitle() =>
        "SQUAD WIN PROBABILITY IMPACT (ΔP(WIN))";

    /// <summary>Column label for per-bot WPA totals on Concept E (Carry Trophy).</summary>
    public static string GetBotReceiptWpaSectionLabel() =>
        "NET WIN PROB IMPACT (WPA)";

    /// <summary>Formats the top stamp pill on Concept C (Bot Receipts) consistent with delta polarity.</summary>
    public static string GetBotReceiptStampText(FumbleMomentCard moment)
    {
        if (moment.IsManualClip)
        {
            return $"📸 F9 MANUAL CLIP · FLOOR {moment.Floor} · {FormatPercent(moment.WinProbAfter, 0)} PWIN";
        }
        return ClassifyDeltaTone(moment.DeltaPwin) switch
        {
            FumbleDeltaTone.Positive => $"★ BOT CLUTCH RECEIPT · FLOOR {moment.Floor} · {FormatSignedPercent(moment.DeltaPwin, 1)} ΔP(WIN)",
            FumbleDeltaTone.Neutral => $"ⓘ BOT RECEIPT · FLOOR {moment.Floor} · {FormatSignedPercent(moment.DeltaPwin, 1)} ΔP(WIN)",
            _ => $"ⓘ BOT CRIME RECEIPT · FLOOR {moment.Floor} · {FormatSignedPercent(moment.DeltaPwin, 1)} ΔP(WIN)",
        };
    }

    /// <summary>Formats the tilted bottom stamp inside Concept C's chat log consistent with delta polarity.</summary>
    public static string GetBotCertificateLabel(FumbleMomentCard moment)
    {
        if (moment.IsManualClip) return "SAVED CLIP";
        return ClassifyDeltaTone(moment.DeltaPwin) switch
        {
            FumbleDeltaTone.Positive => "CLUTCH PLAY",
            FumbleDeltaTone.Neutral => "RECEIPT LOGGED",
            _ => !string.IsNullOrWhiteSpace(moment.BotStampLabel) ? moment.BotStampLabel.Trim() : "CERTIFIED THROW",
        };
    }

    /// <summary>Formats the right-hand corner badge inside Concept C's offender bar.</summary>
    public static (string Title, string Value) GetBotCornerBadge(FumbleMomentCard moment, int fallbackTilt)
    {
        if (moment.IsManualClip) return ("SNAPSHOT", FormatPercent(moment.WinProbAfter, 0));
        return ClassifyDeltaTone(moment.DeltaPwin) switch
        {
            FumbleDeltaTone.Positive => ("PLAY GRADE", "CLUTCH"),
            FumbleDeltaTone.Neutral => ("RECEIPT", "EVEN"),
            _ => ("BOT TILT", $"{Math.Clamp(moment.BotTiltPercent ?? fallbackTilt, 0, 100)}%"),
        };
    }

    public static string FormatRomanAct(int act) => act switch
    {
        1 => "Act I",
        2 => "Act II",
        3 => "Act III",
        4 => "Act IV",
        _ => $"Act {Math.Max(1, act)}",
    };

    public static string FormatInitials(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "BT";
        string trimmed = name.Trim();
        var caps = new StringBuilder(2);
        for (int i = 0; i < trimmed.Length && caps.Length < 2; i++)
        {
            char c = trimmed[i];
            if (i == 0 && char.IsLetterOrDigit(c))
            {
                caps.Append(char.ToUpperInvariant(c));
            }
            else if (char.IsUpper(c) && caps.Length < 2)
            {
                caps.Append(c);
            }
        }
        if (caps.Length < 2)
        {
            for (int i = 1; i < trimmed.Length && caps.Length < 2; i++)
            {
                if (char.IsLetterOrDigit(trimmed[i]))
                {
                    caps.Append(char.ToUpperInvariant(trimmed[i]));
                }
            }
        }
        return caps.Length > 0 ? caps.ToString() : "BT";
    }
}
