using System;
using System.Collections.Generic;
using System.Linq;
using BotTheSpire.Net;
using BotTheSpire.Ui;
using Xunit;

namespace BotTheSpire.Tests;

public sealed class ModVersionAndMainMenuBadgeTests
{
    // ---------------------------------------------------------------------
    //  ModVersionFormatter
    // ---------------------------------------------------------------------

    [Fact]
    public void Parse_StandardVersionWithSha_ExtractsAllFields()
    {
        ModVersionInfo v = ModVersionFormatter.Parse("0.3.0+4962cb8");
        Assert.Equal("0.3.0", v.SemVer);
        Assert.Equal("v0.3.0", v.Display);
        Assert.Equal("4962cb8", v.ShortSha);
        Assert.Equal("v0.3.0 (4962cb8)", v.FullBadge);
        Assert.Equal("v0.3.0+4962cb8", v.LogToken);
    }

    [Theory]
    [InlineData("v0.3.0+4962cb8abcdef1234", "0.2.2", "0.3.0", "v0.3.0", "4962cb8", "v0.3.0 (4962cb8)", "v0.3.0+4962cb8")]
    [InlineData("V1.2.3-beta.1+abc1234", "0.2.2", "1.2.3-beta.1", "v1.2.3-beta.1", "abc1234", "v1.2.3-beta.1 (abc1234)", "v1.2.3-beta.1+abc1234")]
    [InlineData("0.3.0", "0.2.2", "0.3.0", "v0.3.0", "", "v0.3.0", "v0.3.0")]
    [InlineData("0.3.0+dev", "0.2.2", "0.3.0", "v0.3.0", "dev", "v0.3.0 (dev)", "v0.3.0+dev")]
    [InlineData("+4962cb8", "0.2.2", "0.2.2", "v0.2.2", "4962cb8", "v0.2.2 (4962cb8)", "v0.2.2+4962cb8")]
    [InlineData(null, "0.2.2", "0.2.2", "v0.2.2", "", "v0.2.2", "v0.2.2")]
    [InlineData("   ", "", "0.3.0", "v0.3.0", "", "v0.3.0", "v0.3.0")]
    public void Parse_HandlesPrefixesLongShasPrereleasesAndFallbacks(
        string? infoVer,
        string fallback,
        string expectedSemVer,
        string expectedDisplay,
        string expectedSha,
        string expectedFullBadge,
        string expectedLogToken)
    {
        ModVersionInfo v = ModVersionFormatter.Parse(infoVer, fallback);
        Assert.Equal(expectedSemVer, v.SemVer);
        Assert.Equal(expectedDisplay, v.Display);
        Assert.Equal(expectedSha, v.ShortSha);
        Assert.Equal(expectedFullBadge, v.FullBadge);
        Assert.Equal(expectedLogToken, v.LogToken);
    }

    [Theory]
    [InlineData("""{"id":"BotTheSpire","version":"0.3.0"}""", "0.3.0")]
    [InlineData("""{"version":"v0.2.2"}""", "0.2.2")]
    [InlineData("""{"id":"BotTheSpire"}""", null)]
    [InlineData("""{"version":123}""", null)]
    [InlineData("""{"version":"   "}""", null)]
    [InlineData("not json", null)]
    [InlineData("", null)]
    public void TryParseManifestVersion_ExtractsSafely(string json, string? expected)
    {
        Assert.Equal(expected, ModVersionFormatter.TryParseManifestVersion(json));
    }

