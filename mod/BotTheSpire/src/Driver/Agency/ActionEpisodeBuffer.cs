using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace BotTheSpire.Driver.Agency;

/// <summary>
/// Causal explanation category for why an AI teammate committed a notable move
/// (Human-Like Models Phase 1 — Beat 2 Accountable Agency).
/// </summary>
public enum ActionCauseCode : byte
{
    OptimalPlay = 0,
    SelfPreservation = 1,
    HubrisSpike = 2,
    LethalChase = 3,
    PotionHoard = 4,
    QuirkObsession = 5,
    TeamSynergy = 6,
}

/// <summary>
/// Compact, zero-dependency episodic receipt of a single notable AI decision.
/// Stored in an 8-slot per-seat ring buffer so bots can defend their actual play
/// when interrogated by the player ("why did you block??", "wtf", or "?" ping).
/// </summary>
public readonly struct ActionEpisode
{
    public int Act { get; init; }
    public int Floor { get; init; }
    public int Turn { get; init; }
    public int SeatIndex { get; init; }
    public string BotName { get; init; }
    public string PlayedSummary { get; init; }
    public string SkippedAlternative { get; init; }
    public ActionCauseCode CauseCode { get; init; }
    public int Hp { get; init; }
    public int MaxHp { get; init; }
    public int IncomingDmg { get; init; }
    public float DeltaPwinPp { get; init; }
    public bool WasSilentCrime { get; init; }
    public ulong TimestampMs { get; init; }
    public string Screen { get; init; }
    public string CauseDetail { get; init; }
}

/// <summary>
/// Fixed 8-slot per-seat episodic action-reason ring buffer with salience-ranked
/// interrogation retrieval, grounded deadpan causal defenses (0% sycophancy / 0% apologies),
/// and compact prompt metadata ready for SpireGPT v1.2 INTERROGATE mode.
/// </summary>
public sealed class ActionEpisodeBuffer
{
    public const int MaxSeats = 4;
    public const int SlotsPerSeat = 8;

    private const float RecencyTauSec = 45f;

    private readonly object _gate = new object();
    private readonly ActionEpisode[,] _ring = new ActionEpisode[MaxSeats, SlotsPerSeat];
    private readonly int[] _writeIndex = new int[MaxSeats];
    private readonly int[] _count = new int[MaxSeats];

    private static readonly string[] BlockQueryTokens =
    {
        "block", "defend", "defended", "blocking", "shield", "turtle", "turtling", "guard", "armor", "safe", "coward"
    };

    private static readonly string[] AttackQueryTokens =
    {
        "attack", "attacked", "strike", "hit", "kill", "lethal", "dmg", "damage", "aggro", "swing", "greedy", "greed", "face", "claw"
    };

    private static readonly string[] PotionQueryTokens =
    {
        "pot", "pots", "potion", "potions", "drink", "brew", "pop", "popped", "hoard", "hoarding", "save", "saved", "waste", "wasted"
    };

    private static readonly string[] CampfireQueryTokens =
    {
        "rest", "rested", "heal", "healed", "mend", "mended", "smith", "smithed", "upgrade", "upgraded", "campfire", "dig", "lift"
    };

    private static readonly string[] MapQueryTokens =
    {
        "elite", "map", "route", "path", "shop", "event", "node", "room"
    };

    private static readonly string[] EndTurnQueryTokens =
    {
        "pass", "passed", "skip", "skipped", "end", "nothing", "afked", "afk", "idle"
    };

    private static readonly string[] BlockSummaryTokens =
    {
        "defend", "block", "shrug", "impervious", "wall", "frost", "glacier", "leap", "charge", "blur", "dodge", "backflip", "protect", "aegis", "guard", "fortify"
    };

    private static readonly string[] AttackSummaryTokens =
    {
        "strike", "bash", "cleave", "claw", "pommel", "shiv", "dagger", "blade", "slash", "smite", "bludgeon", "whirlwind", "attack", "beam", "rip", "carnage", "pummel"
    };

    private static readonly string[] PotionSummaryTokens =
    {
        "potion", "pot", "brew", "elixir", "jar", "oil", "tonic", "draught", "flask", "juice"
    };

    private static readonly string[] CampfireSummaryTokens =
    {
        "rest", "mend", "smith", "upgrade", "campfire", "dig", "lift", "heal"
    };

