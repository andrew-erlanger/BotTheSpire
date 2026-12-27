using System;
using System.Collections.Generic;
using System.Linq;
using BotTheSpire.Ui;
using Xunit;

namespace BotTheSpire.Tests;

/// <summary>
/// Distinct per-seat player colors (<see cref="SeatColorPalette"/>): unique parties keep vanilla STS2 pen inks and
/// NameColors, duplicate characters (4× Necrobinder, 2×IC+2×DE, ...) get pairwise-distinct high-contrast colors,
/// natives are never stolen by an earlier duplicate, and unknown/empty/out-of-range inputs stay deterministic.
/// </summary>
public sealed class SeatColorPaletteTests
{
    private static readonly string[] Known = { "IRONCLAD", "SILENT", "DEFECT", "NECROBINDER", "REGENT", "FOOL" };

    // Vanilla CharacterModel.MapDrawingColor (pen) + NameColor (StsColors) — identical in v0.111.1/v0.114.0/v0.115.0.
    private static readonly Dictionary<string, (string Ink, string Ui)> Vanilla = new Dictionary<string, (string, string)>
    {
        ["IRONCLAD"] = ("#CB282B", "#FF5555"),
        ["SILENT"] = ("#2F6729", "#7FFF00"),
        ["DEFECT"] = ("#0D638C", "#87CEEB"),
        ["NECROBINDER"] = ("#AC0486", "#EE82EE"),
        ["REGENT"] = ("#935206", "#FFA518"),
    };

    // Perceptual thresholds (CIEDE2000). ≈2.3 is a just-noticeable difference; vanilla Regent vs Fool ink is ≈9.5.
    private const double MinInkDeltaE = 20.0;
    private const double MinUiDeltaE = 18.0;
    private static readonly SeatRgb Parchment = SeatRgb.FromHex("D9C7A0"); // STS2 map parchment mid-tone
    private static readonly SeatRgb DarkPanel = SeatRgb.FromHex("0C1216"); // Tabbed Control Deck background

    private static void AssertPairwiseDistinct(IReadOnlyList<SeatColor> colors, string context)
    {
        for (int i = 0; i < colors.Count; i++)
        {
            for (int j = i + 1; j < colors.Count; j++)
            {
                Assert.True(colors[i].Slot != colors[j].Slot, $"{context}: seats {i}/{j} share slot {colors[i].SlotName}");
                Assert.True(colors[i].Ink != colors[j].Ink, $"{context}: seats {i}/{j} share ink {colors[i].Ink}");
                Assert.True(colors[i].Ui != colors[j].Ui, $"{context}: seats {i}/{j} share UI tone {colors[i].Ui}");
            }
        }
    }

    private static void AssertPerceptuallyDistinct(IReadOnlyList<SeatColor> colors, string context)
    {
        for (int i = 0; i < colors.Count; i++)
        {
            for (int j = i + 1; j < colors.Count; j++)
            {
                double dInk = SeatColorPalette.DeltaE2000(colors[i].Ink, colors[j].Ink);
                double dUi = SeatColorPalette.DeltaE2000(colors[i].Ui, colors[j].Ui);
                Assert.True(dInk >= MinInkDeltaE, $"{context}: ink ΔE00 {dInk:F1} between {colors[i].SlotName}/{colors[j].SlotName}");
                Assert.True(dUi >= MinUiDeltaE, $"{context}: UI ΔE00 {dUi:F1} between {colors[i].SlotName}/{colors[j].SlotName}");
            }
        }
    }

    private static IEnumerable<string[]> AllParties(IReadOnlyList<string> alphabet, int maxSize)
    {
        for (int n = 1; n <= maxSize; n++)
        {
            int total = (int)Math.Pow(alphabet.Count, n);
            for (int code = 0; code < total; code++)
            {
                string[] party = new string[n];
                int c = code;
                for (int i = 0; i < n; i++)
                {
                    party[i] = alphabet[c % alphabet.Count];
                    c /= alphabet.Count;
                }
                yield return party;
            }
        }
    }

    [Fact]
    public void UniqueFourParty_KeepsVanillaPenInkAndNameColor()
    {
        string[] party = { "IRONCLAD", "SILENT", "DEFECT", "NECROBINDER" };
        SeatColor[] colors = SeatColorPalette.AssignAll(party);

        Assert.Equal(4, colors.Length);
        for (int i = 0; i < party.Length; i++)
        {
            Assert.True(colors[i].IsNativeCharacterColor);
            Assert.Equal(i, colors[i].Seat);
            Assert.Equal(Vanilla[party[i]].Ink, colors[i].Ink.Hex);
            Assert.Equal(Vanilla[party[i]].Ui, colors[i].Ui.Hex);
        }
        AssertPairwiseDistinct(colors, "IC/SI/DE/NE");
    }

