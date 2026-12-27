using System;

namespace BotTheSpire.Tutor;

/// <summary>
/// Pure-C# run-scoped Live Tutor override state machine (zero Godot/MegaCrit dependencies,
/// directly unit-testable in <c>BotTheSpire.Tests</c>).
///
/// Separates:
///   1. Global default (<c>Config.TutorWhatIfMode</c>, persisted to disk — applies to Vanilla Singleplayer,
///      Co-op AI Squad, AND Spire Dojo!)
///   2. Run-scoped shadow override (<see cref="RunTutorOverride"/>, <c>null</c> = inherit global)
///   3. Pending Spire Dojo launch flag (<see cref="PendingDojoTutor"/>, consumed on next run start
///      and cleared if the player backs out to Main Menu without embarking)
///   4. Spire Dojo seed Continue memory (<see cref="ActiveDojoSeed"/> + <see cref="SeedsMatch"/>)
///      so Save &amp; Quit → Continue automatically restores <c>RunTutorOverride = true</c>
///      for that exact Spire Dojo run while keeping normal Singleplayer runs bound to Global settings.
/// </summary>
public sealed class TutorScopeState
{
    /// <summary>
    /// Run-scoped override for Live Tutor. <c>null</c> means inherit global <c>Config.TutorWhatIfMode</c>.
    /// Cleared automatically when returning to Main Menu, abandoning/ending a run, or when the user
    /// explicitly changes the global Live Tutor option in Mod Options / Bot Hub.
    /// </summary>
    public bool? RunTutorOverride { get; private set; }

    /// <summary>
    /// True when the player launched Spire Dojo (<c>New Dojo Run</c> or <c>Continue Dojo</c>) and is
    /// waiting to embark/load. Consumed by <see cref="OnRunStarted()"/> to shadow
    /// <see cref="RunTutorOverride"/> = <c>true</c> for that run only, without mutating global config.
    /// Cleared if the player backs out to Main Menu without embarking.
    /// </summary>
    public bool PendingDojoTutor { get; private set; }

    /// <summary>
    /// Normalized seed string of the currently active Spire Dojo run, or <c>null</c> for normal runs.
    /// </summary>
    public string? ActiveDojoSeed { get; private set; }

    /// <summary>
    /// Sticky per-run latch: becomes <c>true</c> as soon as Live Tutor is active at any point
    /// during the current run (Spire Dojo launch, Continue, global setting in Vanilla 1P, or mid-run toggle).
    /// Keeps the compact Solo Tutor bar docked in a muted <c>🎓 Tutor: OFF</c> state when the
    /// player toggles Tutor OFF mid-run so they are never stranded without a way back ON.
    /// Reset cleanly on run start, run end, and return to Main Menu.
    /// </summary>
    public bool WasTutorActiveInCurrentRun { get; private set; }

    public bool IsEffectivelyEnabled(bool globalTutorWhatIfMode) =>
        RunTutorOverride ?? globalTutorWhatIfMode;

    public void MarkTutorActiveInCurrentRun()
    {
        WasTutorActiveInCurrentRun = true;
    }

    public static string? NormalizeSeed(string? seed) =>
        string.IsNullOrWhiteSpace(seed) ? null : seed.Trim();

    public static bool SeedsMatch(string? runSeed, string? persistedSeed)
    {
        string? a = NormalizeSeed(runSeed);
        string? b = NormalizeSeed(persistedSeed);
        return a != null && b != null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    public void SetRunTutorOverride(bool? value)
    {
        RunTutorOverride = value;
        if (value == true)
        {
            WasTutorActiveInCurrentRun = true;
        }
    }

    public void StagePendingDojoTutor()
    {
        PendingDojoTutor = true;
        RunTutorOverride = null;
        ActiveDojoSeed = null;
        WasTutorActiveInCurrentRun = false;
    }

    public void ClearPendingDojoTutor()
    {
        PendingDojoTutor = false;
    }

    /// <summary>
    /// Called when a run transitions into active gameplay.
    /// Consumes <see cref="PendingDojoTutor"/> if staged; otherwise clears any stale override
    /// so the new run inherits the global setting cleanly.
    /// </summary>
    public void OnRunStarted()
    {
        OnRunStarted(runSeed: null, persistedDojoSeed: null, isSoloRun: true);
    }

    /// <summary>
    /// Seed-aware run start transition:
    ///   - If <see cref="PendingDojoTutor"/> is staged, consumes it, enables <c>RunTutorOverride = true</c>,
    ///     records <see cref="ActiveDojoSeed"/>, and returns <c>true</c> (caller should persist seed).
    ///   - Else if <paramref name="isSoloRun"/> is <c>true</c> and <paramref name="runSeed"/> matches
    ///     <paramref name="persistedDojoSeed"/> (Continue of a saved Spire Dojo run), automatically
    ///     restores <c>RunTutorOverride = true</c>, records <see cref="ActiveDojoSeed"/>, and returns <c>true</c>.
    ///   - Otherwise clears any stale override so normal runs strictly follow Global <c>Config.TutorWhatIfMode</c>
    ///     (genuinely enabling Live Tutor in Vanilla Singleplayer when Global is ON!) and returns <c>false</c>.
    /// </summary>
    public bool OnRunStarted(string? runSeed, string? persistedDojoSeed, bool isSoloRun)
    {
        string? normRun = NormalizeSeed(runSeed);
        WasTutorActiveInCurrentRun = false;
        if (PendingDojoTutor)
        {
            PendingDojoTutor = false;
            RunTutorOverride = true;
            ActiveDojoSeed = normRun;
            WasTutorActiveInCurrentRun = true;
            return true;
        }

        if (isSoloRun && SeedsMatch(normRun, persistedDojoSeed))
        {
            RunTutorOverride = true;
            ActiveDojoSeed = normRun;
            WasTutorActiveInCurrentRun = true;
            return true;
        }

        RunTutorOverride = null;
        ActiveDojoSeed = null;
        return false;
    }

    /// <summary>
    /// Called when a run ends (victory, defeat, abandon, or <c>RunManager.CleanUp</c>).
    /// Clears the active run-scoped override so future runs inherit the global default.
    /// </summary>
    public void OnRunEnded()
    {
        RunTutorOverride = null;
        ActiveDojoSeed = null;
        WasTutorActiveInCurrentRun = false;
    }

    /// <summary>
    /// Called when returning to top-level Main Menu (no run in progress, no submenu open).
    /// Clears both any active run-scoped override and any unconsumed pending Spire Dojo flag
    /// (e.g. if the player clicked Back out of Character Select without embarking).
    /// </summary>
    public void OnReturnedToMainMenu()
    {
        RunTutorOverride = null;
        PendingDojoTutor = false;
        ActiveDojoSeed = null;
        WasTutorActiveInCurrentRun = false;
    }

    /// <summary>
    /// Called when the user explicitly edits the global <c>Config.TutorWhatIfMode</c> setting
    /// (e.g. from Mod Options mid-run or Bot Hub Box 1). Clears any active run override so the
    /// user's explicit option change takes effect immediately.
    /// </summary>
    public void OnGlobalSettingChanged()
    {
        RunTutorOverride = null;
        PendingDojoTutor = false;
        ActiveDojoSeed = null;
    }

    public void ResetAll()
    {
        RunTutorOverride = null;
        PendingDojoTutor = false;
        ActiveDojoSeed = null;
        WasTutorActiveInCurrentRun = false;
    }
}
