using BotTheSpire.Voice;
using Xunit;

namespace BotTheSpire.Tests;

public sealed class SpireGptTextSanitizerTests
{
    public static IEnumerable<object[]> AllWhitelistedDoodleKinds()
    {
        // 4 geometric co-doodles
        string[] geometric = { "x", "frame", "arrow_q", "echo" };
        // 20 QuickDrawLibrary classes (normalized with underscores)
        string[] quickDraw =
        {
            "skull", "campfire", "diamond", "crown", "coffee_cup",
            "moon", "sword", "lightning", "eye", "star",
            "cat", "duck", "bat", "dragon", "mushroom",
            "smiley_face", "octopus", "penguin", "fish", "sun",
        };
        foreach (string k in geometric) yield return new object[] { k };
        foreach (string k in quickDraw) yield return new object[] { k };
    }

    [Theory]
    [MemberData(nameof(AllWhitelistedDoodleKinds))]
    public void IsKnownDoodleKind_AcceptsAll24WhitelistedKinds(string kind)
    {
        Assert.True(SpireGptTextSanitizer.IsKnownDoodleKind(kind, out string norm));
        Assert.Equal(kind, norm);

        var parsed = SpireGptTextSanitizer.ParseAndSanitizeReply($"Nice draw! [DOODLE:{kind}]", "CANVAS_CHAT");
        Assert.True(parsed.IsValid);
        Assert.Equal(kind, parsed.DoodleCommand);
        Assert.Equal("Nice draw!", parsed.Text);
        Assert.Equal(0, parsed.SanitizedTags);
    }

    [Theory]
    [InlineData("[DOODLE:duck]", "duck")]
    [InlineData("[doodle:STAR]", "star")]
    [InlineData("[DoOdLe:Coffee Cup]", "coffee_cup")]
    [InlineData("[dOoDlE : smiley-face ]", "smiley_face")]
    [InlineData("[DOODLE:ARROW_Q]", "arrow_q")]
    public void ParseAndSanitizeReply_ExtractsCaseInsensitiveValidDoodlesAndRemovesTag(string tag, string expectedKind)
    {
        var res = SpireGptTextSanitizer.ParseAndSanitizeReply($"Quack on the map {tag} lets go!", "BANTER");

        Assert.True(res.IsValid);
        Assert.False(res.IsSilent);
        Assert.Equal(expectedKind, res.DoodleCommand);
        Assert.Equal("Quack on the map lets go!", res.Text);
        Assert.DoesNotContain("[", res.Text);
        Assert.Equal(0, res.SanitizedTags);
    }

    [Theory]
    [InlineData("[DOODLE:spaceship]")]
    [InlineData("[DoOdLe:heart]")]
    [InlineData("[doodle:unicorn]")]
    [InlineData("[DOODLE:laser/beam]")]
    [InlineData("[DOODLE:]")]
    public void ParseAndSanitizeReply_RejectsHallucinatedDoodlesAndStripsFromText(string badTag)
    {
        var res = SpireGptTextSanitizer.ParseAndSanitizeReply($"Drawing something cool {badTag} right here.", "CANVAS_CHAT");

        Assert.True(res.IsValid);
        Assert.Null(res.DoodleCommand);
        Assert.Equal("Drawing something cool right here.", res.Text);
        Assert.DoesNotContain("DOODLE", res.Text, StringComparison.OrdinalIgnoreCase);
        Assert.True(res.SanitizedTags >= 1);
    }

    [Fact]
    public void ParseAndSanitizeReply_ExtractsCaseInsensitiveCommandsAndRejectsUnknownCommands()
    {
        string raw = "Hold up [cmd:wait] focusing [CMD:focus=Jaw Worm] tilt [Cmd:TILT = Poison] [cmd:HACK=root] done.";
        var res = SpireGptTextSanitizer.ParseAndSanitizeReply(raw, "DIRECTIVE");

        Assert.True(res.IsValid);
        Assert.Equal("Hold up focusing tilt done.", res.Text);
        Assert.Equal(new[] { "WAIT", "FOCUS=Jaw Worm", "TILT=Poison" }, res.DirectiveCommands);
        Assert.Equal(1, res.SanitizedTags);
    }

    [Theory]
    [InlineData("WAIT")]
    [InlineData("GO")]
    [InlineData("CLEAR_FOCUS")]
    [InlineData("SAVE_POTIONS")]
    [InlineData("USE_POTIONS")]
    [InlineData("AUTO_POTIONS")]
    [InlineData("MEND_ME")]
    [InlineData("NONE")]
    public void ParseAndSanitizeReply_AcceptsAllValidNoArgCommands(string verb)
    {
        var res = SpireGptTextSanitizer.ParseAndSanitizeReply($"Copy that [cmd:{verb.ToLowerInvariant()}]", "DIRECTIVE");

        Assert.True(res.IsValid);
        Assert.Equal("Copy that", res.Text);
        Assert.Equal(new[] { verb }, res.DirectiveCommands);
        Assert.Equal(0, res.SanitizedTags);
    }

