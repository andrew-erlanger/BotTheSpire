using System;
using BotTheSpire.Voice;

namespace BotTheSpire.Ui;

public enum CommsReplyCategory
{
    General = 0,
    Greeting = 1,
    Laughter = 2,
    Question = 3,
    InterrogationNoEpisode = 4,
    Praise = 5,
    DirectiveAck = 6,
}

/// <summary>
/// Pure-C# offline chat reply resolver &amp; deterministic fallback for Squad Comms
/// (zero Godot runtime dependencies, 100% Workshop-clean).
/// Guarantees that every player chat message — interrogation, tactical directive, or general banter —
/// receives a visible, crisp, in-character bot reply even when SpireGPT <c>.sgpt</c> is still loading,
/// disabled in Low-Spec mode, returns <c>[SILENT]</c>, or emits raw tokens scrubbed to empty.
/// </summary>
public static class AiCommsReplyFallback
{
    public static CommsReplyCategory ClassifyChatCategory(string? userMessage, bool isInterrogationWithoutEpisode = false)
    {
        if (isInterrogationWithoutEpisode)
        {
            return CommsReplyCategory.InterrogationNoEpisode;
        }
        if (string.IsNullOrWhiteSpace(userMessage))
        {
            return CommsReplyCategory.General;
        }

        string lower = userMessage.Trim().ToLowerInvariant();

        if (MatchesAnyWord(lower, "hey", "hi", "hello", "yo", "sup", "howdy", "greetings")
            || lower.StartsWith("what's up", StringComparison.Ordinal)
            || lower.StartsWith("whats up", StringComparison.Ordinal))
        {
            return CommsReplyCategory.Greeting;
        }

        if (MatchesAnyWord(lower, "lol", "lmao", "lmfao", "haha", "hahaha", "hehe", "xd", "rofl"))
        {
            return CommsReplyCategory.Laughter;
        }

        if (MatchesAnyWord(lower, "nice", "gg", "wp", "clean", "clutch", "sick", "goat", "ty", "thanks", "thx")
            || lower.Contains("good job", StringComparison.Ordinal)
            || lower.Contains("well played", StringComparison.Ordinal)
            || lower.Contains("thank you", StringComparison.Ordinal))
        {
            return CommsReplyCategory.Praise;
        }

        if (lower.Contains('?', StringComparison.Ordinal)
            || lower.StartsWith("what ", StringComparison.Ordinal)
            || lower.StartsWith("why ", StringComparison.Ordinal)
            || lower.StartsWith("how ", StringComparison.Ordinal)
            || lower.StartsWith("should ", StringComparison.Ordinal)
            || lower.Contains("what do you think", StringComparison.Ordinal)
            || lower.Contains("thoughts", StringComparison.Ordinal))
        {
            return CommsReplyCategory.Question;
        }

        return CommsReplyCategory.General;
    }

    /// <summary>
    /// Resolves the final visible bot reply for a player's chat message.
    /// Uses the sanitized neural SpireGPT reply when non-silent and non-empty; otherwise guarantees
    /// an immediate, crisp, personality-matched deterministic fallback (NEVER silent dead air!).
    /// </summary>
    public static string ResolveVisibleChatReply(
        string? neuralReplyText,
        bool neuralIsSilent,
        string? userMessage,
        string? personality,
        string? humanName = null,
        bool allowPwinJargon = false,
        bool isInterrogationWithoutEpisode = false,
        int seed = 0)
    {
        if (!neuralIsSilent && !string.IsNullOrWhiteSpace(neuralReplyText))
        {
            string sanitized = SpireGptTextSanitizer.SanitizeBubbleText(
                neuralReplyText,
                allowPwinJargon: allowPwinJargon,
                out _,
                out _);
            if (!string.IsNullOrWhiteSpace(sanitized))
            {
                return sanitized;
            }
        }

        return BuildDeterministicReply(
            userMessage,
            personality,
            humanName,
            isInterrogationWithoutEpisode,
            seed);
    }

