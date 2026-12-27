using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace BotTheSpire.Tutor;

/// <summary>
/// Pure-C# (zero-Godot, zero-network) grounded Grandmaster explanation engine for Live Tutor.
/// Powers instant (&lt; 1 ms) 2-sentence Hover Whispers (<see cref="ExplainHover(TutorCritiqueContext, HoverWhisperTier)"/>),
/// Blunder Critiques (<see cref="ExplainCritiqueText"/>), and 3–5 sentence conversational Deep Breakdowns
/// (<see cref="ExplainDeepParagraph"/>) across all 8 STS2 decision surfaces.
/// </summary>
public sealed partial class LocalTacticalExplainer
{
    // =========================================================================
    //  Async LLM upgrade guard — Tutor explanations are NEVER overwritten by
    //  the local 135M SpireGPT, and nothing async runs without a Custom LLM URL.
    // =========================================================================

    /// <summary>
    /// Single kill switch for local <c>SpireGPT</c> on EVERY Tutor explanation surface
    /// (Golf <c>💡 [H]</c> / Live <c>Explain [H]</c> Active Hint, Blunder Critique, Map Route Coach,
    /// Hover Whisper coach notes). The shipped 135M <c>spiregpt-135m-q8_0-v11.sgpt</c> writes garbled
    /// Tutor prose, so it stays <c>false</c> until a genuinely strong Tutor model lands.
    /// Bot banter / canvas chat still use SpireGPT — this flag covers Tutor explanations only.
    /// </summary>
    public const bool EnableLocalSpireGptTutorExplanations = false;

    /// <summary><see cref="TutorExplanation.Source"/> tags produced by async upgrades.</summary>
    public const string UpgradeSourceSpireGpt = "SpireGPT";
    public const string UpgradeSourceCustomLlm = "Custom LLM";
    public const string UpgradeSourceSpireScribe = "SpireScribe";
    public const string UpgradeSourceSpireScribeLlm = "SpireScribe LLM";

    /// <summary>
    /// Instant grounded text every Tutor card opens with: <see cref="ExplainDeepParagraph"/> for
    /// Active Hints (Golf <c>💡 [H]</c> / Live <c>Explain [H]</c>), <see cref="ExplainCritiqueText"/> for
    /// Blunder Critiques / Route Coach.
    /// </summary>
    public TutorExplanation ExplainInstant(TutorCritiqueContext ctx)
    {
        string text = ctx.IsActiveHint
            ? ExplainDeepParagraph(ctx)
            : ExplainCritiqueText(ctx);

        return new TutorExplanation
        {
            Text = text,
            Source = "SpireNet",
            IsAsyncUpgrade = false,
        };
    }

    /// <summary><c>true</c> iff <paramref name="customVoiceUrl"/> is an absolute http(s) URL.</summary>
    public static bool IsCustomVoiceUrlConfigured(string? customVoiceUrl)
    {
        string url = (customVoiceUrl ?? "").Trim();
        if (url.Length == 0) return false;
        return Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }

    /// <summary>
    /// Whether ANY off-thread LLM upgrade may even be attempted for a Tutor explanation.
    /// With <see cref="EnableLocalSpireGptTutorExplanations"/> off, only an explicitly configured
    /// external Custom LLM URL opts in; an empty URL means zero async Tutor LLM calls.
    /// </summary>
    public static bool ShouldAttemptTutorLlmUpgrade(bool customVoiceUrlConfigured) =>
        EnableLocalSpireGptTutorExplanations || customVoiceUrlConfigured;

    /// <summary>
    /// Whether a raw <c>SpireVoiceReply.Source</c> (<c>"spiregpt"</c> / <c>"custom_llm"</c> / fallback)
    /// may feed a Tutor explanation. Rejects local SpireGPT even when it arrives as the offline
    /// fallback behind a configured Custom LLM URL.
    /// </summary>
    public static bool IsTutorVoiceReplySourceAllowed(string? voiceReplySource, bool customVoiceUrlConfigured)
    {
        if (string.Equals(voiceReplySource, "spiregpt", StringComparison.OrdinalIgnoreCase))
        {
            return EnableLocalSpireGptTutorExplanations;
        }
        if (string.Equals(voiceReplySource, "custom_llm", StringComparison.OrdinalIgnoreCase))
        {
            return customVoiceUrlConfigured;
        }
        return false;
    }

    /// <summary>
    /// UI-layer defense: whether an async <paramref name="upgrade"/> may be shown on a Tutor card at all.
    /// Anything tagged SpireGPT is refused while <see cref="EnableLocalSpireGptTutorExplanations"/> is off;
    /// every other async source requires an explicitly configured Custom LLM URL.
    /// </summary>
    public static bool IsTutorUpgradeAllowed(TutorExplanation upgrade, bool customVoiceUrlConfigured)
    {
        if (string.IsNullOrWhiteSpace(upgrade.Text)) return false;
        string src = upgrade.Source ?? "";
        if (src.Contains("spiregpt", StringComparison.OrdinalIgnoreCase))
        {
            return EnableLocalSpireGptTutorExplanations;
        }
        return customVoiceUrlConfigured;
    }

    /// <summary>
    /// Composes the text a Tutor card shows after an async upgrade arrives. The grounded
    /// <see cref="ExplainDeepParagraph"/> / <see cref="ExplainCritiqueText"/> body is ALWAYS kept verbatim
    /// at the top; an allowed upgrade is only appended underneath as a <c>💬 Coach:</c> note
    /// (see <see cref="FormatStackedCoachNote"/>). Returns <paramref name="groundedText"/> unchanged when
    /// the upgrade is disallowed, hollow, or a near-duplicate.
    /// </summary>
    public static string ComposeTutorExplanationWithUpgrade(
        string? groundedText,
        TutorExplanation upgrade,
        bool customVoiceUrlConfigured)
    {
        string grounded = groundedText ?? "";
        if (string.IsNullOrWhiteSpace(grounded)) return grounded;
        if (!IsTutorUpgradeAllowed(upgrade, customVoiceUrlConfigured)) return grounded;
        string? note = FormatStackedCoachNote(grounded, upgrade.Text);
        return string.IsNullOrEmpty(note) ? grounded : grounded + "\n\n" + note;
    }

    /// <summary>
    /// Infers the <see cref="HoverWhisperTier"/> from <paramref name="ctx"/> and returns a rich
    /// 2-sentence instant Hover Whisper explanation.
    /// </summary>
    public static string ExplainHover(TutorCritiqueContext ctx)
    {
        HoverWhisperTier tier = InferHoverTier(ctx);
        return ExplainHover(ctx, tier);
    }

    /// <summary>
    /// Instant (&lt; 1 ms) 2-sentence Hover Whisper explaining WHY the hovered choice is strong,
    /// close, or weak compared to Grandmaster's #1 pick using concrete game state and mechanical tradeoffs.
    /// Never emits hollow boilerplate.
    /// </summary>
    public static string ExplainHover(TutorCritiqueContext ctx, HoverWhisperTier tier)
    {
        if (ctx == null) return "SpireNet is evaluating the active board state to compare your available lines.";

        return ctx.Kind switch
        {
            TutorDecisionKind.CombatPlayCard => ExplainHoverCombatPlayCard(ctx, tier),
            TutorDecisionKind.CombatEndTurn => ExplainHoverCombatEndTurn(ctx, tier),
            TutorDecisionKind.CardReward => ExplainHoverCardReward(ctx, tier),
            TutorDecisionKind.RestSite => ExplainHoverRestSite(ctx, tier),
            TutorDecisionKind.Event => ExplainHoverEvent(ctx, tier),
            TutorDecisionKind.Map => ExplainHoverMap(ctx, tier),
            TutorDecisionKind.Shop => ExplainHoverShop(ctx, tier),
            TutorDecisionKind.Relic => ExplainHoverRelic(ctx, tier),
            TutorDecisionKind.CardSelect => ExplainHoverCardSelect(ctx, tier),
            TutorDecisionKind.Bundle => ExplainHoverBundle(ctx, tier),
            _ => ExplainHoverCombatPlayCard(ctx, tier),
        };
    }

    /// <summary>
    /// Instant (&lt; 1 ms) 3–5 sentence "Grandmaster friend over your shoulder" Deep Breakdown paragraph
    /// for <c>[?]</c> / <c>H</c> across all 8 STS2 decision surfaces. Grounded in SpireNet's top-3
    /// probabilities, calibrated win rate, exact board state, comparison vs runner-up or hovered choice,
    /// and a macro takeaway for the upcoming floors / Act.
    /// </summary>
    public static string ExplainDeepParagraph(TutorCritiqueContext ctx)
    {
        if (ctx == null) return "SpireNet is warming up on the current screen. Press H again in a moment for the full breakdown.";

        return ctx.Kind switch
        {
            TutorDecisionKind.CombatPlayCard => ExplainDeepCombat(ctx),
            TutorDecisionKind.CombatEndTurn => ExplainDeepCombat(ctx),
            TutorDecisionKind.CardReward => ExplainDeepCardReward(ctx),
            TutorDecisionKind.RestSite => ExplainDeepRestSite(ctx),
            TutorDecisionKind.Event => ExplainDeepEvent(ctx),
            TutorDecisionKind.Map => ExplainDeepMap(ctx),
            TutorDecisionKind.Shop => ExplainDeepShop(ctx),
            TutorDecisionKind.Relic => ExplainDeepRelic(ctx),
            TutorDecisionKind.CardSelect => ExplainDeepCardSelect(ctx),
            TutorDecisionKind.Bundle => ExplainDeepBundle(ctx),
            _ => ExplainDeepCombat(ctx),
        };
    }

    /// <summary>
    /// Crisp, grounded blunder critique shown inside the What-If Tutor modal when intercepting a suboptimal move.
    /// </summary>
    public static string ExplainCritiqueText(TutorCritiqueContext ctx)
    {
        if (ctx == null) return "Grandmaster found a stronger line on this turn.";
        if (ctx.IsActiveHint) return ExplainDeepParagraph(ctx);

        // Drawn-route map coach keeps its specialized multi-floor route warnings
        if (ctx.Kind == TutorDecisionKind.Map && ctx.IsDrawnRouteCoach)
        {
            return ExplainDrawnRouteMap(ctx);
        }

        // Reuse the rich 2-sentence Blunder reasoning so critiques NEVER fall back to hollow text
        return ExplainHover(ctx, HoverWhisperTier.Blunder);
    }

    /// <summary>
    /// Permanent semantic quality validator: returns <c>true</c> if <paramref name="text"/> is empty,
    /// too short, or hollow boilerplate (e.g., "GM prefers X over Y." / "GM doesn't like this") lacking
    /// concrete mechanical or macro reasoning.
    /// </summary>
    public static bool IsHollowBoilerplate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;
        string s = text.Trim();
        if (s.Length < 40) return true;

        string low = s.ToLowerInvariant();
        if (low.Contains("gm doesn't like this", StringComparison.Ordinal)
            || low.Contains("gm dislikes this", StringComparison.Ordinal))
        {
            return true;
        }

        // Detect single-clause hollow stubs like "GM strongly prefers X over Y." or "X is SpireNet's top line here."
        int sentenceCount = CountSentences(s);
        bool hasHollowStem = low.StartsWith("gm prefers ", StringComparison.Ordinal)
            || low.StartsWith("gm strongly prefers ", StringComparison.Ordinal)
            || low.StartsWith("grandmaster prefers ", StringComparison.Ordinal)
            || low.StartsWith("grandmaster strongly prefers ", StringComparison.Ordinal)
            || low.EndsWith("is spirenet's top line here.", StringComparison.Ordinal)
            || low.EndsWith("is spirenet's top pick.", StringComparison.Ordinal)
            || low.EndsWith("is grandmaster's top pick here.", StringComparison.Ordinal)
            || (low.Contains(" is solid too (gm slightly prefers ", StringComparison.Ordinal) && sentenceCount < 2);

        if (hasHollowStem && sentenceCount < 2)
        {
            bool hasConcreteReason = low.Contains("because", StringComparison.Ordinal)
                || low.Contains("vulnerable", StringComparison.Ordinal)
                || low.Contains("weak", StringComparison.Ordinal)
                || low.Contains("block", StringComparison.Ordinal)
                || low.Contains("damage", StringComparison.Ordinal)
                || low.Contains("unblocked", StringComparison.Ordinal)
                || low.Contains("energy", StringComparison.Ordinal)
                || low.Contains("scaling", StringComparison.Ordinal)
                || low.Contains("tempo", StringComparison.Ordinal)
                || low.Contains("consistency", StringComparison.Ordinal)
                || low.Contains("hp", StringComparison.Ordinal)
                || low.Contains("gold", StringComparison.Ordinal)
                || low.Contains("deck", StringComparison.Ordinal)
                || low.Contains("relic", StringComparison.Ordinal)
                || low.Contains("curse", StringComparison.Ordinal)
                || low.Contains("upgrade", StringComparison.Ordinal)
                || low.Contains("elite", StringComparison.Ordinal)
                || low.Contains("campfire", StringComparison.Ordinal);
            if (!hasConcreteReason) return true;
        }

