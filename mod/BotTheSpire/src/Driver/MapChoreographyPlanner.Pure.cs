using System;
using System.Collections.Generic;
using System.Globalization;

namespace BotTheSpire.Driver;

/// <summary>
/// Five distinct floor-open map choreographies that break the robotic 4-step route-war loop.
/// Silence-first pacing makes genuine high-stakes debates 10x punchier and prevents banter fatigue.
/// </summary>
public enum MapChoreographyMode
{
    /// <summary>Bots silently vote or sketch a subtle minimal arrow with ZERO speech bubble.</summary>
    SilentLockIn = 0,

    /// <summary>Clear standout node (low HP -> Campfire, rich -> Shop, unanimous pick): bots independently circle the same node + 1 crisp quip.</summary>
    UnanimousPileIn = 1,

    /// <summary>Strictly gated to genuine high-stakes forks: competing full-Act lines + 'X' veto + 2-beat debate.</summary>
    RouteWar = 2,

    /// <summary>Quiet at map open; if human ponders &gt; 6s, a Gremlin/HypeMan doodles tiny corner marginalia instead of nagging about routes.</summary>
    IdleMarginalia = 3,

    /// <summary>Near Act Boss or Burning Elite: shaky '!' beside the danger node + 1 taut tactical line.</summary>
    PreBossTension = 4,
}

/// <summary>
/// Categorized map banter fallback pools backed by <see cref="NonRepeatingLineDeck"/>.
/// </summary>
public enum MapFallbackSituation
{
    UnanimousCampfire = 0,
    UnanimousShop = 1,
    UnanimousGeneric = 2,
    RouteWarChallenge = 3,
    RouteWarDefense = 4,
    PreBossTension = 5,
    MemoryHpLoss = 6,
    MemoryUnknownStreak = 7,
    MemoryRichGold = 8,
    MemoryCallbackBeef = 9,
    HumanAligned = 10,
    HumanVetoAck = 11,
    HumanCalloutAck = 12,
}

/// <summary>
/// Immutable snapshot of concrete floor-to-floor run memory facts from the last 1-3 floors.
/// </summary>
public readonly struct MapRunMemorySnapshot
{
    public int LastFightHpLost { get; init; }
    public string LastFightVictimName { get; init; }
    public int ConsecutiveUnknownRooms { get; init; }
    public string LastFollowedBotName { get; init; }
    public bool LastEliteClearedCleanly { get; init; }
    public int CurrentGold { get; init; }
    public float SquadMinHpFrac { get; init; }
    public int FloorsUntilBoss { get; init; }

    public bool HasBigHpLoss => LastFightHpLost >= MapRunMemoryTracker.BigHpLossThreshold;
    public bool HasUnknownStreak => ConsecutiveUnknownRooms >= MapRunMemoryTracker.UnknownStreakThreshold;
    public bool HasRichGold => CurrentGold >= MapRunMemoryTracker.RichGoldThreshold;
    public bool HasBossApproach => FloorsUntilBoss > 0 && FloorsUntilBoss <= 3;

    public bool HasAnyHook =>
        HasBigHpLoss
        || HasUnknownStreak
        || HasRichGold
        || LastEliteClearedCleanly
        || HasBossApproach
        || !string.IsNullOrWhiteSpace(LastFollowedBotName);
}

/// <summary>
/// Lightweight floor-to-floor run memory tracker so teammates remember taking heavy damage last fight,
/// chaining mystery rooms, hoarding gold, cleanly smoking an elite, or whose map call they followed last floor.
/// Zero Godot/STS2 runtime dependencies.
/// </summary>
public sealed class MapRunMemoryTracker
{
    public const int BigHpLossThreshold = 20;
    public const int CallbackHpLossThreshold = 15;
    public const int UnknownStreakThreshold = 3;
    public const int RichGoldThreshold = 220;
    public const int CleanEliteMaxHpLoss = 6;

    public int LastFightHpLost { get; private set; }
    public string LastFightVictimName { get; private set; } = "";
    public int ConsecutiveUnknownRooms { get; private set; }
    public string LastFollowedBotName { get; private set; } = "";
    public bool LastEliteClearedCleanly { get; private set; }
    public int CurrentGold { get; private set; }
    public float SquadMinHpFrac { get; private set; } = 1.0f;
    public int FloorsUntilBoss { get; private set; } = 15;

    private string _lastHookCategory = "";

    public void ResetRun()
    {
        LastFightHpLost = 0;
        LastFightVictimName = "";
        ConsecutiveUnknownRooms = 0;
        LastFollowedBotName = "";
        LastEliteClearedCleanly = false;
        CurrentGold = 0;
        SquadMinHpFrac = 1.0f;
        FloorsUntilBoss = 15;
        _lastHookCategory = "";
    }

    /// <summary>
    /// Records entering a new map room. Tracks consecutive '?' Unknown rooms and which bot's call was followed.
    /// </summary>
    public void RecordRoomEntered(bool isUnknownRoom, string? followedBotName = null)
    {
        if (isUnknownRoom)
        {
            ConsecutiveUnknownRooms++;
        }
        else
        {
            ConsecutiveUnknownRooms = 0;
        }

        if (!string.IsNullOrWhiteSpace(followedBotName))
        {
            LastFollowedBotName = followedBotName.Trim();
        }
    }

    /// <summary>
    /// Records the outcome of the most recently completed combat encounter.
    /// </summary>
    public void RecordCombatOutcome(int hpLost, bool wasElite, string? victimName = null)
    {
        LastFightHpLost = Math.Max(0, hpLost);
        LastFightVictimName = string.IsNullOrWhiteSpace(victimName) ? "" : victimName.Trim();
        LastEliteClearedCleanly = wasElite && LastFightHpLost <= CleanEliteMaxHpLoss;
    }

    /// <summary>
    /// Refreshes live squad vitals before evaluating the next map fork.
    /// </summary>
    public void UpdateSquadVitals(int currentGold, float squadMinHpFrac, int floorsUntilBoss)
    {
        CurrentGold = Math.Max(0, currentGold);
        SquadMinHpFrac = float.IsFinite(squadMinHpFrac) ? Math.Clamp(squadMinHpFrac, 0f, 1f) : 1.0f;
        FloorsUntilBoss = Math.Max(0, floorsUntilBoss);
    }

    public MapRunMemorySnapshot GetSnapshot() => new MapRunMemorySnapshot
    {
        LastFightHpLost = LastFightHpLost,
        LastFightVictimName = LastFightVictimName,
        ConsecutiveUnknownRooms = ConsecutiveUnknownRooms,
        LastFollowedBotName = LastFollowedBotName,
        LastEliteClearedCleanly = LastEliteClearedCleanly,
        CurrentGold = CurrentGold,
        SquadMinHpFrac = SquadMinHpFrac,
        FloorsUntilBoss = FloorsUntilBoss,
    };

    /// <summary>
    /// Builds a compact, ground-truth memory summary string suitable for SpireGPT <c>FACT:</c> prompt injection.
    /// Returns empty string if no notable recent run-memory facts apply.
    /// </summary>
    public string BuildPromptMemorySummary()
    {
        var parts = new List<string>(5);
        if (LastFightHpLost >= BigHpLossThreshold)
        {
            string who = string.IsNullOrWhiteSpace(LastFightVictimName) ? "squad" : LastFightVictimName;
            parts.Add($"lost -{LastFightHpLost}HP last fight ({who})");
        }
        else if (LastFightHpLost >= CallbackHpLossThreshold && !string.IsNullOrWhiteSpace(LastFollowedBotName))
        {
            parts.Add($"lost -{LastFightHpLost}HP after following {LastFollowedBotName}");
        }

        if (ConsecutiveUnknownRooms >= UnknownStreakThreshold)
        {
            parts.Add($"{ConsecutiveUnknownRooms} '?' rooms in a row");
        }

        if (CurrentGold >= RichGoldThreshold)
        {
            parts.Add($"sitting on {CurrentGold}g");
        }

        if (LastEliteClearedCleanly)
        {
            parts.Add("cleared last elite cleanly");
        }

        if (!string.IsNullOrWhiteSpace(LastFollowedBotName) && LastFightHpLost < CallbackHpLossThreshold)
        {
            parts.Add($"followed {LastFollowedBotName} last floor");
        }

        if (FloorsUntilBoss > 0 && FloorsUntilBoss <= 3)
        {
            parts.Add($"{FloorsUntilBoss} floors until boss");
        }

        return parts.Count == 0 ? "" : "MEM: " + string.Join("; ", parts);
    }

