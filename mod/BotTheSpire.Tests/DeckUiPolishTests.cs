using System;
using System.IO;
using System.Linq;
using BotTheSpire.Ui;
using Xunit;

namespace BotTheSpire.Tests;

/// <summary>
/// Playtest UI polish (Andrew's live review): Tutor-tab progressive disclosure, crisp octagonal button
/// padding invariants (content never touches a 45° corner at 0.8×–1.5×), the recessed Live|Golf segmented
/// track geometry, and source guards that the Control Deck footer ("Auto-open on run start") and the
/// pointless "All runs" Tutor button are gone while <c>Config.SquadPanelOpenOnStart</c> stays in F5.
/// </summary>
public sealed class DeckUiPolishTests
{
    private static readonly float[] Scales = { 0.8f, 0.85f, 0.9f, 1.0f, 1.1f, 1.15f, 1.25f, 1.35f, 1.5f };

    // =====================================================================
    //  Tutor tab progressive disclosure
    // =====================================================================

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TutorOff_ShowsOnlyToggleAndHelperLine(bool isGolf)
    {
        TutorTabLayout l = SquadPanelDeckMath.ResolveTutorTabLayout(tutorOn: false, isGolf: isGolf);

        Assert.True(l.ShowToggle);
        Assert.Equal(1, l.ToggleRow);
        Assert.True(l.ShowOffHelper);

        Assert.False(l.ShowModeSegment);
        Assert.False(l.ShowMulligan);
        Assert.False(l.ShowAcc);
        Assert.False(l.ShowBoxes);
        Assert.False(l.ShowHint);
        Assert.Equal(0, l.ModeRow);
        Assert.Equal(0, l.MulliganRow);
        Assert.Equal(0, l.AccRow);
        Assert.Equal(0, l.BoxesRow);
        Assert.Equal(0, l.HintRow);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TutorOn_ThreeRowLayout(bool isGolf)
    {
        TutorTabLayout l = SquadPanelDeckMath.ResolveTutorTabLayout(tutorOn: true, isGolf: isGolf);

        Assert.False(l.ShowOffHelper);
        // Row 1: Tutor toggle + Mulligan on the SAME level
        Assert.Equal(1, l.ToggleRow);
        Assert.Equal(1, l.MulliganRow);
        // Row 2: segmented Live|Golf with Acc right beside Golf
        Assert.Equal(2, l.ModeRow);
        Assert.Equal(2, l.AccRow);
        // Row 3: Boxes + Explain
        Assert.Equal(3, l.BoxesRow);
        Assert.Equal(3, l.HintRow);
        Assert.True(l.ShowMulligan && l.ShowModeSegment && l.ShowAcc && l.ShowBoxes && l.ShowHint);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void ModeSegments_ExactlyOneLit_MatchingPlayMode(bool tutorOn, bool isGolf)
    {
        TutorTabLayout l = SquadPanelDeckMath.ResolveTutorTabLayout(tutorOn, isGolf);
        Assert.NotEqual(l.LiveSegmentActive, l.GolfSegmentActive);
        Assert.Equal(isGolf, l.GolfSegmentActive);
        Assert.Equal(!isGolf, l.LiveSegmentActive);
    }

    [Fact]
    public void TutorOn_MulliganDimmedOnlyInLive_BoxesDimmedOnlyInGolf()
    {
        TutorTabLayout live = SquadPanelDeckMath.ResolveTutorTabLayout(tutorOn: true, isGolf: false);
        TutorTabLayout golf = SquadPanelDeckMath.ResolveTutorTabLayout(tutorOn: true, isGolf: true);
        Assert.True(live.MulliganDimmed);
        Assert.False(golf.MulliganDimmed);
        Assert.False(live.BoxesDimmed);
        Assert.True(golf.BoxesDimmed);
    }

    [Fact]
    public void TutorOn_LayoutIsStableAcrossLiveAndGolf()
    {
        // Switching Live <-> Golf must never make controls jump rows or appear / disappear.
        TutorTabLayout live = SquadPanelDeckMath.ResolveTutorTabLayout(tutorOn: true, isGolf: false);
        TutorTabLayout golf = SquadPanelDeckMath.ResolveTutorTabLayout(tutorOn: true, isGolf: true);
        Assert.Equal(live.ToggleRow, golf.ToggleRow);
        Assert.Equal(live.MulliganRow, golf.MulliganRow);
        Assert.Equal(live.ModeRow, golf.ModeRow);
        Assert.Equal(live.AccRow, golf.AccRow);
        Assert.Equal(live.BoxesRow, golf.BoxesRow);
        Assert.Equal(live.HintRow, golf.HintRow);
    }

    [Fact]
    public void TutorOffHelperText_IsSingleShortLine()
    {
        string t = SquadPanelDeckMath.TutorOffHelperText;
        Assert.False(string.IsNullOrWhiteSpace(t));
        Assert.DoesNotContain("\n", t);
        Assert.True(t.Length <= 64, $"helper line too long ({t.Length}): {t}");
        Assert.Contains("Live", t);
        Assert.Contains("Golf", t);
    }

    [Theory]
    [InlineData(0, 100f, "Acc: —")]
    [InlineData(0, 42f, "Acc: —")]
    [InlineData(-3, 50f, "Acc: —")]
    [InlineData(4, 87.5f, "Acc: 87.5%")]
    [InlineData(1, 100f, "Acc: 100.0%")]
    [InlineData(9, 0f, "Acc: 0.0%")]
    [InlineData(2, 131f, "Acc: 100.0%")]
    [InlineData(2, -4f, "Acc: 0.0%")]
    [InlineData(2, float.NaN, "Acc: —")]
    public void FormatTutorAccLabel(int graded, float pct, string expected) =>
        Assert.Equal(expected, SquadPanelDeckMath.FormatTutorAccLabel(graded, pct));

    [Theory]
    [InlineData(0, 95f, TutorAccTone.Muted)]
    [InlineData(3, 96f, TutorAccTone.Gold)]
    [InlineData(3, 90f, TutorAccTone.Gold)]
    [InlineData(3, 89.9f, TutorAccTone.Teal)]
    [InlineData(3, 75f, TutorAccTone.Teal)]
    [InlineData(3, 74.9f, TutorAccTone.Amber)]
    [InlineData(3, float.PositiveInfinity, TutorAccTone.Muted)]
    public void ResolveTutorAccTone(int graded, float pct, TutorAccTone expected) =>
        Assert.Equal(expected, SquadPanelDeckMath.ResolveTutorAccTone(graded, pct));

    // =====================================================================
    //  Octagonal button padding invariants
    // =====================================================================

    [Fact]
    public void Bevel_And_Border_StayCrispAcrossSupportedScales()
    {
        foreach (float s in Scales)
        {
            foreach (bool compact in new[] { false, true })
            {
                int bevel = OctagonButtonMath.BevelPx(s, compact);
                Assert.InRange(bevel, OctagonButtonMath.MinBevelPx, OctagonButtonMath.MaxBevelPx);
            }
            Assert.InRange(OctagonButtonMath.BorderPx(s), 1, 2);
        }
        Assert.True(OctagonButtonMath.BevelPx(1.5f) >= OctagonButtonMath.BevelPx(0.8f));
        Assert.Equal(2, OctagonButtonMath.BorderPx(1.0f));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(4, 3)]
    [InlineData(6, 2)]
    [InlineData(8, 3)]
    [InlineData(10, 5)]
    [InlineData(14, 8)]
    [InlineData(28, 24)]
    public void ContentMargins_StrictlyExceedBevel_AtEveryScale(int padH, int padV)
    {
        foreach (float s in Scales)
        {
            foreach (bool compact in new[] { false, true })
            {
                int bevel = OctagonButtonMath.BevelPx(s, compact);
                int border = OctagonButtonMath.BorderPx(s);
                OctagonMargins m = OctagonButtonMath.ContentMargins(padH, padV, s, compact);

                Assert.True(m.Left > bevel, $"left {m.Left} <= bevel {bevel} @ {s}x compact={compact}");
                Assert.True(m.Right > bevel, $"right {m.Right} <= bevel {bevel} @ {s}x compact={compact}");
                Assert.True(m.Top > bevel, $"top {m.Top} <= bevel {bevel} @ {s}x compact={compact}");
                Assert.True(m.Bottom > bevel, $"bottom {m.Bottom} <= bevel {bevel} @ {s}x compact={compact}");
                // Left/right also clear the border plus >= 1px breathing room before any glyph.
                Assert.True(m.Left >= bevel + border + 1);
                Assert.True(OctagonButtonMath.ContentClearsBevel(m, bevel, border));
            }
        }
    }

    [Fact]
    public void ContentMargins_NeverShrinkGenerousRequestedPadding()
    {
        OctagonMargins m = OctagonButtonMath.ContentMargins(22, 13, 1.0f);
        Assert.Equal(22, m.Left);
        Assert.Equal(22, m.Right);
        Assert.Equal(13, m.Top);
        Assert.Equal(13, m.Bottom);
    }

    [Fact]
    public void ContentMargins_AreSymmetric()
    {
        foreach (float s in Scales)
        {
            OctagonMargins m = OctagonButtonMath.ContentMargins(3, 1, s);
            Assert.Equal(m.Left, m.Right);
            Assert.Equal(m.Top, m.Bottom);
        }
    }

    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(0f)]
    [InlineData(-2f)]
    public void InvalidScale_FallsBackTo1x(float bad)
    {
        Assert.Equal(1.0f, OctagonButtonMath.SanitizeScale(bad));
        Assert.Equal(OctagonButtonMath.BevelPx(1.0f), OctagonButtonMath.BevelPx(bad));
        OctagonMargins m = OctagonButtonMath.ContentMargins(0, 0, bad);
        Assert.True(OctagonButtonMath.ContentClearsBevel(m, OctagonButtonMath.BevelPx(bad), OctagonButtonMath.BorderPx(bad)));
    }

    [Fact]
    public void ContentClearsBevel_RejectsMarginsThatTouchCorners()
    {
        Assert.False(OctagonButtonMath.ContentClearsBevel(new OctagonMargins(5, 5, 8, 8), bevel: 5, border: 2)); // left == bevel
        Assert.False(OctagonButtonMath.ContentClearsBevel(new OctagonMargins(7, 7, 8, 8), bevel: 5, border: 2)); // left == bevel+border
        Assert.False(OctagonButtonMath.ContentClearsBevel(new OctagonMargins(12, 12, 5, 5), bevel: 5, border: 2)); // top == bevel
        Assert.True(OctagonButtonMath.ContentClearsBevel(new OctagonMargins(11, 11, 6, 6), bevel: 5, border: 2));
    }

    [Fact]
    public void SegmentTrack_IsConcentricWithSegments_AtEveryScale()
    {
        foreach (float s in Scales)
        {
            int trackBevel = OctagonButtonMath.TrackBevelPx(s);
            int pad = OctagonButtonMath.TrackPaddingPx(s);
            int segBevel = OctagonButtonMath.BevelPx(s, compact: true);
            Assert.True(pad >= 2);
            Assert.True(OctagonButtonMath.SegmentFitsTrack(trackBevel, pad, segBevel), $"segment pokes through track @ {s}x");
        }
        Assert.False(OctagonButtonMath.SegmentFitsTrack(trackBevel: 12, trackPad: 2, segmentBevel: 4)); // track chamfer cuts the segment
        Assert.False(OctagonButtonMath.SegmentFitsTrack(trackBevel: 3, trackPad: 2, segmentBevel: 4));  // track sharper than segment
    }

    // =====================================================================
    //  Source guards: footer + "All runs" removed; F5 option + ragged textures retired
    // =====================================================================

    [Fact]
    public void ControlDeck_HasNoAutoOpenFooter_AndNoAllRunsButton()
    {
        string deck = ReadModSource("Ui", "AiLobbyOverlay.Deck.cs");
        Assert.DoesNotContain("_crestAutoOpenBtn", deck);
        Assert.DoesNotContain("_deckFooter", deck);
        Assert.DoesNotContain("\"Auto-open on run start\"", deck);
        Assert.DoesNotContain("_tutorGlobalBtn", deck);
        Assert.DoesNotContain("All runs:", deck);
        // The once-per-run auto-open behaviour itself is still wired from config.
        Assert.Contains("_cfg.SquadPanelOpenOnStart", deck);
    }

    [Fact]
    public void SquadPanelOpenOnStart_StillLivesInF5MapAndHud()
    {
        string options = ReadModSource("Ui", "ModOptionsOverlay.cs");
        string content = ReadModSource("Ui", "ModOptionsContentPanel.cs");
        string nativeTab = ReadModSource("Ui", "NativeSettingsTabMount.cs");
        Assert.Contains("ModOptionsContentPanel", options);
        Assert.Contains("ModOptionsContentPanel", nativeTab);
        Assert.Contains("SquadPanelOpenOnStart", content);
    }

    [Fact]
    public void TutorTab_UsesPureLayout_AndSegmentedTrack()
    {
        string deck = ReadModSource("Ui", "AiLobbyOverlay.Deck.cs");
        Assert.Contains("SquadPanelDeckMath.ResolveTutorTabLayout", deck);
        Assert.Contains("MakeSegmentTrackBox", deck);
        Assert.Contains("\"⚡ Live\"", deck);
        Assert.Contains("\"⛳ Golf\"", deck);
        Assert.Contains("💡 Explain (H)", deck);
    }

    [Fact]
    public void ButtonBuilders_NoLongerUseRaggedTextures()
    {
        string theme = ReadModSource("Ui", "Sts2Theme.cs");
        foreach (string builder in new[]
                 {
                     "public static StyleBox MakePillButtonBox(",
                     "public static StyleBox MakePaintedButtonBox(",
                     "public static StyleBox MakeSettingsTabBox(",
                     "public static StyleBox MakeRibbonButtonBox(",
                 })
        {
            string body = ExtractMethodBody(theme, builder);
            Assert.DoesNotContain("TexEventButton", body);
            Assert.DoesNotContain("TexPopupConfirm", body);
            Assert.DoesNotContain("TexPopupCancel", body);
            Assert.DoesNotContain("TexSettingsTab", body);
            Assert.DoesNotContain("TexTinyOctagon", body);
            Assert.DoesNotContain("MakeTinyOctagonBox", body);
        }
        string octagon = ExtractMethodBody(theme, "public static StyleBoxFlat MakeOctagonBox(");
        Assert.Contains("CornerDetail = 1", octagon);
        Assert.Contains("OctagonButtonMath.ContentMargins", octagon);
    }

    private static string FindModSrcDir()
    {
        DirectoryInfo? dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            string candidate = Path.Combine(dir.FullName, "mod", "BotTheSpire", "src");
            if (Directory.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException($"Could not locate mod/BotTheSpire/src walking up from {AppContext.BaseDirectory}");
    }

    private static string ReadModSource(params string[] relative) =>
        File.ReadAllText(Path.Combine(new[] { FindModSrcDir() }.Concat(relative).ToArray()));

    private static string ExtractMethodBody(string src, string signaturePrefix)
    {
        int start = src.IndexOf(signaturePrefix, StringComparison.Ordinal);
        Assert.True(start >= 0, $"signature not found: {signaturePrefix}");
        int open = src.IndexOf('{', start);
        int depth = 0;
        for (int i = open; i < src.Length; i++)
        {
            if (src[i] == '{') depth++;
            else if (src[i] == '}' && --depth == 0) return src.Substring(open, i - open + 1);
        }
        throw new InvalidOperationException($"unbalanced braces after {signaturePrefix}");
    }
}
