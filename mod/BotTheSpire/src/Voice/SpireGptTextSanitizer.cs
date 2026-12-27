using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace BotTheSpire.Voice;

/// <summary>
/// Pure-C# (zero Godot / zero Entry dependency) parser and defensive sanitizer for
/// SpireGPT / custom HTTP LLM outputs and rendered speech bubbles.
/// Ensures:
///   1. Case-insensitive <c>[SILENT]</c>, <c>[DOODLE:...]</c>, and <c>[CMD:...]</c> parsing.
///   2. Strict whitelist validation of doodle names against QuickDrawLibrary + geometric co-doodles
///      (hallucinated doodle names are ignored and stripped from visible text).
///   3. Stripping of unclosed/truncated trailing control tags at <c>max_tokens</c>
///      (<c>[DOODLE:...</c>, <c>[CMD:...</c>, <c>[SILEN...</c>, <c>&lt;|...|&gt;</c>, trailing <c>CTX:...</c>).
///   4. Optional scrubbing of raw neural <c>pwin</c>/<c>Δpwin</c>/<c>-12.5pp</c>/<c>logit</c> jargon
///      outside Live Tutor mode.
/// </summary>
public static class SpireGptTextSanitizer
{
    private static readonly Regex SilentTokenRegex = new Regex(
        @"\[SILENT\]",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex DoodleTokenRegex = new Regex(
        @"\[DOODLE\s*:\s*([^\]]*)\]",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex CmdTokenRegex = new Regex(
        @"\[CMD\s*:\s*([A-Za-z_]+)(?:\s*=\s*([^\]]*))?\]",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex MalformedCmdOrDoodleRegex = new Regex(
        @"\[(?:CMD|DOODLE)\b[^\]]*\]",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Unclosed / truncated trailing tags when generation hits max_tokens
    private static readonly Regex TruncatedTagRegex = new Regex(
        @"\[(?:DOODLE|CMD|SILEN)[^\]]*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Special chat/template tokens (complete or truncated at end of generation)
    private static readonly Regex SpecialAngleTokenRegex = new Regex(
        @"<\|[^>]*>?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Trailing prompt-context bleed after spoken text
    private static readonly Regex TrailingCtxLeakRegex = new Regex(
        @"(?:\r?\n|\s+)(?:CTX|STATE|PERS|RECENT_CHAT|USER)\s*:.*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant);

    // Whole-reply prompt-header leaks (reject reply -> fallback)
    private static readonly Regex HardPromptLeakRegex = new Regex(
        @"(?:^\s*(?:<\|mode:|```|\[SYSTEM\]|(?:CTX|NET|WHY|GLOSS|OPT|FACT|CHAT|STATE|PERS|RECENT_CHAT|USER)\s*:)|```|\[SYSTEM\]|<\|mode:)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant);

    // Unambiguous chess-only hallucinations (never valid STS2 terms; real STS2 enemies Queen/Knight/King stay untouched)
    private static readonly Regex ChessHallucinationRegex = new Regex(
        @"\b(?:rook|rooks|checkmate|checkmated|castling|en\s+passant|chessboard|chessboards)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Neural pwin / Δpwin / percentage-point / logit jargon (scrubbed outside Tutor mode)
    private static readonly Regex PwinClauseRegex = new Regex(
        @"(?:Δ\s*pwin|\bdelta[\s_-]*pwin\b|\bpwin\b)\s*(?:(?:=|:|\bis\b|\bwas\b|\bat\b|\bdown\b|\bup\b|\bdrops?\b|\bdropped\b)\s*)?(?:[+-]?\d+(?:\.\d+)?\s*(?:%|pp\b))?(?:\s*\(\s*[+-]?\d+(?:\.\d+)?\s*pp\s*\))?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex DeltaPpRegex = new Regex(
        @"(?:(?<=^)|(?<=[\s(\[,;:/]))[+-]?\d+(?:\.\d+)?\s*pp\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex LogitJargonRegex = new Regex(
        @"\blogit(?:\s+gap)?\s*(?:=|:)?\s*[+-]?\d+(?:\.\d+)?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex EmptyParensRegex = new Regex(
        @"\(\s*[,;:/-]*\s*\)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> ValidNoArgCommands = new HashSet<string>(StringComparer.Ordinal)
    {
        "WAIT", "GO", "CLEAR_FOCUS", "SAVE_POTIONS", "USE_POTIONS", "AUTO_POTIONS", "MEND_ME", "NONE"
    };

    private static readonly HashSet<string> ValidArgCommands = new HashSet<string>(StringComparer.Ordinal)
    {
        "FOCUS", "TILT", "STANCE", "SEAT"
    };

    // Whitelisted doodle kinds: 20 QuickDrawLibrary classes + 4 geometric co-doodles
    private static readonly HashSet<string> ValidDoodleKinds = new HashSet<string>(StringComparer.Ordinal)
    {
        // Geometric co-doodles supported by MapDoodleCoordinator.TryExecuteVoiceDoodleOnParchment
        "x", "frame", "arrow_q", "echo",
        // QuickDrawLibrary classes (normalized with underscores)
        "skull", "campfire", "diamond", "crown", "coffee_cup",
        "moon", "sword", "lightning", "eye", "star",
        "cat", "duck", "bat", "dragon", "mushroom",
        "smiley_face", "octopus", "penguin", "fish", "sun",
    };

    public readonly struct ParsedVoiceResult
    {
        public bool IsValid { get; init; }
        public bool PromptLeakDetected { get; init; }
        public bool ChessHallucinationDetected { get; init; }
        public string Text { get; init; }
        public bool IsSilent { get; init; }
        public string? DoodleCommand { get; init; }
        public string[] DirectiveCommands { get; init; }
        public int SanitizedTags { get; init; }
        public bool JargonScrubbed { get; init; }
    }

    /// <summary>
    /// Returns <c>true</c> if <paramref name="text"/> contains an unambiguous chess-only hallucination
    /// (<c>rook</c>, <c>checkmate</c>, <c>castling</c>, <c>en passant</c>, <c>chessboard</c>)
    /// while leaving real STS2 enemies (<c>Queen</c>, <c>Knight</c>, <c>King</c>) completely untouched.
    /// </summary>
    public static bool ContainsChessHallucination(string? text) =>
        !string.IsNullOrWhiteSpace(text) && ChessHallucinationRegex.IsMatch(text);

    public static bool IsKnownDoodleKind(string? raw, out string normalizedKind)
    {
        normalizedKind = "";
        if (string.IsNullOrWhiteSpace(raw)) return false;

        string trimmed = raw.Trim().ToLowerInvariant();
        if (trimmed.Length == 0 || trimmed.Length > 40) return false;

        // Normalize spaces & hyphens to underscores
        var sb = new StringBuilder(trimmed.Length);
        bool prevUnder = false;
        for (int i = 0; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(c);
                prevUnder = false;
            }
            else if (c == ' ' || c == '_' || c == '-')
            {
                if (!prevUnder && sb.Length > 0)
                {
                    sb.Append('_');
                    prevUnder = true;
                }
            }
            else
            {
                return false;
            }
        }
        string norm = sb.ToString().Trim('_');
        if (ValidDoodleKinds.Contains(norm))
        {
            normalizedKind = norm;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Parses raw model output into clean spoken text + validated control tokens,
    /// stripping unknown/hallucinated tags, truncated trailing tags, special angle tokens,
    /// and (outside Tutor mode) raw neural pwin/pp/logit jargon.
    /// </summary>
    public static ParsedVoiceResult ParseAndSanitizeReply(
        string? rawText,
        string? mode,
        bool tutorModeEnabled = false)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return new ParsedVoiceResult { IsValid = false, Text = "", DirectiveCommands = Array.Empty<string>() };
        }

        string normMode = NormalizeMode(mode);
        string cleaned = rawText.Trim();

        if (HardPromptLeakRegex.IsMatch(cleaned))
        {
            return new ParsedVoiceResult
            {
                IsValid = false,
                PromptLeakDetected = true,
                Text = "",
                DirectiveCommands = Array.Empty<string>(),
                SanitizedTags = 1,
            };
        }

        if (ChessHallucinationRegex.IsMatch(cleaned))
        {
            return new ParsedVoiceResult
            {
                IsValid = false,
                ChessHallucinationDetected = true,
                Text = "",
                DirectiveCommands = Array.Empty<string>(),
                SanitizedTags = 1,
            };
        }

        int sanitizedTags = 0;

        // Strip trailing CTX: bleed if preceded by spoken content
        if (TrailingCtxLeakRegex.IsMatch(cleaned))
        {
            cleaned = TrailingCtxLeakRegex.Replace(cleaned, match =>
            {
                sanitizedTags++;
                return string.Empty;
            });
        }

        // Strip special angle tokens (<|im_end|>, truncated <|im_en, etc.)
        if (SpecialAngleTokenRegex.IsMatch(cleaned))
        {
            cleaned = SpecialAngleTokenRegex.Replace(cleaned, match =>
            {
                sanitizedTags++;
                return string.Empty;
            });
        }

        // Strip unclosed/truncated trailing tags ([DOODLE:duc, [CMD:FOCUS=, [SILEN)
        if (TruncatedTagRegex.IsMatch(cleaned))
        {
            cleaned = TruncatedTagRegex.Replace(cleaned, match =>
            {
                sanitizedTags++;
                return string.Empty;
            });
        }

        // 1. Check [SILENT] (case-insensitive)
        if (SilentTokenRegex.IsMatch(cleaned))
        {
            string? silentDoodle = ExtractAndValidateDoodle(ref cleaned, ref sanitizedTags);
            return new ParsedVoiceResult
            {
                IsValid = true,
                Text = "",
                IsSilent = true,
                DoodleCommand = silentDoodle,
                DirectiveCommands = Array.Empty<string>(),
                SanitizedTags = sanitizedTags,
                JargonScrubbed = false,
            };
        }

        // 2. Extract and whitelist-validate [DOODLE:...] (case-insensitive)
        string? doodleCmd = ExtractAndValidateDoodle(ref cleaned, ref sanitizedTags);

        // 3. Extract validated [CMD:...] control tokens (case-insensitive)
        var directives = new List<string>();
        cleaned = CmdTokenRegex.Replace(cleaned, match =>
        {
            string verb = match.Groups[1].Value.Trim().ToUpperInvariant();
            string? val = match.Groups[2].Success ? match.Groups[2].Value.Trim() : null;

            if (ValidNoArgCommands.Contains(verb) && string.IsNullOrEmpty(val))
            {
                directives.Add(verb);
            }
            else if (ValidArgCommands.Contains(verb) && !string.IsNullOrWhiteSpace(val)
                && val.Length <= 40
                && val.IndexOfAny(new[] { '[', ']', '{', '}', '<', '>' }) < 0)
            {
                directives.Add($"{verb}={val}");
            }
            else
            {
                // Hallucinated or malformed command tag — stripped & counted
                sanitizedTags++;
            }
            return string.Empty;
        });

        // Strip any remaining malformed [CMD...] or [DOODLE...] bracket tags
        if (MalformedCmdOrDoodleRegex.IsMatch(cleaned))
        {
            cleaned = MalformedCmdOrDoodleRegex.Replace(cleaned, match =>
            {
                sanitizedTags++;
                return string.Empty;
            });
        }

        // 4. Scrub neural pwin / Δpwin / -12.5pp / logit jargon outside Tutor mode
        bool allowPwinJargon = tutorModeEnabled || string.Equals(normMode, "TUTOR", StringComparison.Ordinal);
        bool jargonScrubbed = false;
        if (!allowPwinJargon)
        {
            cleaned = ScrubNeuralJargon(cleaned, out jargonScrubbed);
        }

        string finalText = CollapseWhitespace(cleaned);
        bool isEmpty = string.IsNullOrEmpty(finalText) && directives.Count == 0 && string.IsNullOrEmpty(doodleCmd);
        if (isEmpty)
        {
            return new ParsedVoiceResult
            {
                IsValid = false,
                Text = "",
                DirectiveCommands = Array.Empty<string>(),
                SanitizedTags = sanitizedTags,
                JargonScrubbed = jargonScrubbed,
            };
        }

        return new ParsedVoiceResult
        {
            IsValid = true,
            Text = finalText,
            IsSilent = string.IsNullOrEmpty(finalText),
            DoodleCommand = doodleCmd,
            DirectiveCommands = directives.ToArray(),
            SanitizedTags = sanitizedTags,
            JargonScrubbed = jargonScrubbed,
        };
    }

    /// <summary>
    /// Final defensive sanitizer executed immediately before rendering any speech bubble
    /// to <c>BodyLabel.Text</c>. Guarantees zero raw control tags or truncated model tokens
    /// can ever reach the player's screen.
    /// </summary>
    public static string SanitizeBubbleText(
        string? rawText,
        bool allowPwinJargon,
        out int sanitizedTags,
        out bool pwinScrubbed)
    {
        sanitizedTags = 0;
        pwinScrubbed = false;
        if (string.IsNullOrWhiteSpace(rawText)) return string.Empty;

        string s = rawText;

        if (SilentTokenRegex.IsMatch(s))
        {
            int count = 0;
            s = SilentTokenRegex.Replace(s, _ => { count++; return string.Empty; });
            sanitizedTags += count;
        }
        if (DoodleTokenRegex.IsMatch(s))
        {
            int count = 0;
            s = DoodleTokenRegex.Replace(s, _ => { count++; return string.Empty; });
            sanitizedTags += count;
        }
        if (CmdTokenRegex.IsMatch(s))
        {
            int count = 0;
            s = CmdTokenRegex.Replace(s, _ => { count++; return string.Empty; });
            sanitizedTags += count;
        }
        if (MalformedCmdOrDoodleRegex.IsMatch(s))
        {
            int count = 0;
            s = MalformedCmdOrDoodleRegex.Replace(s, _ => { count++; return string.Empty; });
            sanitizedTags += count;
        }
        if (TruncatedTagRegex.IsMatch(s))
        {
            int count = 0;
            s = TruncatedTagRegex.Replace(s, _ => { count++; return string.Empty; });
            sanitizedTags += count;
        }
        if (SpecialAngleTokenRegex.IsMatch(s))
        {
            int count = 0;
            s = SpecialAngleTokenRegex.Replace(s, _ => { count++; return string.Empty; });
            sanitizedTags += count;
        }
        if (TrailingCtxLeakRegex.IsMatch(s))
        {
            int count = 0;
            s = TrailingCtxLeakRegex.Replace(s, _ => { count++; return string.Empty; });
            sanitizedTags += count;
        }
        if (ChessHallucinationRegex.IsMatch(s))
        {
            sanitizedTags++;
            return string.Empty;
        }

        if (!allowPwinJargon)
        {
            s = ScrubNeuralJargon(s, out pwinScrubbed);
        }

        return CollapseWhitespace(s);
    }

    private static string? ExtractAndValidateDoodle(ref string text, ref int sanitizedTags)
    {
        string? found = null;
        int localSanitized = 0;
        text = DoodleTokenRegex.Replace(text, match =>
        {
            string val = match.Groups[1].Value.Trim();
            if (IsKnownDoodleKind(val, out string normalized))
            {
                if (found == null)
                    found = normalized;
            }
            else
            {
                // Hallucinated / unknown doodle name — strip & count as sanitized leak
                localSanitized++;
            }
            return string.Empty;
        });
        sanitizedTags += localSanitized;
        return found;
    }

    private static string ScrubNeuralJargon(string text, out bool scrubbed)
    {
        scrubbed = false;
        if (string.IsNullOrWhiteSpace(text)) return text;

        string s = text;
        if (PwinClauseRegex.IsMatch(s))
        {
            s = PwinClauseRegex.Replace(s, " ");
            scrubbed = true;
        }
        if (DeltaPpRegex.IsMatch(s))
        {
            s = DeltaPpRegex.Replace(s, " ");
            scrubbed = true;
        }
        if (LogitJargonRegex.IsMatch(s))
        {
            s = LogitJargonRegex.Replace(s, " ");
            scrubbed = true;
        }

        if (scrubbed)
        {
            s = EmptyParensRegex.Replace(s, " ");
            s = CollapseWhitespace(s);
            // Clean stray leading/trailing punctuation artifacts left after scrubbing
            s = s.Trim(' ', ',', ';', ':');
        }
        return s;
    }

    private static string NormalizeMode(string? mode)
    {
        string m = (mode ?? "BANTER").Trim().ToUpperInvariant();
        return m switch
        {
            "TUTOR" => "TUTOR",
            "DIRECTIVE" => "DIRECTIVE",
            "CANVAS" or "CANVAS_CHAT" => "CANVAS_CHAT",
            "FREE_CHAT" or "FREECHAT" or "CHAT" => "FREE_CHAT",
            _ => "BANTER",
        };
    }

    public static string CollapseWhitespace(string? s)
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
