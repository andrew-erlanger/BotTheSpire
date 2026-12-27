namespace BotTheSpire.Ui;

/// <summary>
/// Pure-C# (zero Godot) run-start tracker for the in-run Squad Crest control panel.
/// Decides the crest's expanded state exactly ONCE per run — the first refresh where the crest is
/// actually shown for a new run — from <c>Config.SquadPanelOpenOnStart</c>, and then stays silent for
/// the rest of that run so the player's manual collapse / expand is never overridden.
/// Leaving the run (null run token, e.g. back on the Main Menu) re-arms it for the next run.
/// </summary>
public sealed class SquadCrestAutoOpen
{
    private object? _appliedRunToken;

    /// <summary>Expanded state to use when the overlay is first created (before any run is seen).</summary>
    public static bool InitialExpanded(bool openOnStart) => openOnStart;

    /// <summary>True once a startup state has been applied for the current run.</summary>
    public bool HasAppliedForCurrentRun => _appliedRunToken != null;

    /// <summary>
    /// Call on every HUD refresh.
    /// </summary>
    /// <param name="runToken">Identity of the live run (e.g. the RunState instance), or <c>null</c> when not in a run.</param>
    /// <param name="crestVisible">Whether the Squad Crest is shown this refresh.</param>
    /// <param name="openOnStart">Current <c>Config.SquadPanelOpenOnStart</c> value.</param>
    /// <returns>
    /// The expanded state to apply when a new run's crest first appears; otherwise <c>null</c>
    /// (leave whatever the player chose alone).
    /// </returns>
    public bool? Observe(object? runToken, bool crestVisible, bool openOnStart)
    {
        if (runToken == null)
        {
            _appliedRunToken = null;
            return null;
        }
        if (!crestVisible) return null;
        if (ReferenceEquals(runToken, _appliedRunToken)) return null;
        _appliedRunToken = runToken;
        return openOnStart;
    }
}
