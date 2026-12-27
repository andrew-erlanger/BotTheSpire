using System;
using System.Collections.Generic;
using System.Linq;
using BotTheSpire.Net;
using Xunit;

namespace BotTheSpire.Tests;

/// <summary>
/// Exit → Resume idempotency for <c>saved_ai_run.json</c> / <c>saved_dojo_run.json</c>.
///
/// <see cref="VanillaRunModel"/> is a faithful miniature of the decompiled STS2 lifecycle (identical in
/// v0.111.1 / v0.114.0 / v0.115.0):
///   RunManager.EnterMapCoord          → VisitedMapCoords.Add + EnterMapPointInternal(saveGame: true)
///   EnterMapPointInternal             → [SaveManager.SaveRun(null)] → roll room → PullNextEncounter →
///                                        AppendToMapPointHistory → EnterRoom (RoomSet.MarkVisited)
///   CombatManager victory             → room.MarkPreFinished(); SaveManager.SaveRun(room)
///   NGame.LoadRun → LoadIntoLatestMapCoord(preFinished) → EnterMapPointInternal(last coord, saveGame: false)
/// </summary>
public sealed class SavedRunResumeTests
{
    private enum SavePolicy
    {
        /// <summary>Fixed: snapshot only at vanilla SaveManager.SaveRun call sites.</summary>
        VanillaCheckpoints,
        /// <summary>Pre-fix BotTheSpire: snapshot on [RoomEntered] (after history append + encounter pull).</summary>
        LegacyPostRoomEntry,
    }

    private sealed class SavedRoom
    {
        public string Kind = "";
        public string? Encounter;
    }

    private sealed class SaveFile
    {
        public int Act;
        public List<List<string>> History = new();
        public List<string> VisitedPointTypes = new();
        public int NormalVisited;
        public int EliteVisited;
        public int BossVisited;
        public SavedRoom? PreFinishedRoom;

        public int TotalFloor => History.Sum(h => h.Count);
        public int VisitedInAct => VisitedPointTypes.Count;
        public int DisplayFloor => SavedRunResumeState.ComputeDisplayFloor(History.Select(h => h.Count).ToList(), Act, VisitedInAct);
    }

    private sealed class VanillaRunModel
    {
        private static readonly string[] NormalPool = { "Nibbits", "ShrinkerBeetle", "FuzzyWurm", "SlimesWeak", "Seapunk", "Toadpoles" };
        private static readonly string[] ElitePool = { "Bygone", "Byrdpip", "PhantasmalGardeners" };
        private static readonly string[] BossPool = { "Ceremonial", "Vantom" };

        private readonly SavePolicy _policy;
        public int Act;
        public List<List<string>> History = new() { new List<string>() };
        public List<string> VisitedPointTypes = new();
        public int NormalVisited, EliteVisited, BossVisited;
        public string? CurrentRoomKind;
        public string? CurrentEncounter;
        public bool CurrentRoomPreFinished;
        public SaveFile? Disk;

        public VanillaRunModel(SavePolicy policy) { _policy = policy; }

        public int TotalFloor => History.Sum(h => h.Count);

        public void EnterMapCoord(string pointType)
        {
            VisitedPointTypes.Add(pointType);
            EnterMapPointInternal(pointType, preFinishedRoom: null, saveGame: true);
        }

        public void WinCombat()
        {
            CurrentRoomPreFinished = true;
            NativeSaveRun(new SavedRoom { Kind = CurrentRoomKind!, Encounter = CurrentEncounter });
        }

        public void EnterNextAct()
        {
            Act++;
            VisitedPointTypes.Clear();
            while (History.Count <= Act) History.Add(new List<string>());
            CurrentRoomKind = "Map";
            CurrentEncounter = null;
            CurrentRoomPreFinished = false;
        }