    [Theory]
    [InlineData("IRONCLAD")]
    [InlineData("SILENT")]
    [InlineData("DEFECT")]
    [InlineData("NECROBINDER")]
    [InlineData("REGENT")]
    public void EveryVanillaCharacter_SoloSeat_MatchesVanilla(string character)
    {
        SeatColor c = SeatColorPalette.CanonicalFor(character);
        Assert.True(c.IsNativeCharacterColor);
        Assert.Equal(Vanilla[character].Ink, c.Ink.Hex);
        Assert.Equal(Vanilla[character].Ui, c.Ui.Hex);
    }

    [Fact]
    public void FourNecrobinders_Seat0KeepsOrchid_OthersGetDistinctHighContrastColors()
    {
        string[] party = { "NECROBINDER", "NECROBINDER", "NECROBINDER", "NECROBINDER" };
        SeatColor[] colors = SeatColorPalette.AssignAll(party);

        Assert.Equal("Orchid", colors[0].SlotName);
        Assert.Equal(Vanilla["NECROBINDER"].Ink, colors[0].Ink.Hex);
        Assert.Equal(Vanilla["NECROBINDER"].Ui, colors[0].Ui.Hex);
        Assert.True(colors[0].IsNativeCharacterColor);
        Assert.All(colors.Skip(1), c => Assert.False(c.IsNativeCharacterColor));
        Assert.Equal(new[] { "Orchid", "Gold", "Sky", "Emerald" }, colors.Select(c => c.SlotName).ToArray());

        AssertPairwiseDistinct(colors, "4×NE");
        AssertPerceptuallyDistinct(colors, "4×NE");
    }

    [Fact]
    public void TwoIroncladsTwoDefects_DuplicatesNeverStealANativeColor()
    {
        string[] party = { "IRONCLAD", "IRONCLAD", "DEFECT", "DEFECT" };
        SeatColor[] colors = SeatColorPalette.AssignAll(party);

        Assert.Equal(Vanilla["IRONCLAD"].Ink, colors[0].Ink.Hex);
        Assert.Equal(Vanilla["DEFECT"].Ink, colors[2].Ink.Hex); // seat 1 (dup IC) must not take Defect's blue
        Assert.NotEqual("Sky", colors[1].SlotName);
        Assert.NotEqual("Crimson", colors[3].SlotName);
        Assert.Equal(new[] { "Crimson", "Gold", "Sky", "Emerald" }, colors.Select(c => c.SlotName).ToArray());

        AssertPairwiseDistinct(colors, "2×IC+2×DE");
        AssertPerceptuallyDistinct(colors, "2×IC+2×DE");
    }

    [Fact]
    public void DuplicateBeforeLaterNative_LaterNativeStillKeepsItsColor()
    {
        // Seat 1 duplicate Necrobinder would take Gold first — but Regent sits at seat 3 and owns Gold.
        string[] party = { "NECROBINDER", "NECROBINDER", "SILENT", "REGENT" };
        SeatColor[] colors = SeatColorPalette.AssignAll(party);

        Assert.Equal(Vanilla["REGENT"].Ink, colors[3].Ink.Hex);
        Assert.Equal(Vanilla["SILENT"].Ink, colors[2].Ink.Hex);
        Assert.Equal("Sky", colors[1].SlotName);
        AssertPairwiseDistinct(colors, "NE,NE,SI,RE");
    }

    [Theory]
    [InlineData("IRONCLAD")]
    [InlineData("SILENT")]
    [InlineData("DEFECT")]
    [InlineData("NECROBINDER")]
    [InlineData("REGENT")]
    [InlineData("FOOL")]
    public void FourOfAnyCharacter_AreFourDistinctColors(string character)
    {
        string[] party = { character, character, character, character };
        SeatColor[] colors = SeatColorPalette.AssignAll(party);

        Assert.Equal(SeatColorPalette.NativeSlotFor(character), colors[0].Slot);
        Assert.True(colors[0].IsNativeCharacterColor);
        AssertPairwiseDistinct(colors, $"4×{character}");
        AssertPerceptuallyDistinct(colors, $"4×{character}");
    }

