using System;
using System.Collections.Generic;
using System.Globalization;
using BotTheSpire.Ui;

namespace BotTheSpire.FilmRoom;

/// <summary>
/// Pure-C# (zero Godot dependencies) conversion bridge mapping live <see cref="FilmRoomRunSummary"/>
/// telemetry into a self-contained <see cref="FumbleCardPayload"/> for <see cref="FumbleCardRenderer"/>
/// and <see cref="SquadSuperlativesOverlay"/>. Linked directly into <c>BotTheSpire.Tests.csproj</c>.
/// </summary>
public static partial class FilmRoomBridge
{
    /// <summary>
    /// Returns <c>true</c> when a completed 1P Solo run has real captured Film Room content
    /// (evaluated Live Tutor decisions, captured moments/fumbles/F9 clips, or a sparkline trajectory).
    /// </summary>
    public static bool HasMeaningfulSoloContent(FilmRoomRunSummary? summary)
    {
        if (summary == null) return false;
        return summary.TotalEvaluatedDecisions > 0
            || summary.TopMoments.Count > 0
            || summary.Sparkline.Count >= 2;
    }

    /// <summary>
    /// Converts a finalized <see cref="FilmRoomRunSummary"/> into a <see cref="FumbleCardPayload"/>.
    /// Enforces strict 1P Solo invariants (zero bot seats, zero bot moments, zero bot throw, empty chat)
    /// and optionally decodes moment <see cref="FilmRoomMoment.ScreenshotPngBytes"/> via <paramref name="pngDecoder"/>.
    /// </summary>
    public static FumbleCardPayload ToCardPayloadPure(
        FilmRoomRunSummary? summary,
        Func<byte[], object?>? pngDecoder = null)
    {
        if (summary == null)
        {
            return FumbleCardPayload.CreateDemoPayload(isSolo: true, isVictory: false);
        }

        bool isSolo = summary.IsSolo;
        int finalAct = Math.Max(1, summary.FinalAct);
        int finalFloor = Math.Max(1, summary.FinalFloor);
        string hostChar = NormalizeCharacterId(summary.LocalCharacter);
        string hostName = string.IsNullOrWhiteSpace(summary.LocalPlayerName) ? "You" : summary.LocalPlayerName.Trim();
        float gmAgreeFrac = Clamp01(summary.GmAgreementPct / 100f);

        List<FumbleSparkPoint> trajectory = MapSparkline(summary.Sparkline, summary.IsVictory, finalFloor, isSolo);
        List<FumbleMomentCard> moments = MapMoments(summary, pngDecoder);
        List<FumbleWpaBar> seatWpas = MapSeatWpas(summary);

        float peakWinProb = ComputePeakWinProb(trajectory, moments, summary.IsVictory);
        int clutchTurns = CountClutchTurns(summary, moments);
        int squadSize = isSolo ? 1 : Math.Max(2, seatWpas.Count);
        float botThrowFrac = isSolo ? 0f : -MathF.Abs(SafeFinite(summary.CumulativeBotThrowPp) / 100f);
        string carryGrade = ComputeCarryGrade(summary.IsVictory, gmAgreeFrac, MathF.Abs(botThrowFrac), summary.MajorFumbleCount);

        FumbleTurnQualityBreakdown soloQuality = BuildSoloTurnQuality(summary, clutchTurns, hostChar);

        return new FumbleCardPayload
        {
            Seed = string.IsNullOrWhiteSpace(summary.SeedString) ? "UNKNOWN" : summary.SeedString.Trim(),
            IsSolo = isSolo,
            IsVictory = summary.IsVictory,
            Ascension = Math.Max(0, summary.Ascension),
            Act = finalAct,
            FinalFloor = finalFloor,
            RunDurationText = $"Floor {finalFloor}",
            HostDisplayName = hostName,
            HostCharacterId = hostChar,
            SquadSize = squadSize,
            HostGmAgreement = gmAgreeFrac,
            PeakWinProb = peakWinProb,
            ClutchTurnCount = clutchTurns,
            MajorFumbleCount = Math.Max(0, summary.MajorFumbleCount),
            CumulativeBotThrowOvercome = botThrowFrac,
            CarryGrade = carryGrade,
            Trajectory = trajectory,
            SeatWpas = seatWpas,
            SoloTurnQuality = soloQuality,
            Moments = moments,
        };
    }