        /// <summary>Save &amp; Quit + Continue: vanilla saves nothing on quit; resume reloads the disk snapshot.</summary>
        public static VanillaRunModel ExitAndResume(SaveFile disk, SavePolicy policy, Func<SaveFile, SaveFile>? repair = null)
        {
            SaveFile save = Clone(disk);
            if (repair != null) save = repair(save);
            var run = new VanillaRunModel(policy)
            {
                Act = save.Act,
                History = save.History.Select(h => h.ToList()).ToList(),
                VisitedPointTypes = save.VisitedPointTypes.ToList(),
                NormalVisited = save.NormalVisited,
                EliteVisited = save.EliteVisited,
                BossVisited = save.BossVisited,
                Disk = disk,
            };
            while (run.History.Count <= run.Act) run.History.Add(new List<string>());
            // LoadIntoLatestMapCoord
            if (run.VisitedPointTypes.Count > 0)
            {
                run.EnterMapPointInternal(run.VisitedPointTypes[^1], save.PreFinishedRoom, saveGame: false);
            }
            else
            {
                run.CurrentRoomKind = "Map";
            }
            return run;
        }

        private void EnterMapPointInternal(string pointType, SavedRoom? preFinishedRoom, bool saveGame)
        {
            if (saveGame) NativeSaveRun(null);
            if (preFinishedRoom == null)
            {
                string roomKind = pointType;
                string? encounter = roomKind switch
                {
                    "Monster" => NormalPool[NormalVisited % NormalPool.Length],
                    "Elite" => ElitePool[EliteVisited % ElitePool.Length],
                    "Boss" => BossPool[Math.Min(BossVisited, BossPool.Length - 1)],
                    _ => null,
                };
                History[Act].Add(roomKind);
                CurrentRoomKind = roomKind;
                CurrentEncounter = encounter;
                CurrentRoomPreFinished = false;
                // EnterRoomInternal → State.Act.MarkRoomVisited(room.RoomType)
                if (roomKind == "Monster") NormalVisited++;
                if (roomKind == "Elite") EliteVisited++;
                if (roomKind == "Boss") BossVisited++;
            }
            else
            {
                CurrentRoomKind = preFinishedRoom.Kind;
                CurrentEncounter = preFinishedRoom.Encounter;
                CurrentRoomPreFinished = true;
            }
            OnRoomEnteredHook();
        }

        private void NativeSaveRun(SavedRoom? preFinishedRoom)
        {
            if (_policy == SavePolicy.VanillaCheckpoints) Disk = Snapshot(preFinishedRoom);
        }

        private void OnRoomEnteredHook()
        {
            if (_policy == SavePolicy.LegacyPostRoomEntry) Disk = Snapshot(null);
        }

        private SaveFile Snapshot(SavedRoom? preFinishedRoom) => new SaveFile
        {
            Act = Act,
            History = History.Select(h => h.ToList()).ToList(),
            VisitedPointTypes = VisitedPointTypes.ToList(),
            NormalVisited = NormalVisited,
            EliteVisited = EliteVisited,
            BossVisited = BossVisited,
            PreFinishedRoom = preFinishedRoom == null ? null : new SavedRoom { Kind = preFinishedRoom.Kind, Encounter = preFinishedRoom.Encounter },
        };
    }

    private static SaveFile Clone(SaveFile s) => new SaveFile
    {
        Act = s.Act,
        History = s.History.Select(h => h.ToList()).ToList(),
        VisitedPointTypes = s.VisitedPointTypes.ToList(),
        NormalVisited = s.NormalVisited,
        EliteVisited = s.EliteVisited,
        BossVisited = s.BossVisited,
        PreFinishedRoom = s.PreFinishedRoom,
    };

    /// <summary>Mirrors <c>AiPartyRun.RepairLegacyPostEntrySave</c> on the model's save shape.</summary>
    private static SaveFile Repair(SaveFile save)
    {
        SaveFile s = Clone(save);
        List<string> hist = s.Act < s.History.Count ? s.History[s.Act] : new List<string>();
        SavedRunRepairPlan plan = SavedRunResumeState.PlanLegacyRepair(
            s.VisitedInAct,
            hist.Select(SavedRunResumeState.CounterKindForRoomType).ToList(),
            s.PreFinishedRoom != null,
            s.NormalVisited, s.EliteVisited, s.BossVisited);
        if (plan.IsNoOp) return s;
        hist.RemoveRange(hist.Count - plan.HistoryEntriesToTrim, plan.HistoryEntriesToTrim);
        s.NormalVisited -= plan.NormalEncounterRewind;
        s.EliteVisited -= plan.EliteEncounterRewind;
        s.BossVisited -= plan.BossEncounterRewind;
        return s;
    }