    [Fact]
    public void RegentAndFool_NoLongerShareNearIdenticalBrownInk()
    {
        SeatColor[] colors = SeatColorPalette.AssignAll(new[] { "REGENT", "FOOL" });
        Assert.True(colors[0].IsNativeCharacterColor);
        Assert.True(colors[1].IsNativeCharacterColor);
        Assert.Equal("#FFFA72", colors[1].Ui.Hex); // Fool NameColor (StsColors.yellow) preserved
        double vanilla = SeatColorPalette.DeltaE2000(SeatRgb.FromHex("935206"), SeatRgb.FromHex("79570F"));
        double ours = SeatColorPalette.DeltaE2000(colors[0].Ink, colors[1].Ink);
        Assert.True(vanilla < 12.0, $"vanilla Regent/Fool ΔE00 {vanilla:F1}");
        Assert.True(ours >= MinInkDeltaE, $"palette Regent/Fool ΔE00 {ours:F1}");
    }

    [Fact]
    public void ExhaustiveOneToFourSeatParties_AlwaysPairwiseAndPerceptuallyDistinct()
    {
        // 6 vanilla characters + modded + blank → 8 + 64 + 512 + 4096 = 4680 parties.
        string[] alphabet = Known.Concat(new[] { "MODDED_HERMIT", "" }).ToArray();
        int checkedParties = 0;
        foreach (string[] party in AllParties(alphabet, 4))
        {
            SeatColor[] colors = SeatColorPalette.AssignAll(party);
            Assert.Equal(party.Length, colors.Length);
            string ctx = string.Join(",", party.Select(p => p.Length == 0 ? "∅" : p));
            AssertPairwiseDistinct(colors, ctx);
            AssertPerceptuallyDistinct(colors, ctx);

            // First occurrence of every known character keeps its native slot, always.
            HashSet<string> seen = new HashSet<string>();
            for (int i = 0; i < party.Length; i++)
            {
                int native = SeatColorPalette.NativeSlotFor(party[i]);
                if (native >= 0 && seen.Add(party[i]))
                {
                    Assert.Equal(native, colors[i].Slot);
                    Assert.True(colors[i].IsNativeCharacterColor);
                }
                else
                {
                    Assert.False(colors[i].IsNativeCharacterColor);
                }
            }
            checkedParties++;
        }
        Assert.Equal(4680, checkedParties);
    }

