using System;
using System.Collections.Generic;
using BotTheSpire.Driver;
using Xunit;

namespace BotTheSpire.Tests;

public sealed class MapChoreographyPlannerTests
{
    private static MapForkContext MakeRoutineFloor(int insanity, bool diverging = false, bool unanimous = true) => new MapForkContext
    {
        Act = 1,
        Floor = 4,
        FloorsUntilBoss = 11,
        TravelableCount = 2,
        HasDivergingBotRoutes = diverging,
        HasUnanimousNextNode = unanimous,
        StandoutNodeType = "Fight",
        HasBurningEliteOnFork = false,
        HasCampfireOnFork = false,
        HasEliteOnFork = false,
        HasShopOnFork = false,
        SquadMinHpFrac = 0.85f,
        SquadAvgHpFrac = 0.88f,
        RichestPlayerGold = 110,
        HasParetoTailSpike = false,
        InsanityLevel = insanity,
    };

    [Fact]
    public void SilenceFraction_ScalesMonotonicallyDown_FromInsanity1To5_AndDominatesRoutineFloors()
    {
        float[] weightSilent = new float[5];
        double[] empSilent = new double[5];

        for (int lvl = 1; lvl <= 5; lvl++)
        {
            MapForkContext routine = MakeRoutineFloor(insanity: lvl, diverging: false, unanimous: true);
            MapChoreographyWeights w = MapChoreographyPlanner.ComputeWeights(routine);
            weightSilent[lvl - 1] = w.SilentLockIn;

            var planner = new MapChoreographyPlanner();
            var rng = new Random(1000 + lvl * 97);
            int silentCount = 0;
            const int trials = 2000;
            for (int i = 0; i < trials; i++)
            {
                // Reset streak state each trial to measure stationary floor distribution cleanly
                planner.ResetRun();
                MapChoreographyPlan plan = planner.PlanFloor(routine, rng);
                if (plan.Mode == MapChoreographyMode.SilentLockIn)
                {
                    Assert.False(plan.EmitSpeech);
                    silentCount++;
                }
            }
            empSilent[lvl - 1] = (double)silentCount / trials;
        }

        // Strict monotonic decrease across Insanity 1 -> 2 -> 3 -> 4 -> 5
        for (int i = 0; i < 4; i++)
        {
            Assert.True(
                weightSilent[i] > weightSilent[i + 1],
                $"Expected SilentLockIn weight at L{i + 1} ({weightSilent[i]:0.000}) > L{i + 2} ({weightSilent[i + 1]:0.000})");
            Assert.True(
                empSilent[i] > empSilent[i + 1],
                $"Expected empirical SilentLockIn at L{i + 1} ({empSilent[i]:0.000}) > L{i + 2} ({empSilent[i + 1]:0.000})");
        }

        // Insanity 1-2: high silence (~65%+); Insanity 3: balanced (~45-60%); Insanity 4-5: low silence (~18-35%)
        Assert.True(empSilent[0] >= 0.70, $"L1 silence should be high, got {empSilent[0]:P1}");
        Assert.True(empSilent[1] >= 0.58, $"L2 silence should be ~65%, got {empSilent[1]:P1}");
        Assert.InRange(empSilent[2], 0.44, 0.62);
        Assert.InRange(empSilent[3], 0.18, 0.36);
        Assert.InRange(empSilent[4], 0.12, 0.28);
    }

    [Fact]
    public void RouteWar_DoesNotSpam_OnRoutineMundaneFloors_EvenWhenBotsDiverge()
    {
        for (int lvl = 1; lvl <= 5; lvl++)
        {
            MapForkContext mundane = MakeRoutineFloor(insanity: lvl, diverging: true, unanimous: false);
            Assert.False(mundane.IsHighStakesFork);

            MapChoreographyWeights w = MapChoreographyPlanner.ComputeWeights(mundane);
            Assert.Equal(0f, w.RouteWar);

            var planner = new MapChoreographyPlanner();
            var rng = new Random(42 + lvl);
            for (int i = 0; i < 400; i++)
            {
                MapChoreographyPlan plan = planner.PlanFloor(mundane, rng);
                Assert.NotEqual(MapChoreographyMode.RouteWar, plan.Mode);
            }
        }
    }

