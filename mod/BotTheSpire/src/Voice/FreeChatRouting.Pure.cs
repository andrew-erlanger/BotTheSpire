using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using BotTheSpire.Brain;

namespace BotTheSpire.Voice;

/// <summary>
/// Resolved routing and sampling parameters for an Enter-to-Chat player message.
/// </summary>
public readonly struct FreeChatRouteDecision
{
    public string Mode { get; init; }
    public float Temperature { get; init; }
    public int MaxTokens { get; init; }
    public int TimeoutMs { get; init; }

    public bool IsDirective => string.Equals(Mode, FreeChatRouting.ModeDirective, StringComparison.Ordinal);
    public bool IsFreeChat => string.Equals(Mode, FreeChatRouting.ModeFreeChat, StringComparison.Ordinal);
}

/// <summary>
/// Pure-C# (zero Godot / zero Entry dependencies) smart router and prompt formatter for
/// free-form player-to-bot chat:
/// <list type="bullet">
///   <item>Classifies tactical directives (<c>focus</c>, <c>wait</c>, <c>go</c>, <c>block</c>, <c>aggro</c>,
///         <c>use/save pot</c>, <c>mend</c>, <c>lean/build &lt;arch&gt;</c>) into <c>DIRECTIVE</c> mode at low
///         temperature (<c>0.25</c>) so <c>[CMD:...]</c> emission stays sharp.</item>
///   <item>Routes conversational messages (greetings, questions, praise, roasts, banter) into <c>FREE_CHAT</c>
///         mode with Insanity-scaled conversational temperature (<c>0.68..0.92</c>, default <c>0.78</c>) and
///         <c>MaxTokens = 56</c>.</item>
///   <item>Formats compact, injection-safe <c>FREE_CHAT</c> prompts (<c>STATE:</c>, <c>PERS:</c>,
///         <c>RECENT_CHAT:</c>, <c>USER: "..."</c>) compatible with both 135M v1.1 and 360M-Pro v1.2.</item>
/// </list>
/// </summary>
public static class FreeChatRouting
{
    public const string ModeDirective = "DIRECTIVE";
    public const string ModeFreeChat = "FREE_CHAT";

    public const float DirectiveTemperature = 0.25f;
    public const int DirectiveMaxTokens = 48;

    public const float MinFreeChatTemperature = 0.68f;
    public const float DefaultFreeChatTemperature = 0.78f;
    public const float MaxFreeChatTemperature = 0.92f;
    public const int FreeChatMaxTokens = 56;
    public const int FreeChatTimeoutMs = 4500;