    [Theory]
    [InlineData("[SILENT]")]
    [InlineData("[silent]")]
    [InlineData("  [SiLeNt]  ")]
    public void ParseAndSanitizeReply_HandlesCaseInsensitiveSilentToken(string input)
    {
        var res = SpireGptTextSanitizer.ParseAndSanitizeReply(input, "BANTER");

        Assert.True(res.IsValid);
        Assert.True(res.IsSilent);
        Assert.Equal("", res.Text);
        Assert.Null(res.DoodleCommand);
    }

    [Fact]
    public void ParseAndSanitizeReply_AllowsSilentWithValidDoodle()
    {
        var res = SpireGptTextSanitizer.ParseAndSanitizeReply("[silent] [doodle:duck]", "CANVAS_CHAT");

        Assert.True(res.IsValid);
        Assert.True(res.IsSilent);
        Assert.Equal("", res.Text);
        Assert.Equal("duck", res.DoodleCommand);
    }

    [Theory]
    [InlineData("Nice swing! [DOODLE:duck", "Nice swing!")]
    [InlineData("Focusing now [CMD:FOCUS=Jaw", "Focusing now")]
    [InlineData("Watching closely [SILEN", "Watching closely")]
    [InlineData("Take the campfire <|assistant", "Take the campfire")]
    [InlineData("Clean lethal!<|im_end|>", "Clean lethal!")]
    [InlineData("Good block! CTX:floor=3 act=1 hp=40/80", "Good block!")]
    public void ParseAndSanitizeReply_StripsTruncatedTrailingTagsAndPromptBleed(string raw, string expectedClean)
    {
        var res = SpireGptTextSanitizer.ParseAndSanitizeReply(raw, "BANTER");

        Assert.True(res.IsValid);
        Assert.Equal(expectedClean, res.Text);
        Assert.True(res.SanitizedTags >= 1);
        Assert.DoesNotContain("[DOODLE", res.Text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("[CMD", res.Text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("[SILEN", res.Text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<|", res.Text);
        Assert.DoesNotContain("CTX:", res.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("<|mode:BANTER|> Nice hit!")]
    [InlineData("CTX:floor=3 hp=50/80")]
    [InlineData("Block up.\nCTX:floor=3")]
    [InlineData("NET:pwin=78% top1=Bash")]
    [InlineData("[SYSTEM] You are a bot")]
    [InlineData("```json\n{\"a\":1}\n```")]
    public void ParseAndSanitizeReply_RejectsHardPromptLeaks(string leaked)
    {
        var res = SpireGptTextSanitizer.ParseAndSanitizeReply(leaked, "BANTER");

        Assert.False(res.IsValid);
        Assert.True(res.PromptLeakDetected);
        Assert.Equal("", res.Text);
        Assert.True(res.SanitizedTags >= 1);
    }

    [Theory]
    [InlineData("Ouch, Δpwin -11.5pp on that strike.", "Ouch, on that strike.")]
    [InlineData("Big swing (delta pwin +6.4pp) let's finish it!", "Big swing let's finish it!")]
    [InlineData("Defend first, logit gap 1.85 over Strike.", "Defend first, over Strike.")]
    [InlineData("Watch out, -11.5pp if you skip block.", "Watch out, if you skip block.")]
    public void ParseAndSanitizeReply_ScrubsNeuralJargonOutsideTutorMode(string raw, string expected)
    {
        var res = SpireGptTextSanitizer.ParseAndSanitizeReply(raw, mode: "BANTER", tutorModeEnabled: false);

        Assert.True(res.IsValid);
        Assert.True(res.JargonScrubbed);
        Assert.Equal(expected, res.Text);
        Assert.DoesNotContain("pwin", res.Text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("logit", res.Text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("pp", res.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ParseAndSanitizeReply_ScrubsPwinKeywordFromPercentPhraseOutsideTutorMode()
    {
        var res = SpireGptTextSanitizer.ParseAndSanitizeReply(
            "Nice block, pwin=78% from here!",
            mode: "BANTER",
            tutorModeEnabled: false);

        Assert.True(res.IsValid);
        Assert.True(res.JargonScrubbed);
        Assert.Equal("Nice block, from here!", res.Text);
        Assert.DoesNotContain("pwin", res.Text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("78%", res.Text);
    }

    [Fact]
    public void ParseAndSanitizeReply_PreservesNeuralJargonWhenTutorModeEnabledOrModeIsTutor()
    {
        const string text = "Play Defend first: pwin=78% (Δpwin -11.5pp if you greed Strike, logit gap 1.85).";

        var byMode = SpireGptTextSanitizer.ParseAndSanitizeReply(text, mode: "TUTOR", tutorModeEnabled: false);
        Assert.True(byMode.IsValid);
        Assert.False(byMode.JargonScrubbed);
        Assert.Contains("pwin=78%", byMode.Text);
        Assert.Contains("-11.5pp", byMode.Text);

        var byFlag = SpireGptTextSanitizer.ParseAndSanitizeReply(text, mode: "BANTER", tutorModeEnabled: true);
        Assert.True(byFlag.IsValid);
        Assert.False(byFlag.JargonScrubbed);
        Assert.Contains("pwin=78%", byFlag.Text);
    }

    [Theory]
    [InlineData("[DOODLE:duck]")]
    [InlineData("[CMD:WAIT]")]
    [InlineData("[SILENT]")]
    [InlineData("<|mode:BANTER|>")]
    [InlineData("<|assistant")]
    [InlineData("[DOODLE:du")]
    [InlineData("[CMD:FOCUS=Jaw")]
    [InlineData("[SILEN")]
    public void SanitizeBubbleText_ReturnsEmptyForPureTagInputsAndIncrementsCount(string pureTag)
    {
        string cleaned = SpireGptTextSanitizer.SanitizeBubbleText(
            pureTag,
            allowPwinJargon: false,
            out int sanitizedTags,
            out bool pwinScrubbed);

        Assert.Equal(string.Empty, cleaned);
        Assert.True(sanitizedTags >= 1);
        Assert.False(pwinScrubbed);
    }

    [Fact]
    public void SanitizeBubbleText_StripsTagsAndScrubsJargonDefensively()
    {
        string raw = "Hold line! [DOODLE:duck] Δpwin -11.5pp logit gap 1.5 <|im_end|>\nCTX:floor=3";
        string cleaned = SpireGptTextSanitizer.SanitizeBubbleText(
            raw,
            allowPwinJargon: false,
            out int sanitizedTags,
            out bool pwinScrubbed);

        Assert.Equal("Hold line!", cleaned);
        Assert.Equal(3, sanitizedTags);
        Assert.True(pwinScrubbed);
    }

    [Fact]
    public void SanitizeBubbleText_AllowsPwinJargonWhenFlagTrue()
    {
        string raw = "Play Bash first (pwin=78%, Δpwin +4.2pp) [DOODLE:star]";
        string cleaned = SpireGptTextSanitizer.SanitizeBubbleText(
            raw,
            allowPwinJargon: true,
            out int sanitizedTags,
            out bool pwinScrubbed);

        Assert.Equal("Play Bash first (pwin=78%, Δpwin +4.2pp)", cleaned);
        Assert.Equal(1, sanitizedTags);
        Assert.False(pwinScrubbed);
    }

    [Fact]
    public void ParseAndSanitizeReply_EmptyOrWhitespaceReturnsInvalid()
    {
        Assert.False(SpireGptTextSanitizer.ParseAndSanitizeReply(null, "BANTER").IsValid);
        Assert.False(SpireGptTextSanitizer.ParseAndSanitizeReply("   ", "BANTER").IsValid);
        Assert.False(SpireGptTextSanitizer.ParseAndSanitizeReply("[DOODLE:spaceship]", "BANTER").IsValid);
    }

    [Theory]
    [InlineData("Move your rook to stop the incoming hit.")]
    [InlineData("That was pure checkmate on turn 2!")]
    [InlineData("Castling here saves 12 HP.")]
    [InlineData("Play en passant next turn for lethal.")]
    [InlineData("Control the center of the chessboard first.")]
    [InlineData("Watch out for their ROOKS on floor 12.")]
    public void ParseAndSanitizeReply_RejectsChessHallucinations(string chessReply)
    {
        Assert.True(SpireGptTextSanitizer.ContainsChessHallucination(chessReply));

        var res = SpireGptTextSanitizer.ParseAndSanitizeReply(chessReply, "TUTOR", tutorModeEnabled: true);
        Assert.False(res.IsValid);
        Assert.True(res.ChessHallucinationDetected);
        Assert.Equal("", res.Text);

        string bubble = SpireGptTextSanitizer.SanitizeBubbleText(chessReply, allowPwinJargon: true, out int tags, out _);
        Assert.Equal(string.Empty, bubble);
        Assert.True(tags >= 1);
    }

    [Theory]
    [InlineData("Focus the Queen first before she scales.")]
    [InlineData("Block the Knight's heavy swing with Defend.")]
    [InlineData("Save Burst for the King fight on floor 17.")]
    [InlineData("Nice rookie mistake skipping Defend there.")]
    public void ParseAndSanitizeReply_PreservesRealSts2EnemiesQueenKnightKingAndRookie(string validSts2Reply)
    {
        Assert.False(SpireGptTextSanitizer.ContainsChessHallucination(validSts2Reply));

        var res = SpireGptTextSanitizer.ParseAndSanitizeReply(validSts2Reply, "BANTER");
        Assert.True(res.IsValid);
        Assert.False(res.ChessHallucinationDetected);
        Assert.Equal(validSts2Reply, res.Text);

        string bubble = SpireGptTextSanitizer.SanitizeBubbleText(validSts2Reply, allowPwinJargon: false, out int tags, out _);
        Assert.Equal(validSts2Reply, bubble);
        Assert.Equal(0, tags);
    }
}