        return false;
    }

    public static int CountSentences(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        string s = text.Trim();
        int count = 0;
        for (int i = 0; i < s.Length; i++)
        {
            char ch = s[i];
            if ((ch == '.' || ch == '!' || ch == '?') && (i + 1 >= s.Length || char.IsWhiteSpace(s[i + 1])))
            {
                // Ignore decimals like "62.4%" or "1.5"
                if (ch == '.' && i > 0 && char.IsDigit(s[i - 1]) && i + 1 < s.Length && char.IsDigit(s[i + 1]))
                {
                    continue;
                }
                count++;
            }
        }
        return count == 0 && s.Length > 0 ? 1 : count;
    }

    public static string CompactToTwoSentences(string raw, int maxLen) =>
        CompactSentences(raw, maxSentences: 2, maxLen: maxLen);

    public static string CompactToParagraph(string raw, int maxLen) =>
        CompactSentences(raw, maxSentences: 5, maxLen: maxLen);

    private static readonly string[] StackedCoachPrefixes =
    {
        "coach's note:",
        "coach note:",
        "coach tip:",
        "coaching note:",
        "coach:",
        "grandmaster note:",
        "grandmaster:",
        "gm note:",
        "gm tip:",
        "gm:",
        "spiregpt:",
        "spirescribe:",
        "spirenet:",
        "tutor:",
        "assistant:",
        "tip:",
        "note:",
        "extra:",
        "update:",
    };

    private static readonly HashSet<string> DedupStopWords = new HashSet<string>(StringComparer.Ordinal)
    {
        "the", "and", "for", "with", "this", "that", "your", "you", "are", "from",
        "into", "over", "here", "can", "will", "not", "but", "all", "has", "have",
        "its", "our", "was", "were", "been", "more", "than", "when", "what", "they",
        "them", "then", "just", "also", "only", "very", "onto", "about", "there",
        "their", "would", "could", "should", "still", "even", "much", "well",
    };

    /// <summary>
    /// Cleans and validates an async LLM / SpireGPT coaching note to stack cleanly beneath the instant
    /// grounded <see cref="ExplainHover(TutorCritiqueContext, HoverWhisperTier)"/> body without replacing it.
    /// Strips redundant speaker prefixes and markdown emphasis, rejects empty/hollow boilerplate, and
    /// rejects exact or near-duplicate paraphrases of <paramref name="groundedBody"/>.
    /// Returns <c>"💬 Coach: &lt;cleaned&gt;"</c> when valid, or <c>null</c> to keep only the grounded read.
    /// </summary>
    public static string? FormatStackedCoachNote(string? groundedBody, string? rawCoachNote)
    {
        if (string.IsNullOrWhiteSpace(rawCoachNote)) return null;

        string cleaned = rawCoachNote
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Replace('\t', ' ')
            .Replace("**", "", StringComparison.Ordinal)
            .Trim();

        while (cleaned.Contains("  ", StringComparison.Ordinal))
        {
            cleaned = cleaned.Replace("  ", " ", StringComparison.Ordinal);
        }

        cleaned = StripOuterQuotes(cleaned);

        for (int pass = 0; pass < 6 && cleaned.Length > 0; pass++)
        {
            string before = cleaned;
            cleaned = TrimLeadingCoachDecorators(cleaned);

            foreach (string prefix in StackedCoachPrefixes)
            {
                if (cleaned.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    cleaned = cleaned.Substring(prefix.Length).Trim();
                    cleaned = TrimLeadingCoachDecorators(cleaned);
                    break;
                }
            }

            cleaned = StripOuterQuotes(cleaned);
            if (string.Equals(cleaned, before, StringComparison.Ordinal))
            {
                break;
            }
        }

        if (string.IsNullOrWhiteSpace(cleaned)) return null;

        cleaned = CompactToTwoSentences(cleaned, maxLen: 220);
        if (cleaned.Length > 0 && char.IsLower(cleaned[0]))
        {
            cleaned = char.ToUpperInvariant(cleaned[0]) + cleaned.Substring(1);
        }

        if (IsHollowBoilerplate(cleaned)) return null;

        string low = cleaned.ToLowerInvariant();
        if (low.Contains("as an ai", StringComparison.Ordinal)
            || low.Contains("nothing else to add", StringComparison.Ordinal)
            || low.Contains("nothing to add", StringComparison.Ordinal)
            || low.Contains("no additional", StringComparison.Ordinal)
            || low.Contains("no further comment", StringComparison.Ordinal)
            || low.Contains("same as above", StringComparison.Ordinal))
        {
            return null;
        }

        if (IsNearDuplicateOfGroundedBody(groundedBody, cleaned))
        {
            return null;
        }

        return "💬 Coach: " + cleaned;
    }

    private static string StripOuterQuotes(string s)
    {
        s = s.Trim();
        while (s.Length >= 2)
        {
            char first = s[0];
            char last = s[s.Length - 1];
            bool matchingQuote = (first == '"' && last == '"')
                || (first == '\'' && last == '\'')
                || (first == '“' && last == '”')
                || (first == '*' && last == '*');
            if (!matchingQuote) break;
            s = s.Substring(1, s.Length - 2).Trim();
        }
        return s;
    }

    private static string TrimLeadingCoachDecorators(string s)
    {
        s = s.TrimStart();
        bool changed = true;
        while (changed && s.Length > 0)
        {
            changed = false;
            if (s.StartsWith("💬", StringComparison.Ordinal)
                || s.StartsWith("🎓", StringComparison.Ordinal))
            {
                s = s.Substring(2).TrimStart();
                changed = true;
            }
            else if (s[0] == '★' || s[0] == '•' || s[0] == '-' || s[0] == '—' || s[0] == '–'
                || s[0] == ':' || s[0] == '|' || s[0] == '*')
            {
                s = s.Substring(1).TrimStart();
                changed = true;
            }
        }
        return s;
    }

    private static bool IsNearDuplicateOfGroundedBody(string? groundedBody, string coachNote)
    {
        if (string.IsNullOrWhiteSpace(groundedBody)) return false;

        string normGround = NormalizeForDuplicateCheck(groundedBody);
        string normCoach = NormalizeForDuplicateCheck(coachNote);
        if (normGround.Length == 0 || normCoach.Length == 0) return false;

        if (string.Equals(normGround, normCoach, StringComparison.Ordinal))
        {
            return true;
        }

        if ((normGround.Contains(normCoach, StringComparison.Ordinal) && normCoach.Length >= 24)
            || (normCoach.Contains(normGround, StringComparison.Ordinal) && normGround.Length >= 24))
        {
            return true;
        }

        HashSet<string> groundTokens = ExtractContentTokens(groundedBody);
        HashSet<string> coachTokens = ExtractContentTokens(coachNote);
        if (groundTokens.Count == 0 || coachTokens.Count == 0) return false;

        int shared = 0;
        foreach (string token in coachTokens)
        {
            if (groundTokens.Contains(token)) shared++;
        }

        int union = groundTokens.Count + coachTokens.Count - shared;
        float jaccard = union > 0 ? (float)shared / union : 0f;
        float coachContainment = (float)shared / coachTokens.Count;

        if (jaccard >= 0.58f) return true;
        if (coachTokens.Count >= 4 && coachContainment >= 0.72f) return true;

        return false;
    }

    private static string NormalizeForDuplicateCheck(string text)
    {
        var sb = new StringBuilder(text.Length);
        bool prevSpace = true;
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
                prevSpace = false;
            }
            else if (!prevSpace)
            {
                sb.Append(' ');
                prevSpace = true;
            }
        }
        return sb.ToString().Trim();
    }

    private static HashSet<string> ExtractContentTokens(string text)
    {
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        var current = new StringBuilder(24);
        for (int i = 0; i <= text.Length; i++)
        {
            char ch = i < text.Length ? text[i] : ' ';
            if (char.IsLetterOrDigit(ch))
            {
                current.Append(char.ToLowerInvariant(ch));
            }
            else if (current.Length > 0)
            {
                string word = current.ToString();
                current.Clear();
                if (word.Length >= 3 && !DedupStopWords.Contains(word))
                {
                    tokens.Add(word);
                }
            }
        }
        return tokens;
    }

    private static string CompactSentences(string raw, int maxSentences, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string flat = raw.Replace('\r', ' ').Replace('\n', ' ').Trim();
        while (flat.Contains("  ", StringComparison.Ordinal))
        {
            flat = flat.Replace("  ", " ", StringComparison.Ordinal);
        }
        if (flat.Length <= maxLen) return flat;

        int cut = -1;
        int sentences = 0;
        int limit = Math.Min(flat.Length, maxLen);
        for (int i = 0; i < limit; i++)
        {
            char ch = flat[i];
            if ((ch == '.' || ch == '!' || ch == '?') && (i + 1 >= flat.Length || flat[i + 1] == ' '))
            {
                if (ch == '.' && i > 0 && char.IsDigit(flat[i - 1]) && i + 1 < flat.Length && char.IsDigit(flat[i + 1]))
                {
                    continue;
                }
                sentences++;
                cut = i + 1;
                if (sentences >= maxSentences) break;
            }
        }
        if (cut >= Math.Min(48, maxLen / 3)) return flat.Substring(0, cut).Trim();
        int sp = flat.LastIndexOf(' ', Math.Min(flat.Length - 1, maxLen - 1));
        return (sp > 40 ? flat.Substring(0, sp) : flat.Substring(0, maxLen - 1)).TrimEnd() + "…";
    }

    private static HoverWhisperTier InferHoverTier(TutorCritiqueContext ctx)
    {
        if (ctx.HumanActionRow >= 0 && ctx.HumanActionRow == ctx.GmActionRow)
        {
            return HoverWhisperTier.GmPick;
        }
        if (!string.IsNullOrWhiteSpace(ctx.HumanActionLabel)
            && string.Equals(ctx.HumanActionLabel, ctx.GmActionLabel, StringComparison.OrdinalIgnoreCase))
        {
            return HoverWhisperTier.GmPick;
        }
        if (ctx.HumanProb >= 0.14f || (ctx.HasLogitGap && ctx.LogitGap <= 1.35f) || (ctx.GmProb - ctx.HumanProb) <= 0.25f)
        {
            return HoverWhisperTier.CloseAlternative;
        }
        return HoverWhisperTier.Blunder;
    }

    // =========================================================================
    //  HOVER WHISPER (Instant < 1 ms, 2 Crisp Grounded Sentences — All 8 Surfaces)
    // =========================================================================

    private static string ExplainHoverCombatPlayCard(TutorCritiqueContext ctx, HoverWhisperTier tier)
    {
        string gm = SafeLabel(ctx.GmActionLabel, "Grandmaster's line");
        string hu = SafeLabel(ctx.HumanActionLabel, "this card");
        string gmCard = SafeLabel(ctx.GmCardTitle, gm);
        string huCard = SafeLabel(ctx.HumanCardTitle, hu);
        string hpStr = FormatHp(ctx);
        int gmPct = ToPct(ctx.GmProb, 1);
        int huPct = ToPct(ctx.HumanProb, 0);

        if (tier == HoverWhisperTier.GmPick)
        {
            if (ctx.GmCardAppliesVulnerable && !ctx.GmTargetHasVulnerable)
            {
                string tgt = !string.IsNullOrEmpty(ctx.GmTargetName) ? $" on {ctx.GmTargetName} ({ctx.GmTargetHp} HP)" : "";
                string coop = ctx.CoopAlliesWithAttacks > 0 ? " for your whole squad" : " for follow-up attacks";
                return $"{gmCard}{tgt} lands Vulnerable first, amplifying damage by +50%{coop}. Sequencing it before spending remaining energy ({ctx.PlayerEnergy}E) maximizes total turn output.";
            }
            if (ctx.GmCardAppliesWeak && ctx.IncomingDamage >= 6)
            {
                string coop = ctx.CoopAllyCount > 0 ? " across the squad" : "";
                return $"{gmCard} applies Weak to shave 25% off the {ctx.IncomingDamage} incoming damage{coop}. At {hpStr} with {ctx.PlayerBlock} Block, mitigating enemy hits beats raw chip damage here.";
            }
            if (ctx.GmCardGainsBlock && ctx.UnblockedIncomingDamage >= 6)
            {
                return $"You are facing {ctx.UnblockedIncomingDamage} unblocked incoming damage at {hpStr}. Playing {gmCard} protects crucial HP so you can stay aggressive on upcoming floors.";
            }
            if (ctx.GmCardIsPower)
            {
                return $"Getting {gmCard} into play on Round {Math.Max(1, ctx.RoundNumber)} compounds value on every remaining turn of this combat. With {ctx.PlayerEnergy}E available and {ctx.UnblockedIncomingDamage} unblocked incoming, investing in scaling now pays off fast.";
            }
            if (ctx.GmCardCost == 0)
            {
                return $"{gmCard} costs 0 energy, giving you free tempo and information before committing your {ctx.PlayerEnergy}E. Always squeeze free cards early while keeping full flexibility for the rest of your hand.";
            }
            if (ctx.GmIsPotion)
            {
                return ctx.UnblockedIncomingDamage > 0
                    ? $"With {ctx.UnblockedIncomingDamage} unblocked damage threatening you at {hpStr}, popping {gm} swings the fight cleanly. Spending a potion here saves far more HP than holding it for later."
                    : $"{gm} creates an immediate combat swing on Floor {Math.Max(1, ctx.Floor)} ({gmPct}% GM). Converting this potion now closes the fight faster and protects your HP pool.";
            }
            if (ctx.GmIsEndTurn)
            {
                return $"Ending turn cleanly is SpireNet's top move here ({gmPct}% GM) at {hpStr} with {ctx.PlayerBlock} Block. Remaining cards in hand either cost more HP/resources than they return or set up awkward triggers.";
            }
            if (!string.IsNullOrEmpty(ctx.GmTargetName))
            {
                string incNote = ctx.UnblockedIncomingDamage > 0
                    ? $"while managing {ctx.UnblockedIncomingDamage} unblocked incoming damage"
                    : "while keeping incoming damage fully covered";
                return $"{gmCard} into {ctx.GmTargetName} ({ctx.GmTargetHp} HP) gives the best damage-to-energy tempo with {ctx.PlayerEnergy}E left. It pushes the highest-priority threat off the board {incNote}.";
            }
            return $"{gm} delivers the strongest energy efficiency at {hpStr} with {ctx.PlayerEnergy}E and {ctx.PlayerBlock} Block ({gmPct}% GM). It sets up the cleanest line against {Math.Max(1, ctx.AliveEnemies)} active {(ctx.AliveEnemies == 1 ? "enemy" : "enemies")} this turn.";
        }

        if (tier == HoverWhisperTier.CloseAlternative)
        {
            if (ctx.GmCardGainsBlock && !ctx.HumanCardGainsBlock && ctx.UnblockedIncomingDamage > 0)
            {
                return $"{hu} ({huPct}%) pushes immediate tempo, which is playable at {hpStr}. Grandmaster leans slightly toward {gm} ({gmPct}%) to cover more of the {ctx.UnblockedIncomingDamage} unblocked incoming damage.";
            }
            if (ctx.HumanCardGainsBlock && !ctx.GmCardGainsBlock)
            {
                return $"{hu} ({huPct}%) plays safer to pad your {ctx.PlayerBlock} Block against {ctx.IncomingDamage} incoming damage. Grandmaster slightly favors {gm} ({gmPct}%) to accelerate the kill clock and save HP on later turns.";
            }
            return $"{hu} ({huPct}%) is a viable line with {ctx.PlayerEnergy}E left at {hpStr}. Grandmaster narrowly prefers {gm} ({gmPct}%) for slightly tighter energy sequencing and better follow-up turns.";
        }

        // Blunder / Weak line
        if (ctx.HumanCardIsAttack && ctx.GmCardAppliesVulnerable && !ctx.GmTargetHasVulnerable)
        {
            string coop = ctx.CoopAlliesWithAttacks > 0 ? " for your entire squad" : "";
            return $"Playing {huCard} before {gmCard} gives up +50% Vulnerable damage{coop} on this turn. Sequence {gmCard} first so every follow-up hit cashes in on the debuff.";
        }
        if (ctx.GmCardGainsBlock && !ctx.HumanCardGainsBlock && ctx.UnblockedIncomingDamage >= 6)
        {
            return $"You have {ctx.UnblockedIncomingDamage} unblocked damage incoming at {hpStr}, and {huCard} leaves your HP exposed. Grandmaster plays {gmCard} ({gmPct}%) first to absorb the hit before trading damage.";
        }
        if (ctx.GmCardAppliesWeak && ctx.IncomingDamage >= 8)
        {
            return $"Enemies are swinging for {ctx.IncomingDamage} this turn, and {huCard} doesn't blunt that burst. Grandmaster leads with {gmCard} ({gmPct}%) to apply Weak and protect your {hpStr}.";
        }
        if (!string.IsNullOrEmpty(ctx.HumanCardId)
            && string.Equals(ctx.HumanCardId, ctx.GmCardId, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrEmpty(ctx.GmTargetName)
            && !string.IsNullOrEmpty(ctx.HumanTargetName)
            && !string.Equals(ctx.GmTargetName, ctx.HumanTargetName, StringComparison.OrdinalIgnoreCase))
        {
            return $"Right card, wrong focus: targeting {ctx.HumanTargetName} ({ctx.HumanTargetHp} HP) lets the bigger threat stay active. Aim {gmCard} at {ctx.GmTargetName} ({ctx.GmTargetHp} HP) to cut incoming damage sooner.";
        }
        if (ctx.GmCardIsPower && !ctx.HumanCardGainsBlock)
        {
            return $"Spending energy on {huCard} delays your fight-winning scaling while {gmCard} sits in hand. Getting {gmCard} online now ({gmPct}% GM) compounds value across every turn left in this fight.";
        }
        if (ctx.GmCardCost == 0 && ctx.HumanCardCost > 0)
        {
            return $"Committing {ctx.HumanCardCost}E to {huCard} narrows your turn before taking the free value of 0-cost {gmCard}. Play {gmCard} first to unlock extra tempo and keep your {ctx.PlayerEnergy}E flexible.";
        }
        if (ctx.GmIsEndTurn)
        {
            return $"Playing {hu} here actually hurts your position compared to ending turn cleanly ({gmPct}% GM). With {ctx.PlayerBlock} Block at {hpStr}, saving your resources avoids unnecessary downside.";
        }
        return $"{hu} ({huPct}%) gives up meaningful turn value at {hpStr} with {ctx.PlayerEnergy}E available. Grandmaster favors {gm} ({gmPct}%) to convert your energy into stronger damage, defense, or scaling.";
    }

    private static string ExplainHoverCombatEndTurn(TutorCritiqueContext ctx, HoverWhisperTier tier)
    {
        string gm = SafeLabel(ctx.GmActionLabel, "your best playable card");
        string gmCard = SafeLabel(ctx.GmCardTitle, gm);
        string hpStr = FormatHp(ctx);
        int gmPct = ToPct(ctx.GmProb, 1);

        if (tier == HoverWhisperTier.GmPick)
        {
            return $"Ending turn now is SpireNet's top play ({gmPct}% GM) at {hpStr} with {ctx.PlayerBlock} Block. Remaining cards in hand are not worth their energy or downside, so pass cleanly and draw fresh.";
        }

        if (tier == HoverWhisperTier.CloseAlternative)
        {
            return $"Passing with {ctx.PlayerEnergy}E left is close here, since {gm} only adds marginal upside. Still, Grandmaster leans toward playing {gm} ({gmPct}%) before ending turn to squeeze free value.";
        }

        if (ctx.GmCardGainsBlock && ctx.UnblockedIncomingDamage > 0)
        {
            return $"Ending turn now eats {ctx.UnblockedIncomingDamage} unblocked damage ({ctx.IncomingDamage} incoming vs {ctx.PlayerBlock} Block) at {hpStr}. Play {gmCard} first to block the hit instead of taking avoidable chip damage.";
        }
        if (ctx.GmCardAppliesWeak && ctx.IncomingDamage > 0)
        {
            return $"Passing into {ctx.IncomingDamage} incoming damage leaves easy mitigation unused on the table. Play {gmCard} before ending turn to apply Weak and protect your {hpStr}.";
        }
        if (ctx.GmIsPotion)
        {
            return $"Ending turn leaves you taking {ctx.UnblockedIncomingDamage} unblocked damage at {hpStr}. Grandmaster uses {gm} ({gmPct}%) first to stabilize and prevent a heavy HP loss.";
        }
        string freeTag = ctx.GmCardCost == 0 ? $"0-cost {gmCard}" : $"{gmCard} with {ctx.PlayerEnergy}E unspent";
        return $"Don't end turn yet — you still have {freeTag} playable right now. Passing leaves free damage or setup behind at {hpStr} when {gm} ({gmPct}% GM) improves the fight immediately.";
    }

    private static string ExplainHoverCardReward(TutorCritiqueContext ctx, HoverWhisperTier tier)
    {
        string gm = SafeLabel(ctx.GmActionLabel, "Grandmaster's pick");
        string hu = SafeLabel(ctx.HumanActionLabel, "this option");
        int deck = Math.Max(1, ctx.DeckSize);
        int act = Math.Max(1, ctx.Act);
        int floor = Math.Max(1, ctx.Floor);
        int gmPct = ToPct(ctx.GmProb, 1);
        int huPct = ToPct(ctx.HumanProb, 0);
        string gmRarity = !string.IsNullOrWhiteSpace(ctx.GmCardRarity) ? $"{ctx.GmCardRarity} " : "";
        string huRarity = !string.IsNullOrWhiteSpace(ctx.HumanCardRarity) ? $"{ctx.HumanCardRarity} " : "";
        string gmType = !string.IsNullOrWhiteSpace(ctx.GmCardType) ? $"{ctx.GmCardType.ToLowerInvariant()} " : "";

        if (tier == HoverWhisperTier.GmPick)
        {
            if (ctx.GmIsSkip)
            {
                return $"Skipping is the disciplined Grandmaster call ({gmPct}% GM) for your {deck}-card deck on Act {act} Floor {floor}. Adding mediocre filler slows down redrawing your best cards in elite and boss fights.";
            }
            return $"{gm} ({gmRarity}{gmType}pick, {gmPct}% GM) adds real power to your {deck}-card deck on Act {act} Floor {floor}. It upgrades your average draw quality immediately and scales cleanly into upcoming elites.";
        }

        if (tier == HoverWhisperTier.CloseAlternative)
        {
            if (ctx.HumanIsSkip)
            {
                return $"Skipping ({huPct}%) keeps your {deck}-card deck tight and consistent, which is defensible on Floor {floor}. Grandmaster still leans toward drafting {gm} ({gmPct}%) because its ceiling outweighs the extra card.";
            }
            if (ctx.GmIsSkip)
            {
                return $"{hu} ({huPct}%) offers decent utility, so taking it isn't a disaster on Act {act} Floor {floor}. Grandmaster slightly favors skipping ({gmPct}%) to keep your {deck}-card deck leaner and faster.";
            }
            return $"{hu} ({huRarity}option, {huPct}%) is a respectable alternative for your {deck}-card deck. Grandmaster narrowly prefers {gm} ({gmPct}%) for stronger Act {act} tempo and cleaner late-game scaling.";
        }

        if (ctx.GmIsSkip)
        {
            return $"Drafting {hu} ({huPct}%) bloats your {deck}-card deck without solving Act {act}'s upcoming threats. Grandmaster skips here ({gmPct}%) to keep your draw cycle sharp and hit your key cards sooner.";
        }
        if (ctx.HumanIsSkip)
        {
            return $"Skipping passes up a high-impact {gmRarity}upgrade in {gm} ({gmPct}% GM) on Act {act} Floor {floor}. Your {deck}-card deck wants this spike in output to stay ahead of the Act {act} damage curve.";
        }
        return $"{hu} ({huPct}%) falls short of what your {deck}-card deck needs on Act {act} Floor {floor}. Grandmaster strongly drafts {gm} ({gmPct}%) for superior per-draw impact and better synergy into upcoming fights.";
    }

    private static string ExplainHoverRestSite(TutorCritiqueContext ctx, HoverWhisperTier tier)
    {
        string gm = SafeLabel(ctx.GmActionLabel, "Grandmaster's campfire pick");
        string hu = SafeLabel(ctx.HumanActionLabel, "this campfire option");
        string hpStr = FormatHp(ctx);
        float hpPct = ComputeHpPct(ctx);
        int gmPct = ToPct(ctx.GmProb, 1);
        int huPct = ToPct(ctx.HumanProb, 0);
        bool gmMend = IsRestOption(ctx.GmOptionId, ctx.GmActionLabel, "MEND");
        bool gmSmith = IsRestOption(ctx.GmOptionId, ctx.GmActionLabel, "SMITH");
        bool gmRest = IsRestOption(ctx.GmOptionId, ctx.GmActionLabel, "HEAL", "REST");
        bool huRest = IsRestOption(ctx.HumanOptionId, ctx.HumanActionLabel, "HEAL", "REST");
        bool huSmith = IsRestOption(ctx.HumanOptionId, ctx.HumanActionLabel, "SMITH");

        if (tier == HoverWhisperTier.GmPick)
        {
            if (gmMend && !string.IsNullOrEmpty(ctx.LowestAllyName))
            {
                return $"Mending {ctx.LowestAllyName} at {ctx.LowestAllyHpPct:0}% HP keeps your whole squad alive for the next encounter. Your own {hpStr} ({hpPct:0}%) is stable enough to invest this campfire in teammate survival.";
            }
            if (gmSmith)
            {
                return $"At {hpStr} ({hpPct:0}% HP), you have plenty of health cushion to Smith instead of resting. Upgrading a key card permanently boosts every fight for the rest of Act {Math.Max(1, ctx.Act)}.";
            }
            if (gmRest)
            {
                return $"Resting at {hpStr} ({hpPct:0}% HP) stabilizes your health buffer before the next combat or elite. Staying out of lethal range matters more than one upgrade when your HP is this low.";
            }
            return $"{gm} gives the highest long-term campfire value at {hpStr} ({hpPct:0}% HP, {gmPct}% GM). Taking this bonus on Floor {Math.Max(1, ctx.Floor)} pays dividends across the rest of the Act.";
        }

        if (tier == HoverWhisperTier.CloseAlternative)
        {
            if (huRest && gmSmith)
            {
                return $"Resting ({huPct}%) is the safer play at {hpStr} ({hpPct:0}% HP) if an elite or boss is right ahead. Grandmaster leans slightly toward Smith ({gmPct}%) to snowball permanent deck power instead.";
            }
            if (huSmith && gmRest)
            {
                return $"Smithing ({huPct}%) greedily pushes deck power, which can work if your upcoming fights are soft. Grandmaster leans toward Resting ({gmPct}%) at {hpStr} ({hpPct:0}% HP) to protect your run against bad draws.";
            }
            return $"{hu} ({huPct}%) is a reasonable campfire line at {hpStr} ({hpPct:0}% HP). Grandmaster narrowly prefers {gm} ({gmPct}%) for better risk-adjusted value over the next few floors.";
        }

        if (gmMend && !string.IsNullOrEmpty(ctx.LowestAllyName))
        {
            return $"Choosing {hu} leaves teammate {ctx.LowestAllyName} critically low at {ctx.LowestAllyHpPct:0}% HP. Grandmaster uses {gm} ({gmPct}%) to prevent a squad knockout on the next floor.";
        }
        if (huRest && gmSmith)
        {
            return $"Resting at {hpStr} ({hpPct:0}% HP) wastes most of the campfire when you aren't in lethal danger. Grandmaster takes Smith ({gmPct}%) to permanently upgrade your deck and end future fights faster.";
        }
        if (gmRest && !huRest)
        {
            return $"Skipping the heal at {hpStr} ({hpPct:0}% HP) leaves you vulnerable to a single bad draw in the next fight. Grandmaster prioritizes Resting ({gmPct}%) to rebuild a safe HP buffer before pushing greed.";
        }
        return $"{hu} ({huPct}%) gives up too much value at {hpStr} ({hpPct:0}% HP) on Floor {Math.Max(1, ctx.Floor)}. Grandmaster favors {gm} ({gmPct}%) to balance immediate survival and Act {Math.Max(1, ctx.Act)} scaling.";
    }

    private static string ExplainHoverEvent(TutorCritiqueContext ctx, HoverWhisperTier tier)
    {
        string gm = SafeLabel(ctx.GmActionLabel, "Grandmaster's pick");
        string hu = SafeLabel(ctx.HumanActionLabel, "this option");
        string hpStr = FormatHp(ctx);
        int gold = ctx.PlayerGold;
        int act = Math.Max(1, ctx.Act);
        int floor = Math.Max(1, ctx.Floor);
        int deck = Math.Max(1, ctx.DeckSize);
        int gmPct = ToPct(ctx.GmProb, 1);
        int huPct = ToPct(ctx.HumanProb, 0);
        string evName = ctx.IsNeowEvent ? "Neow's blessing" : SafeLabel(ctx.EventTitle, "this event");

        string gmRole = DescribeEventOptionEffect(gm, ctx.GmOptionDesc, ctx.IsNeowEvent, ctx.PlayerHp, ctx.PlayerMaxHp, gold, deck, act, floor);
        string huRole = DescribeEventOptionEffect(hu, ctx.HumanOptionDesc, ctx.IsNeowEvent, ctx.PlayerHp, ctx.PlayerMaxHp, gold, deck, act, floor);

        if (ctx.HumanWillKillPlayer && tier != HoverWhisperTier.GmPick)
        {
            return $"Warning: taking {hu} is immediately lethal at {hpStr}! Grandmaster takes {gm} ({gmPct}%) instead, which {gmRole}.";
        }

        if (tier == HoverWhisperTier.GmPick)
        {
            if (ctx.IsNeowEvent)
            {
                return $"For Neow's Act {act} opening ({hpStr}, {gold}g), {gm} ({gmPct}% GM) {gmRole}. That early spike snowballs into cleaner Act {act} elites and stronger floor-by-floor rewards.";
            }
            return $"In {evName} ({hpStr}, {gold}g, Floor {floor}), {gm} ({gmPct}% GM) {gmRole}. It gives the strongest risk-adjusted return for your current Act {act} build.";
        }

        if (tier == HoverWhisperTier.CloseAlternative)
        {
            if (ctx.IsNeowEvent)
            {
                return $"{hu} ({huPct}%) is a solid Neow opening because it {huRole}. Grandmaster edges toward {gm} ({gmPct}%) since it {gmRole} for slightly smoother Act {act} tempo.";
            }
            return $"In {evName} at {hpStr} ({gold}g), {hu} ({huPct}%) is competitive because it {huRole}. Grandmaster slightly favors {gm} ({gmPct}%), which {gmRole}.";
        }

        // Blunder / weak event line
        if (ctx.IsNeowEvent)
        {
            return $"{hu} ({huPct}%) lags behind for an Act {act} start because it {huRole}. Grandmaster takes {gm} ({gmPct}%) instead — it {gmRole} and sets up Act {act} elites far better.";
        }
        return $"In {evName} at {hpStr} ({gold}g), {hu} ({huPct}%) gives up too much value because it {huRole}. Grandmaster takes {gm} ({gmPct}%), which {gmRole}.";
    }

    private static string ExplainHoverMap(TutorCritiqueContext ctx, HoverWhisperTier tier)
    {
        string gm = SafeLabel(ctx.GmActionLabel, "Grandmaster's route");
        string hu = SafeLabel(ctx.HumanActionLabel, "this path");
        string hpStr = FormatHp(ctx);
        float hpPct = ComputeHpPct(ctx);
        int gold = ctx.PlayerGold;
        int act = Math.Max(1, ctx.Act);
        int gmPct = ToPct(ctx.GmProb, 1);
        int huPct = ToPct(ctx.HumanProb, 0);
        string gmPreview = !string.IsNullOrWhiteSpace(ctx.GmRouteSummary) ? $" ({ctx.GmRouteSummary})" : "";
        string huPreview = !string.IsNullOrWhiteSpace(ctx.HumanRouteSummary) ? $" ({ctx.HumanRouteSummary})" : "";

        bool huElite = ctx.HumanMapRoomType.Contains("Elite", StringComparison.OrdinalIgnoreCase);
        bool gmElite = ctx.GmMapRoomType.Contains("Elite", StringComparison.OrdinalIgnoreCase);
        bool gmShop = ctx.GmMapRoomType.Contains("Shop", StringComparison.OrdinalIgnoreCase);
        bool gmCampfire = ctx.GmMapRoomType.Contains("Campfire", StringComparison.OrdinalIgnoreCase);

        if (tier == HoverWhisperTier.GmPick)
        {
            if (gmCampfire && hpPct < 65f)
            {
                return $"Routing to {gm}{gmPreview} gives you a timely Campfire at {hpStr} ({hpPct:0}% HP). Rebuilding HP or landing a key Smith keeps your Act {act} climb safely on track.";
            }
            if (gmShop && gold >= 180)
            {
                return $"With {gold}g banked at {hpStr}, heading into {gm}{gmPreview} converts idle gold into immediate relics, removals, or cards. Spending before the next elite spikes your run power.";
            }
            if (gmElite && hpPct >= 65f)
            {
                return $"At {hpStr} ({hpPct:0}% HP), you are healthy enough to press {gm}{gmPreview} for an extra relic and higher rare-card odds. Early elite snowballing is the fastest path to beating the Act {act} boss.";
            }
            return $"{gm}{gmPreview} offers the best room mix for {hpStr} and {gold}g ({gmPct}% GM). It balances immediate floor rewards with safer options deeper into Act {act}.";
        }

        if (tier == HoverWhisperTier.CloseAlternative)
        {
            return $"{hu}{huPreview} ({huPct}%) is a playable branch at {hpStr} and {gold}g. Grandmaster leans slightly toward {gm}{gmPreview} ({gmPct}%) for cleaner upcoming room tempo and better Act {act} positioning.";
        }

        if (huElite && (hpPct < 55f || ctx.SquadAvgHpPct < 55f))
        {
            return $"Forcing {hu}{huPreview} at {hpStr} ({hpPct:0}% HP) risks a sudden wipe against a heavy elite pattern. Grandmaster routes to {gm}{gmPreview} ({gmPct}%) to stabilize before taking another big fight.";
        }
        if (gmShop && gold >= 200)
        {
            return $"Skipping the Shop while sitting on {gold}g leaves huge unspent power in your pocket. Grandmaster takes {gm}{gmPreview} ({gmPct}%) over {hu} to turn gold into deck consistency or relics now.";
        }
        if (gmCampfire && hpPct < 65f)
        {
            return $"Bypassing recovery at {hpStr} ({hpPct:0}% HP) puts unnecessary pressure on your next fights. Grandmaster routes to {gm}{gmPreview} ({gmPct}%) to heal or upgrade instead of taking {hu}.";
        }
        return $"{hu}{huPreview} ({huPct}%) leads into a weaker room sequence for your current {hpStr} and {gold}g. Grandmaster favors {gm}{gmPreview} ({gmPct}%) for stronger reward density and safer Act {act} flexibility.";
    }

    private static string ExplainHoverShop(TutorCritiqueContext ctx, HoverWhisperTier tier)
    {
        string gm = SafeLabel(ctx.GmActionLabel, "Grandmaster's buy");
        string hu = SafeLabel(ctx.HumanActionLabel, "this slot");
        string hpStr = FormatHp(ctx);
        float hpPct = ComputeHpPct(ctx);
        int gold = ctx.PlayerGold;
        int deck = Math.Max(1, ctx.DeckSize);
        int gmPct = ToPct(ctx.GmProb, 1);
        int huPct = ToPct(ctx.HumanProb, 0);
        string huCost = ctx.HumanItemCost > 0 ? $" ({ctx.HumanItemCost}g)" : "";
        string gmCost = ctx.GmItemCost > 0 ? $" ({ctx.GmItemCost}g)" : "";

        if (tier == HoverWhisperTier.GmPick)
        {
            if (ctx.GmIsSaveGold)
            {
                return $"Holding onto your {gold}g is the smartest Shop discipline here ({gmPct}% GM). None of the stocked slots beat saving for a premium relic or Card Removal at the next Merchant.";
            }
            if (string.Equals(ctx.GmItemCategory, "Card Removal", StringComparison.OrdinalIgnoreCase))
            {
                return $"Buying Card Removal{gmCost} out of {gold}g permanently strips a starter Strike or Defend from your {deck}-card deck. Tighter draws boost your win rate in every remaining fight of the run.";
            }
            if (string.Equals(ctx.GmItemCategory, "Relic", StringComparison.OrdinalIgnoreCase))
            {
                return $"{gm}{gmCost} is a permanent passive upgrade you can afford right now with {gold}g. Relics compound value across every single combat without adding deck bloat.";
            }
            if (string.Equals(ctx.GmItemCategory, "Potion", StringComparison.OrdinalIgnoreCase))
            {
                return $"{gm}{gmCost} buys cheap fight insurance at {hpStr} ({hpPct:0}% HP) while leaving {Math.Max(0, gold - ctx.GmItemCost)}g in reserve. One clutch potion easily saves 20+ HP in an elite or boss fight.";
            }
            return $"{gm}{gmCost} gives the highest power-per-gold return in this Shop with {gold}g available ({gmPct}% GM). It plugs a real gap in your {deck}-card deck without over-spending.";
        }

        if (tier == HoverWhisperTier.CloseAlternative)
        {
            if (ctx.GmIsSaveGold)
            {
                return $"{hu}{huCost} ({huPct}%) is tempting if you want immediate power now with {gold}g. Grandmaster slightly prefers saving gold ({gmPct}%) to keep flexibility for a stronger future Merchant.";
            }
            return $"{hu}{huCost} ({huPct}%) is a fair buy at {gold}g for your {deck}-card deck. Grandmaster leans toward {gm}{gmCost} ({gmPct}%) for slightly stronger gold efficiency over the rest of the Act.";
        }

        if (ctx.GmIsSaveGold)
        {
            return $"Spending on {hu}{huCost} drains your {gold}g on low-impact value for your {deck}-card deck. Grandmaster skips this slot ({gmPct}%) and banks gold for high-impact relics or Card Removals later.";
        }
        if (string.Equals(ctx.GmItemCategory, "Card Removal", StringComparison.OrdinalIgnoreCase))
        {
            return $"{hu}{huCost} adds lower-impact value than thinning your {deck}-card deck at {gold}g. Grandmaster prioritizes Card Removal{gmCost} ({gmPct}%) to draw your best cards every cycle.";
        }
        if (string.Equals(ctx.GmItemCategory, "Relic", StringComparison.OrdinalIgnoreCase))
        {
            return $"Buying {hu}{huCost} passes up permanent run-long value sitting right on the shelf. With {gold}g, Grandmaster invests in {gm}{gmCost} ({gmPct}%) for compounding relic power.";
        }
        return $"{hu}{huCost} ({huPct}%) gives poor gold efficiency out of your {gold}g budget. Grandmaster favors {gm}{gmCost} ({gmPct}%) for stronger immediate and long-term impact on your {deck}-card deck.";
    }

    private static string ExplainHoverRelic(TutorCritiqueContext ctx, HoverWhisperTier tier)
    {
        string gm = SafeLabel(ctx.GmActionLabel, "Grandmaster's relic");
        string hu = SafeLabel(ctx.HumanActionLabel, "this relic");
        int act = Math.Max(1, ctx.Act);
        int floor = Math.Max(1, ctx.Floor);
        int relics = Math.Max(0, ctx.RelicCount);
        int gmPct = ToPct(ctx.GmProb, 1);
        int huPct = ToPct(ctx.HumanProb, 0);
        string src = ctx.IsBossOrChooseRelic ? "relic draft" : "treasure chest";
        string gmRar = !string.IsNullOrWhiteSpace(ctx.GmRelicRarity) ? $" ({ctx.GmRelicRarity})" : "";
        string huRar = !string.IsNullOrWhiteSpace(ctx.HumanRelicRarity) ? $" ({ctx.HumanRelicRarity})" : "";
        string gmDesc = !string.IsNullOrWhiteSpace(ctx.GmRelicDesc) ? $" — {ctx.GmRelicDesc}" : "";
        string huDesc = !string.IsNullOrWhiteSpace(ctx.HumanRelicDesc) ? $" ({ctx.HumanRelicDesc})" : "";

        if (tier == HoverWhisperTier.GmPick)
        {
            return $"{gm}{gmRar} is SpireNet's strongest pick from this {src} ({gmPct}% GM, Floor {floor}){gmDesc}. Adding it to your {relics}-relic kit delivers the highest scaling across Act {act} and beyond.";
        }

        if (tier == HoverWhisperTier.CloseAlternative)
        {
            return $"{hu}{huRar}{huDesc} ({huPct}%) works well with your current {FormatHp(ctx)} and {relics} relics. Grandmaster narrowly favors {gm}{gmRar} ({gmPct}%) for slightly higher late-run consistency.";
        }

        return $"{hu}{huRar}{huDesc} ({huPct}%) gives noticeably weaker passive scaling from this {src} on Act {act} Floor {floor}. Grandmaster locks in {gm}{gmRar} ({gmPct}%){gmDesc} to power up every remaining fight.";
    }

    private static string ExplainHoverCardSelect(TutorCritiqueContext ctx, HoverWhisperTier tier)
    {
        string gm = SafeLabel(ctx.GmActionLabel, "Grandmaster's pick");
        string hu = SafeLabel(ctx.HumanActionLabel, "this card");
        string kind = SafeLabel(ctx.CardSelectKindName, "card selection");
        int deck = Math.Max(1, ctx.DeckSize);
        int gmPct = ToPct(ctx.GmProb, 1);
        int huPct = ToPct(ctx.HumanProb, 0);

        bool gmIsCancel = string.Equals(gm.Trim(), "Cancel", StringComparison.OrdinalIgnoreCase);

        if (tier == HoverWhisperTier.GmPick)
        {
            if (gmIsCancel)
                return $"Backing out ({gmPct}% GM) keeps your options open instead of locking in an awkward pick here. Consider taking a higher-impact line on the previous screen.";
            if (ctx.CardSelectIsUpgrade)
                return $"Upgrading {gm} ({gmPct}% GM) gives the biggest per-draw spike in your {deck}-card deck. Every time you draw this upgraded card, it saves energy or ends fights a turn sooner.";
            if (ctx.CardSelectIsRemoval)
                return $"Removing {gm} ({gmPct}% GM) cuts the weakest link from your {deck}-card deck. Thinning low-impact draws increases how often you hit your strongest combos every shuffle.";
            if (ctx.CardSelectIsDiscard)
                return $"Discarding {gm} ({gmPct}% GM) keeps your highest-impact plays live for the rest of this turn. Ditching the lowest-priority card protects both your energy curve and defense.";
            if (ctx.CardSelectIsEnchant)
                return $"Enchanting {gm} ({gmPct}% GM) maximizes repeatable synergy inside your {deck}-card deck. Putting the bonus on a high-frequency card compounds value all run.";
            if (ctx.CardSelectIsChooseACard && ctx.GmIsSkip)
                return $"Skipping this {kind} ({gmPct}% GM) protects your {deck}-card deck from clunky filler. Keeping your draw pile clean beats taking an awkward off-synergy card.";
            return $"Selecting {gm} ({gmPct}% GM) is the highest-EV choice for this {kind} in your {deck}-card deck. It fits your energy curve and scales cleanly into upcoming fights.";
        }

        if (tier == HoverWhisperTier.CloseAlternative)
        {
            if (gmIsCancel)
                return $"{hu} ({huPct}%) is close, though Grandmaster slightly prefers backing out ({gmPct}%) to keep better options open on the previous screen.";
            if (ctx.CardSelectIsUpgrade)
                return $"Upgrading {hu} ({huPct}%) is a solid runner-up for your {deck}-card deck. Grandmaster leans slightly toward upgrading {gm} ({gmPct}%) for higher impact across both hallway fights and bosses.";
            if (ctx.CardSelectIsRemoval)
                return $"Cutting {hu} ({huPct}%) also trims deck clutter nicely. Grandmaster edges toward removing {gm} ({gmPct}%) to optimize your attack-to-block balance in a {deck}-card deck.";
            if (ctx.CardSelectIsDiscard)
                return $"Discarding {hu} ({huPct}%) is a close call on this hand. Grandmaster slightly prefers discarding {gm} ({gmPct}%) to keep smoother energy spending this turn.";
            return $"Picking {hu} ({huPct}%) is a reasonable {kind} alternative for your {deck}-card deck. Grandmaster leans toward {gm} ({gmPct}%) for slightly stronger consistency.";
        }

        if (gmIsCancel)
            return $"Grandmaster prefers backing out ({gmPct}%) instead of committing to {hu} ({huPct}%) in this {kind} so you can take a stronger option.";
        if (ctx.CardSelectIsUpgrade)
            return $"Upgrading {hu} ({huPct}%) adds far less punch per shuffle than sharpening {gm} ({gmPct}%). Prioritize {gm} so your {deck}-card deck gets the strongest immediate power spike.";
        if (ctx.CardSelectIsRemoval)
            return $"Removing {hu} ({huPct}%) cuts a more useful card while leaving weaker filler in your {deck}-card deck. Grandmaster removes {gm} ({gmPct}%) instead to tighten your draw quality.";
        if (ctx.CardSelectIsDiscard)
            return $"Discarding {hu} ({huPct}%) throws away a key piece of this turn's line. Grandmaster pitches {gm} ({gmPct}%) instead so your best plays stay in hand.";
        if (ctx.CardSelectIsEnchant)
            return $"Enchanting {hu} ({huPct}%) leaves synergy on the table compared to {gm} ({gmPct}%). Put the enchant on {gm} so your {deck}-card deck triggers it reliably.";
        return $"{hu} ({huPct}%) leaves value behind in this {kind} for your {deck}-card deck. Grandmaster selects {gm} ({gmPct}%) for stronger synergy and cleaner upcoming turns.";
    }

    /// <summary>
    /// Formats a human-readable pack label like <c>Pack #1 (Pommel Strike, Shrug It Off, Inflame)</c>.
    /// Pure-C# helper shared by Live Tutor overlays, Hover Whisper, Deep Explain, and Golf verdicts.
    /// </summary>
    public static string FormatBundlePackLabel(int packIndexOneBased, IReadOnlyList<string>? cardTitles, int maxCardsShown = 4)
    {
        int packNum = Math.Max(1, packIndexOneBased);
        if (cardTitles == null || cardTitles.Count == 0)
        {
            return $"Pack #{packNum}";
        }

        int shown = Math.Min(cardTitles.Count, Math.Max(1, maxCardsShown));
        var names = new List<string>(shown);
        for (int i = 0; i < shown; i++)
        {
            string t = cardTitles[i]?.Trim() ?? "";
            if (!string.IsNullOrEmpty(t)) names.Add(t);
        }
        if (names.Count == 0) return $"Pack #{packNum}";
        string joined = string.Join(", ", names);
        if (cardTitles.Count > shown)
        {
            joined += $" +{cardTitles.Count - shown}";
        }
        return $"Pack #{packNum} ({joined})";
    }

    /// <summary>
    /// Formats a concise mechanical profile of a card bundle's Attack/Skill/Power mix and average cost,
    /// e.g. <c>2 Attacks, 1 Skill, 1.0 avg cost</c>.
    /// </summary>
    public static string FormatBundleCompositionProfile(int cardCount, int attacks, int skills, int powers, float avgCost)
    {
        var parts = new List<string>(4);
        if (attacks > 0) parts.Add(attacks == 1 ? "1 Attack" : $"{attacks} Attacks");
        if (skills > 0) parts.Add(skills == 1 ? "1 Skill" : $"{skills} Skills");
        if (powers > 0) parts.Add(powers == 1 ? "1 Power" : $"{powers} Powers");
        if (parts.Count == 0 && cardCount > 0)
        {
            parts.Add(cardCount == 1 ? "1 card" : $"{cardCount} cards");
        }
        if (cardCount > 0 && float.IsFinite(avgCost) && avgCost >= 0f)
        {
            parts.Add(string.Format(CultureInfo.InvariantCulture, "{0:0.0} avg cost", avgCost));
        }
        return parts.Count > 0 ? string.Join(", ", parts) : "mixed cards";
    }

    private static string DescribeBundleIdentity(
        string actionLabel,
        string cardsSummary,
        bool isSkip)
    {
        if (isSkip) return "Skip";
        string lbl = SafeLabel(actionLabel, "this pack");
        if (!string.IsNullOrWhiteSpace(cardsSummary)
            && !lbl.Contains(cardsSummary, StringComparison.OrdinalIgnoreCase))
        {
            return $"{lbl} ({cardsSummary})";
        }
        return lbl;
    }

    private static string DescribeBundleAdvantage(
        int act,
        int gmCards,
        int gmAtk,
        int gmSkl,
        int gmPwr,
        float gmAvgCost,
        int huCards,
        int huAtk,
        int huSkl,
        int huPwr,
        float huAvgCost,
        bool comparingToHuman)
    {
        if (comparingToHuman && gmCards > 0 && huCards > 0)
        {
            if (gmAvgCost + 0.35f <= huAvgCost)
            {
                return string.Format(
                    CultureInfo.InvariantCulture,
                    "keeps a leaner {0:0.0}-energy curve versus {1:0.0} avg cost so you avoid clunky dead hands",
                    gmAvgCost,
                    huAvgCost);
            }
            if (gmPwr > huPwr && gmAtk >= 1)
            {
                return "combines permanent Power scaling with immediate combat tempo instead of pure filler";
            }
            if (act <= 1 && gmAtk > huAtk)
            {
                return "packs stronger Act 1 frontloaded damage to beat early elites without bleeding HP";
            }
            if (gmSkl > huSkl && gmAtk >= 1)
            {
                return "balances Attack output with defensive Skill/Block utility so your turns stay flexible";
            }
            if (gmCards < huCards)
            {
                return $"adds fewer cards ({gmCards} vs {huCards}) to limit draw-pile bloat while still spiking power";
            }
        }

        if (gmPwr > 0 && gmAtk > 0 && gmSkl > 0)
        {
            return $"blends Attack tempo, Skill defense, and Power scaling ({FormatBundleCompositionProfile(gmCards, gmAtk, gmSkl, gmPwr, gmAvgCost)})";
        }
        if (act <= 1 && gmAtk >= 2)
        {
            return $"frontloads Act 1 damage ({FormatBundleCompositionProfile(gmCards, gmAtk, gmSkl, gmPwr, gmAvgCost)}) to snowball early hallways and elites";
        }
        if (gmPwr > 0)
        {
            return $"adds durable Power scaling ({FormatBundleCompositionProfile(gmCards, gmAtk, gmSkl, gmPwr, gmAvgCost)}) that pays off in longer elite and boss fights";
        }
        if (gmSkl >= 2 && gmAtk == 0)
        {
            return $"stabilizes your defensive cycle ({FormatBundleCompositionProfile(gmCards, gmAtk, gmSkl, gmPwr, gmAvgCost)}) to save HP across the Act";
        }
        return $"gives the cleanest mix of energy efficiency and deck synergy ({FormatBundleCompositionProfile(gmCards, gmAtk, gmSkl, gmPwr, gmAvgCost)})";
    }

    private static string ExplainHoverBundle(TutorCritiqueContext ctx, HoverWhisperTier tier)
    {
        string gmDesc = DescribeBundleIdentity(ctx.GmActionLabel, ctx.GmBundleCardsSummary, ctx.GmIsSkip);
        string huDesc = DescribeBundleIdentity(ctx.HumanActionLabel, ctx.HumanBundleCardsSummary, ctx.HumanIsSkip);
        int act = Math.Max(1, ctx.Act);
        int deck = Math.Max(1, ctx.DeckSize);
        int gmPct = ToPct(ctx.GmProb, 1);
        int huPct = ToPct(ctx.HumanProb, 0);

        string gmProfile = FormatBundleCompositionProfile(
            ctx.GmBundleCardCount, ctx.GmBundleAttacks, ctx.GmBundleSkills, ctx.GmBundlePowers, ctx.GmBundleAvgCost);
        string huProfile = FormatBundleCompositionProfile(
            ctx.HumanBundleCardCount, ctx.HumanBundleAttacks, ctx.HumanBundleSkills, ctx.HumanBundlePowers, ctx.HumanBundleAvgCost);
        string advantage = DescribeBundleAdvantage(
            act,
            ctx.GmBundleCardCount, ctx.GmBundleAttacks, ctx.GmBundleSkills, ctx.GmBundlePowers, ctx.GmBundleAvgCost,
            ctx.HumanBundleCardCount, ctx.HumanBundleAttacks, ctx.HumanBundleSkills, ctx.HumanBundlePowers, ctx.HumanBundleAvgCost,
            comparingToHuman: !ctx.GmIsSkip && !ctx.HumanIsSkip);

        if (tier == HoverWhisperTier.GmPick)
        {
            if (ctx.GmIsSkip)
            {
                return $"Skipping all card packs ({gmPct}% GM) protects your {deck}-card deck from multi-card bloat at {FormatHp(ctx)}. Keeping draw consistency high outperforms diluting your deck with awkward bundles.";
            }
            return $"{gmDesc} is SpireNet's #1 bundle ({gmPct}% GM) for your {deck}-card Act {act} deck. Its {gmProfile} {advantage}.";
        }

        if (tier == HoverWhisperTier.CloseAlternative)
        {
            if (ctx.HumanIsSkip)
            {
                return $"Skipping ({huPct}%) keeps your {deck}-card deck lean and avoids bloat, though it passes up free Act {act} power. Grandmaster leans slightly toward {gmDesc} ({gmPct}%) because it {advantage}.";
            }
            if (ctx.GmIsSkip)
            {
                return $"{huDesc} ({huPct}%, {huProfile}) offers playable cards for your {deck}-card deck. Grandmaster narrowly prefers Skip ({gmPct}%) to avoid adding extra draw clutter.";
            }
            return $"{huDesc} ({huPct}%, {huProfile}) is a reasonable alternative for Act {act}. Grandmaster slightly favors {gmDesc} ({gmPct}%) because it {advantage}.";
        }

        if (ctx.HumanIsSkip)
        {
            return $"Skipping here ({huPct}%) walks away from a major Act {act} power spike for your {deck}-card deck. Grandmaster locks in {gmDesc} ({gmPct}%) because it {advantage}.";
        }
        if (ctx.GmIsSkip)
        {
            return $"Taking {huDesc} ({huPct}%, {huProfile}) bloats your {deck}-card deck with lower-value draws every shuffle. Grandmaster skips ({gmPct}%) to keep your strongest cards cycling cleanly.";
        }
        return $"{huDesc} ({huPct}%, {huProfile}) brings weaker synergy and draw consistency into your {deck}-card deck. Grandmaster prefers {gmDesc} ({gmPct}%) because it {advantage}.";
    }

    // =========================================================================
    //  DEEP PARAGRAPH BREAKDOWN ([?] / H Key — 3–5 Grounded Sentences, All 8 Surfaces)
    // =========================================================================

    private static string ExplainDeepCombat(TutorCritiqueContext ctx)
    {
        string gm = SafeLabel(ctx.GmActionLabel, "Grandmaster's top move");
        string gmCard = SafeLabel(ctx.GmCardTitle, gm);
        string alt = ctx.HumanActionLabel;
        bool hasAlt = !string.IsNullOrWhiteSpace(alt) && !string.Equals(alt, gm, StringComparison.OrdinalIgnoreCase);
        int gmPct = ToPct(ctx.GmProb, 1);
        int altPct = ToPct(ctx.HumanProb, 0);
        int act = Math.Max(1, ctx.Act);
        int floor = Math.Max(1, ctx.Floor);
        int round = Math.Max(1, ctx.RoundNumber);

        StringBuilder sb = new StringBuilder(380);

        // 1. Immediate situation
        string incText = ctx.IncomingDamage > 0
            ? $"facing {ctx.IncomingDamage} incoming damage ({ctx.UnblockedIncomingDamage} unblocked)"
            : "with no incoming damage threatening you";
        sb.Append($"On Act {act} Floor {floor} (Turn {round}), you're sitting at {FormatHp(ctx)} with {ctx.PlayerBlock} Block and {ctx.PlayerEnergy} energy, {incText}");
        if (ctx.CalibratedPwin >= 0f && ctx.CalibratedPwin <= 1f)
        {
            sb.Append($" (calibrated run win rate {(int)MathF.Round(ctx.CalibratedPwin * 100f)}%)");
        }
        sb.Append(". ");

        // 2. Why #1 GM pick wins
        if (ctx.GmCardAppliesVulnerable && !ctx.GmTargetHasVulnerable)
        {
            string tgt = !string.IsNullOrEmpty(ctx.GmTargetName) ? $" on {ctx.GmTargetName} ({ctx.GmTargetHp} HP)" : "";
            sb.Append($"SpireNet's #1 move is {gm} ({gmPct}%): landing Vulnerable{tgt} first amplifies every follow-up attack by +50% and unlocks much cleaner lethal lines. ");
        }
        else if (ctx.GmCardAppliesWeak && ctx.IncomingDamage >= 6)
        {
            sb.Append($"SpireNet's #1 move is {gm} ({gmPct}%): applying Weak immediately cuts 25% off the {ctx.IncomingDamage} incoming attack damage, protecting your HP far more efficiently than raw Block alone. ");
        }
        else if (ctx.GmCardGainsBlock && ctx.UnblockedIncomingDamage >= 6)
        {
            sb.Append($"SpireNet's #1 move is {gm} ({gmPct}%): absorbing part of the {ctx.UnblockedIncomingDamage} unblocked damage right now preserves precious HP so you don't bleed out before the Act {act} boss. ");
        }
        else if (ctx.GmCardIsPower)
        {
            sb.Append($"SpireNet's #1 move is {gm} ({gmPct}%): getting {gmCard} into play on Turn {round} compounds scaling across every remaining turn of this encounter. ");
        }
        else if (ctx.GmCardCost == 0)
        {
            sb.Append($"SpireNet's #1 move is {gm} ({gmPct}%): playing a 0-cost card first gives free tempo and extra information before committing your {ctx.PlayerEnergy} energy. ");
        }
        else if (ctx.GmIsEndTurn)
        {
            sb.Append($"SpireNet's #1 move is End Turn ({gmPct}%): remaining cards in hand cost more in HP, draw disruption, or enemy triggers than they return. ");
        }
        else if (ctx.GmIsPotion)
        {
            sb.Append($"SpireNet's #1 move is {gm} ({gmPct}%): burning a potion here swings tempo immediately and avoids a costly HP bleed on Floor {floor}. ");
        }
        else
        {
            string tgtPart = !string.IsNullOrEmpty(ctx.GmTargetName) ? $" into {ctx.GmTargetName} ({ctx.GmTargetHp} HP)" : "";
            sb.Append($"SpireNet's #1 move is {gm} ({gmPct}%): it gives the strongest damage-to-energy efficiency{tgtPart} and accelerates ending the fight cleanly. ");
        }

        // 3. Comparison vs #2 runner-up or hovered choice (+ #3 if available)
        if (hasAlt)
        {
            string vsLabel = ctx.IsHoverComparison ? $"your hovered line ({alt}, {altPct}%)" : $"runner-up {alt} ({altPct}%)";
            string dropPart = FormatDeltaPwinClause(ctx);
            bool close = (ctx.GmProb - ctx.HumanProb) <= 0.18f;
            if (close)
            {
                sb.Append($"Compared to {vsLabel}{dropPart}, this is a close call — {alt} is totally defensible, though {gm} edges ahead on sequencing and next-turn flexibility");
            }
            else
            {
                sb.Append($"Compared to {vsLabel}{dropPart}, {alt} gives up noticeable tempo or leaves extra HP exposed while {gm} converts your {ctx.PlayerEnergy}E more cleanly");
            }
            AppendThirdOptionClause(sb, ctx);
            sb.Append(". ");
        }

        // 4. Macro takeaway
        if (ctx.UnblockedIncomingDamage >= 10)
        {
            sb.Append($"Macro takeaway: protecting HP in hallway and elite fights lets you Smith at upcoming Campfires instead of spending them on emergency Rests.");
        }
        else
        {
            sb.Append($"Macro takeaway: front-loading debuffs, powers, and clean focus fire shortens Act {act} combats by a full turn and preserves your HP for elites.");
        }

        return sb.ToString().Trim();
    }

    private static string ExplainDeepCardReward(TutorCritiqueContext ctx)
    {
        string gm = SafeLabel(ctx.GmActionLabel, "Grandmaster's pick");
        string alt = ctx.HumanActionLabel;
        bool hasAlt = !string.IsNullOrWhiteSpace(alt) && !string.Equals(alt, gm, StringComparison.OrdinalIgnoreCase);
        int gmPct = ToPct(ctx.GmProb, 1);
        int altPct = ToPct(ctx.HumanProb, 0);
        int act = Math.Max(1, ctx.Act);
        int floor = Math.Max(1, ctx.Floor);
        int deck = Math.Max(1, ctx.DeckSize);
        string gmRar = !string.IsNullOrWhiteSpace(ctx.GmCardRarity) ? $" ({ctx.GmCardRarity})" : "";

        StringBuilder sb = new StringBuilder(380);
        sb.Append($"On Act {act} Floor {floor}, your deck currently sits at {deck} cards");
        if (ctx.PlayerMaxHp > 0) sb.Append($" at {FormatHp(ctx)}");
        sb.Append(FormatPwinParenthetical(ctx));
        sb.Append(". ");

        if (ctx.GmIsSkip)
        {
            sb.Append($"SpireNet's #1 call is Skip ({gmPct}%): none of the offered cards raise your average draw quality enough to justify slowing down your key synergies. ");
        }
        else
        {
            sb.Append($"SpireNet's #1 draft is {gm}{gmRar} ({gmPct}%): it directly raises your deck's output per draw and helps solve upcoming Act {act} elites and boss checks. ");
        }

        if (hasAlt)
        {
            string vsLabel = ctx.IsHoverComparison ? $"your hovered choice ({alt}, {altPct}%)" : $"#2 runner-up {alt} ({altPct}%)";
            string dropPart = FormatDeltaPwinClause(ctx);
            bool close = (ctx.GmProb - ctx.HumanProb) <= 0.18f;
            if (close)
            {
                sb.Append($"Against {vsLabel}{dropPart}, it is a tight draft — both options fit well, but {gm} gives slightly higher consistency across varied draw orders");
            }
            else if (ctx.GmIsSkip)
            {
                sb.Append($"Against {vsLabel}{dropPart}, adding {alt} dilutes your {deck}-card draw cycle without giving enough late-Act punch to offset the extra card");
            }
            else if (ctx.HumanIsSkip)
            {
                sb.Append($"Against {vsLabel}{dropPart}, skipping here leaves real power on the table when your {deck}-card deck still needs higher-impact cards");
            }
            else
            {
                sb.Append($"Against {vsLabel}{dropPart}, {gm} brings cleaner energy efficiency and stronger mid-to-late-run scaling than {alt}");
            }
            AppendThirdOptionClause(sb, ctx);
            sb.Append(". ");
        }

        sb.Append(act == 1
            ? "Macro takeaway: in Act 1, prioritize front-loaded damage and clean utility so you can farm elites, while skipping low-impact filler once your core starts clicking."
            : $"Macro takeaway: in Act {act}, every draft should either accelerate your win condition, tighten defense, or stay skipped so your {deck}-card deck cycles reliably.");

        return sb.ToString().Trim();
    }

    private static string ExplainDeepRestSite(TutorCritiqueContext ctx)
    {
        string gm = SafeLabel(ctx.GmActionLabel, "Grandmaster's pick");
        string alt = ctx.HumanActionLabel;
        bool hasAlt = !string.IsNullOrWhiteSpace(alt) && !string.Equals(alt, gm, StringComparison.OrdinalIgnoreCase);
        int gmPct = ToPct(ctx.GmProb, 1);
        int altPct = ToPct(ctx.HumanProb, 0);
        int act = Math.Max(1, ctx.Act);
        int floor = Math.Max(1, ctx.Floor);
        float hpPct = ComputeHpPct(ctx);
        bool gmSmith = IsRestOption(ctx.GmOptionId, ctx.GmActionLabel, "SMITH");
        bool gmRest = IsRestOption(ctx.GmOptionId, ctx.GmActionLabel, "HEAL", "REST");
        bool gmMend = IsRestOption(ctx.GmOptionId, ctx.GmActionLabel, "MEND");

        StringBuilder sb = new StringBuilder(380);
        sb.Append($"Arriving at this Act {act} Floor {floor} Campfire, you are at {FormatHp(ctx)} ({hpPct:0}% HP)");
        if (!string.IsNullOrEmpty(ctx.LowestAllyName) && ctx.LowestAllyHpPct < 99f)
        {
            sb.Append($" with teammate {ctx.LowestAllyName} at {ctx.LowestAllyHpPct:0}% HP");
        }
        sb.Append(FormatPwinParenthetical(ctx));
        sb.Append(". ");

        if (gmMend && !string.IsNullOrEmpty(ctx.LowestAllyName))
        {
            sb.Append($"SpireNet's #1 choice is {gm} ({gmPct}%): rescuing {ctx.LowestAllyName} from {ctx.LowestAllyHpPct:0}% HP prevents a squad collapse in the next encounter while your own HP stays comfortable. ");
        }
        else if (gmSmith)
        {
            sb.Append($"SpireNet's #1 choice is {gm} ({gmPct}%): at {hpPct:0}% HP you have enough cushion to invest in a permanent card upgrade that improves every remaining fight of the run. ");
        }
        else if (gmRest)
        {
            sb.Append($"SpireNet's #1 choice is {gm} ({gmPct}%): at {hpPct:0}% HP, rebuilding your health buffer prevents an unlucky draw from ending your run on the next floor. ");
        }
        else
        {
            sb.Append($"SpireNet's #1 choice is {gm} ({gmPct}%): its permanent campfire bonus outperforms raw healing or a single upgrade at your current health. ");
        }

        if (hasAlt)
        {
            string vsLabel = ctx.IsHoverComparison ? $"your hovered option ({alt}, {altPct}%)" : $"#2 runner-up {alt} ({altPct}%)";
            string dropPart = FormatDeltaPwinClause(ctx);
            sb.Append($"Compared to {vsLabel}{dropPart}, taking {alt} trades away either critical survivability or compounding Act {act} scaling that {gm} captures right now");
            AppendThirdOptionClause(sb, ctx);
            sb.Append(". ");
        }

        sb.Append("Macro takeaway: HP is a resource — Smith whenever you can survive the next two floors safely, and Rest whenever an elite or boss can punish a low draw.");
        return sb.ToString().Trim();
    }

    private static string ExplainDeepEvent(TutorCritiqueContext ctx)
    {
        string gm = SafeLabel(ctx.GmActionLabel, "Grandmaster's pick");
        string alt = ctx.HumanActionLabel;
        bool hasAlt = !string.IsNullOrWhiteSpace(alt) && !string.Equals(alt, gm, StringComparison.OrdinalIgnoreCase);
        int gmPct = ToPct(ctx.GmProb, 1);
        int altPct = ToPct(ctx.HumanProb, 0);
        int act = Math.Max(1, ctx.Act);
        int floor = Math.Max(1, ctx.Floor);
        int deck = Math.Max(1, ctx.DeckSize);
        string evName = ctx.IsNeowEvent ? $"Neow's Act {act} opening" : SafeLabel(ctx.EventTitle, "this event");

        string gmRole = DescribeEventOptionEffect(gm, ctx.GmOptionDesc, ctx.IsNeowEvent, ctx.PlayerHp, ctx.PlayerMaxHp, ctx.PlayerGold, deck, act, floor);
        string altRole = hasAlt
            ? DescribeEventOptionEffect(alt, ctx.HumanOptionDesc, ctx.IsNeowEvent, ctx.PlayerHp, ctx.PlayerMaxHp, ctx.PlayerGold, deck, act, floor)
            : "";

        StringBuilder sb = new StringBuilder(420);
        if (ctx.IsNeowEvent)
        {
            sb.Append($"Starting Act {act} at Neow with {FormatHp(ctx)} and {ctx.PlayerGold}g{FormatPwinParenthetical(ctx)}, this opening sets the tempo for Act {act}. ");
        }
        else
        {
            sb.Append($"In {evName} on Act {act} Floor {floor}, you're at {FormatHp(ctx)} with {ctx.PlayerGold}g and a {deck}-card deck{FormatPwinParenthetical(ctx)}. ");
        }

        sb.Append($"SpireNet's #1 choice is {gm} ({gmPct}%), which {gmRole}. ");

        if (hasAlt)
        {
            string vsLabel = ctx.IsHoverComparison ? $"your hovered choice ({alt}, {altPct}%)" : $"#2 runner-up {alt} ({altPct}%)";
            string dropPart = FormatDeltaPwinClause(ctx);
            bool close = (ctx.GmProb - ctx.HumanProb) <= 0.18f;
            if (ctx.HumanWillKillPlayer)
            {
                sb.Append($"Watch out: {vsLabel} is outright lethal at {FormatHp(ctx)}, making {gm} the clear survival line");
            }
            else if (close)
            {
                sb.Append($"It's a close call against {vsLabel}{dropPart} (which {altRole}) — both lines are viable, though {gm} gives slightly stronger floor-by-floor consistency");
            }
            else
            {
                sb.Append($"By contrast, {vsLabel}{dropPart} {altRole}, giving up either immediate power or cleaner risk management compared to {gm}");
            }
            AppendThirdOptionClause(sb, ctx);
            sb.Append(". ");
        }

        sb.Append(ctx.IsNeowEvent
            ? $"Macro takeaway: strong Neow blessings convert directly into earlier Act {act} elite kills, which snowball into extra relics and rare cards before the boss."
            : $"Macro takeaway: weigh event HP and Curse taxes against your path ahead — permanent deck upgrades and relics beat speculative variance when your Act {act} line is already strong.");

        return sb.ToString().Trim();
    }

    private static string ExplainDeepMap(TutorCritiqueContext ctx)
    {
        string gm = SafeLabel(ctx.GmActionLabel, "Grandmaster's route");
        string alt = ctx.HumanActionLabel;
        bool hasAlt = !string.IsNullOrWhiteSpace(alt) && !string.Equals(alt, gm, StringComparison.OrdinalIgnoreCase);
        int gmPct = ToPct(ctx.GmProb, 1);
        int altPct = ToPct(ctx.HumanProb, 0);
        int act = Math.Max(1, ctx.Act);
        int floor = Math.Max(1, ctx.Floor);
        float hpPct = ComputeHpPct(ctx);
        string gmPreview = !string.IsNullOrWhiteSpace(ctx.GmRouteSummary) ? $" ({ctx.GmRouteSummary})" : "";
        string altPreview = !string.IsNullOrWhiteSpace(ctx.HumanRouteSummary) ? $" ({ctx.HumanRouteSummary})" : "";

        StringBuilder sb = new StringBuilder(400);
        sb.Append($"Planning your Act {act} Floor {floor} map step, you have {FormatHp(ctx)} ({hpPct:0}% HP) and {ctx.PlayerGold}g banked{FormatPwinParenthetical(ctx)}. ");

        bool gmElite = ctx.GmMapRoomType.Contains("Elite", StringComparison.OrdinalIgnoreCase);
        bool gmShop = ctx.GmMapRoomType.Contains("Shop", StringComparison.OrdinalIgnoreCase);
        bool gmCampfire = ctx.GmMapRoomType.Contains("Campfire", StringComparison.OrdinalIgnoreCase);

        if (gmCampfire && hpPct < 65f)
        {
            sb.Append($"SpireNet's #1 path is {gm}{gmPreview} ({gmPct}%): grabbing a Campfire now stabilizes your {hpPct:0}% HP or locks in an upgrade before harder fights. ");
        }
        else if (gmShop && ctx.PlayerGold >= 180)
        {
            sb.Append($"SpireNet's #1 path is {gm}{gmPreview} ({gmPct}%): converting your {ctx.PlayerGold}g into a relic, Card Removal, or key card right now spikes power immediately. ");
        }
        else if (gmElite)
        {
            sb.Append($"SpireNet's #1 path is {gm}{gmPreview} ({gmPct}%): you have the health margin to challenge an Elite for a permanent relic and boosted rare-card odds. ");
        }
        else
        {
            sb.Append($"SpireNet's #1 path is {gm}{gmPreview} ({gmPct}%): it chains the strongest mix of rewards and safety across the next several floors. ");
        }

        if (hasAlt)
        {
            string vsLabel = ctx.IsHoverComparison ? $"your hovered node ({alt}{altPreview}, {altPct}%)" : $"#2 runner-up {alt}{altPreview} ({altPct}%)";
            string dropPart = FormatDeltaPwinClause(ctx);
            bool close = (ctx.GmProb - ctx.HumanProb) <= 0.18f;
            sb.Append(close
                ? $"Against {vsLabel}{dropPart}, the two branches are close — {alt} is reasonable, while {gm} preserves slightly better bailout options ahead"
                : $"Against {vsLabel}{dropPart}, taking {alt} either over-exposes your HP or passes up higher-value rooms along {gm}");
            AppendThirdOptionClause(sb, ctx);
            sb.Append(". ");
        }

        sb.Append($"Macro takeaway: route toward Shops when holding 200g+, press Elites when healthy above 70% HP, and keep Campfire pivots open before the Act {act} boss.");
        return sb.ToString().Trim();
    }

    private static string ExplainDeepShop(TutorCritiqueContext ctx)
    {
        string gm = SafeLabel(ctx.GmActionLabel, "Grandmaster's buy");
        string alt = ctx.HumanActionLabel;
        bool hasAlt = !string.IsNullOrWhiteSpace(alt) && !string.Equals(alt, gm, StringComparison.OrdinalIgnoreCase);
        int gmPct = ToPct(ctx.GmProb, 1);
        int altPct = ToPct(ctx.HumanProb, 0);
        int act = Math.Max(1, ctx.Act);
        int floor = Math.Max(1, ctx.Floor);
        int deck = Math.Max(1, ctx.DeckSize);
        string gmCost = ctx.GmItemCost > 0 ? $" ({ctx.GmItemCost}g)" : "";

        StringBuilder sb = new StringBuilder(400);
        sb.Append($"At this Act {act} Floor {floor} Merchant, you hold {ctx.PlayerGold}g at {FormatHp(ctx)} with a {deck}-card deck{FormatPwinParenthetical(ctx)}. ");

        if (ctx.GmIsSaveGold)
        {
            sb.Append($"SpireNet's #1 move is Save Gold ({gmPct}%): the current inventory doesn't offer enough win-rate per gold compared to carrying {ctx.PlayerGold}g into a future Shop. ");
        }
        else if (string.Equals(ctx.GmItemCategory, "Card Removal", StringComparison.OrdinalIgnoreCase))
        {
            sb.Append($"SpireNet's #1 move is Card Removal{gmCost} ({gmPct}%): permanently cutting a starter Strike or Defend makes your {deck}-card deck noticeably faster every shuffle. ");
        }
        else if (string.Equals(ctx.GmItemCategory, "Relic", StringComparison.OrdinalIgnoreCase))
        {
            sb.Append($"SpireNet's #1 move is {gm}{gmCost} ({gmPct}%): permanent passive relic scaling compounds in every remaining combat without adding draw clutter. ");
        }
        else if (string.Equals(ctx.GmItemCategory, "Potion", StringComparison.OrdinalIgnoreCase))
        {
            sb.Append($"SpireNet's #1 move is {gm}{gmCost} ({gmPct}%): buying cheap potion insurance protects your HP bar against an Act {act} elite or boss spike. ");
        }
        else
        {
            sb.Append($"SpireNet's #1 move is {gm}{gmCost} ({gmPct}%): it delivers the strongest immediate power-per-gold upgrade on the shelf for your {deck}-card build. ");
        }

        if (hasAlt)
        {
            string vsLabel = ctx.IsHoverComparison ? $"your hovered slot ({alt}, {altPct}%)" : $"#2 runner-up {alt} ({altPct}%)";
            string dropPart = FormatDeltaPwinClause(ctx);
            sb.Append($"Compared to {vsLabel}{dropPart}, {gm} stretches your {ctx.PlayerGold}g further and avoids locking gold into lower-ceiling value");
            AppendThirdOptionClause(sb, ctx);
            sb.Append(". ");
        }

        sb.Append("Macro takeaway: treat Shops as consistency engines — prioritize Card Removals, run-defining relics, and clutch potions over marginal filler cards.");
        return sb.ToString().Trim();
    }

    private static string ExplainDeepRelic(TutorCritiqueContext ctx)
    {
        string gm = SafeLabel(ctx.GmActionLabel, "Grandmaster's relic");
        string alt = ctx.HumanActionLabel;
        bool hasAlt = !string.IsNullOrWhiteSpace(alt) && !string.Equals(alt, gm, StringComparison.OrdinalIgnoreCase);
        int gmPct = ToPct(ctx.GmProb, 1);
        int altPct = ToPct(ctx.HumanProb, 0);
        int act = Math.Max(1, ctx.Act);
        int floor = Math.Max(1, ctx.Floor);
        string src = ctx.IsBossOrChooseRelic ? "relic selection" : "treasure chest";
        string gmRar = !string.IsNullOrWhiteSpace(ctx.GmRelicRarity) ? $" ({ctx.GmRelicRarity})" : "";
        string gmDesc = !string.IsNullOrWhiteSpace(ctx.GmRelicDesc) ? $" ({ctx.GmRelicDesc})" : "";

        StringBuilder sb = new StringBuilder(380);
        sb.Append($"On Act {act} Floor {floor}, you're choosing from this {src} at {FormatHp(ctx)} with {ctx.PlayerGold}g and {Math.Max(0, ctx.RelicCount)} existing relics{FormatPwinParenthetical(ctx)}. ");
        sb.Append($"SpireNet's #1 pick is {gm}{gmRar} ({gmPct}%){gmDesc}: it adds the highest repeatable power across both fast hallway fights and long boss battles. ");

        if (hasAlt)
        {
            string vsLabel = ctx.IsHoverComparison ? $"your hovered relic ({alt}, {altPct}%)" : $"#2 runner-up {alt} ({altPct}%)";
            string dropPart = FormatDeltaPwinClause(ctx);
            bool close = (ctx.GmProb - ctx.HumanProb) <= 0.18f;
            sb.Append(close
                ? $"Against {vsLabel}{dropPart}, this is a close relic draft — {alt} is quite playable, though {gm} scales more reliably into the next Act"
                : $"Against {vsLabel}{dropPart}, {alt} carries a narrower ceiling or steeper drawback while {gm} pays off every single combat");
            AppendThirdOptionClause(sb, ctx);
            sb.Append(". ");
        }

        sb.Append($"Macro takeaway: build your Act {Math.Min(4, act + 1)} drafts and pathing around {gm} so your deck maximizes its passive trigger every turn.");
        return sb.ToString().Trim();
    }

    private static string ExplainDeepCardSelect(TutorCritiqueContext ctx)
    {
        string gm = SafeLabel(ctx.GmActionLabel, "Grandmaster's pick");
        string alt = ctx.HumanActionLabel;
        bool hasAlt = !string.IsNullOrWhiteSpace(alt) && !string.Equals(alt, gm, StringComparison.OrdinalIgnoreCase);
        int gmPct = ToPct(ctx.GmProb, 1);
        int altPct = ToPct(ctx.HumanProb, 0);
        int act = Math.Max(1, ctx.Act);
        int floor = Math.Max(1, ctx.Floor);
        int deck = Math.Max(1, ctx.DeckSize);
        string kind = SafeLabel(ctx.CardSelectKindName, "card selection");

        StringBuilder sb = new StringBuilder(380);
        sb.Append($"During this Act {act} Floor {floor} {kind}, you have a {deck}-card deck at {FormatHp(ctx)}{FormatPwinParenthetical(ctx)}. ");

        if (ctx.CardSelectIsUpgrade)
            sb.Append($"SpireNet's #1 upgrade is {gm} ({gmPct}%): sharpening it delivers the biggest recurring value spike every time it cycles through your hand. ");
        else if (ctx.CardSelectIsRemoval)
            sb.Append($"SpireNet's #1 removal is {gm} ({gmPct}%): cutting this weak draw tightens your {deck}-card deck so you find your strongest cards sooner. ");
        else if (ctx.CardSelectIsDiscard)
            sb.Append($"SpireNet's #1 discard is {gm} ({gmPct}%): pitching it keeps your best damage, block, and energy plays intact for the rest of this turn. ");
        else if (ctx.CardSelectIsEnchant)
            sb.Append($"SpireNet's #1 enchant target is {gm} ({gmPct}%): it triggers the bonus most reliably inside your current deck shell. ");
        else if (ctx.CardSelectIsChooseACard && ctx.GmIsSkip)
            sb.Append($"SpireNet's #1 move is Skip ({gmPct}%): keeping your {deck}-card deck lean outperforms adding an awkward off-plan card here. ");
        else
            sb.Append($"SpireNet's #1 selection is {gm} ({gmPct}%): it gives the cleanest value and synergy for your {deck}-card build right now. ");

        if (hasAlt)
        {
            string vsLabel = ctx.IsHoverComparison ? $"your hovered card ({alt}, {altPct}%)" : $"#2 runner-up {alt} ({altPct}%)";
            string dropPart = FormatDeltaPwinClause(ctx);
            bool close = (ctx.GmProb - ctx.HumanProb) <= 0.18f;
            sb.Append(close
                ? $"Against {vsLabel}{dropPart}, it's a close call — {alt} is defensible, while {gm} pulls ahead slightly over the course of Act {act}"
                : $"Against {vsLabel}{dropPart}, {gm} clearly outpaces {alt} on per-draw impact and consistency");
            AppendThirdOptionClause(sb, ctx);
            sb.Append(". ");
        }

        sb.Append("Macro takeaway: every upgrade, removal, and hand-selection choice compounds across dozens of future shuffles — optimize for your average turn, not just a single best-case draw.");
        return sb.ToString().Trim();
    }

    private static string ExplainDeepBundle(TutorCritiqueContext ctx)
    {
        string gmDesc = DescribeBundleIdentity(ctx.GmActionLabel, ctx.GmBundleCardsSummary, ctx.GmIsSkip);
        string altDesc = DescribeBundleIdentity(ctx.HumanActionLabel, ctx.HumanBundleCardsSummary, ctx.HumanIsSkip);
        bool hasAlt = !string.IsNullOrWhiteSpace(ctx.HumanActionLabel)
            && !string.Equals(ctx.HumanActionLabel, ctx.GmActionLabel, StringComparison.OrdinalIgnoreCase);
        int gmPct = ToPct(ctx.GmProb, 1);
        int altPct = ToPct(ctx.HumanProb, 0);
        int act = Math.Max(1, ctx.Act);
        int floor = Math.Max(1, ctx.Floor);
        int deck = Math.Max(1, ctx.DeckSize);

        string gmProfile = FormatBundleCompositionProfile(
            ctx.GmBundleCardCount, ctx.GmBundleAttacks, ctx.GmBundleSkills, ctx.GmBundlePowers, ctx.GmBundleAvgCost);
        string altProfile = FormatBundleCompositionProfile(
            ctx.HumanBundleCardCount, ctx.HumanBundleAttacks, ctx.HumanBundleSkills, ctx.HumanBundlePowers, ctx.HumanBundleAvgCost);
        string advantage = DescribeBundleAdvantage(
            act,
            ctx.GmBundleCardCount, ctx.GmBundleAttacks, ctx.GmBundleSkills, ctx.GmBundlePowers, ctx.GmBundleAvgCost,
            ctx.HumanBundleCardCount, ctx.HumanBundleAttacks, ctx.HumanBundleSkills, ctx.HumanBundlePowers, ctx.HumanBundleAvgCost,
            comparingToHuman: hasAlt && !ctx.GmIsSkip && !ctx.HumanIsSkip);

        StringBuilder sb = new StringBuilder(440);
        sb.Append($"On Act {act} Floor {floor}, you're picking a card bundle at {FormatHp(ctx)} with {ctx.PlayerGold}g and a {deck}-card deck{FormatPwinParenthetical(ctx)}. ");

        if (ctx.GmIsSkip)
        {
            sb.Append($"SpireNet's #1 move is Skip ({gmPct}%): adding an entire multi-card pack here dilutes your {deck}-card deck more than the individual cards help. ");
        }
        else
        {
            sb.Append($"SpireNet's #1 pick is {gmDesc} ({gmPct}%), with {gmProfile}: it {advantage}. ");
        }

        if (hasAlt)
        {
            string vsLabel = ctx.IsHoverComparison
                ? $"your hovered option ({altDesc}, {altPct}%)"
                : $"#2 runner-up {altDesc} ({altPct}%)";
            string dropPart = FormatDeltaPwinClause(ctx);
            bool close = (ctx.GmProb - ctx.HumanProb) <= 0.18f;

            if (ctx.HumanIsSkip)
            {
                sb.Append(close
                    ? $"Against {vsLabel}{dropPart}, keeping the deck thin is close, though {gmDesc} brings enough immediate power to justify the extra cards"
                    : $"Against {vsLabel}{dropPart}, passing on {gmDesc} leaves too much free card quality behind on Floor {floor}");
            }
            else if (ctx.GmIsSkip)
            {
                sb.Append($"Against {vsLabel} ({altProfile}){dropPart}, adding {Math.Max(1, ctx.HumanBundleCardCount)} uneven cards slows down redrawing your core engine");
            }
            else if (close)
            {
                sb.Append($"Against {vsLabel} ({altProfile}){dropPart}, this is a close bundle call — both packs are playable, while {gmDesc} fits your energy curve and Act {act} matchups slightly better");
            }
            else
            {
                sb.Append($"By contrast, {vsLabel} ({altProfile}){dropPart} adds clunkier draws or weaker synergy than {gmDesc}");
            }
            AppendThirdOptionClause(sb, ctx);
            sb.Append(". ");
        }

        sb.Append(act <= 1
            ? "Macro takeaway: early bundles inject several cards at once — favor packs with playable 0–1 cost tempo and clear synergy over heavy situational cards that brick Act 1 hands."
            : $"Macro takeaway: because bundles add multiple cards simultaneously, judge every pack by its weakest card as much as its headline card to keep your Act {act} draws consistent.");

        return sb.ToString().Trim();
    }

    // =========================================================================
    //  Neow & Event Keyword Tradeoff Analyzer + Shared Grounding Helpers
    // =========================================================================

    private static string DescribeEventOptionEffect(
        string label,
        string desc,
        bool isNeow,
        int hp,
        int maxHp,
        int gold,
        int deckSize,
        int act,
        int floor)
    {
        string combined = $"{label} {desc}".ToLowerInvariant();
        float hpPct = maxHp > 0 ? (100f * hp / maxHp) : 100f;

        bool hasCurse = combined.Contains("curse", StringComparison.Ordinal);
        bool hasLoseHp = combined.Contains("lose ", StringComparison.Ordinal)
            && (combined.Contains("hp", StringComparison.Ordinal) || combined.Contains("damage", StringComparison.Ordinal));
        bool hasLoseMaxHp = combined.Contains("lose", StringComparison.Ordinal) && combined.Contains("max hp", StringComparison.Ordinal);
        bool hasTakeDmg = combined.Contains("take ", StringComparison.Ordinal) && combined.Contains("damage", StringComparison.Ordinal);
        bool hasGold = combined.Contains("gold", StringComparison.Ordinal) || combined.Contains("coin", StringComparison.Ordinal);
        bool hasGainMaxHp = combined.Contains("max hp", StringComparison.Ordinal) && !hasLoseMaxHp;
        bool hasHeal = combined.Contains("heal", StringComparison.Ordinal) || combined.Contains("restore", StringComparison.Ordinal);
        bool hasRemove = combined.Contains("remove", StringComparison.Ordinal);
        bool hasTransform = combined.Contains("transform", StringComparison.Ordinal);
        bool hasUpgrade = combined.Contains("upgrade", StringComparison.Ordinal);
        bool hasRareCard = combined.Contains("rare", StringComparison.Ordinal) && combined.Contains("card", StringComparison.Ordinal);
        bool hasColorless = combined.Contains("colorless", StringComparison.Ordinal);
        bool hasRelic = combined.Contains("relic", StringComparison.Ordinal) || combined.Contains("boss", StringComparison.Ordinal);
        bool hasPotion = combined.Contains("potion", StringComparison.Ordinal);
        bool hasOneHp = combined.Contains("1 hp", StringComparison.Ordinal) || combined.Contains("lament", StringComparison.Ordinal);
        bool hasLeave = combined.Contains("leave", StringComparison.Ordinal) || combined.Contains("walk away", StringComparison.Ordinal) || combined.Contains("ignore", StringComparison.Ordinal);

        string upside;
        if (hasRelic)
        {
            upside = isNeow
                ? "gives a permanent relic spike from Floor 1 that compounds in every fight"
                : "adds permanent passive relic scaling for the rest of the run";
        }
        else if (hasRemove)
        {
            upside = $"permanently thins starter bloat from your {Math.Max(1, deckSize)}-card deck so you redraw your best cards faster";
        }
        else if (hasTransform)
        {
            upside = $"turns weak starter cards into higher-ceiling Act {Math.Max(1, act)} plays that can carry early combats";
        }
        else if (hasUpgrade)
        {
            upside = isNeow
                ? "gives immediate Floor 1 damage/block tempo to breeze through early hallways and elites"
                : "immediately upgrades deck output per draw with zero extra bloat";
        }
        else if (hasRareCard)
        {
            upside = $"injects a high-ceiling Rare card early that can define your Act {Math.Max(1, act)} scaling";
        }
        else if (hasColorless)
        {
            upside = "adds flexible colorless utility outside your normal class pool";
        }
        else if (hasGold)
        {
            upside = isNeow
                ? $"banks early gold (on top of {gold}g) to buy a premium relic or Card Removal at your first Shop"
                : $"boosts your {gold}g economy for an upcoming Shop power spike";
        }
        else if (hasPotion)
        {
            upside = $"gives instant Act {Math.Max(1, act)} elite insurance without bloating your draw pile";
        }
        else if (hasOneHp)
        {
            upside = "free-clears early fights (and potentially an early Elite) at the cost of permanent scaling";
        }
        else if (hasGainMaxHp)
        {
            upside = isNeow
                ? "adds long-term durability but offers zero immediate Floor 1 combat tempo"
                : "pads your long-term Max HP buffer rather than immediate damage or draw speed";
        }
        else if (hasHeal)
        {
            upside = hpPct < 65f
                ? $"restores crucial HP from {hp}/{Math.Max(1, maxHp)} HP to stabilize your climb"
                : $"heals when you're already healthy at {hpPct:0}% HP, leaving tempo on the table";
        }
        else if (hasLeave)
        {
            upside = $"avoids downside and preserves your {hp}/{Math.Max(1, maxHp)} HP and {gold}g safely";
        }
        else if (!string.IsNullOrWhiteSpace(desc))
        {
            string trimmed = desc.Trim().TrimEnd('.');
            if (trimmed.Length > 76) trimmed = trimmed.Substring(0, 73).TrimEnd() + "…";
            upside = $"delivers '{trimmed}' on Act {Math.Max(1, act)} Floor {Math.Max(1, floor)}";
        }
        else
        {
            upside = isNeow
                ? $"shapes your Act {Math.Max(1, act)} tempo and early elite readiness"
                : $"trades immediate Act {Math.Max(1, act)} resources against long-run scaling";
        }

        // Append concrete downside penalty when present
        if (hasCurse)
        {
            return $"{upside}, though the added Curse clogs your hand until removed at a Shop";
        }
        if (hasLoseMaxHp)
        {
            return $"{upside}, trading away permanent Max HP for immediate snowball power";
        }
        if (hasLoseHp || hasTakeDmg)
        {
            return hpPct < 55f
                ? $"{upside}, but paying HP at {hp}/{Math.Max(1, maxHp)} HP creates real lethal risk"
                : $"{upside} at an HP tax your current {hp}/{Math.Max(1, maxHp)} HP can weigh carefully";
        }
        return upside;
    }

    private static string ExplainDrawnRouteMap(TutorCritiqueContext ctx)
    {
        float hpPct = ComputeHpPct(ctx);
        string gmRouteSuffix = !string.IsNullOrWhiteSpace(ctx.GmRouteSummary) ? $" ({ctx.GmRouteSummary})" : "";

        if (ctx.TracedElites >= 2 && ctx.TracedCampfires == 0 && (hpPct < 65f || ctx.SquadAvgHpPct < 65f))
        {
            string eliteWord = ctx.TracedBurningElites > 0 ? $"{ctx.TracedElites} Elites (incl. Burning)" : $"{ctx.TracedElites} Elites";
            return $"Your drawn line hits {eliteWord} with zero Campfires at {FormatHp(ctx)} ({hpPct:0}% HP). Grandmaster routes to {ctx.GmActionLabel}{gmRouteSuffix} to avoid getting chipped out before the boss.";
        }
        if (ctx.TracedBurningElites >= 1 && ctx.TracedCampfires == 0 && hpPct < 55f)
        {
            return $"Your drawn line pushes into a Burning Elite with no Campfire at {FormatHp(ctx)} ({hpPct:0}% HP). Grandmaster takes {ctx.GmActionLabel}{gmRouteSuffix} to keep your run safely alive.";
        }
        if (ctx.TracedShops == 0 && ctx.PlayerGold >= 220 && ctx.GmRouteHasShop)
        {
            return $"You are holding {ctx.PlayerGold}g and your drawn line skips the Shop completely. Grandmaster routes to {ctx.GmActionLabel}{gmRouteSuffix} to convert banked gold into power.";
        }
        string tracedText = !string.IsNullOrWhiteSpace(ctx.TracedRouteSummary) ? $" ({ctx.TracedRouteSummary})" : "";
        return $"Your drawn line{tracedText} gives up better reward tempo at {FormatHp(ctx)} and {ctx.PlayerGold}g. Grandmaster favors {ctx.GmActionLabel}{gmRouteSuffix} ({FormatConfidence(ctx)}) for stronger Act {Math.Max(1, ctx.Act)} scaling.";
    }

    private static void AppendThirdOptionClause(StringBuilder sb, TutorCritiqueContext ctx)
    {
        if (!string.IsNullOrWhiteSpace(ctx.ThirdActionLabel) && ctx.ThirdProb >= 0.03f)
        {
            int p3 = ToPct(ctx.ThirdProb, 0);
            sb.Append($" (#3 {ctx.ThirdActionLabel} trails at {p3}%)");
        }
    }

    private static string FormatDeltaPwinClause(TutorCritiqueContext ctx)
    {
        if (ctx.EstimatedPwinDropPct >= 0.8f && float.IsFinite(ctx.EstimatedPwinDropPct))
        {
            return string.Format(CultureInfo.InvariantCulture, " (est. -{0:0.0}% win rate)", ctx.EstimatedPwinDropPct);
        }
        return "";
    }

    private static string FormatPwinParenthetical(TutorCritiqueContext ctx)
    {
        if (ctx.CalibratedPwin >= 0f && ctx.CalibratedPwin <= 1f && float.IsFinite(ctx.CalibratedPwin))
        {
            return $" (calibrated win rate {(int)MathF.Round(ctx.CalibratedPwin * 100f)}%)";
        }
        return "";
    }

    private static bool IsRestOption(string optionId, string label, params string[] tokens)
    {
        for (int i = 0; i < tokens.Length; i++)
        {
            string t = tokens[i];
            if (!string.IsNullOrEmpty(optionId) && optionId.Contains(t, StringComparison.OrdinalIgnoreCase)) return true;
            if (!string.IsNullOrEmpty(label) && label.Contains(t, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static string FormatHp(TutorCritiqueContext ctx) =>
        ctx.PlayerMaxHp > 0 ? $"{ctx.PlayerHp}/{ctx.PlayerMaxHp} HP" : $"{ctx.PlayerHp} HP";

    private static float ComputeHpPct(TutorCritiqueContext ctx) =>
        ctx.PlayerMaxHp > 0 ? Math.Clamp(100f * ctx.PlayerHp / ctx.PlayerMaxHp, 0f, 100f) : 100f;

    private static int ToPct(float prob, int minPct) =>
        (int)MathF.Round(Math.Clamp((float.IsFinite(prob) ? prob : 0f) * 100f, minPct, 99f));

    private static string SafeLabel(string? s, string fallback) =>
        string.IsNullOrWhiteSpace(s) ? fallback : s.Trim();

    private static string FormatConfidence(TutorCritiqueContext ctx)
    {
        int gmPct = ToPct(ctx.GmProb, 1);
        if (ctx.HasLogitGap && float.IsFinite(ctx.LogitGap) && ctx.LogitGap > 0.05f)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0}% GM confidence, logit +{1:F1}", gmPct, ctx.LogitGap);
        }
        return $"{gmPct}% GM confidence";
    }
}
