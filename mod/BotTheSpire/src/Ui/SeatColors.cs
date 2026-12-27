using System;
using System.Collections.Generic;
using Godot;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Runs;

namespace BotTheSpire.Ui;

/// <summary>
/// Godot/STS2 adapter over the pure <see cref="SeatColorPalette"/>: builds the ordered party character list from
/// live run / lobby / config state and converts the resolved tones into Godot <see cref="Color"/>s.
///
/// <para><b>Pen</b> = dark ink used for the real map <c>Line2D</c> and the Map Color Legend swatch (parchment).
/// <b>Ui</b> = luminous tone of the same hue family for names/accents on dark panels.</para>
/// </summary>
public static class SeatColors
{
    public static Color ToGodot(SeatRgb c, float alpha = 1f) => new Color(c.Rf, c.Gf, c.Bf, alpha);

    /// <summary>Ordered character entries (index = seat) of a player list; null characters become <c>""</c>.</summary>
    public static string[] PartyOf(IReadOnlyList<Player>? players)
    {
        if (players == null || players.Count == 0) return Array.Empty<string>();
        string[] res = new string[players.Count];
        for (int i = 0; i < players.Count; i++)
        {
            string entry = "";
            try { entry = players[i]?.Character?.Id.Entry ?? ""; } catch { /* disposed during transition */ }
            res[i] = entry;
        }
        return res;
    }

    /// <summary>Party of the live run (<c>RunManager.Instance.State.Players</c>), or empty when no run is active.</summary>
    public static IReadOnlyList<Player>? LivePlayers()
    {
        try { return RunManager.Instance?.State?.Players; }
        catch { return null; }
    }

    /// <summary>Seat index of <paramref name="player"/> in <paramref name="players"/> (reference, then NetId), or -1.</summary>
    public static int SeatOf(IReadOnlyList<Player>? players, Player? player)
    {
        if (players == null || player == null) return -1;
        for (int i = 0; i < players.Count; i++)
        {
            if (ReferenceEquals(players[i], player)) return i;
        }
        ulong id = player.NetId;
        for (int i = 0; i < players.Count; i++)
        {
            if (players[i] != null && players[i].NetId == id) return i;
        }
        return -1;
    }

    // ---- Explicit party (lobby / Superlatives / anything with its own seat list) ----

    public static Color Ui(IReadOnlyList<string?>? party, int seat, float alpha = 1f)
        => ToGodot(SeatColorPalette.ResolveUi(party, seat), alpha);

    public static Color Pen(IReadOnlyList<string?>? party, int seat, float alpha = 1f)
        => ToGodot(SeatColorPalette.ResolveInk(party, seat), alpha);

    // ---- Live run (in-run UI surfaces) ----

    /// <summary>
    /// UI tone for a run seat. When no run is active (or the seat is out of range) falls back to the character's
    /// canonical color so callers never get a stale/unrelated hue.
    /// </summary>
    public static Color RunSeatUi(int seat, string? fallbackCharacter = null)
    {
        IReadOnlyList<Player>? players = LivePlayers();
        if (players != null && seat >= 0 && seat < players.Count)
        {
            return Ui(PartyOf(players), seat);
        }
        return ToGodot(SeatColorPalette.CanonicalFor(fallbackCharacter).Ui);
    }

    /// <summary>Map-pen ink for a player in a given collection (exactly what our <c>CreateLineForPlayer</c> postfix paints).</summary>
    public static bool TryPenFor(IReadOnlyList<Player>? players, Player? player, out Color pen)
    {
        pen = default;
        int seat = SeatOf(players, player);
        if (seat < 0) return false;
        pen = Pen(PartyOf(players), seat);
        return true;
    }

    /// <summary>Pre-run lobby party from <see cref="Config"/> (seat 0 = human, then AI seats).</summary>
    public static string[] PartyOf(Config cfg)
    {
        try { return cfg.BuildLineup(); }
        catch { return new[] { cfg.HumanCharacter ?? "" }; }
    }
}