    public static List<FumbleSparkPoint> MapSparkline(
        IReadOnlyList<FilmRoomPwinPoint>? points,
        bool isVictory,
        int finalFloor,
        bool isSolo)
    {
        var result = new List<FumbleSparkPoint>((points?.Count ?? 0) + 1);
        if (points != null)
        {
            for (int i = 0; i < points.Count; i++)
            {
                FilmRoomPwinPoint pt = points[i];
                if (pt == null) continue;
                float winProb = Clamp01(SafeFinite(pt.PwinPct) / 100f);
                float delta = SafeFinite(pt.DeltaPp) / 100f;
                int seat = isSolo ? 0 : pt.SeatIndex;

                string tag = "";
                string callout = "";
                if (pt.IsNotable || MathF.Abs(pt.DeltaPp) >= 12f)
                {
                    if (!isSolo && seat > 0 && pt.DeltaPp <= FilmRoomAccumulator.BotCrimeThresholdPp)
                    {
                        tag = "bot_throw";
                        callout = string.Format(CultureInfo.InvariantCulture, "BOT {0:+0;-0}% (F{1})", pt.DeltaPp, pt.Floor);
                    }
                    else if (pt.DeltaPp <= FilmRoomAccumulator.HumanFumbleThresholdPp)
                    {
                        tag = "fumble";
                        callout = string.Format(CultureInfo.InvariantCulture, "FUMBLE {0:+0;-0}% (F{1})", pt.DeltaPp, pt.Floor);
                    }
                    else if (pt.DeltaPp >= FilmRoomAccumulator.ClutchThresholdPp)
                    {
                        tag = "clutch";
                        callout = string.Format(CultureInfo.InvariantCulture, "CLUTCH +{0:0}% (F{1})", pt.DeltaPp, pt.Floor);
                    }
                }

                result.Add(new FumbleSparkPoint(
                    floor: Math.Max(1, pt.Floor),
                    act: Math.Max(1, pt.Act),
                    winProb: winProb,
                    deltaPwin: delta,
                    actorSeat: seat,
                    tag: tag,
                    calloutLabel: callout));
            }
        }

        // Ensure at least a clean 2-point trajectory ending on the actual run outcome
        int safeFloor = Math.Max(1, finalFloor);
        if (result.Count == 0)
        {
            result.Add(new FumbleSparkPoint(1, 1, 0.50f));
            result.Add(new FumbleSparkPoint(
                safeFloor,
                Math.Max(1, (safeFloor - 1) / 17 + 1),
                isVictory ? 1.0f : 0.0f,
                deltaPwin: isVictory ? +0.50f : -0.50f,
                actorSeat: 0,
                tag: isVictory ? "victory" : "defeat",
                calloutLabel: isVictory ? "100% VICTORY" : "DEFEAT"));
        }
        else
        {
            FumbleSparkPoint last = result[result.Count - 1];
            float targetEnd = isVictory ? 1.0f : 0.0f;
            if (MathF.Abs(last.WinProb - targetEnd) > 0.02f)
            {
                result.Add(new FumbleSparkPoint(
                    Math.Max(last.Floor, safeFloor),
                    last.Act,
                    targetEnd,
                    deltaPwin: targetEnd - last.WinProb,
                    actorSeat: isSolo ? 0 : -1,
                    tag: isVictory ? "victory" : "defeat",
                    calloutLabel: isVictory ? "100% VICTORY" : "DEFEAT"));
            }
            else if (string.IsNullOrEmpty(last.Tag))
            {
                last.Tag = isVictory ? "victory" : "defeat";
                last.CalloutLabel = isVictory ? "100% VICTORY" : "DEFEAT";
            }
        }

        return result;
    }