    private static readonly string[] MapSummaryTokens =
    {
        "elite", "shop", "map", "route", "event", "treasure"
    };

    /// <summary>Records an episode into the fixed 8-slot ring buffer for <c>episode.SeatIndex</c>.</summary>
    public void Record(ActionEpisode episode)
    {
        int seat = episode.SeatIndex;
        if (seat < 0 || seat >= MaxSeats) return;

        ActionEpisode normalized = new ActionEpisode
        {
            Act = Math.Max(1, episode.Act),
            Floor = Math.Max(1, episode.Floor),
            Turn = Math.Max(0, episode.Turn),
            SeatIndex = seat,
            BotName = string.IsNullOrWhiteSpace(episode.BotName) ? $"S{seat}" : episode.BotName.Trim(),
            PlayedSummary = (episode.PlayedSummary ?? "").Trim(),
            SkippedAlternative = (episode.SkippedAlternative ?? "").Trim(),
            CauseCode = episode.CauseCode,
            Hp = Math.Max(0, episode.Hp),
            MaxHp = Math.Max(0, episode.MaxHp),
            IncomingDmg = Math.Max(0, episode.IncomingDmg),
            DeltaPwinPp = float.IsFinite(episode.DeltaPwinPp) ? episode.DeltaPwinPp : 0f,
            WasSilentCrime = episode.WasSilentCrime,
            TimestampMs = episode.TimestampMs,
            Screen = string.IsNullOrWhiteSpace(episode.Screen) ? "COMBAT" : episode.Screen.Trim().ToUpperInvariant(),
            CauseDetail = (episode.CauseDetail ?? "").Trim(),
        };

        lock (_gate)
        {
            int idx = _writeIndex[seat];
            _ring[seat, idx] = normalized;
            _writeIndex[seat] = (idx + 1) % SlotsPerSeat;
            if (_count[seat] < SlotsPerSeat)
            {
                _count[seat]++;
            }
        }
    }

    /// <summary>Returns the number of currently stored episodes for <paramref name="seat"/> (0..8).</summary>
    public int GetCount(int seat)
    {
        if (seat < 0 || seat >= MaxSeats) return 0;
        lock (_gate)
        {
            return _count[seat];
        }
    }

    /// <summary>Returns a snapshot of stored episodes for <paramref name="seat"/> ordered newest-first.</summary>
    public ActionEpisode[] GetEpisodesNewestFirst(int seat)
    {
        if (seat < 0 || seat >= MaxSeats) return Array.Empty<ActionEpisode>();
        lock (_gate)
        {
            int n = _count[seat];
            if (n == 0) return Array.Empty<ActionEpisode>();

            ActionEpisode[] result = new ActionEpisode[n];
            int newest = (_writeIndex[seat] - 1 + SlotsPerSeat) % SlotsPerSeat;
            for (int i = 0; i < n; i++)
            {
                int slot = (newest - i + SlotsPerSeat) % SlotsPerSeat;
                result[i] = _ring[seat, slot];
            }
            return result;
        }
    }

    /// <summary>Clears episodes for a single seat.</summary>
    public void ClearSeat(int seat)
    {
        if (seat < 0 || seat >= MaxSeats) return;
        lock (_gate)
        {
            _writeIndex[seat] = 0;
            _count[seat] = 0;
            for (int i = 0; i < SlotsPerSeat; i++)
            {
                _ring[seat, i] = default;
            }
        }
    }

    /// <summary>Clears all seats at the start/end of a run.</summary>
    public void ResetRun()
    {
        lock (_gate)
        {
            Array.Clear(_ring, 0, _ring.Length);
            Array.Clear(_writeIndex, 0, _writeIndex.Length);
            Array.Clear(_count, 0, _count.Length);
        }
    }