    // ---------------------------------------------------------------------
    //  MainMenuBadgeLayout across 1280x720, 1280x800, 1920x1080, 2560x1440
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData(1280f, 720f, 190f, 38f, 14f, 8f)]
    [InlineData(1280f, 800f, 190f, 38f, 14f, 8f)]
    [InlineData(1920f, 1080f, 220f, 44f, 20f, 12f)]
    [InlineData(2560f, 1440f, 260f, 52f, 24f, 14f)]
    public void BadgeLayout_RealisticMainMenu_ZeroOverlapAcrossResolutions(
        float vpW,
        float vpH,
        float badgeW,
        float badgeH,
        float margin,
        float gap)
    {
        float s = vpW / 1920f;
        List<LobbyUiRect> obstacles = new List<LobbyUiRect>
        {
            // Full-screen background & blur must be ignored cleanly
            new LobbyUiRect(0f, 0f, vpW, vpH),
            // Bottom-left MainMenuTextButtons stack (Dojo .. Quit)
            new LobbyUiRect(48f * s, vpH * 0.42f, 320f * s, vpH * 0.50f),
            // Top-left _openProfileScreenButton
            new LobbyUiRect(24f * s, 24f * s, 220f * s, 68f * s),
            // Center title logo
            new LobbyUiRect(vpW * 0.25f, vpH * 0.14f, vpW * 0.50f, vpH * 0.28f),
            // Bottom-right _patchNotesButtonNode & version label
            new LobbyUiRect(vpW - 220f * s, vpH - 110f * s, 196f * s, 86f * s),
        };

        (float x, float y) = MainMenuBadgeLayout.ResolvePosition(badgeW, badgeH, obstacles, vpW, vpH, margin, gap);
        LobbyUiRect placed = new LobbyUiRect(x, y, badgeW, badgeH);

        Assert.True(x >= margin - 0.5f && placed.Right <= vpW - margin + 0.5f, $"X out of bounds: {placed.X}..{placed.Right} in {vpW}");
        Assert.True(y >= margin - 0.5f && placed.Bottom <= vpH - margin + 0.5f, $"Y out of bounds: {placed.Y}..{placed.Bottom} in {vpH}");
        Assert.Equal(vpW - badgeW - margin, x, 1);
        Assert.Equal(margin, y, 1);

        foreach (LobbyUiRect o in obstacles.Where(o => MainMenuBadgeLayout.IsObstacleCandidate(o, vpW, vpH)))
        {
            Assert.Equal(0f, placed.OverlapArea(o));
        }
    }

    [Theory]
    [InlineData(1280f, 720f, 190f, 38f, 14f, 8f)]
    [InlineData(1280f, 800f, 190f, 38f, 14f, 8f)]
    [InlineData(1920f, 1080f, 220f, 44f, 20f, 12f)]
    [InlineData(2560f, 1440f, 260f, 52f, 24f, 14f)]
    public void BadgeLayout_TopRightObstaclePresent_ShiftsWithZeroOverlap(
        float vpW,
        float vpH,
        float badgeW,
        float badgeH,
        float margin,
        float gap)
    {
        LobbyUiRect topRightPatchNotes = new LobbyUiRect(vpW - 140f, 16f, 120f, 64f);
        LobbyUiRect bottomRightVersion = new LobbyUiRect(vpW - 160f, vpH - 48f, 140f, 30f);
        LobbyUiRect menuButtons = new LobbyUiRect(32f, vpH * 0.45f, 260f, vpH * 0.48f);
        var obstacles = new[] { topRightPatchNotes, bottomRightVersion, menuButtons };

        (float x, float y) = MainMenuBadgeLayout.ResolvePosition(badgeW, badgeH, obstacles, vpW, vpH, margin, gap);
        LobbyUiRect placed = new LobbyUiRect(x, y, badgeW, badgeH);

        Assert.True(x >= margin - 0.5f && placed.Right <= vpW - margin + 0.5f);
        Assert.True(y >= margin - 0.5f && placed.Bottom <= vpH - margin + 0.5f);
        Assert.Equal(0f, obstacles.Sum(o => placed.OverlapArea(o)));
    }

    [Fact]
    public void IsObstacleCandidate_IgnoresFullScreenBgAndEmptyRects()
    {
        Assert.False(MainMenuBadgeLayout.IsObstacleCandidate(new LobbyUiRect(0, 0, 1920, 1080), 1920, 1080));
        Assert.False(MainMenuBadgeLayout.IsObstacleCandidate(new LobbyUiRect(100, 100, 0, 40), 1920, 1080));
        Assert.False(MainMenuBadgeLayout.IsObstacleCandidate(new LobbyUiRect(-500, 0, 100, 40), 1920, 1080));
        Assert.True(MainMenuBadgeLayout.IsObstacleCandidate(new LobbyUiRect(1700, 20, 180, 50), 1920, 1080));
    }

    [Fact]
    public void BadgeLayout_RandomizedCornersAcrossAllResolutions_ZeroOverlap()
    {
        var viewports = new[]
        {
            (W: 1280f, H: 720f, BW: 190f, BH: 38f, M: 14f, G: 8f),
            (W: 1280f, H: 800f, BW: 190f, BH: 38f, M: 14f, G: 8f),
            (W: 1920f, H: 1080f, BW: 220f, BH: 44f, M: 20f, G: 12f),
            (W: 2560f, H: 1440f, BW: 260f, BH: 52f, M: 24f, G: 14f),
        };
        Random rng = new Random(20261219);
        for (int trial = 0; trial < 300; trial++)
        {
            var vp = viewports[trial % viewports.Length];
            List<LobbyUiRect> obs = new List<LobbyUiRect>
            {
                new LobbyUiRect(20f, vp.H * 0.42f, vp.W * 0.22f, vp.H * 0.50f),
                new LobbyUiRect(20f, 20f, vp.W * 0.16f, 64f),
            };
            if (rng.Next(2) == 0)
            {
                obs.Add(new LobbyUiRect(vp.W - 180f, 16f, 160f, 56f + rng.Next(0, 40)));
            }
            if (rng.Next(2) == 0)
            {
                obs.Add(new LobbyUiRect(vp.W - 220f, vp.H - 80f, 200f, 60f));
            }

            (float x, float y) = MainMenuBadgeLayout.ResolvePosition(vp.BW, vp.BH, obs, vp.W, vp.H, vp.M, vp.G);
            LobbyUiRect placed = new LobbyUiRect(x, y, vp.BW, vp.BH);

            Assert.True(x >= vp.M - 0.5f && placed.Right <= vp.W - vp.M + 0.5f, $"trial {trial}: X out of bounds");
            Assert.True(y >= vp.M - 0.5f && placed.Bottom <= vp.H - vp.M + 0.5f, $"trial {trial}: Y out of bounds");
            Assert.Equal(0f, obs.Sum(o => placed.OverlapArea(o)));
        }
    }
}
