using System.Linq;
using BotTheSpire.Tutor;
using BotTheSpire.Ui;
using Xunit;

namespace BotTheSpire.Tests;

public sealed class HotkeyPolicyTests
{
    [Theory]
    [InlineData(false, TutorPlayMode.Live, TutorPlayMode.Live, true, TutorPlayMode.Live)]
    [InlineData(false, TutorPlayMode.Golf, TutorPlayMode.Live, true, TutorPlayMode.Live)]
    [InlineData(true, TutorPlayMode.Golf, TutorPlayMode.Live, true, TutorPlayMode.Live)]
    [InlineData(true, TutorPlayMode.Live, TutorPlayMode.Live, false, TutorPlayMode.Live)]
    [InlineData(false, TutorPlayMode.Live, TutorPlayMode.Golf, true, TutorPlayMode.Golf)]
    [InlineData(false, TutorPlayMode.Golf, TutorPlayMode.Golf, true, TutorPlayMode.Golf)]
    [InlineData(true, TutorPlayMode.Live, TutorPlayMode.Golf, true, TutorPlayMode.Golf)]
    [InlineData(true, TutorPlayMode.Golf, TutorPlayMode.Golf, false, TutorPlayMode.Golf)]
    public void ResolveTutorModeHotkey_HandlesAllSixTransitionsCleanly(
        bool curEnabled,
        TutorPlayMode curMode,
        TutorPlayMode targetMode,
        bool expEnabled,
        TutorPlayMode expMode)
    {
        (bool nextEnabled, TutorPlayMode nextMode) = HotkeyPolicy.ResolveTutorModeHotkey(curEnabled, curMode, targetMode);
        Assert.Equal(expEnabled, nextEnabled);
        Assert.Equal(expMode, nextMode);
    }

    [Fact]
    public void NormalizationAndOptionalShinigami_HandleDefaultsAndPowerUserOverrides()
    {
        Assert.Equal("T", HotkeyPolicy.DefaultTutorHotkey);
        Assert.Equal("G", HotkeyPolicy.DefaultGolfHotkey);
        Assert.Equal("C", HotkeyPolicy.DefaultCommsHotkey);
        Assert.Equal("", HotkeyPolicy.DefaultShinigamiHotkey);

        Assert.Equal("T", HotkeyPolicy.NormalizeHotkey("", "T"));
        Assert.Equal("T", HotkeyPolicy.NormalizeHotkey("bad_key", "T"));
        Assert.Equal("F6", HotkeyPolicy.NormalizeHotkey("f6", "T"));
        Assert.Equal("NONE", HotkeyPolicy.NormalizeHotkey("none", "T"));
        Assert.Equal("K", HotkeyPolicy.NormalizeHotkey("k", "T"));
        Assert.Equal("F12", HotkeyPolicy.NormalizeHotkey("f12", "T"));
        Assert.Equal("T", HotkeyPolicy.NormalizeHotkey("F13", "T"));

        Assert.Equal("", HotkeyPolicy.NormalizeOptionalHotkey(""));
        Assert.Equal("", HotkeyPolicy.NormalizeOptionalHotkey("NONE"));
        Assert.Equal("", HotkeyPolicy.NormalizeOptionalHotkey("off"));
        Assert.Equal("F7", HotkeyPolicy.NormalizeOptionalHotkey("f7"));
        Assert.Equal("", HotkeyPolicy.FormatOptionalHotkeySuffix(""));
        Assert.Equal(" (F7)", HotkeyPolicy.FormatOptionalHotkeySuffix("f7"));
        Assert.Equal(" [F7]", HotkeyPolicy.FormatOptionalHotkeySuffix("f7", brackets: true));
    }

    [Fact]
    public void CanFireSingleLetterHotkey_BlocksOutsideRunTextFocusModifiersChatAndModals()
    {
        Assert.True(HotkeyPolicy.CanFireSingleLetterHotkey(
            inActiveRun: true, isSmokeTest: false, anyTextInputFocused: false,
            modifierHeld: false, chatActive: false, blockingModalOpen: false));

        Assert.False(HotkeyPolicy.CanFireSingleLetterHotkey(false, false, false, false, false, false));
        Assert.False(HotkeyPolicy.CanFireSingleLetterHotkey(true, true, false, false, false, false));
        Assert.False(HotkeyPolicy.CanFireSingleLetterHotkey(true, false, true, false, false, false));
        Assert.False(HotkeyPolicy.CanFireSingleLetterHotkey(true, false, false, true, false, false));
        Assert.False(HotkeyPolicy.CanFireSingleLetterHotkey(true, false, false, false, true, false));
        Assert.False(HotkeyPolicy.CanFireSingleLetterHotkey(true, false, false, false, false, true));
    }

