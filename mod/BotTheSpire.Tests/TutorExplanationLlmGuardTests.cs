using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using BotTheSpire.Tutor;
using Xunit;

namespace BotTheSpire.Tests;

/// <summary>
/// Regression gate for the live-playtest bug "Golf mode → Explain → text replaced by LLM garbage":
/// the grounded <see cref="LocalTacticalExplainer"/> text on EVERY Tutor explanation card
/// (Golf / Live <c>[H]</c> Active Hint, Blunder Critique, Map Route Coach, Hover Whisper) must never be
/// overwritten by the local 135M <c>SpireGPT</c>, and no async Tutor LLM call may run unless a Custom LLM
/// URL is explicitly configured. Banter still uses SpireGPT and is out of scope here.
/// </summary>
public sealed class TutorExplanationLlmGuardTests
{
    // Representative garbled 135M v1.1 Tutor output (repeats, chess hallucinations, broken grammar).
    private const string GarbledSpireGptOutput =
        "The the Bash Bash is good because rook the checkmate Jaw Worm deck deck the energy. " +
        "You should castling block the block block for the the elite damage tempo. " +
        "Grandmaster says the Strike Strike Strike is is the scaling of of the relic hp.";

    private const string DistinctCustomCoachNote =
        "Front-loading Vulnerable now means every Strike next turn lands for fifty percent more. " +
        "That converts your remaining energy into a faster kill before the second attacker scales.";

    public static IEnumerable<object[]> TutorExplanationPaths()
    {
        foreach (object[] row in TutorExplanationAndScaleTests.AllDecisionContexts())
        {
            string surface = (string)row[0];
            var ctx = (TutorCritiqueContext)row[1];
            yield return new object[] { surface, "GolfExplain", WithActiveHint(ctx, true) };
            yield return new object[] { surface, "ActiveHintH", WithActiveHint(ctx, true) };
            yield return new object[] { surface, "BlunderCritique", WithActiveHint(ctx, false) };
            yield return new object[] { surface, "HoverUpgrade", WithActiveHint(ctx, false) };
        }
    }

    // ---------------------------------------------------------------------
    // 1. Single kill switch + "no Custom LLM URL => no async call"
    // ---------------------------------------------------------------------

    [Fact]
    public void LocalSpireGptTutorExplanations_AreDisabledBySingleConstant()
    {
        FieldInfo? f = typeof(LocalTacticalExplainer).GetField(
            nameof(LocalTacticalExplainer.EnableLocalSpireGptTutorExplanations),
            BindingFlags.Public | BindingFlags.Static);
        Assert.NotNull(f);
        Assert.True(f!.IsLiteral, "EnableLocalSpireGptTutorExplanations must stay a compile-time const");
        Assert.False((bool)f.GetValue(null)!);
    }

    [Fact]
    public void NoCustomVoiceUrl_NeverAttemptsAnyTutorLlmUpgrade()
    {
        Assert.False(LocalTacticalExplainer.ShouldAttemptTutorLlmUpgrade(customVoiceUrlConfigured: false));
        Assert.True(LocalTacticalExplainer.ShouldAttemptTutorLlmUpgrade(customVoiceUrlConfigured: true));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("not a url", false)]
    [InlineData("ftp://127.0.0.1/model", false)]
    [InlineData("127.0.0.1:11434", false)]
    [InlineData("http://127.0.0.1:11434/v1/chat/completions", true)]
    [InlineData("  https://llm.example.invalid/v1/chat/completions  ", true)]
    public void IsCustomVoiceUrlConfigured_RequiresAbsoluteHttpUrl(string? url, bool expected)
    {
        Assert.Equal(expected, LocalTacticalExplainer.IsCustomVoiceUrlConfigured(url));
    }

    [Theory]
    [InlineData("spiregpt", false, false)]
    [InlineData("spiregpt", true, false)]   // HttpLlmVoice offline fallback to local 135M: still refused
    [InlineData("SpireGPT", true, false)]
    [InlineData("custom_llm", false, false)]
    [InlineData("custom_llm", true, true)]
    [InlineData("fallback", true, false)]
    [InlineData(null, true, false)]
    public void VoiceReplySource_LocalSpireGptNeverFeedsTutor(string? source, bool customConfigured, bool expected)
    {
        Assert.Equal(expected, LocalTacticalExplainer.IsTutorVoiceReplySourceAllowed(source, customConfigured));
    }