    [Theory]
    [InlineData(true, false, false, false, 0.85f, 100, 10, false)]  // Burning Elite on fork
    [InlineData(false, true, true, false, 0.48f, 100, 10, false)]   // Low HP (<55%) facing Elite
    [InlineData(false, false, false, true, 0.85f, 250, 10, false)]  // Rich Shop (>=220g)
    [InlineData(false, false, false, false, 0.85f, 100, 2, false)]  // Boss approach (<=3 floors)
    [InlineData(false, false, false, false, 0.85f, 100, 10, true)]  // Pareto tail-spike!
    public void RouteWar_UnlocksOnGenuineHighStakesForks(
        bool burningElite,
        bool campfire,
        bool elite,
        bool shop,
        float minHpFrac,
        int gold,
        int floorsUntilBoss,
        bool paretoTailSpike)
    {
        var fork = new MapForkContext
        {
            Act = 2,
            Floor = 24,
            FloorsUntilBoss = floorsUntilBoss,
            TravelableCount = 2,
            HasDivergingBotRoutes = true,
            HasUnanimousNextNode = false,
            HasBurningEliteOnFork = burningElite,
            HasCampfireOnFork = campfire,
            HasEliteOnFork = elite,
            HasShopOnFork = shop,
            SquadMinHpFrac = minHpFrac,
            SquadAvgHpFrac = minHpFrac,
            RichestPlayerGold = gold,
            HasParetoTailSpike = paretoTailSpike,
            InsanityLevel = 3,
        };

        Assert.True(fork.IsHighStakesFork);
        MapChoreographyWeights w = MapChoreographyPlanner.ComputeWeights(fork);
        Assert.True(w.RouteWar > 0.15f, $"Expected non-trivial RouteWar weight on high-stakes fork, got {w.RouteWar:0.000}");
    }

    [Fact]
    public void AllFiveChoreographyModes_AreReachable_WithExpectedSpeechFlags()
    {
        var seen = new HashSet<MapChoreographyMode>();
        var rng = new Random(777);
        var planner = new MapChoreographyPlanner();

        // Scenario 1: High-stakes near-boss fork with clear standout -> can hit Silent, PileIn, RouteWar, Idle, PreBoss
        var richFork = new MapForkContext
        {
            Act = 2,
            Floor = 30,
            FloorsUntilBoss = 2,
            TravelableCount = 3,
            HasDivergingBotRoutes = true,
            HasUnanimousNextNode = false,
            StandoutNodeType = "Campfire",
            HasBurningEliteOnFork = true,
            HasCampfireOnFork = true,
            HasEliteOnFork = true,
            HasShopOnFork = true,
            SquadMinHpFrac = 0.42f,
            SquadAvgHpFrac = 0.48f,
            RichestPlayerGold = 290,
            HasParetoTailSpike = true,
            InsanityLevel = 3,
        };

        for (int i = 0; i < 600; i++)
        {
            MapChoreographyPlan p = planner.PlanFloor(richFork, rng);
            seen.Add(p.Mode);
            if (p.Mode == MapChoreographyMode.SilentLockIn || p.Mode == MapChoreographyMode.IdleMarginalia)
            {
                Assert.False(p.EmitSpeech);
            }
            else
            {
                Assert.True(p.EmitSpeech);
            }
            if (p.Mode == MapChoreographyMode.IdleMarginalia)
            {
                Assert.True(p.IdleMarginaliaDelayMs >= 4_500UL && p.IdleMarginaliaDelayMs <= 6_000UL);
            }
            if (p.Mode == MapChoreographyMode.PreBossTension)
            {
                Assert.True(p.DrawDangerExclamation);
            }
        }

        Assert.Contains(MapChoreographyMode.SilentLockIn, seen);
        Assert.Contains(MapChoreographyMode.UnanimousPileIn, seen);
        Assert.Contains(MapChoreographyMode.RouteWar, seen);
        Assert.Contains(MapChoreographyMode.IdleMarginalia, seen);
        Assert.Contains(MapChoreographyMode.PreBossTension, seen);
    }