    /// <summary>
    /// Retrieves the single most salient recent episode for <paramref name="seat"/> given a player
    /// interrogation query (e.g. "why did you block", "why didn't you attack", "wtf", "bro why", "?").
    /// </summary>
    public ActionEpisode? RetrieveMostRelevantEpisode(int seat, string? queryText, ulong nowMs)
    {
        if (seat < 0 || seat >= MaxSeats) return null;
        string[] queryTokens = Tokenize(queryText);

        lock (_gate)
        {
            int n = _count[seat];
            if (n == 0) return null;

            int newest = (_writeIndex[seat] - 1 + SlotsPerSeat) % SlotsPerSeat;
            ActionEpisode best = default;
            float bestScore = float.NegativeInfinity;

            for (int i = 0; i < n; i++)
            {
                int slot = (newest - i + SlotsPerSeat) % SlotsPerSeat;
                ActionEpisode ep = _ring[seat, slot];
                float score = ScoreEpisode(ep, queryTokens, nowMs, recencyRank: i);
                if (score > bestScore)
                {
                    bestScore = score;
                    best = ep;
                }
            }

            return best;
        }
    }

    /// <summary>
    /// Retrieves the most salient episode across a set of candidate AI seats when the player's
    /// interrogation doesn't name a specific bot.
    /// </summary>
    public ActionEpisode? RetrieveMostRelevantAcrossSeats(
        IReadOnlyList<int> candidateSeats,
        string? queryText,
        ulong nowMs,
        out int matchedSeat)
    {
        matchedSeat = -1;
        if (candidateSeats == null || candidateSeats.Count == 0) return null;
        string[] queryTokens = Tokenize(queryText);

        lock (_gate)
        {
            ActionEpisode? best = null;
            float bestScore = float.NegativeInfinity;

            for (int c = 0; c < candidateSeats.Count; c++)
            {
                int seat = candidateSeats[c];
                if (seat < 0 || seat >= MaxSeats) continue;
                int n = _count[seat];
                if (n == 0) continue;

                int newest = (_writeIndex[seat] - 1 + SlotsPerSeat) % SlotsPerSeat;
                for (int i = 0; i < n; i++)
                {
                    int slot = (newest - i + SlotsPerSeat) % SlotsPerSeat;
                    ActionEpisode ep = _ring[seat, slot];
                    float score = ScoreEpisode(ep, queryTokens, nowMs, recencyRank: i);
                    if (score > bestScore)
                    {
                        bestScore = score;
                        best = ep;
                        matchedSeat = seat;
                    }
                }
            }

            return best;
        }
    }