    private static VanillaRunModel PlayToFloor2Combat(SavePolicy policy)
    {
        var run = new VanillaRunModel(policy);
        run.EnterMapCoord("Monster");   // floor 1
        run.WinCombat();
        run.EnterMapCoord("Monster");   // floor 2, exit mid-combat
        return run;
    }

    // =========================================================================
    //  Root cause reproduction (pre-fix behaviour)
    // =========================================================================

    [Fact]
    public void LegacyPostRoomEntrySave_ReproducesPlaytestBug_FloorClimbsAndEncounterChanges_WhileMenuFloorStaysPut()
    {
        VanillaRunModel run = PlayToFloor2Combat(SavePolicy.LegacyPostRoomEntry);
        Assert.Equal(2, run.TotalFloor);
        string original = run.CurrentEncounter!;

        var encounters = new List<string>();
        for (int i = 0; i < 3; i++)
        {
            run = VanillaRunModel.ExitAndResume(run.Disk!, SavePolicy.LegacyPostRoomEntry);
            encounters.Add(run.CurrentEncounter!);
        }

        // "[Save] Resuming ... Floor 4" → "[RoomEntered] floor=5": history double-appends per resume.
        Assert.Equal(5, run.TotalFloor);
        Assert.DoesNotContain(original, encounters);
        Assert.Equal(encounters.Count, encounters.Distinct().Count());
        // ... while the menu (VisitedMapCoords-based) kept saying "Floor 2": the party never moved on the map.
        Assert.Equal(2, run.Disk!.DisplayFloor);
        Assert.Equal(2, run.Disk.VisitedInAct);
    }

    // =========================================================================
    //  Fixed behaviour: vanilla checkpoints
    // =========================================================================

    [Fact]
    public void VanillaCheckpoints_ExitMidCombatOnFloor2_ResumeFiveTimes_SameFloorSameEncounter()
    {
        VanillaRunModel run = PlayToFloor2Combat(SavePolicy.VanillaCheckpoints);
        string original = run.CurrentEncounter!;
        Assert.Equal(2, run.TotalFloor);

        for (int i = 0; i < 5; i++)
        {
            run = VanillaRunModel.ExitAndResume(run.Disk!, SavePolicy.VanillaCheckpoints);
            Assert.Equal(2, run.TotalFloor);
            Assert.Equal(original, run.CurrentEncounter);
            Assert.Equal("Monster", run.CurrentRoomKind);
            Assert.False(run.CurrentRoomPreFinished);
            Assert.Equal(2, run.Disk!.DisplayFloor);
            Assert.Equal(1, run.Disk.TotalFloor); // pre-room checkpoint: history not yet appended
            Assert.Null(run.Disk.PreFinishedRoom);
        }
    }

    [Fact]
    public void VanillaCheckpoints_ExitOnRewardsOrMapAfterVictory_ResumesOnPreFinishedRoom_NoFloorAdvance()
    {
        VanillaRunModel run = PlayToFloor2Combat(SavePolicy.VanillaCheckpoints);
        string fought = run.CurrentEncounter!;
        run.WinCombat();

        for (int i = 0; i < 5; i++)
        {
            run = VanillaRunModel.ExitAndResume(run.Disk!, SavePolicy.VanillaCheckpoints);
            Assert.Equal(2, run.TotalFloor);
            Assert.True(run.CurrentRoomPreFinished);
            Assert.Equal(fought, run.CurrentEncounter);
            Assert.Equal(2, run.Disk!.DisplayFloor);
            Assert.Equal(2, run.NormalVisited);
        }

        // Travelling on afterwards still advances exactly one floor with the next pool encounter.
        run.EnterMapCoord("Monster");
        Assert.Equal(3, run.TotalFloor);
        Assert.NotEqual(fought, run.CurrentEncounter);
    }

