using System;
using System.Collections.Generic;

namespace BotTheSpire.Ui;

/// <summary>An sRGB 8-bit-per-channel color (pure C#, zero Godot dependency).</summary>
public readonly struct SeatRgb : IEquatable<SeatRgb>
{
    public SeatRgb(byte r, byte g, byte b)
    {
        R = r;
        G = g;
        B = b;
    }

    public byte R { get; }
    public byte G { get; }
    public byte B { get; }

    public float Rf => R / 255f;
    public float Gf => G / 255f;
    public float Bf => B / 255f;

    /// <summary><c>#RRGGBB</c> upper-case hex.</summary>
    public string Hex => $"#{R:X2}{G:X2}{B:X2}";

    /// <summary>Parses <c>RRGGBB</c> or <c>#RRGGBB</c>; throws on malformed input (only used for compile-time constants).</summary>
    public static SeatRgb FromHex(string hex)
    {
        string h = hex.StartsWith("#", StringComparison.Ordinal) ? hex.Substring(1) : hex;
        if (h.Length != 6) throw new FormatException($"Expected RRGGBB, got '{hex}'.");
        return new SeatRgb(
            Convert.ToByte(h.Substring(0, 2), 16),
            Convert.ToByte(h.Substring(2, 2), 16),
            Convert.ToByte(h.Substring(4, 2), 16));
    }

    public bool Equals(SeatRgb other) => R == other.R && G == other.G && B == other.B;
    public override bool Equals(object? obj) => obj is SeatRgb o && Equals(o);
    public override int GetHashCode() => (R << 16) | (G << 8) | B;
    public static bool operator ==(SeatRgb a, SeatRgb b) => a.Equals(b);
    public static bool operator !=(SeatRgb a, SeatRgb b) => !a.Equals(b);
    public override string ToString() => Hex;
}

/// <summary>One seat's resolved identity color, in both of its rendering tones.</summary>
public readonly struct SeatColor
{
    public SeatColor(int seat, int slot, string slotName, SeatRgb ink, SeatRgb ui, bool isNativeCharacterColor)
    {
        Seat = seat;
        Slot = slot;
        SlotName = slotName;
        Ink = ink;
        Ui = ui;
        IsNativeCharacterColor = isNativeCharacterColor;
    }

    /// <summary>Seat index (0..N-1, matching <c>RunState.Players</c> order).</summary>
    public int Seat { get; }

    /// <summary>Palette slot index. Unique per seat within a party — the source of the distinctness invariant.</summary>
    public int Slot { get; }

    /// <summary>Human-readable hue family (e.g. <c>"Orchid"</c>).</summary>
    public string SlotName { get; }

    /// <summary>Dark, saturated map-pen ink tone for STS2's light parchment map (<c>Line2D.DefaultColor</c> + legend swatch).</summary>
    public SeatRgb Ink { get; }

    /// <summary>Luminous tone of the same hue family for text/accents on dark UI panels.</summary>
    public SeatRgb Ui { get; }

    /// <summary>True when this seat kept its own character's canonical STS2 color (first seat of that character).</summary>
    public bool IsNativeCharacterColor { get; }
}

/// <summary>
/// The ONE canonical per-seat player color resolver used by the map pen, Map Color Legend, Tabbed Control Deck,
/// speech bubbles, Superlatives and the lobby.
///
/// <para>Algorithm (deterministic, order-only — every peer computes the same answer from the same seat order):</para>
/// <list type="number">
///   <item>Pass 1 — every seat whose character is a known STS2 character AND is that character's first occurrence
///         claims the character's native slot (vanilla <c>CharacterModel.MapDrawingColor</c> ink +
///         <c>CharacterModel.NameColor</c> UI tone). Natives are reserved before any duplicate is placed, so a
///         duplicate Ironclad can never steal a later Defect's blue.</item>
///   <item>Pass 2 — remaining seats (duplicates, unknown/modded/empty characters) in seat order take the first
///         unclaimed slot from <see cref="DuplicateClaimOrder"/> (Gold, Sky, Emerald, Crimson, Orchid, ...).</item>
///   <item>Beyond the curated slots (impossible in a ≤4 player STS2 run) seats get deterministic golden-angle hues.</item>
/// </list>
/// <para>Invariant: slots are claimed at most once, so for any party every seat 0..N-1 gets a pairwise-distinct
/// color in both tones. Unique-character parties are byte-identical to vanilla (pen) and NameColor (UI), except the
/// Fool, whose vanilla pen <c>#79570F</c> is a near-twin of the Regent's <c>#935206</c> (ΔE00 ≈ 9.5) and is
/// replaced by a clearer mustard ink.</para>
/// </summary>
public static class SeatColorPalette
{
    private readonly struct Slot
    {
        public Slot(string name, string ink, string ui, string nativeCharacter)
        {
            Name = name;
            Ink = SeatRgb.FromHex(ink);
            Ui = SeatRgb.FromHex(ui);
            NativeCharacter = nativeCharacter;
        }

        public string Name { get; }
        public SeatRgb Ink { get; }
        public SeatRgb Ui { get; }
        public string NativeCharacter { get; }
    }