    /// <summary>
    /// Builds an immediate, non-empty, personality-flavored deterministic reply for any typed player chat.
    /// </summary>
    public static string BuildDeterministicReply(
        string? userMessage,
        string? personality,
        string? humanName = null,
        bool isInterrogationWithoutEpisode = false,
        int seed = 0)
    {
        CommsReplyCategory cat = ClassifyChatCategory(userMessage, isInterrogationWithoutEpisode);
        string normPers = NormalizePersonality(personality);
        string who = string.IsNullOrWhiteSpace(humanName) ? "boss" : humanName.Trim();

        string[] pool = SelectPool(cat, normPers);
        int idx = Math.Abs(seed) % pool.Length;
        string picked = pool[idx].Replace("{who}", who);
        return string.IsNullOrWhiteSpace(picked) ? "Copy that — right with you." : picked;
    }

    /// <summary>
    /// Formats the compact local player sent-chat echo pill (e.g. <c>💬 You: "why did you block?"</c>)
    /// so the player always gets immediate visual confirmation that their message sent.
    /// </summary>
    public static string FormatPlayerSentEcho(string? rawMessage, int maxChars = 64)
    {
        if (string.IsNullOrWhiteSpace(rawMessage)) return "";
        string trimmed = rawMessage.Trim();
        int limit = Math.Max(12, maxChars);
        if (trimmed.Length > limit)
        {
            trimmed = trimmed.Substring(0, limit - 3).TrimEnd() + "...";
        }
        return $"💬 You: “{trimmed}”";
    }

    private static string NormalizePersonality(string? personality)
    {
        if (string.IsNullOrWhiteSpace(personality)) return "Balanced";
        string p = personality.Trim();
        if (p.Equals("HypeMan", StringComparison.OrdinalIgnoreCase)) return "HypeMan";
        if (p.Equals("Tryhard", StringComparison.OrdinalIgnoreCase)) return "Tryhard";
        if (p.Equals("Gremlin", StringComparison.OrdinalIgnoreCase)) return "Gremlin";
        if (p.Equals("Stoic", StringComparison.OrdinalIgnoreCase)) return "Stoic";
        if (p.Equals("Clown", StringComparison.OrdinalIgnoreCase)
            || p.Equals("Jester", StringComparison.OrdinalIgnoreCase)
            || p.Equals("Circus", StringComparison.OrdinalIgnoreCase)) return "Clown";
        return "Balanced";
    }

    private static string[] SelectPool(CommsReplyCategory cat, string normPers)
    {
        return (cat, normPers) switch
        {
            (CommsReplyCategory.Greeting, "HypeMan") => GreetingHypeMan,
            (CommsReplyCategory.Greeting, "Tryhard") => GreetingTryhard,
            (CommsReplyCategory.Greeting, "Gremlin") => GreetingGremlin,
            (CommsReplyCategory.Greeting, "Stoic") => GreetingStoic,
            (CommsReplyCategory.Greeting, "Clown") => GreetingClown,
            (CommsReplyCategory.Greeting, _) => GreetingBalanced,

            (CommsReplyCategory.Laughter, "HypeMan") => LaughterHypeMan,
            (CommsReplyCategory.Laughter, "Tryhard") => LaughterTryhard,
            (CommsReplyCategory.Laughter, "Gremlin") => LaughterGremlin,
            (CommsReplyCategory.Laughter, "Stoic") => LaughterStoic,
            (CommsReplyCategory.Laughter, "Clown") => LaughterClown,
            (CommsReplyCategory.Laughter, _) => LaughterBalanced,

            (CommsReplyCategory.Praise, "HypeMan") => PraiseHypeMan,
            (CommsReplyCategory.Praise, "Tryhard") => PraiseTryhard,
            (CommsReplyCategory.Praise, "Gremlin") => PraiseGremlin,
            (CommsReplyCategory.Praise, "Stoic") => PraiseStoic,
            (CommsReplyCategory.Praise, "Clown") => PraiseClown,
            (CommsReplyCategory.Praise, _) => PraiseBalanced,

            (CommsReplyCategory.InterrogationNoEpisode, "HypeMan") => NoEpHypeMan,
            (CommsReplyCategory.InterrogationNoEpisode, "Tryhard") => NoEpTryhard,
            (CommsReplyCategory.InterrogationNoEpisode, "Gremlin") => NoEpGremlin,
            (CommsReplyCategory.InterrogationNoEpisode, "Stoic") => NoEpStoic,
            (CommsReplyCategory.InterrogationNoEpisode, "Clown") => NoEpClown,
            (CommsReplyCategory.InterrogationNoEpisode, _) => NoEpBalanced,

            (CommsReplyCategory.Question, "HypeMan") => QuestionHypeMan,
            (CommsReplyCategory.Question, "Tryhard") => QuestionTryhard,
            (CommsReplyCategory.Question, "Gremlin") => QuestionGremlin,
            (CommsReplyCategory.Question, "Stoic") => QuestionStoic,
            (CommsReplyCategory.Question, "Clown") => QuestionClown,
            (CommsReplyCategory.Question, _) => QuestionBalanced,

            (_, "HypeMan") => GeneralHypeMan,
            (_, "Tryhard") => GeneralTryhard,
            (_, "Gremlin") => GeneralGremlin,
            (_, "Stoic") => GeneralStoic,
            (_, "Clown") => GeneralClown,
            _ => GeneralBalanced,
        };
    }

