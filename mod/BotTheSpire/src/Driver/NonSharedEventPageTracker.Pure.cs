using System;
using System.Collections.Generic;

namespace BotTheSpire.Driver;

/// <summary>
/// Pure-C# tracker for non-shared multi-page events (e.g., Neow <c>SealedDeck</c> Page 0 →
/// Custom <c>Specialized</c> Page 1, where <c>EventModel.IsShared == false</c> and STS2 advances
/// via <c>SetEventState</c> without incrementing <c>EventSynchronizer._pageIndex</c>).
/// Ensures AI seats answer every distinct option page once without double-sending on an unchanged
/// page while the server processes the previous choice (<c>#103</c> / <c>BTS-E3CZGY</c>).
/// </summary>
public sealed class NonSharedEventPageTracker
{
    private readonly Dictionary<int, ulong> _lastAnsweredPageSigBySeat = new Dictionary<int, ulong>();

    /// <summary>Computes a stable FNV-1a signature for a seat's current event option page.</summary>
    public static ulong ComputePageSignature(int optionCount, IReadOnlyList<string?>? optionKeys)
    {
        ulong h = 14695981039346656037UL;
        h = Mix(h, (ulong)Math.Max(0, optionCount));
        if (optionKeys != null)
        {
            for (int i = 0; i < optionKeys.Count; i++)
            {
                string key = optionKeys[i] ?? "";
                for (int c = 0; c < key.Length; c++)
                {
                    h = Mix(h, key[c]);
                }
                h = Mix(h, 0xFFUL);
            }
        }
        return h;
    }

    /// <summary>
    /// Returns <c>true</c> if <paramref name="seat"/> has transitioned onto a new option signature
    /// since it last acted (so callers should clear <paramref name="seat"/> from <c>_eventActed</c>).
    /// </summary>
    public bool ShouldReopenSeat(int seat, ulong currentPageSig)
    {
        return _lastAnsweredPageSigBySeat.TryGetValue(seat, out ulong prevSig) && prevSig != currentPageSig;
    }

    /// <summary>
    /// Returns <c>true</c> if <paramref name="seat"/> has not yet answered <paramref name="currentPageSig"/>.
    /// </summary>
    public bool NeedsAnswer(int seat, ulong currentPageSig)
    {
        return !_lastAnsweredPageSigBySeat.TryGetValue(seat, out ulong prevSig) || prevSig != currentPageSig;
    }

    /// <summary>Marks <paramref name="currentPageSig"/> as answered for <paramref name="seat"/>.</summary>
    public void MarkAnswered(int seat, ulong currentPageSig)
    {
        _lastAnsweredPageSigBySeat[seat] = currentPageSig;
    }

    /// <summary>Clears tracked signatures for a single seat (e.g., event finished).</summary>
    public void ClearSeat(int seat)
    {
        _lastAnsweredPageSigBySeat.Remove(seat);
    }

    /// <summary>Clears all tracked per-seat non-shared event signatures.</summary>
    public void Clear()
    {
        _lastAnsweredPageSigBySeat.Clear();
    }

    private static ulong Mix(ulong h, ulong value)
    {
        h ^= value;
        h *= 1099511628211UL;
        return h;
    }
}
