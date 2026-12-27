using System;
using System.Collections.Generic;

namespace BotTheSpire.Net;

/// <summary>Room kinds whose per-act encounter counter (<c>SerializableRoomSet.*Visited</c>) is advanced on room entry.</summary>
public enum SavedRoomCounterKind
{
    None = 0,
    Monster = 1,
    Elite = 2,
    Boss = 3,
}

/// <summary>Outcome of <see cref="SavedRunResumeState.PlanLegacyRepair"/>.</summary>
public readonly struct SavedRunRepairPlan
{
    public SavedRunRepairPlan(int historyEntriesToTrim, int normalRewind, int eliteRewind, int bossRewind)
    {
        HistoryEntriesToTrim = historyEntriesToTrim;
        NormalEncounterRewind = normalRewind;
        EliteEncounterRewind = eliteRewind;
        BossEncounterRewind = bossRewind;
    }

    public int HistoryEntriesToTrim { get; }
    public int NormalEncounterRewind { get; }
    public int EliteEncounterRewind { get; }
    public int BossEncounterRewind { get; }
    public bool IsNoOp => HistoryEntriesToTrim == 0;
}

/// <summary>
/// Pure (Godot/MegaCrit-free) save/resume floor invariants for BotTheSpire's isolated
/// <c>saved_ai_run.json</c> / <c>saved_dojo_run.json</c> files, mirroring vanilla STS2's lifecycle
/// (identical in v0.111.1, v0.114.0 and v0.115.0):
///
/// <list type="bullet">
/// <item><c>RunManager.EnterMapCoord</c> appends the coord to <c>VisitedMapCoords</c>, then
/// <c>EnterMapPointInternal(saveGame: true)</c> calls <c>SaveManager.SaveRun(null)</c> <b>before</b> it rolls the
/// room type, pulls the encounter (<c>ActModel.PullNextEncounter</c>) and calls
/// <c>RunState.AppendToMapPointHistory</c>. So a "pre-room" save has
/// <c>MapPointHistory[act].Count == VisitedMapCoords.Count - 1</c> and an un-advanced encounter counter.</item>
/// <item><c>CombatManager</c> (victory) and <c>EventRoom</c> (ancient finished) call
/// <c>SaveRun(room)</c> with the room marked pre-finished: <c>MapPointHistory[act].Count == VisitedMapCoords.Count</c>.</item>
/// <item>Resume: <c>NGame.LoadRun</c> → <c>RunManager.LoadIntoLatestMapCoord(preFinishedRoom)</c> re-enters the
/// <b>last</b> visited coord with <c>saveGame: false</c>; it appends a history entry (TotalFloor +1) and pulls the
/// next encounter only when <c>preFinishedRoom == null</c>.</item>
/// </list>
///
/// The old BotTheSpire saves were written <b>after</b> room entry (history already appended, encounter counter
/// already advanced, <c>PreFinishedRoom == null</c>), so every Exit → Resume appended one more history entry for the
/// same map coord (+1 floor) and pulled the next encounter. This class detects that never-vanilla shape and plans the
/// exact repair.
/// </summary>
public static class SavedRunResumeState
{
    /// <summary>
    /// The floor vanilla's <c>NContinueRunInfo</c> shows for a save: current-act visited coords plus every finished
    /// act's history. Unlike <c>TotalFloor</c> this is immune to duplicated history entries.
    /// </summary>
    public static int ComputeDisplayFloor(IReadOnlyList<int>? historyCountsPerAct, int currentActIndex, int visitedCoordsInCurrentAct)
    {
        int floor = Math.Max(0, visitedCoordsInCurrentAct);
        if (historyCountsPerAct != null)
        {
            int prior = Math.Min(Math.Max(0, currentActIndex), historyCountsPerAct.Count);
            for (int i = 0; i < prior; i++)
            {
                floor += Math.Max(0, historyCountsPerAct[i]);
            }
        }
        return floor;
    }

    /// <summary>
    /// Number of current-act history entries a vanilla-shaped save holds, or -1 when unconstrained
    /// (no visited coord yet: resume enters a plain <c>MapRoom</c> without touching history).
    /// </summary>
    public static int ExpectedHistoryEntriesInCurrentAct(int visitedCoordsInCurrentAct, bool hasPreFinishedRoom)
    {
        if (visitedCoordsInCurrentAct <= 0) return -1;
        return hasPreFinishedRoom ? visitedCoordsInCurrentAct : visitedCoordsInCurrentAct - 1;
    }

    /// <summary>
    /// Trailing current-act history entries that were written by BotTheSpire's old post-room-entry saves
    /// (and by each buggy resume of them) and that vanilla's resume path will re-create.
    /// </summary>
    public static int CountLegacyHistoryEntriesToTrim(int visitedCoordsInCurrentAct, int historyEntriesInCurrentAct, bool hasPreFinishedRoom)
    {
        int expected = ExpectedHistoryEntriesInCurrentAct(visitedCoordsInCurrentAct, hasPreFinishedRoom);
        if (expected < 0) return 0;
        return Math.Max(0, historyEntriesInCurrentAct - expected);
    }

    /// <summary>Maps a history entry's base room type name (<c>RoomType</c> enum name) to its encounter counter.</summary>
    public static SavedRoomCounterKind CounterKindForRoomType(string? roomTypeName)
    {
        switch (roomTypeName)
        {
            case "Monster": return SavedRoomCounterKind.Monster;
            case "Elite": return SavedRoomCounterKind.Elite;
            case "Boss": return SavedRoomCounterKind.Boss;
            default: return SavedRoomCounterKind.None;
        }
    }

    /// <summary>
    /// Plans the repair of a legacy post-entry save: trims phantom history entries and rewinds each trimmed entry's
    /// encounter counter (vanilla <c>RoomSet.MarkVisited</c> ran once per entry), clamped to the saved counters so a
    /// counter never goes negative. <paramref name="currentActBaseRoomKinds"/> lists the current act's entries in order.
    /// </summary>
    public static SavedRunRepairPlan PlanLegacyRepair(
        int visitedCoordsInCurrentAct,
        IReadOnlyList<SavedRoomCounterKind> currentActBaseRoomKinds,
        bool hasPreFinishedRoom,
        int normalVisited,
        int eliteVisited,
        int bossVisited)
    {
        int count = currentActBaseRoomKinds?.Count ?? 0;
        int trim = CountLegacyHistoryEntriesToTrim(visitedCoordsInCurrentAct, count, hasPreFinishedRoom);
        int n = 0, e = 0, b = 0;
        for (int i = count - trim; i < count; i++)
        {
            switch (currentActBaseRoomKinds![i])
            {
                case SavedRoomCounterKind.Monster: n++; break;
                case SavedRoomCounterKind.Elite: e++; break;
                case SavedRoomCounterKind.Boss: b++; break;
            }
        }
        return new SavedRunRepairPlan(
            trim,
            Math.Min(n, Math.Max(0, normalVisited)),
            Math.Min(e, Math.Max(0, eliteVisited)),
            Math.Min(b, Math.Max(0, bossVisited)));
    }

    /// <summary>
    /// Async save writes are dispatched to the thread pool; only commit a snapshot newer than the last one
    /// committed (or newer than the last delete), so a slow older write can never clobber a newer checkpoint.
    /// </summary>
    public static bool ShouldCommitSnapshot(long snapshotSeq, long lastCommittedSeq) => snapshotSeq > lastCommittedSeq;
}