    [Fact]
    public void SpireGptTemperature_ScalesHotterInTwoAmMode()
    {
        float t1 = MapChoreographyPlanner.ComputeSpireGptTemperature(1);
        float t2 = MapChoreographyPlanner.ComputeSpireGptTemperature(2);
        float t3 = MapChoreographyPlanner.ComputeSpireGptTemperature(3);
        float t4 = MapChoreographyPlanner.ComputeSpireGptTemperature(4);
        float t5 = MapChoreographyPlanner.ComputeSpireGptTemperature(5);

        Assert.True(t1 < t2 && t2 < t3 && t3 < t4 && t4 < t5);
        // Insanity 4-5 should be +0.15 to +0.25 hotter than Insanity 3 baseline
        Assert.InRange(t4 - t3, 0.14f, 0.20f);
        Assert.InRange(t5 - t3, 0.20f, 0.26f);
    }

    [Fact]
    public void NonRepeatingLineDeck_EmitsZeroDuplicates_Across30ConsecutiveDraws()
    {
        var deck = new NonRepeatingLineDeck();
        var rng = new Random(1337);

        // 1. Generic list draw: 30 unique lines from a 32-line list
        var rawPool = new List<string>(32);
        for (int i = 1; i <= 32; i++) rawPool.Add($"custom line #{i}");

        var seenRaw = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < 30; i++)
        {
            string line = deck.Draw(rawPool, rng);
            Assert.False(string.IsNullOrWhiteSpace(line));
            Assert.True(seenRaw.Add(line), $"Duplicate raw line emitted on draw {i + 1}: \"{line}\"");
        }
        Assert.Equal(30, seenRaw.Count);

        // 2. Built-in situation pools: 30 consecutive draws per major situation emit 0 duplicates
        MapFallbackSituation[] majorSituations =
        {
            MapFallbackSituation.UnanimousCampfire,
            MapFallbackSituation.UnanimousShop,
            MapFallbackSituation.RouteWarChallenge,
            MapFallbackSituation.RouteWarDefense,
            MapFallbackSituation.PreBossTension,
            MapFallbackSituation.MemoryHpLoss,
            MapFallbackSituation.MemoryUnknownStreak,
            MapFallbackSituation.MemoryRichGold,
        };

        var tokens = new MapLineTokens
        {
            Floor = 8,
            Hp = 34,
            MaxHp = 80,
            Gold = 290,
            HpLost = 28,
            UnknownStreak = 3,
            FloorsUntilBoss = 2,
            RoomName = "elite",
            BotName = "Nyx",
            HumanName = "Andrew",
        };