    /// <summary>
    /// Detects whether a player chat message is a Beat 2 interrogation ("why did you...", "wtf",
    /// "bro why", "what was that", "?", "Silent??") rather than a routine command or praise.
    /// </summary>
    public static bool IsInterrogationQuery(string? rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return false;
        string trimmed = rawText.Trim();
        string lower = trimmed.ToLowerInvariant();

        if (trimmed == "?" || trimmed == "??" || trimmed == "???" || trimmed.EndsWith("??", StringComparison.Ordinal))
        {
            return true;
        }

        if (lower.StartsWith("why ", StringComparison.Ordinal)
            || lower == "why"
            || lower == "why?"
            || lower.Contains(" why ", StringComparison.Ordinal)
            || lower.Contains("why did", StringComparison.Ordinal)
            || lower.Contains("why didn't", StringComparison.Ordinal)
            || lower.Contains("why didnt", StringComparison.Ordinal)
            || lower.Contains("why would", StringComparison.Ordinal)
            || lower.Contains("why not", StringComparison.Ordinal)
            || lower.Contains("bro why", StringComparison.Ordinal)
            || lower.Contains("bruh why", StringComparison.Ordinal)
            || lower.Contains("what was that", StringComparison.Ordinal)
            || lower.Contains("what are you doing", StringComparison.Ordinal)
            || lower.Contains("what were you doing", StringComparison.Ordinal)
            || lower.Contains("what the hell", StringComparison.Ordinal)
            || lower.Contains("what the fuck", StringComparison.Ordinal)
            || lower.Contains("explain", StringComparison.Ordinal)
            || ContainsWholeWord(lower, "wtf"))
        {
            return true;
        }

        if (trimmed.EndsWith("?", StringComparison.Ordinal))
        {
            // Short pointed questions like "block?", "potion?", "Silent?", "hello?"
            string[] words = Tokenize(lower);
            if (words.Length >= 1 && words.Length <= 5)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Formats a grounded, deadpan, non-sycophantic first-person causal defense citing real HP,
    /// incoming damage, played move, skipped alternative, and/or quirk (0% apologies, 0% engine jargon).
    /// </summary>
    public static string BuildGroundedDefenseReply(ActionEpisode ep, string? personality, string? quirk)
    {
        string normPers = NormalizePersonality(personality);
        string played = string.IsNullOrWhiteSpace(ep.PlayedSummary) ? "that line" : ep.PlayedSummary.Trim();
        string skipped = (ep.SkippedAlternative ?? "").Trim();
        string cleanQuirk = (quirk ?? "").Trim();
        string hpTag = ep.MaxHp > 0
            ? string.Format(CultureInfo.InvariantCulture, "{0}/{1} HP", ep.Hp, ep.MaxHp)
            : string.Format(CultureInfo.InvariantCulture, "{0} HP", ep.Hp);

        if (normPers == "Stoic")
        {
            return BuildStoicDefense(ep, played, skipped, hpTag, cleanQuirk);
        }
        if (normPers == "Clown")
        {
            return BuildClownDefense(ep, played, skipped, hpTag, cleanQuirk);
        }

        return ep.CauseCode switch
        {
            ActionCauseCode.SelfPreservation => ep.IncomingDmg > 0
                ? normPers switch
                {
                    "Tryhard" => !string.IsNullOrEmpty(skipped)
                        ? $"{ep.IncomingDmg} incoming at {hpTag} — {played} over {skipped} keeps me in the fight."
                        : $"{ep.IncomingDmg} incoming at {hpTag}; {played} was the only survival line.",
                    "Gremlin" => $"I'm at {hpTag} with {ep.IncomingDmg} incoming — took {played}, you face-tank it next time.",
                    "HypeMan" => $"Sitting at {hpTag} with {ep.IncomingDmg} incoming — locked in {played} so we stay standing!",
                    _ => $"I'm at {hpTag} with {ep.IncomingDmg} incoming — played {played}, you take the hit.",
                }
                : !string.IsNullOrEmpty(skipped)
                    ? $"I'm at {hpTag} — played {played} over {skipped} to stay alive."
                    : $"I'm at {hpTag} — {played} keeps me upright.",

            ActionCauseCode.HubrisSpike => normPers switch
            {
                "Gremlin" => !string.IsNullOrEmpty(skipped)
                    ? $"Sitting at {hpTag} and sent {played} over {skipped} — scared money doesn't clear!"
                    : $"At {hpTag} and full-sent {played} — live a little!",
                "HypeMan" => $"We had {hpTag} — ran {played} for tempo, trust the vision!",
                "Tryhard" => !string.IsNullOrEmpty(skipped)
                    ? $"At {hpTag} I had room to grease {played} over {skipped} for tempo."
                    : $"Had {hpTag} to burn; {played} accelerates the fight.",
                _ => !string.IsNullOrEmpty(skipped)
                    ? $"Had {hpTag} to work with and sent {played} over {skipped} — trust the process."
                    : $"Had {hpTag} and committed to {played} — worth the swing.",
            },

            ActionCauseCode.LethalChase => !string.IsNullOrEmpty(skipped)
                ? normPers == "Gremlin"
                    ? $"Sent {played} over {skipped} — dead enemies deal zero damage!"
                    : $"Went {played} over {skipped} at {hpTag} — dead enemies don't swing back."
                : $"Committed to {played} at {hpTag} to close the kill.",

            ActionCauseCode.PotionHoard => !string.IsNullOrEmpty(skipped)
                ? $"Holding {skipped} for a real emergency — I'm at {hpTag}, {played} gets us through."
                : !string.IsNullOrEmpty(cleanQuirk) && cleanQuirk.Contains("potion", StringComparison.OrdinalIgnoreCase)
                    ? $"Not burning a potion at {hpTag} — {played} is plenty, save it for the boss."
                    : $"Saving potions for the boss at {hpTag} — {played} is fine.",

            ActionCauseCode.QuirkObsession => !string.IsNullOrEmpty(cleanQuirk)
                ? normPers == "Gremlin"
                    ? $"Played {played} at {hpTag} ({cleanQuirk}) — math is fake, trust the process!"
                    : $"Played {played} at {hpTag} — {cleanQuirk}, trust the process."
                : !string.IsNullOrEmpty(skipped)
                    ? $"Went {played} over {skipped} at {hpTag} — had the combo live, trust the process."
                    : $"Had {played} live at {hpTag}, trust the process.",

            ActionCauseCode.TeamSynergy => !string.IsNullOrEmpty(skipped)
                ? $"Played {played} over {skipped} at {hpTag} to set up the squad."
                : $"Ran {played} at {hpTag} to keep the squad rolling.",

            _ => ep.IncomingDmg > 0
                ? !string.IsNullOrEmpty(skipped)
                    ? $"{played} over {skipped} was the cleanest line at {hpTag} with {ep.IncomingDmg} incoming."
                    : $"{played} was the clean line at {hpTag} with {ep.IncomingDmg} incoming."
                : !string.IsNullOrEmpty(skipped)
                    ? $"{played} beat {skipped} at {hpTag} — clean line."
                    : $"{played} was the clean line at {hpTag}.",
        };
    }

    /// <summary>
    /// Formats a compact (&lt;25 token) structured receipt line ready for SpireGPT v1.2 INTERROGATE mode.
    /// </summary>
    public static string FormatEpisodePromptContext(ActionEpisode ep)
    {
        string played = SanitizePromptField(ep.PlayedSummary, "unknown");
        string skipped = SanitizePromptField(ep.SkippedAlternative, "none");
        string cause = FormatCauseToken(ep.CauseCode);
        string hp = ep.MaxHp > 0
            ? string.Format(CultureInfo.InvariantCulture, "{0}/{1}", ep.Hp, ep.MaxHp)
            : ep.Hp.ToString(CultureInfo.InvariantCulture);

        StringBuilder sb = new StringBuilder(128);
        sb.Append("EP: took=").Append(played);
        sb.Append(" | skipped=").Append(skipped);
        sb.Append(" | hp=").Append(hp);
        if (ep.IncomingDmg > 0)
        {
            sb.Append(" | inc=").Append(ep.IncomingDmg.ToString(CultureInfo.InvariantCulture));
        }
        sb.Append(" | cause=").Append(cause);
        if (ep.WasSilentCrime)
        {
            sb.Append(" | silent_crime=1");
        }
        return sb.ToString();
    }

    private static string BuildClownDefense(ActionEpisode ep, string played, string skipped, string hpTag, string cleanQuirk)
    {
        return ep.CauseCode switch
        {
            ActionCauseCode.SelfPreservation => ep.IncomingDmg > 0
                ? $"{ep.IncomingDmg} incoming at {hpTag} — played {played}. calculated. do not check the math."
                : $"Played {played} at {hpTag}. calculated. do not check the math.",
            ActionCauseCode.HubrisSpike => !string.IsNullOrEmpty(skipped)
                ? $"Sent {played} over {skipped} at {hpTag}. the bit required it."
                : $"Played {played} at {hpTag}. the bit required it.",
            ActionCauseCode.LethalChase => $"Sent {played} at {hpTag}. honk. next question.",
            ActionCauseCode.PotionHoard => !string.IsNullOrEmpty(skipped)
                ? $"Holding {skipped} at {hpTag}, played {played}. trust the circus."
                : $"Played {played} at {hpTag}. trust the circus.",
            ActionCauseCode.QuirkObsession => !string.IsNullOrEmpty(cleanQuirk)
                ? $"Played {played} at {hpTag} ({cleanQuirk}). the bit required it."
                : $"Played {played} at {hpTag}. the bit required it.",
            ActionCauseCode.TeamSynergy => $"Played {played} at {hpTag}. trust the circus.",
            _ => ep.IncomingDmg > 0
                ? $"{ep.IncomingDmg} incoming at {hpTag}, played {played}. calculated. do not check the math."
                : $"Played {played} at {hpTag}. honk. next question.",
        };
    }

    private static string BuildStoicDefense(ActionEpisode ep, string played, string skipped, string hpTag, string cleanQuirk)
    {
        return ep.CauseCode switch
        {
            ActionCauseCode.SelfPreservation => ep.IncomingDmg > 0
                ? $"{hpTag}, {ep.IncomingDmg} incoming. Played {played}."
                : $"{hpTag}. Played {played}.",
            ActionCauseCode.HubrisSpike => !string.IsNullOrEmpty(skipped)
                ? $"{hpTag}. Took {played} over {skipped}."
                : $"{hpTag}. Committed to {played}.",
            ActionCauseCode.LethalChase => $"Played {played}. Dead enemies deal zero.",
            ActionCauseCode.PotionHoard => !string.IsNullOrEmpty(skipped)
                ? $"{hpTag}. Holding {skipped}. Played {played}."
                : $"{hpTag}. Saving potion. Played {played}.",
            ActionCauseCode.QuirkObsession => !string.IsNullOrEmpty(cleanQuirk)
                ? $"{hpTag}. Played {played}. {cleanQuirk}."
                : $"{hpTag}. Played {played}.",
            ActionCauseCode.TeamSynergy => $"{hpTag}. Played {played} for squad setup.",
            _ => ep.IncomingDmg > 0
                ? $"{hpTag}, {ep.IncomingDmg} incoming. {played} was optimal."
                : $"{hpTag}. {played} was the line.",
        };
    }

    private static float ScoreEpisode(ActionEpisode ep, string[] queryTokens, ulong nowMs, int recencyRank)
    {
        float dtSec = nowMs >= ep.TimestampMs ? (nowMs - ep.TimestampMs) / 1000f : 0f;
        float recency = MathF.Exp(-dtSec / RecencyTauSec);
        // Tiny rank tie-breaker so newer records win ties with identical timestamps
        float rankTieBreak = 0.01f * (SlotsPerSeat - recencyRank) / SlotsPerSeat;

        float nonOptimalBonus = ep.CauseCode != ActionCauseCode.OptimalPlay ? 0.45f : 0f;
        float silentCrimeBonus = ep.WasSilentCrime ? 0.15f : 0f;
        float importance = MathF.Min(1f, (MathF.Abs(ep.DeltaPwinPp) / 10f) + nonOptimalBonus + silentCrimeBonus);

        float topicMatch = ComputeTopicRelevance(ep, queryTokens);

        return (0.35f * recency) + (0.30f * importance) + (0.55f * topicMatch) + rankTieBreak;
    }

    private static float ComputeTopicRelevance(ActionEpisode ep, string[] queryTokens)
    {
        if (queryTokens.Length == 0) return 0f;

        string playedLower = (ep.PlayedSummary ?? "").ToLowerInvariant();
        string skippedLower = (ep.SkippedAlternative ?? "").ToLowerInvariant();
        string detailLower = (ep.CauseDetail ?? "").ToLowerInvariant();
        string combined = playedLower + " " + skippedLower + " " + detailLower;

        float score = 0f;

        // 1. Direct token overlap (e.g., card/potion/enemy name mentioned by human)
        int directHits = 0;
        for (int i = 0; i < queryTokens.Length; i++)
        {
            string tok = queryTokens[i];
            if (tok.Length < 3 || IsStopWord(tok)) continue;
            if (playedLower.Contains(tok, StringComparison.Ordinal))
            {
                directHits += 2;
            }
            else if (skippedLower.Contains(tok, StringComparison.Ordinal) || detailLower.Contains(tok, StringComparison.Ordinal))
            {
                directHits += 1;
            }
        }
        if (directHits > 0)
        {
            score = MathF.Max(score, MathF.Min(1.0f, 0.55f + 0.20f * directHits));
        }

        // 2. Semantic bucket matching (block / attack / potion / campfire / map / pass)
        bool asksBlock = HasAnyToken(queryTokens, BlockQueryTokens);
        bool asksAttack = HasAnyToken(queryTokens, AttackQueryTokens);
        bool asksPotion = HasAnyToken(queryTokens, PotionQueryTokens);
        bool asksCampfire = HasAnyToken(queryTokens, CampfireQueryTokens);
        bool asksMap = HasAnyToken(queryTokens, MapQueryTokens);
        bool asksEndTurn = HasAnyToken(queryTokens, EndTurnQueryTokens);

        if (asksBlock)
        {
            if (ContainsAnySubstring(playedLower, BlockSummaryTokens) || ep.CauseCode == ActionCauseCode.SelfPreservation)
            {
                score = MathF.Max(score, 0.95f);
            }
            else if (ContainsAnySubstring(skippedLower, BlockSummaryTokens))
            {
                score = MathF.Max(score, 0.80f);
            }
        }

        if (asksAttack)
        {
            if (ContainsAnySubstring(playedLower, AttackSummaryTokens)
                || ep.CauseCode is ActionCauseCode.LethalChase or ActionCauseCode.HubrisSpike)
            {
                score = MathF.Max(score, 0.90f);
            }
            else if (ContainsAnySubstring(skippedLower, AttackSummaryTokens))
            {
                score = MathF.Max(score, 0.85f);
            }
        }

        if (asksPotion)
        {
            if (ContainsAnySubstring(playedLower, PotionSummaryTokens)
                || ContainsAnySubstring(skippedLower, PotionSummaryTokens)
                || ep.CauseCode == ActionCauseCode.PotionHoard)
            {
                score = MathF.Max(score, 0.98f);
            }
        }

        if (asksCampfire)
        {
            if (ep.Screen == "REST" || ContainsAnySubstring(combined, CampfireSummaryTokens))
            {
                score = MathF.Max(score, 0.95f);
            }
        }

        if (asksMap)
        {
            if (ep.Screen == "MAP" || ContainsAnySubstring(combined, MapSummaryTokens))
            {
                score = MathF.Max(score, 0.92f);
            }
        }

        if (asksEndTurn && playedLower.Contains("end turn", StringComparison.Ordinal))
        {
            score = MathF.Max(score, 0.88f);
        }

        return Math.Clamp(score, 0f, 1f);
    }

    private static string[] Tokenize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return Array.Empty<string>();
        List<string> tokens = new List<string>(8);
        StringBuilder sb = new StringBuilder(16);
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (char.IsLetterOrDigit(c) || c == '-')
            {
                sb.Append(char.ToLowerInvariant(c));
            }
            else if (sb.Length > 0)
            {
                tokens.Add(sb.ToString());
                sb.Clear();
            }
        }
        if (sb.Length > 0) tokens.Add(sb.ToString());
        return tokens.ToArray();
    }