    // Vanilla inks/name colors verified identical in sts2.dll v0.111.1, v0.114.0 and v0.115.0
    // (Ironclad/Silent/Defect/Necrobinder/Regent .get_MapDrawingColor + StsColors.red/green/blue/purple/orange/yellow).
    private static readonly Slot[] Slots =
    {
        new Slot("Crimson", "CB282B", "FF5555", "IRONCLAD"),     // 0 vanilla Ironclad pen + StsColors.red
        new Slot("Emerald", "2F6729", "7FFF00", "SILENT"),       // 1 vanilla Silent pen + StsColors.green
        new Slot("Sky", "0D638C", "87CEEB", "DEFECT"),           // 2 vanilla Defect pen + StsColors.blue
        new Slot("Orchid", "AC0486", "EE82EE", "NECROBINDER"),   // 3 vanilla Necrobinder pen + StsColors.purple
        new Slot("Gold", "935206", "FFA518", "REGENT"),          // 4 vanilla Regent pen + StsColors.orange
        new Slot("Sunflower", "8F8000", "FFFA72", "FOOL"),       // 5 mustard ink (vanilla #79570F ≈ Regent) + StsColors.yellow
        new Slot("Periwinkle", "4C3FB8", "ADA8FF", ""),          // 6 extras: never anyone's native color
        new Slot("Teal", "00756A", "4FE3C8", ""),                // 7
        new Slot("Rose", "C2185B", "FF8FB8", ""),                // 8
        new Slot("Graphite", "333333", "E6E6E6", ""),            // 9
    };

    /// <summary>Order in which duplicate / unknown seats claim free slots (most parchment-legible + most separated first).</summary>
    private static readonly int[] DuplicateClaimOrder = { 4, 2, 1, 0, 3, 6, 7, 5, 8, 9 };

    /// <summary>Number of hand-curated slots before the golden-angle overflow generator kicks in.</summary>
    public static int CuratedSlotCount => Slots.Length;

