using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using BotTheSpire.Tutor;
using Xunit;

namespace BotTheSpire.Tests;

/// <summary>
/// Unit tests for #9 (per-surface Tutor toggles &amp; instant refresh):
/// defaults, legacy config migration, Turn All OFF -&gt; Card Rewards only flow,
/// EvalSurface / TutorOverlaySurfaceKind mappings, summary/footer labels,
/// modal viewport bounds across 1280×800 / 1920×1080 / 2560×1440, and source wiring guards.
/// </summary>
public sealed class TutorSurfacePreferencesTests
{
    [Fact]
    public void Defaults_AllEightSurfacesEnabled()
    {
        Assert.Equal(8, TutorSurfacePreferences.SurfaceCount);
        Assert.Equal(8, TutorSurfacePreferences.All.Count);
        Assert.Equal(0xFF, TutorSurfacePreferences.AllMask);

        var cfg = new Config();
        Assert.Equal(TutorSurfacePreferences.AllMask, cfg.TutorEnabledSurfacesMask);
        Assert.Equal(8, TutorSurfacePreferences.CountEnabled(cfg.TutorEnabledSurfacesMask));
        foreach (TutorSurfaceInfo info in TutorSurfacePreferences.All)
        {
            Assert.True(cfg.IsTutorSurfaceEnabled(info.Kind), $"{info.Key} should default ON");
        }
        Assert.Equal("8/8", TutorSurfacePreferences.FormatSummaryLabel(cfg.TutorEnabledSurfacesMask));
        Assert.Equal("🎛 Surfaces (8/8)", TutorSurfacePreferences.FormatDeckButtonLabel(cfg.TutorEnabledSurfacesMask));
        Assert.Equal("All 8 surfaces active", TutorSurfacePreferences.FormatFooterSummary(cfg.TutorEnabledSurfacesMask));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"config_version\":4,\"party_size\":4}")]
    [InlineData("{\"tutor_enabled_surfaces\":null}")]
    public void Config_LegacyOrNullJson_DefaultsAllEightOn(string json)
    {
        Config? cfg = JsonSerializer.Deserialize<Config>(json);
        Assert.NotNull(cfg);
        Assert.Equal(TutorSurfacePreferences.AllMask, cfg!.TutorEnabledSurfacesMask);
        Assert.Equal(8, cfg.TutorEnabledSurfaces.Length);
        cfg.NormalizeTutorSurfaces();
        Assert.Equal(TutorSurfacePreferences.AllMask, cfg.TutorEnabledSurfacesMask);
    }

    [Fact]
    public void Config_ExplicitEmptyArray_PersistsAllOff()
    {
        Config? cfg = JsonSerializer.Deserialize<Config>("{\"tutor_enabled_surfaces\":[]}");
        Assert.NotNull(cfg);
        Assert.Equal(0, cfg!.TutorEnabledSurfacesMask);
        Assert.Equal(0, TutorSurfacePreferences.CountEnabled(cfg.TutorEnabledSurfacesMask));
        Assert.Empty(cfg.TutorEnabledSurfaces);
        Assert.Equal("0/8", TutorSurfacePreferences.FormatSummaryLabel(cfg.TutorEnabledSurfacesMask));
        Assert.Equal("Active: 0/8 — Tutor paused on all screens", TutorSurfacePreferences.FormatFooterSummary(cfg.TutorEnabledSurfacesMask));
    }

    [Fact]
    public void FriendFlow_TurnAllOffThenCardRewardsOnly_RoundTripsJson()
    {
        var cfg = new Config();

        // Click 1: Turn All OFF
        cfg.SetAllTutorSurfaces(false);
        Assert.Equal(0, cfg.TutorEnabledSurfacesMask);
        Assert.Equal("0/8", TutorSurfacePreferences.FormatSummaryLabel(cfg.TutorEnabledSurfacesMask));

        // Click 2: Check Card Rewards
        cfg.SetTutorSurfaceEnabled(TutorSurfaceKind.CardRewards, true);
        Assert.Equal(1, TutorSurfacePreferences.CountEnabled(cfg.TutorEnabledSurfacesMask));
        Assert.True(cfg.IsTutorSurfaceEnabled(TutorSurfaceKind.CardRewards));
        Assert.False(cfg.IsTutorSurfaceEnabled(TutorSurfaceKind.Combat));
        Assert.False(cfg.IsTutorSurfaceEnabled(TutorSurfaceKind.Loot));
        Assert.False(cfg.IsTutorSurfaceEnabled(TutorSurfaceKind.Shop));
        Assert.False(cfg.IsTutorSurfaceEnabled(TutorSurfaceKind.RestSite));
        Assert.False(cfg.IsTutorSurfaceEnabled(TutorSurfaceKind.Map));
        Assert.False(cfg.IsTutorSurfaceEnabled(TutorSurfaceKind.Events));
        Assert.False(cfg.IsTutorSurfaceEnabled(TutorSurfaceKind.BossRelics));

        Assert.Equal("1/8 (Cards)", TutorSurfacePreferences.FormatSummaryLabel(cfg.TutorEnabledSurfacesMask));
        Assert.Equal("🎛 Surfaces (1/8 (Cards))", TutorSurfacePreferences.FormatDeckButtonLabel(cfg.TutorEnabledSurfacesMask));
        Assert.Equal("Active: 1/8 (Card Rewards)", TutorSurfacePreferences.FormatFooterSummary(cfg.TutorEnabledSurfacesMask));

        string json = JsonSerializer.Serialize(cfg);
        using (JsonDocument doc = JsonDocument.Parse(json))
        {
            JsonElement arr = doc.RootElement.GetProperty(Config.TutorEnabledSurfacesJsonKey);
            Assert.Equal(JsonValueKind.Array, arr.ValueKind);
            Assert.Equal(1, arr.GetArrayLength());
            Assert.Equal("card_rewards", arr[0].GetString());
        }

        Config? loaded = JsonSerializer.Deserialize<Config>(json);
        Assert.NotNull(loaded);
        Assert.Equal(cfg.TutorEnabledSurfacesMask, loaded!.TutorEnabledSurfacesMask);
        Assert.True(loaded.IsTutorSurfaceEnabled(TutorSurfaceKind.CardRewards));
        Assert.False(loaded.IsTutorSurfaceEnabled(TutorSurfaceKind.Combat));

        // Turn All ON restores all 8
        loaded.SetAllTutorSurfaces(true);
        Assert.Equal(TutorSurfacePreferences.AllMask, loaded.TutorEnabledSurfacesMask);
    }

    [Fact]
    public void Toggle_FlipsSingleBitWithoutAffectingOthers()
    {
        var cfg = new Config();
        cfg.ToggleTutorSurface(TutorSurfaceKind.Combat);
        Assert.Equal(7, TutorSurfacePreferences.CountEnabled(cfg.TutorEnabledSurfacesMask));
        Assert.False(cfg.IsTutorSurfaceEnabled(TutorSurfaceKind.Combat));
        Assert.True(cfg.IsTutorSurfaceEnabled(TutorSurfaceKind.CardRewards));
        Assert.Equal("7/8", TutorSurfacePreferences.FormatSummaryLabel(cfg.TutorEnabledSurfacesMask));

        cfg.ToggleTutorSurface(TutorSurfaceKind.Combat);
        Assert.Equal(8, TutorSurfacePreferences.CountEnabled(cfg.TutorEnabledSurfacesMask));
        Assert.True(cfg.IsTutorSurfaceEnabled(TutorSurfaceKind.Combat));
    }

    [Fact]
    public void KeysToMask_IgnoresUnknownAndDeduplicates()
    {
        int mask = TutorSurfacePreferences.KeysToMask(new[] { "CardRewards", "card_rewards", "not_a_real_surface", "MAP" });
        Assert.Equal(2, TutorSurfacePreferences.CountEnabled(mask));
        Assert.True(TutorSurfacePreferences.IsEnabled(mask, TutorSurfaceKind.CardRewards));
        Assert.True(TutorSurfacePreferences.IsEnabled(mask, TutorSurfaceKind.Map));
        Assert.Equal(new[] { "card_rewards", "map" }, TutorSurfacePreferences.MaskToKeys(mask));
        Assert.Equal("Active: 2/8 (Cards, Map)", TutorSurfacePreferences.FormatFooterSummary(mask));
    }

    [Theory]
    [InlineData("combat", TutorSurfaceKind.Combat)]
    [InlineData("card_rewards", TutorSurfaceKind.CardRewards)]
    [InlineData("CardRewards", TutorSurfaceKind.CardRewards)]
    [InlineData("card-rewards", TutorSurfaceKind.CardRewards)]
    [InlineData("loot", TutorSurfaceKind.Loot)]
    [InlineData("rewards", TutorSurfaceKind.Loot)]
    [InlineData("shop", TutorSurfaceKind.Shop)]
    [InlineData("rest_site", TutorSurfaceKind.RestSite)]
    [InlineData("campfire", TutorSurfaceKind.RestSite)]
    [InlineData("map", TutorSurfaceKind.Map)]
    [InlineData("events", TutorSurfaceKind.Events)]
    [InlineData("neow", TutorSurfaceKind.Events)]
    [InlineData("boss_relics", TutorSurfaceKind.BossRelics)]
    [InlineData("relics", TutorSurfaceKind.BossRelics)]
    public void TryParseKey_AcceptsCanonicalAndAliases(string raw, TutorSurfaceKind expected)
    {
        Assert.True(TutorSurfacePreferences.TryParseKey(raw, out TutorSurfaceKind actual));
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void TryParseKey_RejectsInvalidKeys()
    {
        Assert.False(TutorSurfacePreferences.TryParseKey(null, out _));
        Assert.False(TutorSurfacePreferences.TryParseKey("", out _));
        Assert.False(TutorSurfacePreferences.TryParseKey("   ", out _));
        Assert.False(TutorSurfacePreferences.TryParseKey("crystal_sphere", out _));
    }

    [Theory]
    [InlineData(EvalSurface.None, null)]
    [InlineData(EvalSurface.Combat, TutorSurfaceKind.Combat)]
    [InlineData(EvalSurface.CardReward, TutorSurfaceKind.CardRewards)]
    [InlineData(EvalSurface.CardSelect, TutorSurfaceKind.CardRewards)]
    [InlineData(EvalSurface.Bundle, TutorSurfaceKind.CardRewards)]
    [InlineData(EvalSurface.RestSite, TutorSurfaceKind.RestSite)]
    [InlineData(EvalSurface.Event, TutorSurfaceKind.Events)]
    [InlineData(EvalSurface.Map, TutorSurfaceKind.Map)]
    [InlineData(EvalSurface.Shop, TutorSurfaceKind.Shop)]
    [InlineData(EvalSurface.Relic, TutorSurfaceKind.BossRelics)]
    public void FromEvalSurface_MapsEverySurface(EvalSurface surface, TutorSurfaceKind? expected)
    {
        Assert.Equal(expected, TutorSurfacePreferences.FromEvalSurface(surface));
    }

    [Theory]
    [InlineData(TutorOverlaySurfaceKind.None, null)]
    [InlineData(TutorOverlaySurfaceKind.Combat, TutorSurfaceKind.Combat)]
    [InlineData(TutorOverlaySurfaceKind.CardReward, TutorSurfaceKind.CardRewards)]
    [InlineData(TutorOverlaySurfaceKind.CardSelect, TutorSurfaceKind.CardRewards)]
    [InlineData(TutorOverlaySurfaceKind.Bundle, TutorSurfaceKind.CardRewards)]
    [InlineData(TutorOverlaySurfaceKind.Reward, TutorSurfaceKind.Loot)]
    [InlineData(TutorOverlaySurfaceKind.Shop, TutorSurfaceKind.Shop)]
    [InlineData(TutorOverlaySurfaceKind.Campfire, TutorSurfaceKind.RestSite)]
    [InlineData(TutorOverlaySurfaceKind.Event, TutorSurfaceKind.Events)]
    [InlineData(TutorOverlaySurfaceKind.Map, TutorSurfaceKind.Map)]
    [InlineData(TutorOverlaySurfaceKind.Relic, TutorSurfaceKind.BossRelics)]
    public void FromOverlaySurfaceKind_MapsEverySurface(TutorOverlaySurfaceKind surface, TutorSurfaceKind? expected)
    {
        Assert.Equal(expected, TutorSurfacePreferences.FromOverlaySurfaceKind(surface));
    }

    [Fact]
    public void FooterSummary_FormatsThreeAndFourSurfacesCleanly()
    {
        int three = TutorSurfacePreferences.KeysToMask(new[] { "combat", "card_rewards", "shop" });
        Assert.Equal("Active: 3/8 (Combat, Cards, Shop)", TutorSurfacePreferences.FormatFooterSummary(three));

        int four = TutorSurfacePreferences.KeysToMask(new[] { "combat", "card_rewards", "shop", "map" });
        Assert.Equal("Active: 4/8 surfaces", TutorSurfacePreferences.FormatFooterSummary(four));
    }

    [Theory]
    [InlineData(8, 8, "Surfaces (8/8)")]
    [InlineData(3, 8, "⚠ Surfaces (3/8)")]
    [InlineData(1, 8, "⚠ Surfaces (1/8)")]
    [InlineData(0, 8, "⚠ Surfaces (0/8 OFF)")]
    [InlineData(-2, 8, "⚠ Surfaces (0/8 OFF)")]
    [InlineData(99, 8, "Surfaces (8/8)")]
    public void FormatSurfacesButtonLabel_HighlightsPartialAndZero(int enabled, int total, string expected)
    {
        Assert.Equal(expected, TutorSurfacePreferences.FormatSurfacesButtonLabel(enabled, total));
    }

    [Fact]
    public void FormatSurfacesTooltip_ListsEnabledAndDisabledClearly()
    {
        string allTip = TutorSurfacePreferences.FormatSurfacesTooltip(TutorSurfacePreferences.AllMask);
        Assert.Contains("All 8/8 Tutor surfaces enabled.", allTip);
        Assert.Contains("Card Rewards", allTip);
        Assert.DoesNotContain("Disabled:", allTip);

        int cardsOnly = TutorSurfacePreferences.Bit(TutorSurfaceKind.CardRewards);
        string partialTip = TutorSurfacePreferences.FormatSurfacesTooltip(cardsOnly);
        Assert.Contains("⚠ Partial Tutor surfaces (1/8 active).", partialTip);
        Assert.Contains("Enabled: Card Rewards", partialTip);
        Assert.Contains("Disabled: Combat", partialTip);

        string zeroTip = TutorSurfacePreferences.FormatSurfacesTooltip(0);
        Assert.Contains("⚠ All Tutor surfaces OFF (0/8)", zeroTip);
        Assert.Contains("Disabled: Combat", zeroTip);
    }

    [Fact]
    public void FormatTutorToggleToast_WarnsOnPartialAndZeroWhenTurningOn()
    {
        Assert.Equal(
            "🎓 Live Tutor: ON (F6)",
            TutorSurfacePreferences.FormatTutorToggleToast(nowOn: true, "F6", TutorSurfacePreferences.AllMask));
        Assert.Equal(
            "🎓 Live Tutor: ON (F6) — ⚠ 1/8 surfaces (Card Rewards only)",
            TutorSurfacePreferences.FormatTutorToggleToast(nowOn: true, "F6", TutorSurfacePreferences.Bit(TutorSurfaceKind.CardRewards)));
        int three = TutorSurfacePreferences.KeysToMask(new[] { "combat", "card_rewards", "shop" });
        Assert.Equal(
            "🎓 Live Tutor: ON (F4) — ⚠ 3/8 surfaces active",
            TutorSurfacePreferences.FormatTutorToggleToast(nowOn: true, "F4", three));
        Assert.Equal(
            "🎓 Live Tutor: ON (F6) — ⚠ 0/8 surfaces enabled! Open Surfaces to enable",
            TutorSurfacePreferences.FormatTutorToggleToast(nowOn: true, "F6", 0));
        Assert.Equal(
            "🎓 Live Tutor: OFF (F6)",
            TutorSurfacePreferences.FormatTutorToggleToast(nowOn: false, "F6", 0));

        // #132: Button source with no bound hotkey (null / blank) omits hotkey parentheses
        Assert.Equal(
            "🎓 Live Tutor: ON",
            TutorSurfacePreferences.FormatTutorToggleToast(nowOn: true, "", TutorSurfacePreferences.AllMask));
        Assert.Equal(
            "🎓 Live Tutor: ON",
            TutorSurfacePreferences.FormatTutorToggleToast(nowOn: true, null, TutorSurfacePreferences.AllMask));
        Assert.Equal(
            "🎓 Live Tutor: OFF",
            TutorSurfacePreferences.FormatTutorToggleToast(nowOn: false, null, TutorSurfacePreferences.AllMask));
        Assert.Equal(
            "🎓 Live Tutor: ON — ⚠ 1/8 surfaces (Card Rewards only)",
            TutorSurfacePreferences.FormatTutorToggleToast(nowOn: true, "", TutorSurfacePreferences.Bit(TutorSurfaceKind.CardRewards)));
        Assert.Equal(
            "🎓 Live Tutor: ON — ⚠ 0/8 surfaces enabled! Open Surfaces to enable",
            TutorSurfacePreferences.FormatTutorToggleToast(nowOn: true, null, 0));

        // Extended 3.6s warning duration when turning ON with partial or 0 surfaces; 1.8s otherwise
        Assert.Equal(1_800UL, TutorSurfacePreferences.ResolveTutorToggleToastDurationMs(nowOn: true, TutorSurfacePreferences.AllMask));
        Assert.Equal(3_600UL, TutorSurfacePreferences.ResolveTutorToggleToastDurationMs(nowOn: true, three));
        Assert.Equal(3_600UL, TutorSurfacePreferences.ResolveTutorToggleToastDurationMs(nowOn: true, 0));
        Assert.Equal(1_800UL, TutorSurfacePreferences.ResolveTutorToggleToastDurationMs(nowOn: false, 0));
    }

    [Theory]
    [InlineData(1280f, 800f, 0.85f)]
    [InlineData(1280f, 800f, 1.0f)]
    [InlineData(1920f, 1080f, 1.0f)]
    [InlineData(1920f, 1080f, 1.15f)]
    [InlineData(2560f, 1440f, 1.25f)]
    [InlineData(2560f, 1440f, 1.50f)]
    public void ComputeModalLayout_FitsInsideViewportAndReadableFonts(float vpW, float vpH, float scale)
    {
        TutorSurfacesModalLayout l = TutorSurfacePreferences.ComputeModalLayout(vpW, vpH, scale);
        Assert.True(l.X >= 15.9f);
        Assert.True(l.Y >= 15.9f);
        Assert.True(l.X + l.Width <= vpW - 15.9f, $"Modal right edge clips on {vpW}x{vpH} @ {scale}x");
        Assert.True(l.Y + l.Height <= vpH - 15.9f, $"Modal bottom edge clips on {vpW}x{vpH} @ {scale}x");
        Assert.True(l.HeaderFontPx >= 15);
        Assert.True(l.RowFontPx >= 12);
        Assert.True(l.SubtitleFontPx >= 11);
        Assert.True(l.ButtonFontPx >= 11);
    }

    [Fact]
    public void ComputeModalLayout_NoScrollNeededAtStandardResolutions()
    {
        Assert.False(TutorSurfacePreferences.ComputeModalLayout(1280f, 800f, 1.0f).NeedsScroll);
        Assert.False(TutorSurfacePreferences.ComputeModalLayout(1920f, 1080f, 1.0f).NeedsScroll);
        Assert.False(TutorSurfacePreferences.ComputeModalLayout(2560f, 1440f, 1.25f).NeedsScroll);
    }

    [Fact]
    public void SourceWiring_GuardsLiveBadgesWhisperGolfAndDevApi()
    {
        string repoRoot = FindRepoRoot();
        string ctrl = File.ReadAllText(Path.Combine(repoRoot, "mod/BotTheSpire/src/Tutor/TutorWhatIfController.cs"));
        string prob = File.ReadAllText(Path.Combine(repoRoot, "mod/BotTheSpire/src/Ui/AutopilotProbOverlay.cs"));
        string map = File.ReadAllText(Path.Combine(repoRoot, "mod/BotTheSpire/src/Ui/TutorMapPathOverlay.cs"));
        string dev = File.ReadAllText(Path.Combine(repoRoot, "mod/BotTheSpire/src/DevApi/DevWidgetRegistry.cs"));
        string deck = File.ReadAllText(Path.Combine(repoRoot, "mod/BotTheSpire/src/Ui/AiLobbyOverlay.Deck.cs"));
        string opts = File.ReadAllText(Path.Combine(repoRoot, "mod/BotTheSpire/src/Ui/ModOptionsOverlay.cs"));
        string optsContent = File.ReadAllText(Path.Combine(repoRoot, "mod/BotTheSpire/src/Ui/ModOptionsContentPanel.cs"));
        string nativeSettings = File.ReadAllText(Path.Combine(repoRoot, "mod/BotTheSpire/src/Ui/NativeSettingsTabMount.cs"));

        Assert.Contains("OnSurfacePreferencesChanged()", ctrl);
        Assert.Contains("IsEvalSurfaceEnabled(ce.Surface)", ctrl);
        Assert.Contains("IsSurfaceEnabled(TutorSurfaceKind.Loot)", ctrl);
        Assert.Contains("ToTutorSurfaceKind(surface)", prob);
        Assert.Contains("IsSurfaceEnabled(TutorSurfaceKind.Map)", map);
        Assert.Contains("tutor.surfaces.open", dev);
        Assert.Contains("tutor.surfaces.all_on", dev);
        Assert.Contains("tutor.surfaces.all_off", dev);
        Assert.Contains("tutor.surfaces.toggle.", dev);
        Assert.Contains("tutor.surfaces.close", dev);
        Assert.Contains("_tutorSurfacesBtn.Visible = active;", deck);
        Assert.Contains("FormatSurfacesButtonLabel", deck);
        Assert.Contains("FormatSurfacesTooltip", deck);
        Assert.Contains("StyleSurfacesWarningButton", deck);
        Assert.Contains("ModOptionsContentPanel", opts);
        Assert.Contains("ModOptionsContentPanel", nativeSettings);
        Assert.Contains("Entry.TutorSurfacesModal?.Open()", optsContent);
        Assert.Contains("FormatSurfacesButtonLabel", optsContent);
        Assert.Contains("FormatSurfacesTooltip", optsContent);
        Assert.Contains("ApplySurfacesWarningStyle", optsContent);
        string reg = File.ReadAllText(Path.Combine(repoRoot, "mod/BotTheSpire/src/Tutor/TutorSurfaceRegistry.cs"));
        Assert.Contains("FormatTutorToggleToast", reg);
        Assert.Contains("ShowTutorToggleToast", reg);
        Assert.Contains("TutorSurfaceRegistry.ShowTutorToggleToast", deck);
        Assert.Contains("TutorSurfaceRegistry.ShowTutorToggleToast", optsContent);
    }

    private static string FindRepoRoot()
    {
        string dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8; i++)
        {
            if (Directory.Exists(Path.Combine(dir, "mod", "BotTheSpire"))) return dir;
            DirectoryInfo? parent = Directory.GetParent(dir);
            if (parent == null) break;
            dir = parent.FullName;
        }
        throw new DirectoryNotFoundException("Could not locate repo root from " + AppContext.BaseDirectory);
    }
}