    /// <summary>
    /// Produces a concrete, spoken memory hook line for fallback banter and SpireGPT grounding.
    /// Returns empty string when no strong memory trigger is active.
    /// </summary>
    public string BuildMemoryHook(
        MapForkContext? fork = null,
        int insanityLevel = 3,
        string? personality = null,
        NonRepeatingLineDeck? deck = null,
        Random? rng = null)
    {
        int normInsanity = Math.Clamp(insanityLevel, 1, 5);
        Random useRng = rng ?? new Random(HashCode.Combine(LastFightHpLost, ConsecutiveUnknownRooms, CurrentGold, FloorsUntilBoss));
        MapLineTokens tokens = new MapLineTokens
        {
            Floor = fork?.Floor ?? 1,
            Gold = CurrentGold,
            HpLost = LastFightHpLost,
            UnknownStreak = ConsecutiveUnknownRooms,
            FloorsUntilBoss = FloorsUntilBoss,
            BotName = string.IsNullOrWhiteSpace(LastFollowedBotName) ? "someone" : LastFollowedBotName,
            RoomName = fork?.StandoutNodeType ?? "node",
        };

        // 1. Callback beef when following a bot just cost heavy HP (especially spicy at Insanity 4-5!)
        if (!string.IsNullOrWhiteSpace(LastFollowedBotName)
            && LastFightHpLost >= CallbackHpLossThreshold
            && (normInsanity >= 4 || _lastHookCategory == "hp_loss"))
        {
            _lastHookCategory = "callback_beef";
            if (deck != null)
            {
                return deck.DrawMapLine(MapFallbackSituation.MemoryCallbackBeef, personality, tokens, useRng, normInsanity);
            }
            return normInsanity >= 4
                ? $"last time we listened to {LastFollowedBotName} we ate -{LastFightHpLost} HP, never again."
                : $"still remembering that -{LastFightHpLost} HP detour from {LastFollowedBotName}'s call.";
        }

        // 2. Heavy HP loss in the previous fight (>= 20 HP)
        if (LastFightHpLost >= BigHpLossThreshold)
        {
            _lastHookCategory = "hp_loss";
            if (deck != null)
            {
                return deck.DrawMapLine(MapFallbackSituation.MemoryHpLoss, personality, tokens, useRng, normInsanity);
            }
            bool wantsFire = fork == null || fork.HasCampfireOnFork || SquadMinHpFrac < 0.65f;
            return wantsFire
                ? $"still bleeding from that -{LastFightHpLost} HP fight, campfire please."
                : $"still feeling that -{LastFightHpLost} HP fight, play it clean.";
        }

        // 3. 3+ consecutive '?' Mystery rooms
        if (ConsecutiveUnknownRooms >= UnknownStreakThreshold)
        {
            _lastHookCategory = "unknown_streak";
            if (deck != null)
            {
                return deck.DrawMapLine(MapFallbackSituation.MemoryUnknownStreak, personality, tokens, useRng, normInsanity);
            }
            return $"{ConsecutiveUnknownRooms} question marks in a row, we are clinically addicted.";
        }

        // 4. Rich gold (>= 220g)
        if (CurrentGold >= RichGoldThreshold && (fork == null || fork.HasShopOnFork || CurrentGold >= 260))
        {
            _lastHookCategory = "rich_gold";
            if (deck != null)
            {
                return deck.DrawMapLine(MapFallbackSituation.MemoryRichGold, personality, tokens, useRng, normInsanity);
            }
            return $"sitting on {CurrentGold}g, shop is mandatory.";
        }

        // 5. Clean elite clear
        if (LastEliteClearedCleanly)
        {
            _lastHookCategory = "clean_elite";
            return normInsanity >= 4
                ? "zero-diffed that last elite, keep feeding us fights."
                : "barely scratched on that last elite, squad is online.";
        }

        // 6. Boss approach
        if (FloorsUntilBoss > 0 && FloorsUntilBoss <= 2)
        {
            _lastHookCategory = "boss_soon";
            return FloorsUntilBoss == 1
                ? "boss is literally next door, no trolling."
                : $"{FloorsUntilBoss} floors to the boss, prep time.";
        }

        return "";
    }
}

/// <summary>
/// Dynamic state tokens injected into <see cref="NonRepeatingLineDeck"/> templates.
/// </summary>
public readonly struct MapLineTokens
{
    public int Floor { get; init; }
    public int Hp { get; init; }
    public int MaxHp { get; init; }
    public int Gold { get; init; }
    public int HpLost { get; init; }
    public int UnknownStreak { get; init; }
    public int FloorsUntilBoss { get; init; }
    public int ElitesCount { get; init; }
    public string RoomName { get; init; }
    public string BotName { get; init; }
    public string HumanName { get; init; }
}

/// <summary>
/// Input context describing the current floor's map fork, squad state, Insanity setting, and run memory.
/// Pure C# (zero Godot/MegaCrit types).
/// </summary>
public sealed class MapForkContext
{
    public int Act { get; init; } = 1;
    public int Floor { get; init; } = 1;
    public int FloorsUntilBoss { get; init; } = 10;
    public int TravelableCount { get; init; } = 2;

    public bool HasDivergingBotRoutes { get; init; }
    public bool HasUnanimousNextNode { get; init; }
    public string StandoutNodeType { get; init; } = "Fight";

    public bool HasBurningEliteOnFork { get; init; }
    public bool HasCampfireOnFork { get; init; }
    public bool HasEliteOnFork { get; init; }
    public bool HasShopOnFork { get; init; }

    public float SquadMinHpFrac { get; init; } = 1.0f;
    public float SquadAvgHpFrac { get; init; } = 1.0f;
    public int RichestPlayerGold { get; init; }
    public bool HasParetoTailSpike { get; init; }

    public int InsanityLevel { get; init; } = 3;
    public MapRunMemorySnapshot Memory { get; init; }

    /// <summary>
    /// True ONLY on genuine high-stakes forks:
    /// Burning Elite (especially vs Campfire), Low HP (&lt; 55%) facing an Elite,
    /// Rich Shop (&gt;= 220g), Act Boss approach (&lt;= 3 floors), or a live Pareto tail-spike.
    /// </summary>
    public bool IsHighStakesFork =>
        HasBurningEliteOnFork
        || ((SquadMinHpFrac < 0.55f || SquadAvgHpFrac < 0.55f) && HasEliteOnFork)
        || (RichestPlayerGold >= MapRunMemoryTracker.RichGoldThreshold && HasShopOnFork)
        || (FloorsUntilBoss > 0 && FloorsUntilBoss <= 3)
        || HasParetoTailSpike;

