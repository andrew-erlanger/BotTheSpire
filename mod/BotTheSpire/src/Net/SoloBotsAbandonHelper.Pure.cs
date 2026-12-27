using System;

namespace BotTheSpire.Net;

/// <summary>
/// Pure-C# rules controlling pause-menu <c>Give Up</c> enablement and local-host abandon dispatch
/// for Solo+Bots runs (<c>LocalAiHostNetService</c>, zero remote human peers) vs. multi-human multiplayer.
/// </summary>
public static class SoloBotsAbandonHelper
{
    /// <summary>
    /// Computes the count of remote human peers in the active run.
    /// <c>LocalAiHostNetService</c> runs purely in-process with zero sockets and always has 0 remote humans.
    /// </summary>
    public static int CountRemoteHumans(bool isLocalAiHost, bool isHybridMultiplayer, int humanSeatCount)
    {
        if (isLocalAiHost)
        {
            return 0;
        }
        if (isHybridMultiplayer)
        {
            return Math.Max(0, humanSeatCount - 1);
        }
        return 0;
    }

    /// <summary>
    /// Returns <c>true</c> when <c>NPauseMenu</c> should explicitly keep <c>Give Up</c> visible and enabled
    /// (active non-ended Solo+Bots or 1-human Hybrid run with 0 remote humans).
    /// Returns <c>false</c> for multi-human MP (<c>&gt;= 2</c> real humans), inactive runs, or game-over states
    /// so vanilla STS2 behavior stays completely untouched.
    /// </summary>
    public static bool ShouldEnableGiveUpInPauseMenu(
        bool isLocalAiHost,
        bool isHybridMultiplayer,
        int remoteHumanCount,
        bool isRunInProgress,
        bool isGameOver)
    {
        if (!isRunInProgress || isGameOver)
        {
            return false;
        }
        if (isLocalAiHost && remoteHumanCount <= 0)
        {
            return true;
        }
        if (isHybridMultiplayer && remoteHumanCount <= 0)
        {
            return true;
        }
        return false;
    }

    /// <summary>
    /// Returns <c>true</c> when <c>RunLobby.AbandonRun()</c> must bypass vanilla's hard cast
    /// <c>(NetHostGameService)_netService</c> (which throws <see cref="InvalidCastException"/> for
    /// <c>LocalAiHostNetService</c>).
    /// </summary>
    public static bool ShouldBypassNetHostCastOnAbandon(bool isLocalAiHost, int remoteHumanCount) =>
        isLocalAiHost && remoteHumanCount <= 0;

    /// <summary>
    /// Returns <c>true</c> when abandoning should delete BotTheSpire's isolated <c>saved_ai_run.json</c>
    /// (Solo+Bots runs have <c>ShouldSave = false</c>, so vanilla <c>RunManager.OnEnded</c> will not delete it).
    /// </summary>
    public static bool ShouldDeleteIsolatedAiSaveOnAbandon(bool isLocalAiHost, bool isHybridMultiplayer) =>
        isLocalAiHost && !isHybridMultiplayer;
}