    // ---------------------------------------------------------------------
    // 2. Every explanation path keeps the grounded text intact
    // ---------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(TutorExplanationPaths))]
    public void SpireGptUpgrade_NeverOverwritesGroundedText(string surface, string path, TutorCritiqueContext ctx)
    {
        string grounded = GroundedTextFor(path, ctx);
        Assert.False(LocalTacticalExplainer.IsHollowBoilerplate(grounded), $"{surface}/{path} grounded text is hollow: '{grounded}'");

        var garbage = new TutorExplanation
        {
            Text = GarbledSpireGptOutput,
            Source = LocalTacticalExplainer.UpgradeSourceSpireGpt,
            IsAsyncUpgrade = true,
        };

        foreach (bool customConfigured in new[] { false, true })
        {
            Assert.False(LocalTacticalExplainer.IsTutorUpgradeAllowed(garbage, customConfigured));
            string shown = LocalTacticalExplainer.ComposeTutorExplanationWithUpgrade(grounded, garbage, customConfigured);
            Assert.Equal(grounded, shown);
            Assert.DoesNotContain("rook", shown, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [MemberData(nameof(TutorExplanationPaths))]
    public void AnyUpgrade_WithoutCustomVoiceUrl_LeavesGroundedTextUntouched(string surface, string path, TutorCritiqueContext ctx)
    {
        string grounded = GroundedTextFor(path, ctx);
        foreach (string src in new[]
        {
            LocalTacticalExplainer.UpgradeSourceCustomLlm,
            LocalTacticalExplainer.UpgradeSourceSpireScribe,
            LocalTacticalExplainer.UpgradeSourceSpireScribeLlm,
            "SomeFutureBackend",
        })
        {
            var upgrade = new TutorExplanation { Text = DistinctCustomCoachNote, Source = src, IsAsyncUpgrade = true };
            Assert.False(LocalTacticalExplainer.IsTutorUpgradeAllowed(upgrade, customVoiceUrlConfigured: false), $"{surface}/{path}/{src}");
            Assert.Equal(grounded, LocalTacticalExplainer.ComposeTutorExplanationWithUpgrade(grounded, upgrade, customVoiceUrlConfigured: false));
        }
    }

    [Theory]
    [MemberData(nameof(TutorExplanationPaths))]
    public void ConfiguredCustomLlm_OnlyAppendsBeneathGroundedText(string surface, string path, TutorCritiqueContext ctx)
    {
        string grounded = GroundedTextFor(path, ctx);
        var upgrade = new TutorExplanation
        {
            Text = DistinctCustomCoachNote,
            Source = LocalTacticalExplainer.UpgradeSourceCustomLlm,
            IsAsyncUpgrade = true,
        };

        string shown = LocalTacticalExplainer.ComposeTutorExplanationWithUpgrade(grounded, upgrade, customVoiceUrlConfigured: true);
        Assert.StartsWith(grounded, shown, StringComparison.Ordinal);
        Assert.Contains("💬 Coach:", shown, StringComparison.Ordinal);
        Assert.True(shown.Length > grounded.Length, $"{surface}/{path} expected an appended coach note");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("GM prefers Bash.")]
    public void ConfiguredCustomLlm_HollowOrEmptyReply_KeepsGroundedText(string hollow)
    {
        string grounded = LocalTacticalExplainer.ExplainDeepParagraph(FirstContext(activeHint: true));
        var upgrade = new TutorExplanation { Text = hollow, Source = LocalTacticalExplainer.UpgradeSourceCustomLlm, IsAsyncUpgrade = true };
        Assert.Equal(grounded, LocalTacticalExplainer.ComposeTutorExplanationWithUpgrade(grounded, upgrade, customVoiceUrlConfigured: true));
    }

    [Theory]
    [MemberData(nameof(TutorExplanationAndScaleTests.AllDecisionContexts), MemberType = typeof(TutorExplanationAndScaleTests))]
    public void GroundedDeepAndCritiqueText_RemainRichAndReadableOnEverySurface(
        string surface,
        TutorCritiqueContext ctx,
        string[] expectedDomainTokens)
    {
        var explainer = new LocalTacticalExplainer();

        TutorExplanation hint = explainer.ExplainInstant(WithActiveHint(ctx, true));
        Assert.Equal("SpireNet", hint.Source);
        Assert.False(hint.IsAsyncUpgrade);
        Assert.Equal(LocalTacticalExplainer.ExplainDeepParagraph(WithActiveHint(ctx, true)), hint.Text);
        Assert.True(LocalTacticalExplainer.CountSentences(hint.Text) >= 3, $"{surface} deep paragraph too short: '{hint.Text}'");
        AssertReadable(surface, hint.Text);
        int hits = expectedDomainTokens.Count(t => hint.Text.Contains(t, StringComparison.OrdinalIgnoreCase));
        Assert.True(hits >= 2, $"{surface} grounded deep paragraph should cite concrete facts (hits={hits}): '{hint.Text}'");

        TutorExplanation critique = explainer.ExplainInstant(WithActiveHint(ctx, false));
        Assert.Equal(LocalTacticalExplainer.ExplainCritiqueText(WithActiveHint(ctx, false)), critique.Text);
        Assert.False(LocalTacticalExplainer.IsHollowBoilerplate(critique.Text), $"{surface} critique hollow: '{critique.Text}'");
        AssertReadable(surface, critique.Text);
    }

    // ---------------------------------------------------------------------
    // 3. Structural guards on every production call site
    // ---------------------------------------------------------------------

    [Fact]
    public void Controller_EveryAsyncExplanationUpgrade_RoutesThroughSingleGatedHelper()
    {
        string src = ReadModSource("Tutor", "TutorWhatIfController.cs");

        Assert.Equal(1, Regex.Matches(src, @"\.TryUpgradeAsync\(ctx, cts\.Token\)").Count);
        string helper = ExtractMethodBody(src, "private void StartAsyncExplanationUpgrade(");
        Assert.StartsWith("if (!LocalTacticalExplainer.AreTutorAsyncUpgradesAllowed()) return;", helper.Trim(), StringComparison.Ordinal);
        Assert.Contains(".TryUpgradeAsync(ctx, cts.Token)", helper, StringComparison.Ordinal);

        foreach (string sig in new[] { "private void ShowHintWithAsyncUpgrade(", "private void ShowCritiqueWithAsyncUpgrade(" })
        {
            string body = ExtractMethodBody(src, sig);
            Assert.Contains("StartAsyncExplanationUpgrade(ctx, token);", body, StringComparison.Ordinal);
            Assert.DoesNotContain("Task.Run", body, StringComparison.Ordinal);
            Assert.DoesNotContain("TryUpgradeAsync", body, StringComparison.Ordinal);
        }

        string hover = ExtractMethodBody(src, "public Task<TutorExplanation?> TryUpgradeHoverAsync(");
        Assert.StartsWith("if (!LocalTacticalExplainer.AreTutorAsyncUpgradesAllowed())", hover.Trim(), StringComparison.Ordinal);
    }

    [Fact]
    public void Explainer_EveryVoiceCall_IsGatedAndSourceChecked()
    {
        string src = ReadModSource("Tutor", "LocalTacticalExplainer.cs");
        int generateCalls = Regex.Matches(src, @"voice\.GenerateAsync\(").Count;
        Assert.Equal(2, generateCalls);
        Assert.Equal(generateCalls, Regex.Matches(src, @"IsTutorVoiceReplySourceAllowed\(reply\.Source, customConfigured\)").Count);

        foreach (string sig in new[]
        {
            "public async Task<TutorExplanation?> TryUpgradeAsync(",
            "public async Task<TutorExplanation?> TryUpgradeHoverAsync(",
        })
        {
            string body = ExtractMethodBody(src, sig);
            int gate = body.IndexOf("if (!ShouldAttemptTutorLlmUpgrade(customConfigured)) return null;", StringComparison.Ordinal);
            int voice = body.IndexOf("Entry.Voice", StringComparison.Ordinal);
            int warRoom = body.IndexOf("TryWarRoomUpgradeAsync", StringComparison.Ordinal);
            Assert.True(gate >= 0, $"{sig} missing ShouldAttemptTutorLlmUpgrade gate");
            Assert.True(voice > gate, $"{sig} touches Entry.Voice before the gate");
            Assert.True(warRoom > gate, $"{sig} reaches War Room before the gate");
        }
    }

    [Fact]
    public void Overlays_NeverReplaceGroundedTextWithRawUpgrade()
    {
        string whatIf = ReadModSource("Ui", "TutorWhatIfOverlay.cs");
        Assert.DoesNotContain("_whyLabel.Text = upgraded.Text", whatIf, StringComparison.Ordinal);
        string update = ExtractMethodBody(whatIf, "public void UpdateExplanationIfTokenMatches(");
        Assert.Contains("LocalTacticalExplainer.IsTutorUpgradeAllowed(", update, StringComparison.Ordinal);
        Assert.Contains("LocalTacticalExplainer.ComposeTutorExplanationWithUpgrade(", update, StringComparison.Ordinal);
        Assert.Contains("_groundedWhyText", update, StringComparison.Ordinal);

        string whisper = ReadModSource("Ui", "TutorWhisperOverlay.cs");
        Assert.Contains("private const bool EnableLlmHoverCoachNotes = false;", whisper, StringComparison.Ordinal);
        Assert.DoesNotContain("_bodyLabel.Text = rawCoachNote", whisper, StringComparison.Ordinal);
        Assert.DoesNotContain("_bodyLabel.Text = upgraded", whisper, StringComparison.Ordinal);
        string linger = ExtractMethodBody(whisper, "private void StartHoverLingerUpgrade(");
        Assert.Contains("LocalTacticalExplainer.IsTutorUpgradeAllowed(", linger, StringComparison.Ordinal);
    }

    [Fact]
    public void OnlyLocalTacticalExplainer_IssuesTutorModeVoiceRequests()
    {
        string srcRoot = FindModSrcDir();
        var offenders = Directory.EnumerateFiles(srcRoot, "*.cs", SearchOption.AllDirectories)
            .Where(p => Regex.IsMatch(File.ReadAllText(p), @"Mode\s*=\s*""TUTOR"""))
            .Select(p => Path.GetFileName(p))
            .ToList();
        Assert.Equal(new[] { "LocalTacticalExplainer.cs" }, offenders);
    }

    // ---------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------

    private static string GroundedTextFor(string path, TutorCritiqueContext ctx) => path switch
    {
        "GolfExplain" or "ActiveHintH" => new LocalTacticalExplainer().ExplainInstant(ctx).Text,
        "BlunderCritique" => new LocalTacticalExplainer().ExplainInstant(ctx).Text,
        "HoverUpgrade" => LocalTacticalExplainer.ExplainHover(ctx, HoverWhisperTier.Blunder),
        _ => throw new ArgumentOutOfRangeException(nameof(path), path, null),
    };

    private static TutorCritiqueContext FirstContext(bool activeHint) =>
        WithActiveHint((TutorCritiqueContext)TutorExplanationAndScaleTests.AllDecisionContexts().First()[1], activeHint);

    private static TutorCritiqueContext WithActiveHint(TutorCritiqueContext src, bool activeHint)
    {
        var copy = new TutorCritiqueContext();
        foreach (PropertyInfo p in typeof(TutorCritiqueContext).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (p.CanWrite) p.SetValue(copy, p.GetValue(src));
        }
        typeof(TutorCritiqueContext).GetProperty(nameof(TutorCritiqueContext.IsActiveHint))!.SetValue(copy, activeHint);
        return copy;
    }

    private static void AssertReadable(string surface, string text)
    {
        Assert.False(string.IsNullOrWhiteSpace(text));
        Assert.True(text.Length >= 60, $"{surface} text too short: '{text}'");
        Assert.DoesNotMatch(@"\b(\w{3,})\s+\1\b", text.ToLowerInvariant());
        foreach (string hallucination in new[] { "rook", "checkmate", "castling", "as an ai" })
        {
            Assert.DoesNotContain(hallucination, text, StringComparison.OrdinalIgnoreCase);
        }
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

    /// <summary>Returns the text between the method's opening brace and its matching closing brace.</summary>
    private static string ExtractMethodBody(string src, string signaturePrefix)
    {
        int sigIdx = src.IndexOf(signaturePrefix, StringComparison.Ordinal);
        Assert.True(sigIdx >= 0, $"Signature not found: {signaturePrefix}");
        int open = src.IndexOf('{', sigIdx);
        int depth = 0;
        for (int i = open; i < src.Length; i++)
        {
            if (src[i] == '{') depth++;
            else if (src[i] == '}' && --depth == 0) return src.Substring(open + 1, i - open - 1);
        }
        throw new InvalidOperationException($"Unbalanced braces after {signaturePrefix}");
    }
}