    public static List<FumbleWpaBar> MapSeatWpas(FilmRoomRunSummary summary)
    {
        // Strict 1P Solo zero-bot-clutter invariant
        if (summary.IsSolo || summary.SeatWpa == null || summary.SeatWpa.Count == 0)
        {
            return new List<FumbleWpaBar>();
        }

        var result = new List<FumbleWpaBar>(summary.SeatWpa.Count);
        for (int i = 0; i < summary.SeatWpa.Count; i++)
        {
            SeatWpaEntry s = summary.SeatWpa[i];
            if (s == null) continue;
            bool isAi = !s.IsHuman;
            float wpaFrac = SafeFinite(s.CumulativeWpaPp) / 100f;
            float gmAgree = s.IsHuman
                ? Clamp01(SafeFinite(summary.GmAgreementPct) / 100f)
                : Math.Clamp(0.76f + wpaFrac * 0.5f, 0.25f, 0.96f);

            string charId = NormalizeCharacterId(s.Character);
            string display = string.IsNullOrWhiteSpace(s.DisplayName)
                ? (s.IsHuman ? "You" : $"Bot {s.SeatIndex + 1}")
                : s.DisplayName.Trim();

            string soulTag = isAi ? ExtractShortSoulTag(s.SoulSummary) : "";
            string worstCrime = FindSeatReceiptQuote(summary.TopMoments, s.SeatIndex, isAi);
            string roleSub = BuildSeatRoleSubtitle(s, gmAgree, charId);

            result.Add(new FumbleWpaBar
            {
                Seat = s.SeatIndex,
                DisplayName = display,
                CharacterId = charId,
                IsAi = isAi,
                WpaDelta = wpaFrac,
                GmAgreement = gmAgree,
                RoleSubtitle = roleSub,
                SoulTag = soulTag,
                WorstCrimeQuote = worstCrime,
            });
        }
        return result;
    }

    public static List<FumbleMomentCard> MapMoments(
        FilmRoomRunSummary summary,
        Func<byte[], object?>? pngDecoder = null)
    {
        var result = new List<FumbleMomentCard>(summary.TopMoments?.Count ?? 0);
        if (summary.TopMoments != null)
        {
            for (int i = 0; i < summary.TopMoments.Count; i++)
            {
                FilmRoomMoment m = summary.TopMoments[i];
                if (m == null) continue;
                if (summary.IsSolo && (m.IsBot || m.Kind == FilmRoomMomentKind.BotCrime))
                {
                    continue;
                }
                result.Add(MapSingleMoment(m, summary.IsSolo, pngDecoder));
            }
        }
        return result;
    }