    private static bool MatchesAnyWord(string haystack, params string[] words)
    {
        for (int i = 0; i < words.Length; i++)
        {
            if (MatchesWord(haystack, words[i])) return true;
        }
        return false;
    }

    private static bool MatchesWord(string haystack, string word)
    {
        int idx = 0;
        while ((idx = haystack.IndexOf(word, idx, StringComparison.Ordinal)) >= 0)
        {
            bool leftOk = idx == 0 || !char.IsLetterOrDigit(haystack[idx - 1]);
            int end = idx + word.Length;
            bool rightOk = end >= haystack.Length || !char.IsLetterOrDigit(haystack[end]);
            if (leftOk && rightOk) return true;
            idx = end;
        }
        return false;
    }

    // ---- Pools (crisp, natural, non-cringe, zero jargon) ----

    private static readonly string[] GreetingBalanced =
    {
        "Hey {who} — ready when you are.",
        "Yo {who}, let's climb.",
        "Right here with you, {who}. Call targets anytime.",
    };
    private static readonly string[] GreetingHypeMan =
    {
        "YO {who}!! Ready to tear this floor up!",
        "Hey {who}! Squad is locked in, let's roll!",
        "What's good {who} — let's cook this Spire!",
    };
    private static readonly string[] GreetingTryhard =
    {
        "Ready, {who}. Call targets or stances anytime.",
        "Locked in, {who}. Let's play clean.",
    };
    private static readonly string[] GreetingGremlin =
    {
        "yo {who}, what are we breaking first?",
        "sup {who}, point me at something.",
    };
    private static readonly string[] GreetingStoic =
    {
        "Ready.",
        "Here, {who}.",
    };

    private static readonly string[] LaughterBalanced =
    {
        "Honestly fair — that was wild.",
        "Classic Spire moment right there.",
        "Can't even argue with that.",
    };
    private static readonly string[] LaughterHypeMan =
    {
        "HAHAHA peak Spire content right there!",
        "Still laughing at that one, {who}!",
    };
    private static readonly string[] LaughterTryhard =
    {
        "Fair enough. Back to the line.",
        "Amusing — stay sharp though.",
    };
    private static readonly string[] LaughterGremlin =
    {
        "lmao we live for the chaos.",
        "don't laugh, watch me top that.",
    };
    private static readonly string[] LaughterStoic =
    {
        "Hmph.",
        "Noted.",
    };