    [Fact]
    public void EveryCuratedTone_HasStrongContrastOnParchmentAndDarkPanels()
    {
        // Every slot a ≤4-seat party can ever reach, plus the remaining curated extras.
        string[] party = Enumerable.Repeat("MODDED", SeatColorPalette.CuratedSlotCount).ToArray();
        SeatColor[] colors = SeatColorPalette.AssignAll(party);
        Assert.Equal(SeatColorPalette.CuratedSlotCount, colors.Select(c => c.Slot).Distinct().Count());
        foreach (SeatColor c in colors)
        {
            double inkL = SeatColorPalette.LabLightness(c.Ink);
            double uiL = SeatColorPalette.LabLightness(c.Ui);
            Assert.True(inkL <= 56.0, $"{c.SlotName} ink too light for parchment (L*={inkL:F1})");
            Assert.True(SeatColorPalette.DeltaE2000(c.Ink, Parchment) >= 25.0, $"{c.SlotName} ink vs parchment");
            Assert.True(uiL >= 58.0, $"{c.SlotName} UI tone too dark for panels (L*={uiL:F1})");
            Assert.True(SeatColorPalette.DeltaE2000(c.Ui, DarkPanel) >= 40.0, $"{c.SlotName} UI vs dark panel");
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("SOME_MODDED_HERO")]
    [InlineData("SEAT 2")]
    public void UnknownOrEmptyCharacters_GetDeterministicValidDistinctColors(string? unknown)
    {
        string?[] party = { unknown, unknown, unknown, unknown };
        SeatColor[] a = SeatColorPalette.AssignAll(party);
        SeatColor[] b = SeatColorPalette.AssignAll(party);
        Assert.Equal(a.Select(c => c.Ink), b.Select(c => c.Ink));
        Assert.All(a, c => Assert.False(c.IsNativeCharacterColor));
        Assert.Equal(new[] { "Gold", "Sky", "Emerald", "Crimson" }, a.Select(c => c.SlotName).ToArray());
        AssertPairwiseDistinct(a, $"4×'{unknown}'");
        AssertPerceptuallyDistinct(a, $"4×'{unknown}'");
    }

    [Theory]
    [InlineData("necrobinder")]
    [InlineData("  Necrobinder ")]
    [InlineData("CHARACTER.NECROBINDER")]
    public void CharacterKeys_AreNormalized(string raw)
    {
        Assert.Equal("NECROBINDER", SeatColorPalette.NormalizeCharacterKey(raw));
        Assert.Equal(Vanilla["NECROBINDER"].Ink, SeatColorPalette.CanonicalFor(raw).Ink.Hex);
        // Mixed spellings of the same character are still duplicates of each other.
        SeatColor[] colors = SeatColorPalette.AssignAll(new[] { "NECROBINDER", raw });
        Assert.NotEqual(colors[0].Ink, colors[1].Ink);
    }

    [Fact]
    public void OutOfRangeSeats_AreDeterministicAndNeverCollideWithRealSeats()
    {
        string[] party = { "NECROBINDER", "NECROBINDER", "NECROBINDER" };
        SeatColor[] real = SeatColorPalette.AssignAll(party);

        foreach (int seat in new[] { -1, -50, 3, 4, 7, 99, int.MinValue })
        {
            SeatColor c1 = SeatColorPalette.Resolve(party, seat);
            SeatColor c2 = SeatColorPalette.Resolve(party, seat);
            Assert.Equal(seat, c1.Seat);
            Assert.Equal(c1.Ink, c2.Ink);
            Assert.Equal(c1.Ui, c2.Ui);
            Assert.All(real, r => Assert.NotEqual(r.Ink, c1.Ink));
            Assert.All(real, r => Assert.NotEqual(r.Ui, c1.Ui));
        }

        // In-range Resolve agrees with AssignAll; ResolveInk/ResolveUi agree with Resolve.
        for (int i = 0; i < party.Length; i++)
        {
            Assert.Equal(real[i].Ink, SeatColorPalette.Resolve(party, i).Ink);
            Assert.Equal(real[i].Ink, SeatColorPalette.ResolveInk(party, i));
            Assert.Equal(real[i].Ui, SeatColorPalette.ResolveUi(party, i));
        }
    }

    [Fact]
    public void NullOrEmptyParty_NeverThrows()
    {
        Assert.Empty(SeatColorPalette.AssignAll(null));
        Assert.Empty(SeatColorPalette.AssignAll(Array.Empty<string>()));
        SeatColor fromNull = SeatColorPalette.Resolve(null, 0);
        SeatColor fromEmpty = SeatColorPalette.Resolve(Array.Empty<string>(), 2);
        Assert.Equal("Gold", fromNull.SlotName);
        Assert.Equal(fromNull.Ink, SeatColorPalette.Resolve(null, -3).Ink);
        Assert.NotEqual(fromNull.Ink, fromEmpty.Ink);
    }

    [Fact]
    public void OversizedParties_StayPairwiseDistinctPastTheCuratedPalette()
    {
        for (int n = 1; n <= 24; n++)
        {
            string[] party = Enumerable.Repeat("IRONCLAD", n).ToArray();
            SeatColor[] colors = SeatColorPalette.AssignAll(party);
            Assert.Equal(n, colors.Length);
            Assert.Equal(n, colors.Select(c => c.Ink).Distinct().Count());
            Assert.Equal(n, colors.Select(c => c.Ui).Distinct().Count());
            Assert.Equal(n, colors.Select(c => c.Slot).Distinct().Count());
        }
    }

    [Fact]
    public void AddingASeat_NeverRecolorsExistingSeats()
    {
        // Late joiners / padding must not reshuffle the colors everyone already sees on the map.
        string[] alphabet = Known.Concat(new[] { "MODDED" }).ToArray();
        foreach (string[] party in AllParties(alphabet, 3))
        {
            SeatColor[] before = SeatColorPalette.AssignAll(party);
            foreach (string joiner in alphabet)
            {
                // A brand-new native character reclaims its own color by design (natives are never stolen), which
                // can move an earlier duplicate; every other joiner (duplicate / modded) must leave seats untouched.
                if (SeatColorPalette.NativeSlotFor(joiner) >= 0 && !party.Contains(joiner)) continue;
                SeatColor[] after = SeatColorPalette.AssignAll(party.Append(joiner).ToArray());
                for (int i = 0; i < party.Length; i++) Assert.Equal(before[i].Ink, after[i].Ink);
            }
        }
    }

    [Fact]
    public void SeatRgb_HexRoundTripsAndValueEquality()
    {
        SeatRgb c = SeatRgb.FromHex("#AC0486");
        Assert.Equal("#AC0486", c.Hex);
        Assert.Equal(c, SeatRgb.FromHex("ac0486"));
        Assert.True(c == new SeatRgb(0xAC, 0x04, 0x86));
        Assert.Throws<FormatException>(() => SeatRgb.FromHex("12345"));
        Assert.Equal(0.0, SeatColorPalette.DeltaE2000(c, c), 6);
        Assert.InRange(SeatColorPalette.LabLightness(new SeatRgb(255, 255, 255)), 99.9, 100.1);
        Assert.InRange(SeatColorPalette.LabLightness(new SeatRgb(0, 0, 0)), -0.1, 0.1);
    }
}