    [Fact]
    public void BuildLegendEntries_OmitsUnboundShinigamiAndIncludesWhenBound()
    {
        var defaultRows = HotkeyPolicy.BuildLegendEntries("T", "G", "");
        Assert.Equal(6, defaultRows.Count);
        Assert.Contains(defaultRows, r => r.KeyLabel == "T" && r.Description.Contains("Live Tutor"));
        Assert.Contains(defaultRows, r => r.KeyLabel == "G" && r.Description.Contains("Golf Mode"));
        Assert.Contains(defaultRows, r => r.KeyLabel == "H" && r.Description.Contains("Explain"));
        Assert.Contains(defaultRows, r => r.KeyLabel == "C" && r.Description.Contains("Squad Comms"));
        Assert.Contains(defaultRows, r => r.KeyLabel == "F5" && r.Description.Contains("Options"));
        Assert.Contains(defaultRows, r => r.KeyLabel == "Space" && r.Description.Contains("Map Route Guide"));
        Assert.DoesNotContain(defaultRows, r => r.Description.Contains("Shinigami"));

        var powerUserRows = HotkeyPolicy.BuildLegendEntries("F6", "NONE", "F7");
        Assert.Equal(7, powerUserRows.Count);
        Assert.Equal("F6", powerUserRows[0].KeyLabel);
        Assert.Equal("—", powerUserRows[2].KeyLabel);
        Assert.Equal("F7", powerUserRows.Last().KeyLabel);
    }

    [Fact]
    public void ConfigMigration_V5ToV6_MigratesDefaultF6ToTAndPreservesCustomBindings()
    {
        bool badges = true;
        var mode = TutorPlayMode.Live;
        bool mulligan = false;
        bool chat = false;
        string brain = "purecs";

        string hkF6 = "F6";
        Assert.True(ConfigMigration.Apply(5, ref badges, ref mode, ref mulligan, ref chat, ref brain, ref hkF6, out int v1));
        Assert.Equal(6, v1);
        Assert.Equal("T", hkF6);

        string hkF4 = "F4";
        Assert.True(ConfigMigration.Apply(5, ref badges, ref mode, ref mulligan, ref chat, ref brain, ref hkF4, out _));
        Assert.Equal("F4", hkF4);

        string hkNone = "NONE";
        Assert.True(ConfigMigration.Apply(5, ref badges, ref mode, ref mulligan, ref chat, ref brain, ref hkNone, out _));
        Assert.Equal("NONE", hkNone);

        // Already v6 -> no-op even if user intentionally re-bound back to F6!
        string hkUserF6 = "F6";
        Assert.False(ConfigMigration.Apply(6, ref badges, ref mode, ref mulligan, ref chat, ref brain, ref hkUserF6, out int vSame));
        Assert.Equal(6, vSame);
        Assert.Equal("F6", hkUserF6);
    }

    [Fact]
    public void GolfToastFormatting_MatchesDesign()
    {
        Assert.Equal("⛳ Golf Mode: ON (G)", HotkeyPolicy.FormatGolfToggleToast(true, "G"));
        Assert.Equal("⛳ Golf Mode: OFF (G)", HotkeyPolicy.FormatGolfToggleToast(false, "G"));
        Assert.Equal("⛳ Golf Mode: ON", HotkeyPolicy.FormatGolfToggleToast(true, "NONE"));
    }

    [Fact]
    public void DeckTutorFooterStrip_MatchesSoloAndCoopFormats()
    {
        Assert.Equal(
            "Keys: [T] Live Tutor · [G] Golf · [H] Explain · [F5] Options",
            HotkeyPolicy.FormatDeckTutorFooterStrip("T", "G", isCoop: false));
        Assert.Equal(
            "Keys: [T] Live Tutor · [G] Golf · [H] Explain · [C] Comms · [F5] Options",
            HotkeyPolicy.FormatDeckTutorFooterStrip("T", "G", isCoop: true));
        Assert.Equal(
            "Keys: [F6] Live Tutor · [H] Explain · [C] Comms · [F5] Options",
            HotkeyPolicy.FormatDeckTutorFooterStrip("f6", "NONE", isCoop: true));
    }

    [Fact]
    public void HotkeysTabEntries_IncludeAllKeysAndShinigamiConfigHint()
    {
        var defaults = HotkeyPolicy.BuildHotkeysTabEntries("T", "G", "");
        Assert.Equal(7, defaults.Count);
        Assert.Contains(defaults, r => r.KeyLabel == "T" && r.Description.Contains("Live Tutor"));
        Assert.Contains(defaults, r => r.KeyLabel == "G" && r.Description.Contains("Golf Mode"));
        Assert.Contains(defaults, r => r.KeyLabel == "H" && r.Description.Contains("Explain"));
        Assert.Contains(defaults, r => r.KeyLabel == "C" && r.Description.Contains("Squad Comms"));
        Assert.Contains(defaults, r => r.KeyLabel == "F5" && r.Description.Contains("Options"));
        Assert.Contains(defaults, r => r.KeyLabel == "Space" && r.Description.Contains("Map Route Guide"));
        Assert.Contains(defaults, r => r.KeyLabel == "—" && r.Description.Contains("shinigami_toggle_hotkey"));

        var bound = HotkeyPolicy.BuildHotkeysTabEntries("F6", "NONE", "F7");
        Assert.Contains(bound, r => r.KeyLabel == "F7" && r.Description.Contains("Shinigami Eyes"));
        Assert.Equal("Press T or G again while active to turn Tutor off.", HotkeyPolicy.FormatTutorToggleOffNote("T", "G"));
        Assert.Equal("Press F6 again while active to turn Tutor off.", HotkeyPolicy.FormatTutorToggleOffNote("f6", "NONE"));
    }
}