    private static readonly string[] PraiseBalanced =
    {
        "Appreciate it, {who} — clean teamwork.",
        "We're clicking right now.",
        "Right back at you, {who}.",
    };
    private static readonly string[] PraiseHypeMan =
    {
        "LET'S GO {who}!! Couldn't do it without you!",
        "Squad synergy is unreal today!",
    };
    private static readonly string[] PraiseTryhard =
    {
        "Solid execution. Keep the tempo.",
        "Clean turn. Let's maintain it.",
    };
    private static readonly string[] PraiseGremlin =
    {
        "told you i'm cracked.",
        "easy clap, next!",
    };
    private static readonly string[] PraiseStoic =
    {
        "Well played.",
        "Good.",
    };

    private static readonly string[] NoEpBalanced =
    {
        "Haven't made a move to defend yet, {who} — watch this turn.",
        "Clean slate so far — grill me after my next card.",
    };
    private static readonly string[] NoEpHypeMan =
    {
        "Give me one turn to cook first, {who}!",
        "Haven't even warmed up yet — just watch!",
    };
    private static readonly string[] NoEpTryhard =
    {
        "No recent combat play logged yet. Ask after the next turn.",
        "Clean board so far — I'll justify my next line.",
    };
    private static readonly string[] NoEpGremlin =
    {
        "innocent until proven guilty, {who}.",
        "i literally didn't even touch anything yet!",
    };
    private static readonly string[] NoEpStoic =
    {
        "Nothing to explain yet.",
        "Wait for the turn.",
    };

    private static readonly string[] QuestionBalanced =
    {
        "Looks winnable — call a focus target or stance whenever.",
        "Solid spot so far — play steady and I'll follow your lead.",
        "We're in good shape, {who}. Say 'safe', 'aggro', or 'focus' anytime.",
    };
    private static readonly string[] QuestionHypeMan =
    {
        "I think we crush this floor, {who}!",
        "Looking strong — say the word and we full send!",
    };
    private static readonly string[] QuestionTryhard =
    {
        "Keep HP clean and prioritize scaling. Call focus anytime.",
        "Manageable board. Stay disciplined on block.",
    };
    private static readonly string[] QuestionGremlin =
    {
        "my professional opinion: hit the biggest one.",
        "more damage, fewer questions.",
    };
    private static readonly string[] QuestionStoic =
    {
        "Manageable. Stay steady.",
        "Play the board. I'll adapt.",
    };

    private static readonly string[] GeneralBalanced =
    {
        "Heard you, {who} — right with you.",
        "Copy that, {who}. Keeping an eye on the board.",
        "Gotcha — let's handle this floor.",
    };
    private static readonly string[] GeneralHypeMan =
    {
        "Loud and clear, {who}! Let's cook!",
        "Say less, {who} — locked in!",
    };
    private static readonly string[] GeneralTryhard =
    {
        "Acknowledged, {who}. Adjusting lines.",
        "Copy. Staying on target.",
    };
    private static readonly string[] GeneralGremlin =
    {
        "say less, {who} — sending it.",
        "heard, chaos mode standing by.",
    };
    private static readonly string[] GeneralStoic =
    {
        "Understood.",
        "Copy.",
    };
    private static readonly string[] GreetingClown =
    {
        "circus is open, {who}. take a seat.",
        "honk. the court jester has clocked in, {who}.",
        "ready when you are, {who}. do not ask for the safety waiver.",
    };
    private static readonly string[] LaughterClown =
    {
        "thank you, thank you. i'm here all act.",
        "glad someone appreciates fine theater, {who}.",
    };
    private static readonly string[] PraiseClown =
    {
        "calculated. do not check the math.",
        "trust the circus, {who}.",
    };
    private static readonly string[] NoEpClown =
    {
        "honk. next question. i haven't even touched a card yet.",
        "bold of you to assume i have a plan yet, {who}.",
    };
    private static readonly string[] QuestionClown =
    {
        "trust the circus, {who}.",
        "bold of you to assume i have a plan. looks winnable though.",
    };
    private static readonly string[] GeneralClown =
    {
        "the jester bows to management.",
        "noted, {who}. committing to the bit.",
        "honk. standing by.",
    };
}