    public static FumbleMomentCard MapSingleMoment(
        FilmRoomMoment m,
        bool isSolo,
        Func<byte[], object?>? pngDecoder = null)
    {
        bool isBotMoment = !isSolo && (m.IsBot || m.Kind == FilmRoomMomentKind.BotCrime);
        string kindStr = m.Kind switch
        {
            FilmRoomMomentKind.BotCrime => isSolo ? "Fumble" : "BotCrime",
            FilmRoomMomentKind.ClutchPlay => "Clutch",
            FilmRoomMomentKind.ManualClip => "ManualClip",
            FilmRoomMomentKind.MapDefacement => "MapDefacement",
            _ => "Fumble",
        };

        float pBefore = Clamp01(SafeFinite(m.PwinBeforePct) / 100f);
        float pAfter = Clamp01(SafeFinite(m.PwinAfterPct) / 100f);
        float gmConf = m.GmProbPct > 0f ? Clamp01(SafeFinite(m.GmProbPct) / 100f) : 0.85f;

        var chat = new List<FumbleChatEntry>();
        if (!isSolo && m.RecentChat != null)
        {
            for (int i = 0; i < m.RecentChat.Count; i++)
            {
                FilmRoomChatLine line = m.RecentChat[i];
                if (line == null || string.IsNullOrWhiteSpace(line.Text)) continue;
                chat.Add(new FumbleChatEntry(
                    speaker: string.IsNullOrWhiteSpace(line.Speaker) ? (line.IsHuman ? "YOU" : "BOT") : line.Speaker.Trim().ToUpperInvariant(),
                    timestamp: $"F{Math.Max(1, m.Floor)}",
                    text: line.Text.Trim(),
                    isBot: !line.IsHuman));
            }
        }

        object? imageHandle = null;
        if (m.ScreenshotPngBytes is { Length: > 0 } png && pngDecoder != null)
        {
            try { imageHandle = pngDecoder(png); } catch { imageHandle = null; }
        }

        string played = string.IsNullOrWhiteSpace(m.PlayedLabel) ? "Turn Play" : m.PlayedLabel.Trim();
        string gmPick = string.IsNullOrWhiteSpace(m.GmPickLabel) ? played : m.GmPickLabel.Trim();
        string why = !string.IsNullOrWhiteSpace(m.WhyText)
            ? m.WhyText.Trim()
            : BuildFallbackWhy(m, played, gmPick, isBotMoment);
        string flavor = !string.IsNullOrWhiteSpace(m.FlavorLine)
            ? m.FlavorLine.Trim()
            : BuildFallbackFlavor(m, played, gmPick, isBotMoment);

        return new FumbleMomentCard
        {
            MomentKind = kindStr,
            Act = Math.Max(1, m.Act),
            Floor = Math.Max(1, m.Floor),
            Turn = 1,
            EncounterName = string.IsNullOrWhiteSpace(m.RoomName) ? "Spire Combat" : m.RoomName.Trim(),
            Hp = 50,
            MaxHp = 75,
            IncomingDamage = 0,
            EnergyLeft = 0,
            WinProbBefore = pBefore,
            WinProbAfter = pAfter,
            PlayedSummary = played,
            PlayedDetail = (m.Kind == FilmRoomMomentKind.ManualClip && MathF.Abs(SafeFinite(m.DeltaPp)) < 0.05f)
                ? string.Format(
                    CultureInfo.InvariantCulture,
                    "Clipped live at {0:0.0}% win probability on Act {1} Floor {2}.",
                    pAfter * 100f,
                    Math.Max(1, m.Act),
                    Math.Max(1, m.Floor))
                : string.Format(
                    CultureInfo.InvariantCulture,
                    "Win probability shifted {0:0.0}% → {1:0.0}% ({2:+0.0;-0.0}pp).",
                    pBefore * 100f,
                    pAfter * 100f,
                    SafeFinite(m.DeltaPp)),
            GmPickSummary = gmPick,
            GmPickDetail = m.GmProbPct > 0f
                ? string.Format(CultureInfo.InvariantCulture, "SpireNet Grandmaster pick ({0:0}% policy).", m.GmProbPct)
                : "SpireNet Grandmaster reference line.",
            GmConfidence = gmConf,
            GroundedWhy = why,
            CurseFlavorQuote = flavor,
            OffendingBotName = isBotMoment ? (string.IsNullOrWhiteSpace(m.ActorName) ? $"Bot {m.SeatIndex + 1}" : m.ActorName.Trim()) : null,
            OffendingBotCharacterId = isBotMoment ? NormalizeCharacterId(m.Character) : null,
            OffendingBotSoul = isBotMoment ? ExtractShortSoulTag(m.BotSoulTag) : null,
            BotTiltPercent = (isBotMoment && SafeFinite(m.DeltaPp) < -0.5f)
                ? Math.Clamp((int)MathF.Round(MathF.Abs(SafeFinite(m.DeltaPp)) * 3.2f), 25, 99)
                : null,
            BotStampLabel = m.Kind == FilmRoomMomentKind.MapDefacement
                ? "MAP VANDALISM"
                : (m.Kind == FilmRoomMomentKind.ManualClip
                    ? "SAVED CLIP"
                    : (SafeFinite(m.DeltaPp) > 0.5f
                        ? "CLUTCH PLAY"
                        : (SafeFinite(m.DeltaPp) < -0.5f ? "CERTIFIED THROW" : "RECEIPT LOGGED"))),
            RecentChat = chat,
            CapturedImageHandle = imageHandle,
        };
    }