    /// <summary>Upper-case, trimmed character key; strips a <c>CHARACTER.</c>-style namespace prefix. Null/blank → <c>""</c>.</summary>
    public static string NormalizeCharacterKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string key = raw.Trim().ToUpperInvariant();
        int dot = key.LastIndexOf('.');
        if (dot >= 0 && dot < key.Length - 1) key = key.Substring(dot + 1);
        return key;
    }

    /// <summary>Native palette slot for a known STS2 character, or -1 for unknown/modded/empty.</summary>
    public static int NativeSlotFor(string? character)
    {
        string key = NormalizeCharacterKey(character);
        if (key.Length == 0) return -1;
        for (int i = 0; i < Slots.Length; i++)
        {
            if (Slots[i].NativeCharacter.Length > 0 && string.Equals(Slots[i].NativeCharacter, key, StringComparison.Ordinal))
            {
                return i;
            }
        }
        return -1;
    }

    /// <summary>Canonical colors of a character when it is the only one of its kind (seat-independent).</summary>
    public static SeatColor CanonicalFor(string? character)
    {
        return Resolve(new[] { character }, 0);
    }

    /// <summary>Resolves every seat of the party at once (index i ↔ seat i). Never throws; null party → empty.</summary>
    public static SeatColor[] AssignAll(IReadOnlyList<string?>? party)
    {
        int n = party?.Count ?? 0;
        SeatColor[] result = new SeatColor[n];
        if (n == 0) return result;

        int[] slotOf = new int[n];
        bool[] native = new bool[n];
        bool[] used = new bool[Slots.Length];
        HashSet<string> seenCharacters = new HashSet<string>(StringComparer.Ordinal);

        // Pass 1: first occurrence of each known character reserves its native slot.
        for (int i = 0; i < n; i++)
        {
            slotOf[i] = -1;
            string key = NormalizeCharacterKey(party![i]);
            bool first = key.Length > 0 && seenCharacters.Add(key);
            if (!first) continue;
            int nativeSlot = NativeSlotFor(key);
            if (nativeSlot >= 0 && !used[nativeSlot])
            {
                slotOf[i] = nativeSlot;
                native[i] = true;
                used[nativeSlot] = true;
            }
        }

        // Pass 2: duplicates & unknowns, in seat order, take the next free curated slot (then overflow hues).
        int overflow = 0;
        for (int i = 0; i < n; i++)
        {
            if (slotOf[i] >= 0) continue;
            for (int k = 0; k < DuplicateClaimOrder.Length; k++)
            {
                int s = DuplicateClaimOrder[k];
                if (!used[s])
                {
                    slotOf[i] = s;
                    used[s] = true;
                    break;
                }
            }
            if (slotOf[i] < 0)
            {
                slotOf[i] = Slots.Length + overflow;
                overflow++;
            }
        }

        for (int i = 0; i < n; i++)
        {
            int s = slotOf[i];
            if (s < Slots.Length)
            {
                Slot slot = Slots[s];
                result[i] = new SeatColor(i, s, slot.Name, slot.Ink, slot.Ui, native[i]);
            }
            else
            {
                int k = s - Slots.Length;
                result[i] = new SeatColor(i, s, $"Hue{k + 1}", OverflowInk(k), OverflowUi(k), isNativeCharacterColor: false);
            }
        }
        return result;
    }

    /// <summary>
    /// Resolves one seat. Out-of-range seats (negative or ≥ N) resolve as an extra unknown-character seat appended
    /// after the party (a negative seat maps to seat N), so they are deterministic and never collide with a real seat.
    /// </summary>
    public static SeatColor Resolve(IReadOnlyList<string?>? party, int seat)
    {
        int n = party?.Count ?? 0;
        if (seat >= 0 && seat < n) return AssignAll(party)[seat];

        int effective = seat < 0 ? n : seat;
        string?[] padded = new string?[effective + 1];
        for (int i = 0; i < n; i++) padded[i] = party![i];
        SeatColor c = AssignAll(padded)[effective];
        return new SeatColor(seat, c.Slot, c.SlotName, c.Ink, c.Ui, c.IsNativeCharacterColor);
    }

    /// <summary>Map-pen ink for a seat (what <c>NMapDrawings.CreateLineForPlayer</c> paints + legend swatch).</summary>
    public static SeatRgb ResolveInk(IReadOnlyList<string?>? party, int seat) => Resolve(party, seat).Ink;

    /// <summary>Dark-panel UI tone for a seat (names, accents, pips).</summary>
    public static SeatRgb ResolveUi(IReadOnlyList<string?>? party, int seat) => Resolve(party, seat).Ui;

    // ---- Overflow generator (only reachable with > CuratedSlotCount seats) ----

    private const double GoldenAngleDeg = 137.50776405003785;

    private static SeatRgb OverflowInk(int k) => FromHsv(OverflowHue(k), 0.85, 0.55);
    private static SeatRgb OverflowUi(int k) => FromHsv(OverflowHue(k), 0.50, 1.00);
    private static double OverflowHue(int k) => (17.0 + k * GoldenAngleDeg) % 360.0;

    private static SeatRgb FromHsv(double hDeg, double s, double v)
    {
        double c = v * s;
        double hp = hDeg / 60.0;
        double x = c * (1 - Math.Abs(hp % 2 - 1));
        double r = 0, g = 0, b = 0;
        if (hp < 1) { r = c; g = x; }
        else if (hp < 2) { r = x; g = c; }
        else if (hp < 3) { g = c; b = x; }
        else if (hp < 4) { g = x; b = c; }
        else if (hp < 5) { r = x; b = c; }
        else { r = c; b = x; }
        double m = v - c;
        return new SeatRgb(ToByte(r + m), ToByte(g + m), ToByte(b + m));
    }

    private static byte ToByte(double unit) => (byte)Math.Clamp((int)Math.Round(unit * 255.0), 0, 255);

    // ---- Perceptual metrics (CIE L*a*b*, D65) — used by tests to prove contrast, cheap enough for runtime checks ----

    /// <summary>CIE L* lightness (0 = black, 100 = white).</summary>
    public static double LabLightness(SeatRgb c) => ToLab(c).L;

    /// <summary>CIEDE2000 color difference. ≈2.3 is a just-noticeable difference; ≥15–20 is clearly distinct.</summary>
    public static double DeltaE2000(SeatRgb x, SeatRgb y)
    {
        (double l1, double a1, double b1) = ToLab(x);
        (double l2, double a2, double b2) = ToLab(y);

        double c1 = Math.Sqrt(a1 * a1 + b1 * b1);
        double c2 = Math.Sqrt(a2 * a2 + b2 * b2);
        double cBar = (c1 + c2) / 2.0;
        double cBar7 = Math.Pow(cBar, 7);
        double g = 0.5 * (1 - Math.Sqrt(cBar7 / (cBar7 + Math.Pow(25, 7))));
        double a1p = (1 + g) * a1;
        double a2p = (1 + g) * a2;
        double c1p = Math.Sqrt(a1p * a1p + b1 * b1);
        double c2p = Math.Sqrt(a2p * a2p + b2 * b2);
        double h1p = HueDeg(b1, a1p);
        double h2p = HueDeg(b2, a2p);

        double dL = l2 - l1;
        double dC = c2p - c1p;
        double dh = 0;
        if (c1p * c2p != 0)
        {
            dh = h2p - h1p;
            if (dh > 180) dh -= 360;
            else if (dh < -180) dh += 360;
        }
        double dH = 2 * Math.Sqrt(c1p * c2p) * Math.Sin(Rad(dh / 2));

        double lBar = (l1 + l2) / 2.0;
        double cBarP = (c1p + c2p) / 2.0;
        double hBar;
        if (c1p * c2p == 0) hBar = h1p + h2p;
        else if (Math.Abs(h1p - h2p) <= 180) hBar = (h1p + h2p) / 2.0;
        else if (h1p + h2p < 360) hBar = (h1p + h2p + 360) / 2.0;
        else hBar = (h1p + h2p - 360) / 2.0;

        double t = 1 - 0.17 * Math.Cos(Rad(hBar - 30)) + 0.24 * Math.Cos(Rad(2 * hBar))
                   + 0.32 * Math.Cos(Rad(3 * hBar + 6)) - 0.20 * Math.Cos(Rad(4 * hBar - 63));
        double dTheta = 30 * Math.Exp(-Math.Pow((hBar - 275) / 25, 2));
        double cBarP7 = Math.Pow(cBarP, 7);
        double rc = 2 * Math.Sqrt(cBarP7 / (cBarP7 + Math.Pow(25, 7)));
        double sl = 1 + 0.015 * Math.Pow(lBar - 50, 2) / Math.Sqrt(20 + Math.Pow(lBar - 50, 2));
        double sc = 1 + 0.045 * cBarP;
        double sh = 1 + 0.015 * cBarP * t;
        double rt = -Math.Sin(Rad(2 * dTheta)) * rc;

        double tl = dL / sl, tc = dC / sc, th = dH / sh;
        return Math.Sqrt(tl * tl + tc * tc + th * th + rt * tc * th);
    }

    private static double Rad(double deg) => deg * Math.PI / 180.0;

    private static double HueDeg(double b, double a)
    {
        double h = Math.Atan2(b, a) * 180.0 / Math.PI;
        return h < 0 ? h + 360 : h;
    }

    private static (double L, double A, double B) ToLab(SeatRgb c)
    {
        double r = Linear(c.Rf), g = Linear(c.Gf), b = Linear(c.Bf);
        double x = (0.4124564 * r + 0.3575761 * g + 0.1804375 * b) / 0.95047;
        double y = 0.2126729 * r + 0.7151522 * g + 0.0721750 * b;
        double z = (0.0193339 * r + 0.1191920 * g + 0.9503041 * b) / 1.08883;
        double fx = LabF(x), fy = LabF(y), fz = LabF(z);
        return (116 * fy - 16, 500 * (fx - fy), 200 * (fy - fz));
    }

    private static double Linear(double c) => c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);

    private static double LabF(double t) => t > 216.0 / 24389.0 ? Math.Cbrt(t) : (24389.0 / 27.0 * t + 16) / 116.0;
}