    private static readonly Regex SpecialAngleRegex = new Regex(
        @"<\|[^>]*>?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex ControlBracketTagRegex = new Regex(
        @"\[(?:CMD|DOODLE|SILENT|SYSTEM)\b[^\]]*\]?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex TruncatedBracketTagRegex = new Regex(
        @"\[(?:CMD|DOODLE|SILEN|SYSTE)[^\]]*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex PromptHeaderInjectionRegex = new Regex(
        @"\b(?:CTX|STATE|PERS|RECENT_CHAT|RECENT|USER|NET|WHY|GLOSS|OPT|FACT|CHAT|EV|Q)\s*:",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly string[] LeadingAddressPrefixes =
    {
        "hey", "yo", "ok", "okay", "alright", "please", "pls", "plz",
        "ironclad", "silent", "defect", "necrobinder", "regent",
        "s1", "s2", "s3", "bot", "bots", "squad", "team", "guys", "everyone", "all",
    };

    private static readonly string[] ConversationalReactionOpeners =
    {
        "nice ", "good ", "great ", "sick ", "clean ", "clutch ", "huge ",
        "insane ", "crazy ", "wild ", "amazing ", "awesome ", "solid ",
        "thanks ", "thank ", "ty ", "thx ", "lol ", "lmao ", "lmfao ", "haha ", "hahaha ",
        "bro ", "bruh ", "dude ", "man ", "wtf ", "lmao", "lol",
    };

    private static readonly string[] ArchetypeTokens =
    {
        "frost", "lightning", "dark orb", "dark", "claw", "0-cost", "zero cost",
        "poison", "shiv", "shivs", "discard", "strength", "str", "exhaust",
        "vulnerable", "vuln", "osty", "doom", "soul", "forge",
        "stars", "star", "arrows", "arrow", "melody", "block", "defense", "defensive", "orbs", "orb",
    };

    private static readonly string[] BuildVerbs =
    {
        "lean into", "lean toward", "lean towards", "lean",
        "build into", "build toward", "build towards", "build",
        "pivot into", "pivot to", "pivot toward", "pivot",
        "tilt toward", "tilt towards", "tilt to", "tilt",
        "draft", "spec into", "spec", "force", "go", "play",
    };

    /// <summary>
    /// Computes conversational sampling temperature for <c>FREE_CHAT</c> scaled by Bot Insanity (1..5):
    /// 1 -> 0.68, 2 -> 0.73, 3 (default) -> 0.78, 4 -> 0.85, 5 -> 0.92.
    /// </summary>
    public static float GetFreeChatTemperature(int botInsanityLevel)
    {
        int clamped = Math.Clamp(botInsanityLevel, 1, 5);
        return clamped switch
        {
            1 => 0.68f,
            2 => 0.73f,
            3 => 0.78f,
            4 => 0.85f,
            _ => 0.92f,
        };
    }

    /// <summary>
    /// Routes a typed player chat message into either <c>DIRECTIVE</c> (low temperature, crisp <c>[CMD:...]</c>)
    /// or <c>FREE_CHAT</c> (conversational temperature scaled by <paramref name="botInsanityLevel"/>).
    /// </summary>
    public static FreeChatRouteDecision Route(string? userMessage, int botInsanityLevel = 3)
    {
        if (IsTacticalDirective(userMessage))
        {
            return new FreeChatRouteDecision
            {
                Mode = ModeDirective,
                Temperature = DirectiveTemperature,
                MaxTokens = DirectiveMaxTokens,
                TimeoutMs = FreeChatTimeoutMs,
            };
        }

        return new FreeChatRouteDecision
        {
            Mode = ModeFreeChat,
            Temperature = GetFreeChatTemperature(botInsanityLevel),
            MaxTokens = FreeChatMaxTokens,
            TimeoutMs = FreeChatTimeoutMs,
        };
    }

    /// <summary>
    /// Returns <c>true</c> if <paramref name="userMessage"/> is a clear tactical command
    /// (<c>focus</c>, <c>wait</c>, <c>go</c>, <c>block</c>, <c>aggro</c>, <c>use/save pot</c>,
    /// <c>mend</c>, <c>lean/build &lt;arch&gt;</c>, etc.), and <c>false</c> for conversational chat.
    /// </summary>
    public static bool IsTacticalDirective(string? userMessage)
    {
        if (string.IsNullOrWhiteSpace(userMessage)) return false;

        string trimmed = CollapseWhitespace(userMessage);
        if (trimmed.Length == 0) return false;
        string lower = trimmed.ToLowerInvariant();
        bool hasQuestionMark = lower.EndsWith("?", StringComparison.Ordinal);

        // Conversational praise / reaction openers ("nice block", "bro you're crazy", "thanks for the mend")
        // should stay FREE_CHAT unless explicitly paired with a polite command request.
        for (int i = 0; i < ConversationalReactionOpeners.Length; i++)
        {
            string opener = ConversationalReactionOpeners[i];
            if (opener.EndsWith(" ", StringComparison.Ordinal))
            {
                if (lower.StartsWith(opener, StringComparison.Ordinal))
                    return false;
            }
            else if (lower == opener)
            {
                return false;
            }
        }

        // Celebratory hype ("let's go", "lets go", "way to go", "here we go") is conversational, NOT resume!
        if (lower.StartsWith("let's go", StringComparison.Ordinal)
            || lower.StartsWith("lets go", StringComparison.Ordinal)
            || lower.StartsWith("way to go", StringComparison.Ordinal)
            || lower.StartsWith("here we go", StringComparison.Ordinal))
        {
            return false;
        }

        // Open-ended questions ("are we cooked?", "why did you block?", "should we save pot?", "what's up?")
        // are conversational FREE_CHAT; only polite imperative requests ("can you mend me?", "could you focus cultist?")
        // continue into directive checking.
        bool isPoliteRequest = false;
        string body = lower;
        if (body.StartsWith("can you ", StringComparison.Ordinal))
        {
            body = body.Substring("can you ".Length).TrimStart();
            isPoliteRequest = true;
        }
        else if (body.StartsWith("could you ", StringComparison.Ordinal))
        {
            body = body.Substring("could you ".Length).TrimStart();
            isPoliteRequest = true;
        }

        if (hasQuestionMark && !isPoliteRequest)
        {
            return false;
        }
        if (!isPoliteRequest && StartsWithQuestionWord(body))
        {
            return false;
        }

        // Strip trailing punctuation (!, ., ?) and optional leading seat/polite address prefixes
        // ("ironclad focus cultist", "please save pot", "s1 block", "hey wait").
        string core = StripTrailingPunctuation(body);
        core = StripLeadingAddressPrefixes(core);
        if (core.Length == 0) return false;

        // 1. Wait / Hold / Go (Resume)
        if (MatchesExactAny(core,
            "wait", "wait up", "wait for me", "hold", "hold up", "hold on", "stop", "pause",
            "go", "go ahead", "resume", "unpause", "continue", "keep going", "you can go"))
        {
            return true;
        }

        // 2. Focus / Target
        if (MatchesExactAny(core, "focus", "unfocus", "clear focus", "focus clear", "free target", "any target", "stop focusing"))
        {
            return true;
        }
        if (StartsWithCommandWord(core, "focus")
            || StartsWithCommandWord(core, "target")
            || StartsWithCommandWord(core, "kill")
            || StartsWithCommandWord(core, "burst")
            || StartsWithCommandWord(core, "nuke")
            || StartsWithCommandWord(core, "burn"))
        {
            return true;
        }
        if (StartsWithCommandWord(core, "hit") && !core.StartsWith("hit me up", StringComparison.Ordinal))
        {
            return true;
        }

        // 3. Potion Policy
        if (ContainsPhrase(core,
            "save pot", "save pots", "save potion", "save potions",
            "hold pot", "hold pots", "hold potion", "hold potions",
            "no pot", "no pots", "no potion", "no potions",
            "keep pot", "keep pots", "keep potion", "keep potions",
            "don't use pot", "dont use pot",
            "use pot", "use pots", "use potion", "use potions",
            "pop pot", "pop pots", "pop potion", "pop potions",
            "drink pot", "drink pots", "drink potion", "drink potions",
            "throw pot", "throw pots", "throw potion", "throw potions",
            "auto pot", "auto pots", "auto potion", "auto potions",
            "reset pot", "reset pots", "reset potion", "reset potions"))
        {
            return true;
        }

        // 4. Campfire Mend / Heal
        if (MatchesExactAny(core, "mend", "heal")
            || ContainsPhrase(core, "mend me", "heal me", "campfire heal", "campfire mend", "need mend", "need a mend", "need heal", "need a heal"))
        {
            return true;
        }

        // 5. Combat Stance (Block / Safe / Aggro / Balanced)
        if (MatchesExactAny(core,
            "block", "safe", "defend", "defensive", "turtle", "careful",
            "aggro", "aggressive", "attack", "all in", "all-in", "full send", "send it",
            "balanced", "normal")
            || ContainsPhrase(core,
                "play safe", "go safe", "play defensive", "go defensive", "be careful",
                "stack block", "block up", "full block", "more block", "prioritize block", "turtle up",
                "go aggro", "go aggressive", "play aggro", "play aggressive", "max damage", "full offense", "go face", "push damage",
                "play balanced", "go balanced", "reset stance", "normal stance", "balanced stance"))
        {
            return true;
        }

        // 6. Archetype / Build Tilt ("lean frost", "build poison", "go shiv", "frost build", "pivot to claw")
        if (MatchesArchetypeBuildDirective(core))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Sanitizes raw player text before embedding inside <c>USER: "..."</c> or <c>RECENT_CHAT:</c>,
    /// stripping control tags (<c>&lt;|...|&gt;</c>, <c>[CMD:...]</c>, <c>[SILENT]</c>, <c>[DOODLE:...]</c>,
    /// <c>[SYSTEM]</c>), prompt-header markers (<c>CTX:</c>, <c>STATE:</c>, <c>USER:</c>, etc.),
    /// newlines, and escaping double quotes so the user cannot inject synthetic prompt turns.
    /// </summary>
    public static string SanitizeUserPromptText(string? raw, int maxChars = 120)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;

        string s = raw;
        s = SpecialAngleRegex.Replace(s, " ");
        s = ControlBracketTagRegex.Replace(s, " ");
        s = TruncatedBracketTagRegex.Replace(s, " ");
        s = s.Replace("```", " ", StringComparison.Ordinal);
        s = PromptHeaderInjectionRegex.Replace(s, " ");

        // Replace double quotes with single quotes so USER: "..." framing stays unbroken
        var sb = new StringBuilder(s.Length);
        bool prevSpace = false;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (char.IsControl(c) || char.IsWhiteSpace(c))
            {
                if (!prevSpace && sb.Length > 0)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else if (c == '"')
            {
                sb.Append('\'');
                prevSpace = false;
            }
            else
            {
                sb.Append(c);
                prevSpace = false;
            }
        }

        string clean = sb.ToString().Trim();
        int limit = Math.Max(12, maxChars);
        if (clean.Length <= limit) return clean;
        return clean.Substring(0, Math.Max(1, limit - 1)).TrimEnd(' ', ',', ';', ':') + "…";
    }

    /// <summary>
    /// Formats a clean, compact <c>FREE_CHAT</c> conversational prompt aligned with both
    /// SpireGPT 135M v1.1 and 360M-Pro v1.2, containing <c>STATE:</c>, <c>PERS:</c>,
    /// optional <c>RECENT_CHAT:</c>, and <c>USER: "&lt;trimmed&gt;"</c>.
    /// </summary>
    public static string FormatFreeChatPrompt(SpireVoiceRequest req, string? moodTagOverride = null)
    {
        if (req == null) throw new ArgumentNullException(nameof(req));

        string screen = string.IsNullOrWhiteSpace(req.Screen) ? "COMBAT" : req.Screen.Trim().ToUpperInvariant();
        string personality = string.IsNullOrWhiteSpace(req.Personality) ? "Balanced" : req.Personality.Trim();
        string relation = string.IsNullOrWhiteSpace(req.RelationDynamic) ? "Neutral" : req.RelationDynamic.Trim();
        string character = string.IsNullOrWhiteSpace(req.Character) ? "Ironclad" : req.Character.Trim();

        var lines = new List<string>(5)
        {
            "<|mode:FREE_CHAT|>"
        };

        // STATE: line
        var stateParts = new List<string>(5);
        string rnd = (screen == "COMBAT" && req.RoundNumber > 0) ? $" R{req.RoundNumber}" : "";
        stateParts.Add($"A{Math.Max(1, req.Act)} F{Math.Max(1, req.Floor)} {screen}{rnd}");
        stateParts.Add($"S{req.SpeakerSeat} {character}");
        if (!string.IsNullOrWhiteSpace(req.StateSummary))
            stateParts.Add(CompactStr(req.StateSummary, 120));
        stateParts.Add($"P:{personality},{relation}");
        if (!string.IsNullOrWhiteSpace(req.CanvasEvent))
            stateParts.Add("CANVAS:" + CompactStr(req.CanvasEvent, 64));
        lines.Add("STATE: " + string.Join(" | ", stateParts));

        // PERS: line (always present for strong persona grounding)
        var persParts = new List<string>(3);
        string oceanTag = !string.IsNullOrWhiteSpace(req.OceanTag)
            ? req.OceanTag
            : BotSoul.CanonicalOceanForPersonality(personality);
        if (!string.IsNullOrWhiteSpace(oceanTag))
            persParts.Add(CompactStr(oceanTag, 40));
        else
            persParts.Add(personality);
        if (!string.IsNullOrWhiteSpace(req.Quirk))
            persParts.Add("Q:" + CompactStr(req.Quirk, 48));
        string mood = !string.IsNullOrWhiteSpace(req.MoodTag)
            ? CompactStr(req.MoodTag, 24)
            : (!string.IsNullOrWhiteSpace(moodTagOverride) ? CompactStr(moodTagOverride, 24) : "");
        if (!string.IsNullOrWhiteSpace(mood))
            persParts.Add(mood);
        lines.Add("PERS: " + string.Join(" | ", persParts));

        // RECENT_CHAT: line (last 3 turns, sanitized against tag injection)
        if (req.RecentSquadChat != null && req.RecentSquadChat.Length > 0)
        {
            var tail = new List<string>(3);
            int start = Math.Max(0, req.RecentSquadChat.Length - 3);
            for (int i = start; i < req.RecentSquadChat.Length; i++)
            {
                string cleanEntry = SanitizeUserPromptText(req.RecentSquadChat[i], 54);
                if (!string.IsNullOrEmpty(cleanEntry))
                    tail.Add(cleanEntry);
            }
            if (tail.Count > 0)
                lines.Add("RECENT_CHAT: " + string.Join(" // ", tail));
        }

        // USER: "<trimmed>" line
        string safeUser = SanitizeUserPromptText(req.RecentChat, 120);
        lines.Add($"USER: \"{safeUser}\"");

        return string.Join("\n", lines);
    }

    private static bool StartsWithQuestionWord(string lower)
    {
        return lower.StartsWith("are we ", StringComparison.Ordinal)
            || lower.StartsWith("are you ", StringComparison.Ordinal)
            || lower.StartsWith("is it ", StringComparison.Ordinal)
            || lower.StartsWith("is this ", StringComparison.Ordinal)
            || lower.StartsWith("do we ", StringComparison.Ordinal)
            || lower.StartsWith("do you ", StringComparison.Ordinal)
            || lower.StartsWith("did you ", StringComparison.Ordinal)
            || lower.StartsWith("what ", StringComparison.Ordinal)
            || lower.StartsWith("what's ", StringComparison.Ordinal)
            || lower.StartsWith("whats ", StringComparison.Ordinal)
            || lower.StartsWith("why ", StringComparison.Ordinal)
            || lower.StartsWith("how ", StringComparison.Ordinal)
            || lower.StartsWith("who ", StringComparison.Ordinal)
            || lower.StartsWith("where ", StringComparison.Ordinal)
            || lower.StartsWith("when ", StringComparison.Ordinal)
            || lower.StartsWith("should we ", StringComparison.Ordinal)
            || lower.StartsWith("should i ", StringComparison.Ordinal);
    }

    private static string StripLeadingAddressPrefixes(string lower)
    {
        string s = lower.Trim();
        // Strip at most 2 leading address/polite words (e.g., "hey ironclad, focus cultist" -> "focus cultist")
        for (int pass = 0; pass < 2; pass++)
        {
            bool stripped = false;
            for (int i = 0; i < LeadingAddressPrefixes.Length; i++)
            {
                string prefix = LeadingAddressPrefixes[i];
                if (s.Length > prefix.Length && s.StartsWith(prefix, StringComparison.Ordinal))
                {
                    char next = s[prefix.Length];
                    if (next == ' ' || next == ',' || next == ':' || next == '!')
                    {
                        string rest = s.Substring(prefix.Length).TrimStart(' ', ',', ':', '!', '-');
                        if (rest.Length > 0)
                        {
                            s = rest;
                            stripped = true;
                            break;
                        }
                    }
                }
            }
            if (!stripped) break;
        }
        return s;
    }

    private static string StripTrailingPunctuation(string s)
    {
        return s.Trim().TrimEnd('!', '.', '?', ',').Trim();
    }

    private static bool MatchesExactAny(string text, params string[] options)
    {
        for (int i = 0; i < options.Length; i++)
        {
            if (string.Equals(text, options[i], StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static bool StartsWithCommandWord(string text, string verb)
    {
        if (!text.StartsWith(verb, StringComparison.Ordinal)) return false;
        if (text.Length == verb.Length) return false;
        return text[verb.Length] == ' ';
    }

    private static bool ContainsPhrase(string haystack, params string[] phrases)
    {
        for (int i = 0; i < phrases.Length; i++)
        {
            if (MatchesWholePhrase(haystack, phrases[i]))
                return true;
        }
        return false;
    }

    private static bool MatchesWholePhrase(string haystack, string phrase)
    {
        int idx = 0;
        while ((idx = haystack.IndexOf(phrase, idx, StringComparison.Ordinal)) >= 0)
        {
            bool leftOk = idx == 0 || !char.IsLetterOrDigit(haystack[idx - 1]);
            int end = idx + phrase.Length;
            bool rightOk = end >= haystack.Length || !char.IsLetterOrDigit(haystack[end]);
            if (leftOk && rightOk) return true;
            idx = end;
        }
        return false;
    }

    private static bool MatchesArchetypeBuildDirective(string core)
    {
        // "<verb> <arch>" (e.g., "lean frost", "build poison", "go shiv", "pivot to claw")
        for (int v = 0; v < BuildVerbs.Length; v++)
        {
            string verb = BuildVerbs[v];
            if (core.Length > verb.Length + 1
                && core.StartsWith(verb, StringComparison.Ordinal)
                && core[verb.Length] == ' ')
            {
                string rest = core.Substring(verb.Length + 1).Trim();
                if (rest.StartsWith("a ", StringComparison.Ordinal)) rest = rest.Substring(2).Trim();
                if (rest.StartsWith("my ", StringComparison.Ordinal)) rest = rest.Substring(3).Trim();
                if (rest.StartsWith("your ", StringComparison.Ordinal)) rest = rest.Substring(5).Trim();
                for (int a = 0; a < ArchetypeTokens.Length; a++)
                {
                    if (MatchesWholePhrase(rest, ArchetypeTokens[a]))
                        return true;
                }
            }
        }

        // "<arch> build" or "<arch> deck" (e.g., "frost build", "poison deck")
        for (int a = 0; a < ArchetypeTokens.Length; a++)
        {
            string arch = ArchetypeTokens[a];
            if (MatchesWholePhrase(core, arch + " build") || MatchesWholePhrase(core, arch + " deck"))
                return true;
        }

        return false;
    }

    private static string CompactStr(string? s, int maxChars)
    {
        string clean = CollapseWhitespace(s);
        if (clean.Length <= maxChars) return clean;
        return clean.Substring(0, Math.Max(1, maxChars - 1)).TrimEnd(' ', ',', ';', ':') + "…";
    }

    private static string CollapseWhitespace(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return string.Empty;
        var sb = new StringBuilder(s.Length);
        bool prevSpace = false;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (char.IsWhiteSpace(c))
            {
                if (!prevSpace && sb.Length > 0)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(c);
                prevSpace = false;
            }
        }
        return sb.ToString().Trim();
    }
}