    public static string ComputeCarryGrade(
        bool isVictory,
        float gmAgreementFrac,
        float botThrowOvercomeFrac,
        int majorFumbles)
    {
        float score = Clamp01(gmAgreementFrac) * 100f;
        if (isVictory) score += 14f;
        score += Math.Min(15f, MathF.Abs(botThrowOvercomeFrac) * 20f);
        score -= Math.Max(0, majorFumbles) * 6f;

        if (isVictory && score >= 102f) return "S+";
        if (score >= 92f) return "S";
        if (score >= 82f) return "A";
        if (score >= 72f) return "B+";
        if (score >= 60f) return "B";
        if (score >= 48f) return "C";
        return "D";
    }

    private static FumbleTurnQualityBreakdown BuildSoloTurnQuality(
        FilmRoomRunSummary summary,
        int clutchTurns,
        string hostChar)
    {
        int evalTotal = Math.Max(0, summary.TotalEvaluatedDecisions);
        int gmBest = evalTotal > 0
            ? Math.Clamp((int)MathF.Round(evalTotal * Clamp01(summary.GmAgreementPct / 100f)), 0, evalTotal)
            : 0;
        int fumbles = Math.Max(0, summary.MajorFumbleCount);
        int inaccuracies = Math.Max(0, evalTotal - gmBest - fumbles);

        return new FumbleTurnQualityBreakdown
        {
            ClutchCount = clutchTurns,
            GmBestCount = gmBest,
            InaccuracyCount = inaccuracies,
            FumbleCount = fumbles,
            MvpCardOrRelic = FormatTitleCase(hostChar),
            LowestHpSurvived = summary.IsVictory ? 1 : 0,
        };
    }

    private static float ComputePeakWinProb(
        IReadOnlyList<FumbleSparkPoint> trajectory,
        IReadOnlyList<FumbleMomentCard> moments,
        bool isVictory)
    {
        float peak = isVictory ? 1.0f : 0.0f;
        for (int i = 0; i < trajectory.Count; i++)
        {
            if (trajectory[i].WinProb > peak) peak = trajectory[i].WinProb;
        }
        for (int i = 0; i < moments.Count; i++)
        {
            if (moments[i].WinProbBefore > peak) peak = moments[i].WinProbBefore;
            if (moments[i].WinProbAfter > peak) peak = moments[i].WinProbAfter;
        }
        return Clamp01(peak > 0f ? peak : 0.50f);
    }

    private static int CountClutchTurns(FilmRoomRunSummary summary, IReadOnlyList<FumbleMomentCard> moments)
    {
        int seatClutch = 0;
        if (summary.SeatWpa != null)
        {
            for (int i = 0; i < summary.SeatWpa.Count; i++)
            {
                if (summary.SeatWpa[i].IsHuman)
                {
                    seatClutch += Math.Max(0, summary.SeatWpa[i].ClutchPlays);
                }
            }
        }
        int momentClutch = 0;
        for (int i = 0; i < moments.Count; i++)
        {
            if (string.Equals(moments[i].MomentKind, "Clutch", StringComparison.OrdinalIgnoreCase))
            {
                momentClutch++;
            }
        }
        return Math.Max(seatClutch, momentClutch);
    }

    private static string BuildSeatRoleSubtitle(SeatWpaEntry s, float gmAgree, string charId)
    {
        string charTitle = FormatTitleCase(charId);
        int gmPct = (int)MathF.Round(gmAgree * 100f);
        if (s.IsHuman)
        {
            return $"{charTitle} · {gmPct}% GM Agreement";
        }
        if (s.MajorFumbles >= 2 || s.CumulativeWpaPp <= -20f)
        {
            return $"{charTitle} · {s.MajorFumbles} Major Throws";
        }
        if (s.ClutchPlays >= 1 && s.CumulativeWpaPp > 0f)
        {
            return $"{charTitle} · {s.ClutchPlays} Clutch Plays";
        }
        return $"{charTitle} · AI Teammate";
    }