    [Theory]
    [InlineData("RestSite")]
    [InlineData("Shop")]
    [InlineData("Treasure")]
    [InlineData("Elite")]
    [InlineData("Boss")]
    public void VanillaCheckpoints_ExitInAnyRoomType_ResumesSameFloorSameRoom(string pointType)
    {
        VanillaRunModel run = PlayToFloor2Combat(SavePolicy.VanillaCheckpoints);
        run.WinCombat();
        run.EnterMapCoord(pointType); // floor 3
        string? encounter = run.CurrentEncounter;

        for (int i = 0; i < 5; i++)
        {
            run = VanillaRunModel.ExitAndResume(run.Disk!, SavePolicy.VanillaCheckpoints);
            Assert.Equal(3, run.TotalFloor);
            Assert.Equal(pointType, run.CurrentRoomKind);
            Assert.Equal(encounter, run.CurrentEncounter);
            Assert.Equal(3, run.Disk!.DisplayFloor);
        }
    }

    [Fact]
    public void VanillaCheckpoints_InterleavedProgressAndResumes_FloorAlwaysMatchesMapPosition()
    {
        var run = new VanillaRunModel(SavePolicy.VanillaCheckpoints);
        string[] path = { "Monster", "Monster", "Unknown", "Elite", "RestSite", "Monster", "Shop", "Treasure", "Monster" };
        for (int f = 0; f < path.Length; f++)
        {
            run.EnterMapCoord(path[f]);
            int floor = f + 1;
            for (int r = 0; r < 3; r++)
            {
                run = VanillaRunModel.ExitAndResume(run.Disk!, SavePolicy.VanillaCheckpoints);
                Assert.Equal(floor, run.TotalFloor);
                Assert.Equal(floor, run.Disk!.DisplayFloor);
            }
            if (path[f] is "Monster" or "Elite") run.WinCombat();
        }
    }