    private static bool IsStopWord(string tok) => tok is
        "why" or "did" or "you" or "didn" or "didnt" or "not" or "bro" or "bruh" or "wtf"
        or "what" or "was" or "that" or "the" or "are" or "for" or "with" or "your" or "there" or "here" or "just";

    private static bool HasAnyToken(string[] queryTokens, string[] bucket)
    {
        for (int i = 0; i < queryTokens.Length; i++)
        {
            string q = queryTokens[i];
            for (int j = 0; j < bucket.Length; j++)
            {
                if (string.Equals(q, bucket[j], StringComparison.Ordinal)) return true;
            }
        }
        return false;
    }

    private static bool ContainsAnySubstring(string haystack, string[] needles)
    {
        if (string.IsNullOrEmpty(haystack)) return false;
        for (int i = 0; i < needles.Length; i++)
        {
            if (haystack.Contains(needles[i], StringComparison.Ordinal)) return true;
        }
        return false;
    }

    private static bool ContainsWholeWord(string haystack, string word)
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

    private static string NormalizePersonality(string? personality)
    {
        if (string.IsNullOrWhiteSpace(personality)) return "Balanced";
        string t = personality.Trim().ToLowerInvariant();
        return t switch
        {
            "stoic" => "Stoic",
            "gremlin" or "chaos gremlin" or "grem" => "Gremlin",
            "tryhard" or "try" => "Tryhard",
            "hypeman" or "hype man" or "hype" => "HypeMan",
            "clown" or "jester" or "circus" => "Clown",
            _ => "Balanced",
        };
    }

    private static string FormatCauseToken(ActionCauseCode code) => code switch
    {
        ActionCauseCode.SelfPreservation => "SELF_PRESERVATION",
        ActionCauseCode.HubrisSpike => "HUBRIS_SPIKE",
        ActionCauseCode.LethalChase => "LETHAL_CHASE",
        ActionCauseCode.PotionHoard => "POTION_HOARD",
        ActionCauseCode.QuirkObsession => "QUIRK_OBSESSION",
        ActionCauseCode.TeamSynergy => "TEAM_SYNERGY",
        _ => "OPTIMAL_PLAY",
    };

    private static string SanitizePromptField(string? value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value)) return fallback;
        string clean = value.Replace('\n', ' ').Replace('\r', ' ').Replace('|', '/').Trim();
        if (clean.Length > 36) clean = clean.Substring(0, 36).TrimEnd();
        return clean.Length > 0 ? clean : fallback;
    }
}