    private static string FindSeatReceiptQuote(IReadOnlyList<FilmRoomMoment>? moments, int seatIndex, bool isAi)
    {
        if (moments == null) return "";
        for (int i = 0; i < moments.Count; i++)
        {
            FilmRoomMoment m = moments[i];
            if (m != null && m.SeatIndex == seatIndex && m.IsBot == isAi)
            {
                if (!string.IsNullOrWhiteSpace(m.FlavorLine)) return $"\"{m.FlavorLine.Trim()}\"";
                if (!string.IsNullOrWhiteSpace(m.WhyText)) return $"\"{m.WhyText.Trim()}\"";
                if (!string.IsNullOrWhiteSpace(m.PlayedLabel)) return $"\"Floor {m.Floor}: {m.PlayedLabel.Trim()}\"";
            }
        }
        return "";
    }

    private static string ExtractShortSoulTag(string? rawSoul)
    {
        if (string.IsNullOrWhiteSpace(rawSoul)) return "AI BOT";
        string[] parts = rawSoul.Split('·', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2)
        {
            return parts[1].Trim().ToUpperInvariant();
        }
        string t = rawSoul.Trim();
        return t.Length > 20 ? t.Substring(0, 20).TrimEnd().ToUpperInvariant() : t.ToUpperInvariant();
    }

    private static string BuildFallbackWhy(FilmRoomMoment m, string played, string gmPick, bool isBot)
    {
        if (m.Kind == FilmRoomMomentKind.ManualClip)
        {
            return string.Format(
                CultureInfo.InvariantCulture,
                "Manually clipped with F9 at Act {0} Floor {1} ({2:0.#}% win probability).",
                Math.Max(1, m.Act),
                Math.Max(1, m.Floor),
                m.PwinAfterPct);
        }
        if (m.DeltaPp >= 0f)
        {
            return string.Format(
                CultureInfo.InvariantCulture,
                "{0} boosted win chance by +{1:0.1}pp on Floor {2}.",
                played,
                m.DeltaPp,
                Math.Max(1, m.Floor));
        }
        if (isBot)
        {
            return string.Format(
                CultureInfo.InvariantCulture,
                "{0} dropped squad win chance by {1:0.1}pp with {2} on Floor {3}.",
                string.IsNullOrWhiteSpace(m.ActorName) ? "AI Teammate" : m.ActorName,
                m.DeltaPp,
                played,
                Math.Max(1, m.Floor));
        }
        return string.Format(
            CultureInfo.InvariantCulture,
            "Playing {0} instead of {1} swung win probability by {2:0.1}pp on Floor {3}.",
            played,
            gmPick,
            m.DeltaPp,
            Math.Max(1, m.Floor));
    }

    private static string BuildFallbackFlavor(FilmRoomMoment m, string played, string gmPick, bool isBot)
    {
        if (m.Kind == FilmRoomMomentKind.ManualClip)
        {
            return "\"Clipped live for the Film Room.\"";
        }
        if (m.DeltaPp >= 0f)
        {
            return $"\"Played {played}.\nClean Grandmaster line.\"";
        }
        if (isBot)
        {
            return $"\"Played {played}.\nZero regrets.\"";
        }
        return $"\"Played {played}.\nSpireNet begged for {gmPick}.\"";
    }

    private static string NormalizeCharacterId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "IRONCLAD";
        return raw.Trim().ToUpperInvariant();
    }

    private static string FormatTitleCase(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "Ironclad";
        string low = raw.Trim().ToLowerInvariant();
        return char.ToUpperInvariant(low[0]) + low.Substring(1);
    }

    private static float SafeFinite(float v) => float.IsFinite(v) ? v : 0f;
    private static float Clamp01(float v) => !float.IsFinite(v) ? 0f : (v < 0f ? 0f : (v > 1f ? 1f : v));
}