        foreach (MapFallbackSituation sit in majorSituations)
        {
            deck.ResetRun();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < 30; i++)
            {
                string line = deck.DrawMapLine(sit, "Balanced", tokens, rng, insanityLevel: 4);
                Assert.False(string.IsNullOrWhiteSpace(line));
                Assert.True(seen.Add(line), $"Duplicate fallback line on {sit} draw {i + 1}: \"{line}\"");
            }
            Assert.Equal(30, seen.Count);
        }

        // 3. ResetRun clears history cleanly
        Assert.True(deck.UsedCount >= 30);
        deck.ResetRun();
        Assert.Equal(0, deck.UsedCount);
    }

    [Fact]
    public void MapRunMemoryTracker_EmitsConcreteMemoryHooks_ForHpLoss_UnknownStreak_AndRichGold()
    {
        var tracker = new MapRunMemoryTracker();
        var deck = new NonRepeatingLineDeck();
        var rng = new Random(99);

        // 1. Big HP loss (>= 20)
        tracker.RecordCombatOutcome(hpLost: 28, wasElite: false, victimName: "Ironclad");
        tracker.UpdateSquadVitals(currentGold: 95, squadMinHpFrac: 0.44f, floorsUntilBoss: 8);
        var campfireFork = new MapForkContext { Floor = 6, HasCampfireOnFork = true, SquadMinHpFrac = 0.44f, InsanityLevel = 3 };

        string hpHook = tracker.BuildMemoryHook(campfireFork, insanityLevel: 3, personality: "Balanced", deck: deck, rng: rng);
        Assert.Contains("28", hpHook, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("-28HP", tracker.BuildPromptMemorySummary(), StringComparison.OrdinalIgnoreCase);

        // 2. 3+ consecutive '?' rooms
        tracker.ResetRun();
        tracker.RecordRoomEntered(isUnknownRoom: true, followedBotName: "Nyx");
        tracker.RecordRoomEntered(isUnknownRoom: true, followedBotName: "Nyx");
        tracker.RecordRoomEntered(isUnknownRoom: true, followedBotName: "Nyx");
        tracker.UpdateSquadVitals(currentGold: 120, squadMinHpFrac: 0.85f, floorsUntilBoss: 9);

        Assert.Equal(3, tracker.ConsecutiveUnknownRooms);
        string unknownHook = tracker.BuildMemoryHook(MakeRoutineFloor(3), insanityLevel: 3, personality: "Gremlin", deck: deck, rng: rng);
        Assert.Contains("3", unknownHook, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("3 '?' rooms", tracker.BuildPromptMemorySummary(), StringComparison.OrdinalIgnoreCase);

        // Entering a non-Unknown room resets the streak to 0
        tracker.RecordRoomEntered(isUnknownRoom: false);
        Assert.Equal(0, tracker.ConsecutiveUnknownRooms);

        // 3. Rich gold (>= 220g)
        tracker.ResetRun();
        tracker.UpdateSquadVitals(currentGold: 290, squadMinHpFrac: 0.80f, floorsUntilBoss: 7);
        var shopFork = new MapForkContext { Floor = 9, HasShopOnFork = true, RichestPlayerGold = 290, InsanityLevel = 3 };

        string goldHook = tracker.BuildMemoryHook(shopFork, insanityLevel: 3, personality: "Tryhard", deck: deck, rng: rng);
        Assert.Contains("290g", goldHook, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("290g", tracker.BuildPromptMemorySummary(), StringComparison.OrdinalIgnoreCase);

        // 4. Callback beef when following a bot just cost heavy HP in 2AM mode (Insanity 4-5)
        tracker.ResetRun();
        tracker.RecordRoomEntered(isUnknownRoom: false, followedBotName: "Vex");
        tracker.RecordCombatOutcome(hpLost: 24, wasElite: true, victimName: "Silent");
        tracker.UpdateSquadVitals(currentGold: 140, squadMinHpFrac: 0.50f, floorsUntilBoss: 6);

        string beefHook = tracker.BuildMemoryHook(MakeRoutineFloor(5), insanityLevel: 5, personality: "Gremlin", deck: deck, rng: rng);
        Assert.Contains("Vex", beefHook, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("24", beefHook, StringComparison.OrdinalIgnoreCase);

        // 5. Clean elite clear
        tracker.ResetRun();
        tracker.RecordCombatOutcome(hpLost: 4, wasElite: true, victimName: "Defect");
        tracker.UpdateSquadVitals(currentGold: 150, squadMinHpFrac: 0.90f, floorsUntilBoss: 5);
        Assert.True(tracker.LastEliteClearedCleanly);
        Assert.Contains("elite cleanly", tracker.BuildPromptMemorySummary(), StringComparison.OrdinalIgnoreCase);
    }
}