    // =========================================================================
    //  Legacy save repair (saves already on disk from pre-fix builds)
    // =========================================================================

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(7)]
    public void LegacyRepair_RestoresTrueFloorAndOriginalEncounter_AfterAnyNumberOfBuggyResumes(int buggyResumes)
    {
        VanillaRunModel run = PlayToFloor2Combat(SavePolicy.LegacyPostRoomEntry);
        string original = run.CurrentEncounter!;
        for (int i = 0; i < buggyResumes; i++)
        {
            run = VanillaRunModel.ExitAndResume(run.Disk!, SavePolicy.LegacyPostRoomEntry);
        }
        Assert.Equal(2 + buggyResumes, run.Disk!.TotalFloor);

        // First fixed-build resume of the legacy file: repair, then vanilla checkpoints from here on.
        run = VanillaRunModel.ExitAndResume(run.Disk!, SavePolicy.VanillaCheckpoints, Repair);
        Assert.Equal(2, run.TotalFloor);
        Assert.Equal(original, run.CurrentEncounter);

        // Exiting again before any new checkpoint re-reads the same legacy file: repair is deterministic.
        for (int i = 0; i < 4; i++)
        {
            run = VanillaRunModel.ExitAndResume(run.Disk!, SavePolicy.VanillaCheckpoints, Repair);
            Assert.Equal(2, run.TotalFloor);
            Assert.Equal(original, run.CurrentEncounter);
        }
    }

    [Fact]
    public void LegacyRepair_IsNoOpOnEveryVanillaShapedSave_AndIdempotent()
    {
        var run = new VanillaRunModel(SavePolicy.VanillaCheckpoints);
        string[] path = { "Monster", "Elite", "RestSite", "Monster", "Boss" };
        foreach (string p in path)
        {
            run.EnterMapCoord(p);
            AssertNoOp(run.Disk!);
            if (p is "Monster" or "Elite" or "Boss")
            {
                run.WinCombat();
                AssertNoOp(run.Disk!);
            }
        }

        VanillaRunModel legacy = PlayToFloor2Combat(SavePolicy.LegacyPostRoomEntry);
        SaveFile once = Repair(legacy.Disk!);
        AssertNoOp(once);

        static void AssertNoOp(SaveFile s)
        {
            SaveFile r = Repair(s);
            Assert.Equal(s.TotalFloor, r.TotalFloor);
            Assert.Equal(s.NormalVisited, r.NormalVisited);
            Assert.Equal(s.EliteVisited, r.EliteVisited);
            Assert.Equal(s.BossVisited, r.BossVisited);
        }
    }

    // =========================================================================
    //  Pure helper unit tests
    // =========================================================================

    [Fact]
    public void DisplayFloor_MatchesVanillaContinueRunInfoFormula_AcrossActs()
    {
        // Act 1 finished with 17 floors, Act 2 has 4 visited coords → Floor 21 (not 4, not TotalFloor).
        Assert.Equal(21, SavedRunResumeState.ComputeDisplayFloor(new[] { 17, 3 }, 1, 4));
        Assert.Equal(2, SavedRunResumeState.ComputeDisplayFloor(new[] { 6 }, 0, 2));       // legacy-inflated history ignored
        Assert.Equal(17, SavedRunResumeState.ComputeDisplayFloor(new[] { 17 }, 1, 0));     // fresh act, on map
        Assert.Equal(0, SavedRunResumeState.ComputeDisplayFloor(null, 0, 0));
        Assert.Equal(8, SavedRunResumeState.ComputeDisplayFloor(new[] { 5 }, 3, 3));       // missing act lists tolerated
        Assert.Equal(0, SavedRunResumeState.ComputeDisplayFloor(new[] { 5 }, -1, -2));
    }

    [Theory]
    [InlineData(0, 0, false, 0)]   // act start on map: unconstrained
    [InlineData(0, 3, false, 0)]   // visited unknown → never trim
    [InlineData(2, 1, false, 0)]   // vanilla pre-room
    [InlineData(2, 2, true, 0)]    // vanilla pre-finished
    [InlineData(2, 2, false, 1)]   // legacy post-entry
    [InlineData(2, 6, false, 5)]   // legacy after 4 buggy resumes
    [InlineData(2, 4, true, 2)]
    [InlineData(3, 0, false, 0)]   // fewer entries than expected → never fabricate
    public void CountLegacyHistoryEntriesToTrim_Cases(int visited, int history, bool preFinished, int expected)
    {
        Assert.Equal(expected, SavedRunResumeState.CountLegacyHistoryEntriesToTrim(visited, history, preFinished));
    }

    [Fact]
    public void PlanLegacyRepair_RewindsOnlyTrimmedEntries_AndClampsToSavedCounters()
    {
        var kinds = new[] { SavedRoomCounterKind.Monster, SavedRoomCounterKind.Elite, SavedRoomCounterKind.Elite, SavedRoomCounterKind.None };
        SavedRunRepairPlan plan = SavedRunResumeState.PlanLegacyRepair(2, kinds, hasPreFinishedRoom: false, 5, 1, 0);
        Assert.Equal(3, plan.HistoryEntriesToTrim);
        Assert.Equal(0, plan.NormalEncounterRewind);  // entry 0 is kept
        Assert.Equal(1, plan.EliteEncounterRewind);   // 2 trimmed, clamped to saved counter 1
        Assert.Equal(0, plan.BossEncounterRewind);
        Assert.False(plan.IsNoOp);

        Assert.True(SavedRunResumeState.PlanLegacyRepair(0, kinds, false, 5, 5, 5).IsNoOp);
        Assert.True(SavedRunResumeState.PlanLegacyRepair(3, Array.Empty<SavedRoomCounterKind>(), false, 0, 0, 0).IsNoOp);
    }

    [Theory]
    [InlineData("Monster", SavedRoomCounterKind.Monster)]
    [InlineData("Elite", SavedRoomCounterKind.Elite)]
    [InlineData("Boss", SavedRoomCounterKind.Boss)]
    [InlineData("Event", SavedRoomCounterKind.None)]
    [InlineData("RestSite", SavedRoomCounterKind.None)]
    [InlineData(null, SavedRoomCounterKind.None)]
    public void CounterKindForRoomType_MapsRoomTypeEnumNames(string? name, SavedRoomCounterKind expected)
    {
        Assert.Equal(expected, SavedRunResumeState.CounterKindForRoomType(name));
    }

    [Fact]
    public void ShouldCommitSnapshot_RejectsStaleOrDeletedWrites()
    {
        Assert.True(SavedRunResumeState.ShouldCommitSnapshot(1, 0));
        Assert.True(SavedRunResumeState.ShouldCommitSnapshot(5, 4));
        Assert.False(SavedRunResumeState.ShouldCommitSnapshot(4, 5)); // older checkpoint finishing late
        Assert.False(SavedRunResumeState.ShouldCommitSnapshot(5, 5));
    }
}
