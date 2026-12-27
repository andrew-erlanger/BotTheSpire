using System;
using System.Collections.Generic;

namespace BotTheSpire.Telemetry;

/// <summary>One frame queued for the Shinigami shadow <c>.btsm</c> engine (all buffers are private copies).</summary>
public sealed class ShinigamiShadowRequest
{
    public byte[] Frame { get; init; } = Array.Empty<byte>();
    public string Character { get; init; } = "";
    public int Seat { get; init; } = -1;
    public int[]? AiSeats { get; init; }
    public int[]? BannedRows { get; init; }
    public float[]? ActionBiases { get; init; }
    /// <summary>Players in the run (1 = Solo, 2–4 = Co-op); 0 = read from the frame's <c>n_seats</c>.</summary>
    public int PartySize { get; init; }
    /// <summary>Monotonic offer order (assigned by <see cref="ShinigamiFrameMailbox.Offer"/>).</summary>
    public long Order { get; internal set; }

    /// <summary>Defensive copy of caller-owned buffers so a later frame-encoder reuse can never corrupt the queued frame.</summary>
    public static ShinigamiShadowRequest Copy(
        byte[] frame,
        string? character,
        int seat,
        IReadOnlyCollection<int>? aiSeats,
        IReadOnlyList<int>? bannedRows,
        float[]? actionBiases,
        int partySize = 0)
    {
        int[]? ai = null;
        if (aiSeats != null && aiSeats.Count > 0)
        {
            ai = new int[aiSeats.Count];
            int i = 0;
            foreach (int s in aiSeats) ai[i++] = s;
        }
        int[]? bans = null;
        if (bannedRows != null && bannedRows.Count > 0)
        {
            bans = new int[bannedRows.Count];
            for (int i = 0; i < bans.Length; i++) bans[i] = bannedRows[i];
        }
        return new ShinigamiShadowRequest
        {
            Frame = (byte[])frame.Clone(),
            Character = character ?? "",
            Seat = seat,
            AiSeats = ai,
            BannedRows = bans,
            ActionBiases = actionBiases != null ? (float[])actionBiases.Clone() : null,
            PartySize = partySize,
        };
    }
}

/// <summary>
/// Latest-frame-per-seat coalescing mailbox for the Shinigami shadow engine. At most one pending frame per seat
/// (seats -1…3), so the shadow can never pile up behind gameplay; a newer frame from the same seat replaces the
/// older one. <see cref="TryTake"/> serves the preferred (local) seat first, then the oldest pending seat.
/// Not thread-safe on its own: callers hold their own lock. Pure C#, zero Godot.
/// </summary>
public sealed class ShinigamiFrameMailbox
{
    public const int Slots = ShinigamiTelemetryHub.MaxSeats + 1; // index = seat + 1 (seat -1 = joint / unknown)

    private readonly ShinigamiShadowRequest?[] _slots = new ShinigamiShadowRequest?[Slots];
    private long _order;

    public int Count
    {
        get
        {
            int n = 0;
            for (int i = 0; i < Slots; i++) if (_slots[i] != null) n++;
            return n;
        }
    }

    public long CoalescedCount { get; private set; }

    public static int SlotFor(int seat) => seat >= -1 && seat < ShinigamiTelemetryHub.MaxSeats ? seat + 1 : 0;

    /// <summary>Queues <paramref name="req"/>; returns true when it replaced (coalesced) an older pending frame.</summary>
    public bool Offer(ShinigamiShadowRequest req)
    {
        if (req == null) throw new ArgumentNullException(nameof(req));
        req.Order = ++_order;
        int slot = SlotFor(req.Seat);
        bool replaced = _slots[slot] != null;
        if (replaced) CoalescedCount++;
        _slots[slot] = req;
        return replaced;
    }

    public bool TryTake(int preferredSeat, out ShinigamiShadowRequest? req)
    {
        int pref = preferredSeat >= 0 && preferredSeat < ShinigamiTelemetryHub.MaxSeats ? preferredSeat + 1 : -1;
        int pick = -1;
        if (pref >= 0 && _slots[pref] != null)
        {
            pick = pref;
        }
        else
        {
            long best = long.MaxValue;
            for (int i = 0; i < Slots; i++)
            {
                ShinigamiShadowRequest? r = _slots[i];
                if (r != null && r.Order < best)
                {
                    best = r.Order;
                    pick = i;
                }
            }
        }
        if (pick < 0)
        {
            req = null;
            return false;
        }
        req = _slots[pick];
        _slots[pick] = null;
        return true;
    }

    public void Clear() => Array.Clear(_slots);
}