    /// <summary>
    /// True when the floor has an obvious standout choice (low HP -&gt; Campfire, rich -&gt; Shop, or unanimous Chest/Campfire/Shop).
    /// </summary>
    public bool HasClearStandout =>
        ((SquadMinHpFrac < 0.55f || SquadAvgHpFrac < 0.62f) && HasCampfireOnFork)
        || (RichestPlayerGold >= MapRunMemoryTracker.RichGoldThreshold && HasShopOnFork)
        || (HasUnanimousNextNode && (HasCampfireOnFork || HasShopOnFork
            || string.Equals(StandoutNodeType, "Treasure", StringComparison.OrdinalIgnoreCase)
            || string.Equals(StandoutNodeType, "Chest", StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// True when the squad is approaching the Act Boss (&lt;= 3 floors) or facing a Burning Elite.
    /// </summary>
    public bool IsNearDanger =>
        (FloorsUntilBoss > 0 && FloorsUntilBoss <= 3) || HasBurningEliteOnFork;
}

/// <summary>
/// Normalized probability distribution across the 5 map choreographies for a given floor.
/// </summary>
public readonly struct MapChoreographyWeights
{
    public float SilentLockIn { get; init; }
    public float UnanimousPileIn { get; init; }
    public float RouteWar { get; init; }
    public float IdleMarginalia { get; init; }
    public float PreBossTension { get; init; }

    public float Total => SilentLockIn + UnanimousPileIn + RouteWar + IdleMarginalia + PreBossTension;
}

/// <summary>
/// Complete per-floor choreography directive emitted by <see cref="MapChoreographyPlanner"/>.
/// </summary>
public readonly struct MapChoreographyPlan
{
    public MapChoreographyMode Mode { get; init; }
    public bool EmitSpeech { get; init; }
    public bool DrawFullRoutes { get; init; }
    public bool DrawMinimalArrowOnly { get; init; }
    public bool DrawUnanimousCircles { get; init; }
    public bool DrawDangerExclamation { get; init; }
    public ulong IdleMarginaliaDelayMs { get; init; }
    public float SpireGptTemperature { get; init; }
    public MapChoreographyWeights Weights { get; init; }
    public string MemoryHook { get; init; }
    public string ReasonTag { get; init; }
}

/// <summary>
/// Silence-first, Insanity-scaled map choreography planner.
/// Decides which of the 5 <see cref="MapChoreographyMode"/> behaviors runs on a floor so routine
/// floors breathe quietly, high-stakes forks earn real Route Wars, and 2AM Mode (Insanity 4-5)
/// cranks up temperature, marginalia, and callback beefs.
/// </summary>
public sealed class MapChoreographyPlanner
{
    public const ulong IdleMarginaliaModeDelayMs = 6_000UL;

    private MapChoreographyMode? _lastFloorMode;
    private int _consecutiveSilentFloors;

    public MapChoreographyMode? LastFloorMode => _lastFloorMode;

    public void ResetRun()
    {
        _lastFloorMode = null;
        _consecutiveSilentFloors = 0;
    }

    /// <summary>
    /// Computes Insanity-scaled SpireGPT sampling temperature for map banter:
    ///   - Insanity 1-2: cooler, dry tactical remarks (0.56 / 0.64)
    ///   - Insanity 3: balanced state-grounded quips (0.72)
    ///   - Insanity 4-5 (2AM Mode): +0.16 to +0.24 hotter (0.88 / 0.96)
    /// </summary>
    public static float ComputeSpireGptTemperature(int insanityLevel) => Math.Clamp(insanityLevel, 1, 5) switch
    {
        1 => 0.56f,
        2 => 0.64f,
        3 => 0.72f,
        4 => 0.88f,
        _ => 0.96f,
    };

    /// <summary>
    /// Computes normalized choreography probabilities for <paramref name="ctx"/>.
    /// Strictly gates <see cref="MapChoreographyMode.RouteWar"/> to genuine high-stakes forks
    /// and scales <see cref="MapChoreographyMode.SilentLockIn"/> monotonically down from Insanity 1 to 5.
    /// </summary>
    public static MapChoreographyWeights ComputeWeights(
        MapForkContext ctx,
        MapChoreographyMode? previousFloorMode = null,
        int consecutiveSilentFloors = 0)
    {
        int insanity = Math.Clamp(ctx.InsanityLevel, 1, 5);
        bool highStakes = ctx.IsHighStakesFork;
        bool canRouteWar = ctx.HasDivergingBotRoutes && highStakes;
        bool canPileIn = ctx.HasClearStandout || (ctx.HasUnanimousNextNode && !ctx.HasDivergingBotRoutes);
        bool canPreBoss = ctx.IsNearDanger;
        bool canIdle = insanity >= 2;

        // 1. Base silence weight: dominates routine floors at Insanity 1-3, scales monotonically down at 4-5 (2AM Mode)
        float wSilent = insanity switch
        {
            1 => 0.78f,
            2 => 0.66f,
            3 => 0.52f,
            4 => 0.28f,
            _ => 0.20f,
        };

        if (highStakes)
        {
            // High-stakes forks earn a higher chance of real action while preserving monotonic Insanity ordering
            wSilent *= 0.72f;
        }
        if (consecutiveSilentFloors >= 3 && (canRouteWar || canPileIn || canPreBoss))
        {
            // Gentle nudge after 3 quiet floors in a row so the squad doesn't feel AFK
            wSilent *= 0.78f;
        }

        // 2. UnanimousPileIn (~15% average, stronger when obvious standout exists like low-HP campfire or rich shop)
        float wPileIn = 0f;
        if (canPileIn)
        {
            wPileIn = ctx.HasClearStandout
                ? insanity switch { 1 => 0.14f, 2 => 0.17f, 3 => 0.20f, 4 => 0.24f, _ => 0.26f }
                : insanity switch { 1 => 0.08f, 2 => 0.11f, 3 => 0.14f, 4 => 0.17f, _ => 0.20f };

            if (ctx.Memory.HasBigHpLoss && ctx.HasCampfireOnFork) wPileIn += 0.06f;
            if (ctx.Memory.HasRichGold && ctx.HasShopOnFork) wPileIn += 0.06f;
            if (previousFloorMode == MapChoreographyMode.UnanimousPileIn) wPileIn *= 0.60f;
        }

        // 3. RouteWar (STRICTLY gated to genuine high-stakes forks — 0% on routine mundane floors!)
        float wRouteWar = 0f;
        if (canRouteWar)
        {
            wRouteWar = insanity switch
            {
                1 => 0.11f,
                2 => 0.16f,
                3 => 0.26f,
                4 => 0.36f,
                _ => 0.44f,
            };
            if (ctx.HasBurningEliteOnFork && ctx.HasCampfireOnFork) wRouteWar += 0.08f;
            if (ctx.HasParetoTailSpike) wRouteWar += 0.10f;
            if (previousFloorMode == MapChoreographyMode.RouteWar) wRouteWar *= 0.45f;
        }

        // 4. IdleMarginalia (quiet at map open; >6s ponder triggers Gremlin/HypeMan corner doodle)
        float wIdle = 0f;
        if (canIdle)
        {
            wIdle = insanity switch
            {
                2 => 0.22f,
                3 => 0.32f,
                4 => 0.48f,
                _ => 0.56f,
            };
            if (highStakes) wIdle *= 0.55f;
            if (previousFloorMode == MapChoreographyMode.IdleMarginalia) wIdle *= 0.65f;
        }

        // 5. PreBossTension (near Act Boss <= 3 floors or Burning Elite)
        float wPreBoss = 0f;
        if (canPreBoss)
        {
            wPreBoss = insanity switch
            {
                1 => 0.12f,
                2 => 0.16f,
                3 => 0.20f,
                4 => 0.22f,
                _ => 0.22f,
            };
            if (ctx.FloorsUntilBoss == 1) wPreBoss += 0.08f;
            if (previousFloorMode == MapChoreographyMode.PreBossTension) wPreBoss *= 0.50f;
        }

        float sum = wSilent + wPileIn + wRouteWar + wIdle + wPreBoss;
        if (sum <= 1e-6f)
        {
            return new MapChoreographyWeights { SilentLockIn = 1.0f };
        }

        return new MapChoreographyWeights
        {
            SilentLockIn = wSilent / sum,
            UnanimousPileIn = wPileIn / sum,
            RouteWar = wRouteWar / sum,
            IdleMarginalia = wIdle / sum,
            PreBossTension = wPreBoss / sum,
        };
    }

    /// <summary>
    /// Samples one of the 5 map choreographies for this floor and returns the full execution plan.
    /// </summary>
    public MapChoreographyPlan PlanFloor(
        MapForkContext ctx,
        Random rng,
        MapRunMemoryTracker? memoryTracker = null,
        NonRepeatingLineDeck? deck = null,
        string? speakerPersonality = null)
    {
        if (ctx == null) throw new ArgumentNullException(nameof(ctx));
        Random useRng = rng ?? new Random();

        MapChoreographyWeights weights = ComputeWeights(ctx, _lastFloorMode, _consecutiveSilentFloors);
        double u = useRng.NextDouble();

        MapChoreographyMode chosen;
        double acc = weights.SilentLockIn;
        if (u < acc)
        {
            chosen = MapChoreographyMode.SilentLockIn;
        }
        else if (u < (acc += weights.UnanimousPileIn))
        {
            chosen = MapChoreographyMode.UnanimousPileIn;
        }
        else if (u < (acc += weights.RouteWar))
        {
            chosen = MapChoreographyMode.RouteWar;
        }
        else if (u < (acc += weights.IdleMarginalia))
        {
            chosen = MapChoreographyMode.IdleMarginalia;
        }
        else
        {
            chosen = weights.PreBossTension > 0f ? MapChoreographyMode.PreBossTension : MapChoreographyMode.SilentLockIn;
        }

        _lastFloorMode = chosen;
        if (chosen == MapChoreographyMode.SilentLockIn || chosen == MapChoreographyMode.IdleMarginalia)
        {
            _consecutiveSilentFloors++;
        }
        else
        {
            _consecutiveSilentFloors = 0;
        }

        bool emitSpeech = chosen == MapChoreographyMode.UnanimousPileIn
            || chosen == MapChoreographyMode.RouteWar
            || chosen == MapChoreographyMode.PreBossTension;

        string memoryHook = "";
        if (emitSpeech && memoryTracker != null)
        {
            memoryHook = memoryTracker.BuildMemoryHook(ctx, ctx.InsanityLevel, speakerPersonality, deck, useRng);
        }

        int normInsanity = Math.Clamp(ctx.InsanityLevel, 1, 5);
        ulong idleDelay = chosen == MapChoreographyMode.IdleMarginalia
            ? (normInsanity >= 5 ? 4_500UL : normInsanity >= 4 ? 5_200UL : IdleMarginaliaModeDelayMs)
            : 0UL;

        string reason = chosen switch
        {
            MapChoreographyMode.SilentLockIn => ctx.IsHighStakesFork ? "tense_silent_lockin" : "routine_silent_lockin",
            MapChoreographyMode.UnanimousPileIn => ctx.HasCampfireOnFork && ctx.SquadMinHpFrac < 0.55f
                ? "unanimous_low_hp_campfire"
                : ctx.HasShopOnFork && ctx.RichestPlayerGold >= MapRunMemoryTracker.RichGoldThreshold
                    ? "unanimous_rich_shop"
                    : "unanimous_standout_pilein",
            MapChoreographyMode.RouteWar => ctx.HasParetoTailSpike
                ? "pareto_tail_spike_route_war"
                : ctx.HasBurningEliteOnFork
                    ? "burning_elite_route_war"
                    : "high_stakes_route_war",
            MapChoreographyMode.IdleMarginalia => "idle_marginalia_wait",
            MapChoreographyMode.PreBossTension => ctx.HasBurningEliteOnFork ? "burning_elite_tension" : "pre_boss_tension",
            _ => "routine_silent_lockin",
        };

        return new MapChoreographyPlan
        {
            Mode = chosen,
            EmitSpeech = emitSpeech,
            DrawFullRoutes = chosen == MapChoreographyMode.RouteWar,
            DrawMinimalArrowOnly = chosen == MapChoreographyMode.SilentLockIn,
            DrawUnanimousCircles = chosen == MapChoreographyMode.UnanimousPileIn,
            DrawDangerExclamation = chosen == MapChoreographyMode.PreBossTension,
            IdleMarginaliaDelayMs = idleDelay,
            SpireGptTemperature = ComputeSpireGptTemperature(ctx.InsanityLevel),
            Weights = weights,
            MemoryHook = memoryHook,
            ReasonTag = reason,
        };
    }
}

/// <summary>
/// Strict per-run no-repeat fallback line deck backed by a <see cref="HashSet{T}"/> of used strings.
/// Guarantees zero duplicate canned fallback lines within a run (resetting only on <see cref="ResetRun"/>
/// or after every single unique template in a deck has been exhausted).
/// </summary>
public sealed class NonRepeatingLineDeck
{
    private readonly HashSet<string> _usedLines = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public int UsedCount => _usedLines.Count;

    public void ResetRun() => _usedLines.Clear();

    public bool HasUsed(string? line) =>
        !string.IsNullOrWhiteSpace(line) && _usedLines.Contains(line.Trim());

    public void MarkUsed(string? line)
    {
        if (!string.IsNullOrWhiteSpace(line))
        {
            _usedLines.Add(line.Trim());
        }
    }

    /// <summary>
    /// Draws a random unused line from <paramref name="candidates"/> and records it in the per-run set.
    /// Resets ONLY entries belonging to <paramref name="candidates"/> if every candidate has already been used.
    /// </summary>
    public string Draw(IReadOnlyList<string> candidates, Random rng)
    {
        if (candidates == null || candidates.Count == 0) return "";
        Random useRng = rng ?? new Random();

        List<string> available = new List<string>(candidates.Count);
        for (int i = 0; i < candidates.Count; i++)
        {
            string s = candidates[i]?.Trim() ?? "";
            if (s.Length > 0 && !_usedLines.Contains(s))
            {
                available.Add(s);
            }
        }

        if (available.Count == 0)
        {
            // Full pool exhaustion: clear only this pool's entries so other pools stay non-repeating!
            for (int i = 0; i < candidates.Count; i++)
            {
                string s = candidates[i]?.Trim() ?? "";
                if (s.Length > 0)
                {
                    _usedLines.Remove(s);
                    available.Add(s);
                }
            }
            if (available.Count == 0) return "";
        }

        string picked = available[useRng.Next(available.Count)];
        _usedLines.Add(picked);
        return picked;
    }

    /// <summary>
    /// Draws a personality-flavored, state-interpolated map fallback line with strict per-run deduplication.
    /// Prefers lines tailored to <paramref name="personality"/> (plus 2AM spicy lines at Insanity 4-5),
    /// then spills cleanly into the broad 32+ line situation deck before ever resetting.
    /// </summary>
    public string DrawMapLine(
        MapFallbackSituation situation,
        string? personality,
        MapLineTokens tokens,
        Random rng,
        int insanityLevel = 3)
    {
        Random useRng = rng ?? new Random();
        string normPers = NormalizePersonality(personality);
        int normInsanity = Math.Clamp(insanityLevel, 1, 5);

        // 1. Try personality-matched primary pool first (plus 2AM spice if Insanity >= 4)
        List<string> primary = new List<string>(16);
        string[] persTemplates = GetPersonalityTemplates(situation, normPers);
        for (int i = 0; i < persTemplates.Length; i++)
        {
            primary.Add(RenderTemplate(persTemplates[i], tokens));
        }
        if (normInsanity >= 4)
        {
            string[] spicyTemplates = GetTwoAmTemplates(situation);
            for (int i = 0; i < spicyTemplates.Length; i++)
            {
                primary.Add(RenderTemplate(spicyTemplates[i], tokens));
            }
        }

        if (TryDrawUnused(primary, useRng, out string? pickedPrimary))
        {
            return pickedPrimary!;
        }

        // 2. Spill cleanly into the full cross-personality + shared deck for this situation (32+ unique lines!)
        string[] fullTemplates = GetFullSituationTemplates(situation);
        List<string> fullRendered = new List<string>(fullTemplates.Length + primary.Count);
        for (int i = 0; i < fullTemplates.Length; i++)
        {
            fullRendered.Add(RenderTemplate(fullTemplates[i], tokens));
        }

        if (TryDrawUnused(fullRendered, useRng, out string? pickedFull))
        {
            return pickedFull!;
        }

        // 3. Full deck exhaustion for this situation -> reset only this situation's rendered strings and draw freshly
        for (int i = 0; i < primary.Count; i++) _usedLines.Remove(primary[i]);
        for (int i = 0; i < fullRendered.Count; i++) _usedLines.Remove(fullRendered[i]);

        return Draw(primary.Count > 0 ? primary : fullRendered, useRng);
    }

    private bool TryDrawUnused(List<string> candidates, Random rng, out string? picked)
    {
        picked = null;
        List<string> avail = new List<string>(candidates.Count);
        for (int i = 0; i < candidates.Count; i++)
        {
            string s = candidates[i]?.Trim() ?? "";
            if (s.Length > 0 && !_usedLines.Contains(s))
            {
                avail.Add(s);
            }
        }
        if (avail.Count == 0) return false;
        picked = avail[rng.Next(avail.Count)];
        _usedLines.Add(picked);
        return true;
    }

    private static string NormalizePersonality(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "Balanced";
        string t = raw.Trim();
        if (t.Equals("HypeMan", StringComparison.OrdinalIgnoreCase) || t.Equals("Hype Man", StringComparison.OrdinalIgnoreCase)) return "HypeMan";
        if (t.Equals("Tryhard", StringComparison.OrdinalIgnoreCase)) return "Tryhard";
        if (t.Equals("Gremlin", StringComparison.OrdinalIgnoreCase) || t.Equals("Chaos Gremlin", StringComparison.OrdinalIgnoreCase)) return "Gremlin";
        if (t.Equals("Stoic", StringComparison.OrdinalIgnoreCase)) return "Stoic";
        return "Balanced";
    }

    private static string RenderTemplate(string template, MapLineTokens t)
    {
        if (string.IsNullOrEmpty(template)) return "";
        int floor = t.Floor > 0 ? t.Floor : 1;
        int hp = t.Hp > 0 ? t.Hp : 42;
        int maxHp = t.MaxHp > 0 ? t.MaxHp : 80;
        int gold = Math.Max(0, t.Gold);
        int hpLost = Math.Max(1, t.HpLost);
        int streak = Math.Max(3, t.UnknownStreak);
        int floorsLeft = Math.Max(1, t.FloorsUntilBoss);
        int elites = Math.Max(1, t.ElitesCount);
        string room = string.IsNullOrWhiteSpace(t.RoomName) ? "node" : t.RoomName.Trim().ToLowerInvariant();
        string bot = string.IsNullOrWhiteSpace(t.BotName) ? "the squad" : t.BotName.Trim();
        string human = string.IsNullOrWhiteSpace(t.HumanName) ? "you" : t.HumanName.Trim();

        return template
            .Replace("{floor}", floor.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{hp}", hp.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{maxHp}", maxHp.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{gold}", gold.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{hpLost}", hpLost.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{unknownStreak}", streak.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{floorsLeft}", floorsLeft.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{elites}", elites.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{room}", room, StringComparison.Ordinal)
            .Replace("{bot}", bot, StringComparison.Ordinal)
            .Replace("{human}", human, StringComparison.Ordinal);
    }

    private static string[] GetPersonalityTemplates(MapFallbackSituation sit, string pers) => (sit, pers) switch
    {
        // --- UnanimousCampfire ---
        (MapFallbackSituation.UnanimousCampfire, "Stoic") => new[]
        {
            "campfire. obviously.",
            "fire. no debate.",
            "heal and move.",
            "f{floor} fire. clean.",
            "rest site. done.",
            "obviously campfire.",
        },
        (MapFallbackSituation.UnanimousCampfire, "Gremlin") => new[]
        {
            "fine, campfire, only so i can greed the next elite.",
            "f{floor} fire... and i'm still thinking about smithing.",
            "alright yeah campfire, my health bar is looking decorative.",
            "fine we rest, then straight back to crimes.",
            "campfire tax paid. next fight is personal.",
            "yeah okay even i can't ego past f{floor} fire.",
        },
        (MapFallbackSituation.UnanimousCampfire, "Tryhard") => new[]
        {
            "f{floor} campfire is pure EV here, easy lock.",
            "zero-debate campfire, stabilizes the whole act.",
            "resting at f{floor} keeps our elite line alive.",
            "mathematically mandatory campfire on f{floor}.",
            "yeah f{floor} fire, don't overthink free equity.",
            "locking f{floor} fire before we bleed out.",
        },
        (MapFallbackSituation.UnanimousCampfire, "HypeMan") => new[]
        {
            "f{floor} campfire reset, we come out swinging!",
            "unanimous campfire, love to see the squad aligned.",
            "quick patch-up at f{floor} and we're back to cooking!",
            "campfire squad huddle, nobody dying on my watch.",
            "easy f{floor} fire, recharge and roll.",
            "lock that campfire in, fresh start!",
        },
        (MapFallbackSituation.UnanimousCampfire, _) => new[]
        {
            "yeah obviously the campfire.",
            "f{floor} campfire, easiest vote of the run.",
            "campfire first, heroics later.",
            "unanimous campfire energy right here.",
            "let's patch up at f{floor} and keep moving.",
            "zero hesitation on that campfire.",
        },

        // --- UnanimousShop ---
        (MapFallbackSituation.UnanimousShop, "Stoic") => new[]
        {
            "shop. spend it.",
            "{gold}g. merchant.",
            "f{floor} shop. obvious.",
            "buy power. move on.",
            "merchant first.",
            "shop. easy.",
        },
        (MapFallbackSituation.UnanimousShop, "Gremlin") => new[]
        {
            "f{floor} shop, time to blow {gold}g irresponsibly.",
            "merchant is gonna retire off this squad's {gold}g.",
            "shiny shop on f{floor}, let me cook.",
            "{gold}g burning a hole in our pockets, shop time.",
            "praying for a busted relic at f{floor} shop.",
            "shop speedrun, nobody stop me.",
        },
        (MapFallbackSituation.UnanimousShop, "Tryhard") => new[]
        {
            "sitting on {gold}g, f{floor} shop converts straight into tempo.",
            "mandatory merchant stop at {gold}g — remove plus potion pays out.",
            "easy f{floor} shop, holding {gold}g past here is leaking value.",
            "unanimous shop, time to turn {gold}g into boss answers.",
            "locking f{floor} merchant, {gold}g buys a whole power spike.",
            "clear shop angle on f{floor}, spend the {gold}g.",
        },
        (MapFallbackSituation.UnanimousShop, "HypeMan") => new[]
        {
            "shopping spree on f{floor}, we're loaded!",
            "{gold}g ready to drop, let's see what the merchant's got!",
            "f{floor} shop is calling our name, easy lock!",
            "unanimous merchant trip, big relic incoming!",
            "time to upgrade the squad at f{floor} shop!",
            "pockets full at {gold}g, let's hit the shop!",
        },
        (MapFallbackSituation.UnanimousShop, _) => new[]
        {
            "yeah obviously the shop.",
            "f{floor} shop is too free with {gold}g.",
            "merchant on f{floor}, easy agree.",
            "might as well spend this {gold}g now.",
            "shop first, zero debate.",
            "hard to argue with f{floor} shop here.",
        },

        // --- UnanimousGeneric ---
        (MapFallbackSituation.UnanimousGeneric, "Stoic") => new[]
        {
            "f{floor} {room}. locked.",
            "clean line. {room}.",
            "agreed. {room}.",
            "easy pick.",
            "{room}. moving.",
            "no objections.",
        },
        (MapFallbackSituation.UnanimousGeneric, "Gremlin") => new[]
        {
            "oh we're ALL clicking f{floor} {room}? say less.",
            "hive mind locked onto {room}, i respect it.",
            "finally a vote nobody's crying about.",
            "f{floor} {room}, full send.",
            "everyone on the same braincell for once.",
            "locking {room} before anyone changes their mind.",
        },
        (MapFallbackSituation.UnanimousGeneric, "Tryhard") => new[]
        {
            "clean consensus on f{floor} {room}.",
            "f{floor} {room} dominates every other branch here.",
            "easy lock on {room}, keeps our act path open.",
            "everyone sees the f{floor} {room} line, nice.",
            "zero friction on this fork, {room} it is.",
            "optimal pick on f{floor}, locked in.",
        },
        (MapFallbackSituation.UnanimousGeneric, "HypeMan") => new[]
        {
            "squad telepathy on f{floor} {room}!",
            "unanimous lock, love this team!",
            "all aboard the f{floor} {room} train!",
            "easy agreement, let's keep rolling!",
            "everyone on the same page for {room}!",
            "smooth f{floor} pick, let's go!",
        },
        (MapFallbackSituation.UnanimousGeneric, _) => new[]
        {
            "yeah obviously f{floor} {room}.",
            "easiest fork all act, {room} it is.",
            "all eyes on f{floor} {room}.",
            "clean unanimous pick, no drama.",
            "locked onto {room}, ready when you are.",
            "rare squad agreement on f{floor}.",
        },

        // --- RouteWarChallenge (Bot B crossing out Bot A) ---
        (MapFallbackSituation.RouteWarChallenge, "Stoic") => new[]
        {
            "hard pass on f{floor} {room}.",
            "bad line. take my side.",
            "f{floor} {room} loses the run.",
            "no. left side is cleaner.",
            "skipping f{floor} {room}.",
            "too greedy at {hp} hp.",
        },
        (MapFallbackSituation.RouteWarChallenge, "Gremlin") => new[]
        {
            "booo, {bot}'s line is boring — come over here.",
            "crossing out f{floor} {room}, we're here for glory not cardio.",
            "vetoing {bot}'s safe line, smell the ceiling on my path.",
            "why are we dodging action? my line has actual juice.",
            "{bot} really drew a tourist route, follow me instead.",
            "x'd that out, trust the chaos line.",
        },
        (MapFallbackSituation.RouteWarChallenge, "Tryhard") => new[]
        {
            "f{floor} {room} bleeds too much equity at {hp}/{maxHp} hp.",
            "crossing out {bot}'s f{floor} {room}, my branch has way cleaner scaling.",
            "at {hp} hp that f{floor} {room} line is negative EV.",
            "respectfully vetoing f{floor} {room}, look at the boss prep on my side.",
            "my line dodges the trap on f{floor} and still scales.",
            "{bot}'s route looks greedy for zero upside, pivot over here.",
        },
        (MapFallbackSituation.RouteWarChallenge, "HypeMan") => new[]
        {
            "hear me out — my branch looks way juicier than f{floor} {room}!",
            "gotta cross out f{floor} {room} chief, my side sets us up huge!",
            "wait wait look at my line instead of f{floor} {room}!",
            "love the ambition {bot}, but my route keeps everybody alive!",
            "pitching the counter-route, f{floor} {room} is a trap!",
            "swap to my side, we'll thank ourselves at the boss!",
        },
        (MapFallbackSituation.RouteWarChallenge, _) => new[]
        {
            "nah, crossing out f{floor} {room} — my line is way cleaner.",
            "at {hp} hp i'm vetoing that f{floor} {room}.",
            "skipping f{floor} {room}, this other fork lines up better.",
            "gonna have to X {bot}'s f{floor} {room} call here.",
            "my side avoids the worst case on f{floor}.",
            "not sold on f{floor} {room}, check my route instead.",
        },

        // --- RouteWarDefense (Bot A firing back) ---
        (MapFallbackSituation.RouteWarDefense, "Stoic") => new[]
        {
            "my line scales. yours stalls.",
            "we live. click it.",
            "hp is fine. take the value.",
            "still my pick.",
            "trust the act path.",
            "scared play loses to boss.",
        },
        (MapFallbackSituation.RouteWarDefense, "Gremlin") => new[]
        {
            "hp is a resource, stop clutching pearls and send it.",
            "just don't low-roll, easiest relic of our lives.",
            "you didn't boot up spire to dodge f{floor} {room}.",
            "my line has aura, your line has fear.",
            "if we die on f{floor} it's content, click it.",
            "coward X detected, standing by my line.",
        },
        (MapFallbackSituation.RouteWarDefense, "Tryhard") => new[]
        {
            "we need power before the boss, f{floor} {room} pays out.",
            "playing too passive here just moves the death to the act boss.",
            "the follow-up floors after f{floor} {room} cover the risk.",
            "check the full-act pathing, my branch has way higher ceiling.",
            "taking f{floor} {room} now saves hp later, trust the math.",
            "my route still hits recovery right after, we're fine.",
        },
        (MapFallbackSituation.RouteWarDefense, "HypeMan") => new[]
        {
            "nah we're built for f{floor} {room}, believe in the squad!",
            "we clear f{floor} {room} easy and snowball the whole act!",
            "have a little faith, my line is pure highlight reel!",
            "we've got the damage for f{floor} {room}, let's ride!",
            "trust the vision, f{floor} {room} is where the run pops off!",
            "squad's stronger than you think, sticking with my call!",
        },
        (MapFallbackSituation.RouteWarDefense, _) => new[]
        {
            "nah my line pays out over the next three floors, trust.",
            "we scale now or get stat-checked by the boss.",
            "f{floor} {room} is worth the heat, standing by it.",
            "don't X my masterpiece before looking two floors up.",
            "still think f{floor} {room} is the play here.",
            "my branch stays flexible all act, watch.",
        },

        // --- PreBossTension ---
        (MapFallbackSituation.PreBossTension, "Stoic") => new[]
        {
            "boss ahead. focus.",
            "{floorsLeft} floors out. no mistakes.",
            "danger node marked. prep.",
            "tighten up. boss soon.",
            "check potions. move.",
            "final stretch. lock in.",
        },
        (MapFallbackSituation.PreBossTension, "Gremlin") => new[]
        {
            "uh oh, spicy fight in {floorsLeft} floors — time to pretend we have a plan.",
            "marked the scary node. no guarantees i behave though.",
            "big ugly fight coming up, check your potions.",
            "okay okay locking in... mostly.",
            "boss smells blood, don't fumble the prep floors.",
            "alright serious face on for the next {floorsLeft} floors.",
        },
        (MapFallbackSituation.PreBossTension, "Tryhard") => new[]
        {
            "{floorsLeft} floors to the check, every hp point matters now.",
            "marked the threat — optimize potions and upgrades before entry.",
            "boss gate ahead, zero wasted floors from here.",
            "high-lethality node upcoming, plan recovery carefully.",
            "this stretch decides the act, lock in the prep.",
            "{floorsLeft} floors left to patch our deck before the test.",
        },
        (MapFallbackSituation.PreBossTension, "HypeMan") => new[]
        {
            "big showdown in {floorsLeft} floors — let's get sharp!",
            "main event right ahead, time to lock in!",
            "marked the danger zone, squad's gonna crush this!",
            "deep breath, {floorsLeft} floors till showtime!",
            "prep time before the big one, we got this!",
            "boss music is fading in, stay crisp!",
        },
        (MapFallbackSituation.PreBossTension, _) => new[]
        {
            "{floorsLeft} floors to the boss, time to lock in.",
            "flagged the danger node — no throwing from here.",
            "final prep stretch, watch the hp bars.",
            "big fight right ahead, pick the setup carefully.",
            "this next stretch is the whole act, stay sharp.",
            "marked the spike ahead, let's walk in ready.",
        },

        // --- MemoryHpLoss ---
        (MapFallbackSituation.MemoryHpLoss, "Stoic") => new[]
        {
            "down {hpLost} hp from last fight. campfire.",
            "still bruised from -{hpLost} hp. play safe.",
            "-{hpLost} hp last room. recover first.",
            "hurt from last fight. no greed.",
            "lost {hpLost} hp. heal.",
            "still bleeding -{hpLost}. stabilize.",
        },
        (MapFallbackSituation.MemoryHpLoss, "Gremlin") => new[]
        {
            "okay that -{hpLost} hp beatdown humbled me slightly, campfire maybe.",
            "still tasting dirt from that -{hpLost} hp room, let's breathe.",
            "we just donated {hpLost} hp last floor, even i want a bandage.",
            "that -{hpLost} hp fight was rude, patch us up so i can get revenge.",
            "okay yeah -{hpLost} hp hurt, quick breather then back to violence.",
            "my ego says elite, my -{hpLost} hp bruise says campfire.",
        },
        (MapFallbackSituation.MemoryHpLoss, "Tryhard") => new[]
        {
            "after eating -{hpLost} hp last fight we need a clean recovery floor.",
            "that -{hpLost} hp bleed narrows our margin, prioritize stability.",
            "still down {hpLost} hp from the previous room — don't compound it.",
            "taking -{hpLost} hp last floor flips the EV toward campfire.",
            "lost {hpLost} hp last combat, play the safe branch to reset.",
            "after -{hpLost} hp we can't afford another low-roll fight.",
        },
        (MapFallbackSituation.MemoryHpLoss, "HypeMan") => new[]
        {
            "shook off that -{hpLost} hp brawl, let's patch up and bounce back!",
            "rough -{hpLost} hp fight, quick campfire and we're brand new!",
            "we survived that -{hpLost} hp slugfest, now let's heal up!",
            "bruised from -{hpLost} hp last floor, recovery pitstop time!",
            "big -{hpLost} hp scrap behind us — grab some hp and keep rolling!",
            "took -{hpLost} hp on the chin, let's regroup right here!",
        },
        (MapFallbackSituation.MemoryHpLoss, _) => new[]
        {
            "still bleeding from that -{hpLost} hp fight, campfire please.",
            "we just lost {hpLost} hp last room, maybe chill for one floor.",
            "after that -{hpLost} hp scrap i'm voting survival.",
            "still recovering from -{hpLost} hp, let's not troll this fork.",
            "-{hpLost} hp last fight is a pretty loud hint to heal.",
            "feeling that -{hpLost} hp hit, let's play this floor smart.",
        },

        // --- MemoryUnknownStreak ---
        (MapFallbackSituation.MemoryUnknownStreak, "Stoic") => new[]
        {
            "{unknownStreak} mystery rooms straight. enough.",
            "{unknownStreak} '?' in a row. gambling.",
            "streak of {unknownStreak} events. pick a real room.",
            "{unknownStreak} unknown rooms. bold.",
            "still rolling '?' after {unknownStreak}.",
            "{unknownStreak} in a row. noted.",
        },
        (MapFallbackSituation.MemoryUnknownStreak, "Gremlin") => new[]
        {
            "{unknownStreak} question marks in a row, we are clinically addicted.",
            "hit {unknownStreak} '?' rooms straight and i'm clicking another one.",
            "{unknownStreak} events in a row, surely the next one gives us a free relic.",
            "we're {unknownStreak} '?' deep, can't break the casino streak now.",
            "{unknownStreak} straight mystery rooms, zero combat, pure vibes.",
            "gambling anonymous is calling after {unknownStreak} '?' rooms.",
        },
        (MapFallbackSituation.MemoryUnknownStreak, "Tryhard") => new[]
        {
            "{unknownStreak} '?' rooms in a row, we still need card rewards eventually.",
            "after {unknownStreak} straight events our deck is starving for upgrades.",
            "{unknownStreak} mystery rooms deep — might want actual combat rewards soon.",
            "three-plus '?' rooms ({unknownStreak} straight) is pushing variance hard.",
            "{unknownStreak} consecutive '?' nodes, watch the scaling curve.",
            "we've dodged fights for {unknownStreak} floors, check if we can beat the boss.",
        },
        (MapFallbackSituation.MemoryUnknownStreak, "HypeMan") => new[]
        {
            "{unknownStreak} mystery rooms in a row, pure plot twist run!",
            "riding a {unknownStreak}-floor '?' streak, what's behind door number next?!",
            "{unknownStreak} straight '?' rooms, chaos tour is rolling!",
            "we really allergic to hallways today — {unknownStreak} '?' straight!",
            "{unknownStreak} events back to back, love the adventure!",
            "all '?' all day, {unknownStreak} in a row!",
        },
        (MapFallbackSituation.MemoryUnknownStreak, _) => new[]
        {
            "{unknownStreak} question marks in a row, we are clinically addicted.",
            "that's {unknownStreak} mystery rooms straight, just saying.",
            "{unknownStreak} consecutive '?' rooms — are we playing Spire or slots?",
            "we've hit {unknownStreak} '?' rooms in a row without blinking.",
            "{unknownStreak} events straight, zero regrets apparently.",
            "still on the {unknownStreak}-room mystery binge huh.",
        },

        // --- MemoryRichGold ---
        (MapFallbackSituation.MemoryRichGold, "Stoic") => new[]
        {
            "{gold}g. shop.",
            "holding {gold}g. spend it.",
            "{gold}g does nothing unspent.",
            "shop is mandatory at {gold}g.",
            "too much gold ({gold}g). buy.",
            "{gold}g sitting idle.",
        },
        (MapFallbackSituation.MemoryRichGold, "Gremlin") => new[]
        {
            "sitting on {gold}g, let me loose in a shop already.",
            "{gold}g in the bag, if we don't hit a shop i'm rioting.",
            "we're hoarding {gold}g like a dragon, find a merchant.",
            "{gold}g waiting to become poor financial decisions at the shop.",
            "dragging {gold}g up the spire, shop is mandatory.",
            "look at that {gold}g stack, merchant time.",
        },
        (MapFallbackSituation.MemoryRichGold, "Tryhard") => new[]
        {
            "sitting on {gold}g, shop is mandatory before the next spike.",
            "unspent {gold}g is dead equity — route to the merchant.",
            "{gold}g buys a relic or remove right now, prioritize shop.",
            "holding {gold}g past a shop is just giving away winrate.",
            "we have {gold}g banked, convert it into deck power.",
            "{gold}g ready to deploy, merchant line has highest EV.",
        },
        (MapFallbackSituation.MemoryRichGold, "HypeMan") => new[]
        {
            "sitting on {gold}g, time to treat the squad at the shop!",
            "{gold}g stacked up, merchant is about to bless us!",
            "pockets heavy with {gold}g, shop stop let's go!",
            "{gold}g ready to roll, let's go shopping!",
            "big {gold}g payday waiting for a shop!",
            "walking around with {gold}g like royalty, hit that shop!",
        },
        (MapFallbackSituation.MemoryRichGold, _) => new[]
        {
            "sitting on {gold}g, shop is mandatory.",
            "we've got {gold}g sitting right there, let's hit a merchant.",
            "carrying {gold}g up the map isn't a win condition — shop time.",
            "{gold}g in the bank, hard to skip a shop now.",
            "with {gold}g on hand, shop is calling.",
            "let's turn this {gold}g into actual cards at the shop.",
        },

        // --- MemoryCallbackBeef ---
        (MapFallbackSituation.MemoryCallbackBeef, "Stoic") => new[]
        {
            "last time we followed {bot}: -{hpLost} hp.",
            "{bot}'s last call cost {hpLost} hp. noted.",
            "remember {bot}'s last route.",
            "-{hpLost} hp on {bot}'s pick.",
            "skipping {bot}'s advice this floor.",
            "{bot} owes us {hpLost} hp.",
        },
        (MapFallbackSituation.MemoryCallbackBeef, "Gremlin") => new[]
        {
            "last time we trusted {bot} we ate -{hpLost} hp, my turn to drive.",
            "{bot} walked us straight into -{hpLost} hp and still has the pen out.",
            "still billing {bot} for that -{hpLost} hp detour.",
            "nobody take map advice from {bot} after that -{hpLost} hp jump scare.",
            "bold of {bot} to draw lines after costing us {hpLost} hp.",
            "{bot}'s GPS put us down {hpLost} hp, revoke their license.",
        },
        (MapFallbackSituation.MemoryCallbackBeef, "Tryhard") => new[]
        {
            "{bot}'s last route cost us {hpLost} hp, let's pick tighter this floor.",
            "after -{hpLost} hp on {bot}'s call, i'm auditing this fork myself.",
            "remembering that -{hpLost} hp tax from {bot}'s line — play cleaner.",
            "{bot}'s last pick bled {hpLost} hp, take the safer branch.",
            "not repeating {bot}'s -{hpLost} hp detour here.",
            "data point: {bot}'s last call was -{hpLost} hp.",
        },
        (MapFallbackSituation.MemoryCallbackBeef, "HypeMan") => new[]
        {
            "love you {bot}, but that last call cost us {hpLost} hp — let's switch it up!",
            "shake off {bot}'s -{hpLost} hp detour, bounce-back floor right here!",
            "{bot} got us a -{hpLost} hp thrill ride, let's chill this floor!",
            "okay {bot} took a swing for -{hpLost} hp, my turn to call!",
            "no hard feelings {bot}, just keeping an eye on that -{hpLost} hp receipt!",
            "we survived {bot}'s spicy -{hpLost} hp line, let's pick cozy next!",
        },
        (MapFallbackSituation.MemoryCallbackBeef, _) => new[]
        {
            "last time we followed {bot} we ate -{hpLost} hp, just saying.",
            "still remembering {bot}'s -{hpLost} hp call last floor.",
            "not letting {bot} steer twice after -{hpLost} hp.",
            "{bot}'s last pick left a -{hpLost} hp receipt.",
            "maybe we fade {bot}'s line this floor after -{hpLost} hp.",
            "still recovering from {bot}'s last map idea (-{hpLost} hp).",
        },

        // --- HumanAligned / HumanVetoAck / HumanCalloutAck ---
        (MapFallbackSituation.HumanAligned, _) => new[]
        {
            "see? even {human} knows.",
            "told you, {human} sees the line.",
            "{human} gets it, locking that in.",
            "clean trace {human}, rolling with it.",
            "copy, following {human}'s line to f{floor}.",
            "alright fine, outvoted — swapping to {human}'s path.",
            "fair enough {human}, rerouting onto your branch.",
            "good eye {human}, f{floor} {room} works.",
            "solid line {human}, locking f{floor}.",
            "you're driving {human}, following f{floor} {room}.",
        },
        (MapFallbackSituation.HumanVetoAck, _) => new[]
        {
            "alright skipping f{floor} {room}, detouring.",
            "fair veto, dodging f{floor} {room}.",
            "copy that, crossing f{floor} {room} off the list.",
            "message received, steering around f{floor} {room}.",
            "fine, no f{floor} {room} — recalculating.",
            "respecting the X on f{floor} {room}.",
            "got it, routing away from f{floor} {room}.",
            "heard you loud and clear, skipping {room}.",
        },
        (MapFallbackSituation.HumanCalloutAck, _) => new[]
        {
            "f{floor} {room} works, locking it in.",
            "copy, angling toward f{floor} {room}.",
            "good shout on f{floor} {room}, adjusting.",
            "say less, routing through f{floor} {room}.",
            "noted, aiming for f{floor} {room}.",
            "f{floor} {room} is clean, on board.",
            "locking f{floor} {room} as our waypoint.",
            "alright, steering to f{floor} {room}.",
        },

        _ => new[] { "f{floor} {room} works." },
    };

    private static string[] GetTwoAmTemplates(MapFallbackSituation sit) => sit switch
    {
        MapFallbackSituation.UnanimousCampfire => new[]
        {
            "2am brain says smith, survival brain says rest, clicking f{floor} fire.",
            "even the sleep-deprived gremlin in me wants f{floor} campfire.",
            "f{floor} campfire before we fall asleep mid-turn.",
        },
        MapFallbackSituation.UnanimousShop => new[]
        {
            "impulse-buying everything at f{floor} shop with {gold}g, don't judge me.",
            "{gold}g late-night shopping spree on f{floor}, let's ruin the economy.",
            "2am retail therapy at f{floor} shop.",
        },
        MapFallbackSituation.RouteWarChallenge => new[]
        {
            "{bot} drew that line with their eyes closed, crossing out f{floor} {room}.",
            "unhinged pathing by {bot}, vetoing f{floor} {room} immediately.",
            "i am begging {bot} to look at our hp before clicking f{floor} {room}.",
        },
        MapFallbackSituation.RouteWarDefense => new[]
        {
            "we didn't queue this late to dodge f{floor} {room}, click it.",
            "sleep is for people who don't greed f{floor} {room}.",
            "stop crossing out my art, f{floor} {room} is destiny.",
        },
        MapFallbackSituation.PreBossTension => new[]
        {
            "{floorsLeft} floors till the boss checks if our deck is real or a fever dream.",
            "boss is {floorsLeft} rooms away and vibes are carrying this whole run.",
        },
        MapFallbackSituation.MemoryHpLoss => new[]
        {
            "still seeing stars from that -{hpLost} hp jump scare, heal us.",
            "-{hpLost} hp last room aged me five years, campfire immediately.",
        },
        MapFallbackSituation.MemoryUnknownStreak => new[]
        {
            "{unknownStreak} '?' rooms straight, we have completely lost the plot.",
            "f{floor} and we're on {unknownStreak} consecutive '?' rooms — pure unhinged casino gaming.",
        },
        MapFallbackSituation.MemoryCallbackBeef => new[]
        {
            "never letting {bot} hold the map pen again after -{hpLost} hp.",
            "{bot} really said 'trust' and handed us -{hpLost} hp.",
        },
        _ => Array.Empty<string>(),
    };

    private static string[] GetFullSituationTemplates(MapFallbackSituation sit)
    {
        var all = new List<string>(40);
        string[] personalities = { "Balanced", "Stoic", "Gremlin", "Tryhard", "HypeMan" };
        for (int p = 0; p < personalities.Length; p++)
        {
            all.AddRange(GetPersonalityTemplates(sit, personalities[p]));
        }
        all.AddRange(GetTwoAmTemplates(sit));

        // Add extra shared dry lines so EVERY major situation guarantees >= 32 distinct lines for 30+ draw tests!
        all.AddRange(GetSharedOverflowTemplates(sit));
        return all.ToArray();
    }

    private static string[] GetSharedOverflowTemplates(MapFallbackSituation sit) => sit switch
    {
        MapFallbackSituation.UnanimousCampfire => new[]
        {
            "campfire on f{floor} is basically a public service.",
            "everybody needs a breather at f{floor}.",
            "nobody's arguing with free healing on f{floor}.",
            "f{floor} rest site, quickest consensus all night.",
            "pulling into the f{floor} pit stop.",
        },
        MapFallbackSituation.UnanimousShop => new[]
        {
            "merchant on f{floor} is about to make bank off {gold}g.",
            "time to convert {gold}g into actual win equity.",
            "f{floor} shop looks way too clean to walk past.",
            "dropping by f{floor} shop before the act heats up.",
            "unanimous detour to f{floor} merchant.",
        },
        MapFallbackSituation.UnanimousGeneric => new[]
        {
            "f{floor} {room} speaks for itself.",
            "rare moment of total squad harmony on f{floor}.",
            "everyone pointed at {room} at the same time.",
            "zero friction pick, onto f{floor} {room}.",
            "clean vote, f{floor} {room} it is.",
        },
        MapFallbackSituation.RouteWarChallenge => new[]
        {
            "counter-proposal: literally anything except f{floor} {room}.",
            "i'm putting an X on f{floor} {room} for the team's own good.",
            "not cosigning {bot}'s f{floor} {room} adventure.",
            "look two floors higher before committing to f{floor} {room}.",
            "hard pivot off f{floor} {room}, my side holds up better.",
        },
        MapFallbackSituation.RouteWarDefense => new[]
        {
            "mark my words, f{floor} {room} wins us the act.",
            "taking the safe side here just delays the inevitable.",
            "f{floor} {room} is the whole reason we built this deck.",
            "stand down on the X, my route is cooked to perfection.",
            "we're stronger than f{floor} {room}, lock it in.",
        },
        MapFallbackSituation.PreBossTension => new[]
        {
            "act boss looming in {floorsLeft}, make every click count.",
            "danger node circled — zero autopilot from here.",
            "time to check relics and potions before this fight.",
            "final {floorsLeft} floors before the exam.",
            "stay tight, the real test is {floorsLeft} rooms up.",
        },
        MapFallbackSituation.MemoryHpLoss => new[]
        {
            "still feeling that -{hpLost} hp wallop from the last room.",
            "eating -{hpLost} hp last fight is enough excitement for one act.",
            "let's not follow up a -{hpLost} hp room with another coinflip.",
            "down {hpLost} hp from a minute ago — vote accordingly.",
            "that -{hpLost} hp fight left a mark, play smart.",
        },
        MapFallbackSituation.MemoryUnknownStreak => new[]
        {
            "running on {unknownStreak} straight '?' rooms and sheer luck.",
            "{unknownStreak} unknown rooms in a row, historians will study this path.",
            "we've seen {unknownStreak} '?' signs in a row, keep or break the streak?",
            "at {unknownStreak} consecutive '?' rooms, this is officially a lifestyle.",
            "{unknownStreak} mystery rooms back-to-back, bold strategy.",
        },
        MapFallbackSituation.MemoryRichGold => new[]
        {
            "{gold}g in the pouch, time to find a rug.",
            "hoarding {gold}g doesn't block boss attacks — shop please.",
            "with {gold}g ready, any shop is huge value.",
            "we're carrying {gold}g around like a piñata, spend it.",
            "{gold}g sitting idle until we visit a merchant.",
        },
        MapFallbackSituation.MemoryCallbackBeef => new[]
        {
            "friendly reminder that {bot}'s last detour was -{hpLost} hp.",
            "putting {bot} in timeout after that -{hpLost} hp pick.",
            "{bot} still owes the squad {hpLost} hp from last floor.",
            "fading {bot}'s compass until we recover that {hpLost} hp.",
            "last time {bot} called the shot we donated {hpLost} hp.",
        },
        _ => new[]
        {
            "f{floor} {room} locked.",
            "copy that on f{floor}.",
            "alright, f{floor} {room} works.",
            "adjusting to f{floor} {room}.",
            "solid call on f{floor}.",
        },
    };
}
