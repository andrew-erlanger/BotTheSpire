using System;

namespace BotTheSpire.Net;

/// <summary>
/// Pure-C# (zero Godot / MegaCrit dependencies) helper enforcing single-shot multiplayer choice commits.
/// Isolates choice resolution/transmission from post-commit presentation (formatting, logs, activity feeds,
/// banter) so a post-send exception can NEVER trigger a duplicate fallback send for the same ChoiceId.
/// </summary>
public static class ChoiceCommitHelper
{
    /// <summary>
    /// Runs <paramref name="sendChoice"/> once. If it throws before returning, invokes
    /// <paramref name="sendFallback"/> at most once. Once <paramref name="sendChoice"/> returns,
    /// <paramref name="sendFallback"/> is permanently unreachable even if <paramref name="onPostCommit"/> throws.
    /// </summary>
    public static bool CommitOnce(
        Action sendChoice,
        Action sendFallback,
        Action? onPostCommit = null,
        Action<Exception>? onSendError = null,
        Action<Exception>? onPostCommitError = null)
    {
        bool choiceSent = false;
        try
        {
            sendChoice();
            choiceSent = true;
        }
        catch (Exception ex)
        {
            onSendError?.Invoke(ex);
            if (!choiceSent)
            {
                try
                {
                    sendFallback();
                }
                catch
                {
                    // Primary send error was already reported; never throw out of the commit guard.
                }
            }
            return false;
        }

        if (onPostCommit != null)
        {
            try
            {
                onPostCommit();
            }
            catch (Exception ex)
            {
                onPostCommitError?.Invoke(ex);
            }
        }
        return true;
    }
}
