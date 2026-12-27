using System;
using System.Globalization;
#if !WORKSHOP_BUILD
using System.Net.Http;
using System.Text;
using System.Text.Json;
#endif
using System.Threading;
using System.Threading.Tasks;
using BotTheSpire.Brain;
using BotTheSpire.Voice;

namespace BotTheSpire.Tutor;

/// <summary>
/// Built-in zero-latency grounded Grandmaster explainer.
/// Pure-C# instant explanations live in <c>LocalTacticalExplainer.Pure.cs</c>
/// (<see cref="ExplainHover(TutorCritiqueContext, HoverWhisperTier)"/>, <see cref="ExplainDeepParagraph"/>,
/// <see cref="ExplainCritiqueText"/>). This partial handles optional off-thread upgrades, which run ONLY
/// when a user explicitly configures an external Custom LLM URL (non-Workshop builds). The local 135M
/// <c>SpireGPT</c> is never consulted for Tutor explanations while
/// <see cref="EnableLocalSpireGptTutorExplanations"/> is <c>false</c>.
/// </summary>
public sealed partial class LocalTacticalExplainer : ITutorExplainer
{
    public string Name => "Local Tactical Explainer";

#if !WORKSHOP_BUILD
    private const string WarRoomAskUrl = "http://127.0.0.1:8765/api/tutor/ask";
    private static readonly HttpClient _http = new HttpClient
    {
        Timeout = TimeSpan.FromMilliseconds(2200),
    };
    private long _warRoomBackoffUntilUtcTicks;
#endif

    /// <summary>
    /// <c>true</c> iff this build honours <c>Config.CustomVoiceUrl</c> AND the user set a valid http(s) URL.
    /// Always <c>false</c> in Workshop builds (no HTTP LLM client ships there).
    /// </summary>
    public static bool IsCustomTutorLlmConfigured()
    {
#if WORKSHOP_BUILD
        return false;
#else
        return IsCustomVoiceUrlConfigured(Entry.Config?.CustomVoiceUrl);
#endif
    }

    /// <summary>Whether any async Tutor explanation upgrade may run right now (see <see cref="ShouldAttemptTutorLlmUpgrade"/>).</summary>
    public static bool AreTutorAsyncUpgradesAllowed() =>
        ShouldAttemptTutorLlmUpgrade(IsCustomTutorLlmConfigured());

    public async Task<TutorExplanation?> TryUpgradeAsync(TutorCritiqueContext ctx, CancellationToken ct)
    {
        // No Custom LLM URL (and local SpireGPT Tutor disabled) => zero async LLM calls; the grounded
        // ExplainDeepParagraph / ExplainCritiqueText already on screen is the final answer.
        bool customConfigured = IsCustomTutorLlmConfigured();
        if (!ShouldAttemptTutorLlmUpgrade(customConfigured)) return null;

        bool deepMode = ctx.IsActiveHint;
        int maxChars = deepMode ? 550 : 280;

        // 1. Primary: explicitly configured external Custom LLM URL (local SpireGPT only if re-enabled)
        ISpireVoice? voice = Entry.Voice;
        if (voice != null && voice.IsNeuralLoaded)
        {
            try
            {
                SpireVoiceRequest req = BuildTutorVoiceRequest(ctx, deepMode: deepMode, hoverTier: null);
                SpireVoiceReply reply = await voice.GenerateAsync(req, ct).ConfigureAwait(false);
                // HttpLlmVoice silently falls back to local SpireGPT when the custom endpoint is offline —
                // reject that 135M reply here so it can never reach a Tutor card.
                if (reply.IsFromNeural && !reply.IsSilent && !string.IsNullOrWhiteSpace(reply.Text)
                    && IsTutorVoiceReplySourceAllowed(reply.Source, customConfigured))
                {
                    string compacted = deepMode
                        ? CompactToParagraph(reply.Text, maxChars)
                        : CompactToTwoSentences(reply.Text, maxChars);
                    bool passesQuality = !IsHollowBoilerplate(compacted)
                        && (deepMode
                            ? (compacted.Length >= 180 && CountSentences(compacted) >= 3)
                            : compacted.Length >= 60);
                    if (passesQuality)
                    {
                        return new TutorExplanation
                        {
                            Text = compacted,
                            Source = reply.IsFromSpireGpt ? UpgradeSourceSpireGpt : UpgradeSourceCustomLlm,
                            IsAsyncUpgrade = true,
                        };
                    }
                }
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (Exception e)
            {
                Log.Warn($"[Tutor] SpireVoice upgrade failed (keeping instant explanation): {e.Message}");
            }
        }

#if WORKSHOP_BUILD
        return null;
#else
        return await TryWarRoomUpgradeAsync(ctx, deepMode: deepMode, hoverTier: null, maxChars: maxChars, ct: ct).ConfigureAwait(false);
#endif
    }

    /// <summary>
    /// Optional debounced (~350 ms linger) off-thread LLM upgrade for Hover Whisper.
    /// Returns a crisp 2-sentence upgrade only when an explicitly configured Custom LLM URL (or War Room
    /// behind it) produces non-hollow text, or <c>null</c> to keep the rich instant grounded whisper intact.
    /// </summary>
    public async Task<TutorExplanation?> TryUpgradeHoverAsync(
        TutorCritiqueContext ctx,
        HoverWhisperTier tier,
        CancellationToken ct)
    {
        bool customConfigured = IsCustomTutorLlmConfigured();
        if (!ShouldAttemptTutorLlmUpgrade(customConfigured)) return null;

        const int maxHoverChars = 220;
        ISpireVoice? voice = Entry.Voice;
        if (voice != null && voice.IsNeuralLoaded)
        {
            try
            {
                SpireVoiceRequest req = BuildTutorVoiceRequest(ctx, deepMode: false, hoverTier: tier);
                SpireVoiceReply reply = await voice.GenerateAsync(req, ct).ConfigureAwait(false);
                if (reply.IsFromNeural && !reply.IsSilent && !string.IsNullOrWhiteSpace(reply.Text)
                    && IsTutorVoiceReplySourceAllowed(reply.Source, customConfigured))
                {
                    string compacted = CompactToTwoSentences(reply.Text, maxHoverChars);
                    if (compacted.Length >= 45 && !IsHollowBoilerplate(compacted))
                    {
                        return new TutorExplanation
                        {
                            Text = compacted,
                            Source = reply.IsFromSpireGpt ? UpgradeSourceSpireGpt : UpgradeSourceCustomLlm,
                            IsAsyncUpgrade = true,
                        };
                    }
                }
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (Exception e)
            {
                Log.Warn($"[Tutor] Hover SpireVoice upgrade failed (keeping instant whisper): {e.Message}");
            }
        }

#if WORKSHOP_BUILD
        return null;
#else
        return await TryWarRoomUpgradeAsync(ctx, deepMode: false, hoverTier: tier, maxChars: maxHoverChars, ct: ct).ConfigureAwait(false);
#endif
    }

#if !WORKSHOP_BUILD
    private async Task<TutorExplanation?> TryWarRoomUpgradeAsync(
        TutorCritiqueContext ctx,
        bool deepMode,
        HoverWhisperTier? hoverTier,
        int maxChars,
        CancellationToken ct)
    {
        long nowTicks = DateTime.UtcNow.Ticks;
        if (nowTicks < Interlocked.Read(ref _warRoomBackoffUntilUtcTicks))
        {
            return null;
        }

        try
        {
            string question;
            if (hoverTier.HasValue)
            {
                question = hoverTier.Value == HoverWhisperTier.GmPick
                    ? $"In 2 crisp sentences, why is {ctx.GmActionLabel} the #1 play right now?"
                    : $"In 2 crisp sentences, how does {ctx.HumanActionLabel} compare to {ctx.GmActionLabel} here?";
            }
            else if (deepMode)
            {
                question = !string.IsNullOrWhiteSpace(ctx.HumanActionLabel)
                    ? $"Give a clear 3-4 sentence Grandmaster breakdown: why is {ctx.GmActionLabel} better than {ctx.HumanActionLabel} here, and what is the macro plan?"
                    : $"Give a clear 3-4 sentence Grandmaster breakdown of why {ctx.GmActionLabel} is the best move here and the macro plan.";
            }
            else
            {
                question = $"Why {ctx.GmActionLabel} instead of {ctx.HumanActionLabel}?";
            }

            var payload = new
            {
                question = question,
                alt_action = ctx.HumanActionLabel,
                persona = "Grandmaster",
                seat = ctx.Seat,
                alt_row = ctx.HumanActionRow >= 0 ? (int?)ctx.HumanActionRow : null,
            };
            string json = JsonSerializer.Serialize(payload);
            using StringContent content = new StringContent(json, Encoding.UTF8, "application/json");
            using HttpResponseMessage resp = await _http.PostAsync(WarRoomAskUrl, content, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                BackoffWarRoom(30);
                return null;
            }
            string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using JsonDocument doc = JsonDocument.Parse(body);
            JsonElement root = doc.RootElement;
            if (!root.TryGetProperty("ok", out JsonElement okEl) || !okEl.GetBoolean())
            {
                return null;
            }
            if (!root.TryGetProperty("answer", out JsonElement ansEl) || ansEl.ValueKind != JsonValueKind.String)
            {
                return null;
            }
            string? answer = ansEl.GetString()?.Trim();
            if (string.IsNullOrWhiteSpace(answer)) return null;

            string cleaned = deepMode
                ? CompactToParagraph(answer, maxChars)
                : CompactToTwoSentences(answer, maxChars);
            if (IsHollowBoilerplate(cleaned)) return null;
            if (hoverTier.HasValue && cleaned.Length < 45) return null;
            if (deepMode && (cleaned.Length < 180 || CountSentences(cleaned) < 3)) return null;
            if (!hoverTier.HasValue && !deepMode && cleaned.Length < 60) return null;

            string src = root.TryGetProperty("source", out JsonElement srcEl) && srcEl.GetString() == "llm"
                ? UpgradeSourceSpireScribeLlm
                : UpgradeSourceSpireScribe;
            return new TutorExplanation
            {
                Text = cleaned,
                Source = src,
                IsAsyncUpgrade = true,
            };
        }
        catch
        {
            // War Room is optional and usually not running — stay completely silent for 30s!
            BackoffWarRoom(30);
            return null;
        }
    }

    private void BackoffWarRoom(int seconds)
    {
        long until = DateTime.UtcNow.AddSeconds(seconds).Ticks;
        Interlocked.Exchange(ref _warRoomBackoffUntilUtcTicks, until);
    }
#endif

    private static SpireVoiceRequest BuildTutorVoiceRequest(
        TutorCritiqueContext ctx,
        bool deepMode,
        HoverWhisperTier? hoverTier)
    {
        string screen = ctx.Kind switch
        {
            TutorDecisionKind.CardReward => "REWARD",
            TutorDecisionKind.RestSite => "REST",
            TutorDecisionKind.Event => "EVENT",
            TutorDecisionKind.Map => "MAP",
            TutorDecisionKind.Shop => "SHOP",
            TutorDecisionKind.Relic => "RELIC",
            TutorDecisionKind.CardSelect => "CARD_SELECT",
            TutorDecisionKind.Bundle => "BUNDLE",
            _ => "COMBAT",
        };

        string stateSummary = ctx.Kind switch
        {
            TutorDecisionKind.CardReward => string.Format(
                CultureInfo.InvariantCulture,
                "{0}/{1}HP {2}g deck={3}",
                ctx.PlayerHp,
                Math.Max(1, ctx.PlayerMaxHp),
                ctx.PlayerGold,
                Math.Max(0, ctx.DeckSize)),
            TutorDecisionKind.Relic => string.Format(
                CultureInfo.InvariantCulture,
                "{0}/{1}HP {2}g relics={3}",
                ctx.PlayerHp,
                Math.Max(1, ctx.PlayerMaxHp),
                ctx.PlayerGold,
                Math.Max(0, ctx.RelicCount)),
            TutorDecisionKind.CardSelect => string.Format(
                CultureInfo.InvariantCulture,
                "{0} {1}/{2}HP deck={3}",
                string.IsNullOrEmpty(ctx.CardSelectKindName) ? "Select" : ctx.CardSelectKindName,
                ctx.PlayerHp,
                Math.Max(1, ctx.PlayerMaxHp),
                Math.Max(0, ctx.DeckSize)),
            TutorDecisionKind.Bundle => string.Format(
                CultureInfo.InvariantCulture,
                "Bundle {0}/{1}HP {2}g deck={3}{4}",
                ctx.PlayerHp,
                Math.Max(1, ctx.PlayerMaxHp),
                ctx.PlayerGold,
                Math.Max(0, ctx.DeckSize),
                !string.IsNullOrWhiteSpace(ctx.GmBundleCardsSummary) ? $" | GM:[{ctx.GmBundleCardsSummary}]" : ""),
            TutorDecisionKind.RestSite => string.Format(
                CultureInfo.InvariantCulture,
                "{0}/{1}HP{2}",
                ctx.PlayerHp,
                Math.Max(1, ctx.PlayerMaxHp),
                !string.IsNullOrEmpty(ctx.LowestAllyName)
                    ? $" | Ally:{ctx.LowestAllyName}({ctx.LowestAllyHpPct:0}%)"
                    : ""),
            TutorDecisionKind.Event => string.Format(
                CultureInfo.InvariantCulture,
                "{0}/{1}HP {2}g deck={3}{4}",
                ctx.PlayerHp,
                Math.Max(1, ctx.PlayerMaxHp),
                ctx.PlayerGold,
                Math.Max(0, ctx.DeckSize),
                !string.IsNullOrEmpty(ctx.EventTitle) ? $" | {ctx.EventTitle}" : ""),
            TutorDecisionKind.Map => string.Format(
                CultureInfo.InvariantCulture,
                "{0}/{1}HP {2}g{3}{4}",
                ctx.PlayerHp,
                Math.Max(1, ctx.PlayerMaxHp),
                ctx.PlayerGold,
                ctx.SquadAvgHpPct < 99.5f ? $" squad={ctx.SquadAvgHpPct:0}%" : "",
                !string.IsNullOrEmpty(ctx.GmRouteSummary) ? $" | GM:{ctx.GmRouteSummary}" : ""),
            TutorDecisionKind.Shop => string.Format(
                CultureInfo.InvariantCulture,
                "{0}/{1}HP {2}g deck={3}",
                ctx.PlayerHp,
                Math.Max(1, ctx.PlayerMaxHp),
                ctx.PlayerGold,
                Math.Max(0, ctx.DeckSize)),
            _ => string.Format(
                CultureInfo.InvariantCulture,
                "{0}/{1}HP {2}Blk {3}E{4}{5}",
                ctx.PlayerHp,
                Math.Max(1, ctx.PlayerMaxHp),
                ctx.PlayerBlock,
                ctx.PlayerEnergy,
                ctx.IncomingDamage > 0 ? $" inc={ctx.IncomingDamage}(u{ctx.UnblockedIncomingDamage})" : "",
                !string.IsNullOrEmpty(ctx.GmTargetName) ? $" | vs {ctx.GmTargetName}({ctx.GmTargetHp}HP)" : ""),
        };

        float? pwinPct = ctx.CalibratedPwin >= 0f && float.IsFinite(ctx.CalibratedPwin)
            ? Math.Clamp(ctx.CalibratedPwin * 100f, 0f, 100f)
            : (float?)null;
        float? deltaPp = ctx.EstimatedPwinDropPct > 0f && float.IsFinite(ctx.EstimatedPwinDropPct)
            ? -ctx.EstimatedPwinDropPct
            : (float?)null;

        int gmPct = (int)MathF.Round(Math.Clamp(ctx.GmProb * 100f, 1f, 99f));
        int humanPct = (int)MathF.Round(Math.Clamp(ctx.HumanProb * 100f, 0f, 99f));
        string pwinPrefix = pwinPct.HasValue
            ? (deltaPp.HasValue
                ? string.Format(CultureInfo.InvariantCulture, "pwin={0:0.0}%({1:+0.0;-0.0;+0.0}pp) | ", pwinPct.Value, deltaPp.Value)
                : string.Format(CultureInfo.InvariantCulture, "pwin={0:0.0}% | ", pwinPct.Value))
            : "";
        string marginPart = ctx.HasLogitGap && float.IsFinite(ctx.LogitGap)
            ? string.Format(CultureInfo.InvariantCulture, " Δ={0:+0.00;-0.00}", -ctx.LogitGap)
            : "";
        string thirdPart = !string.IsNullOrWhiteSpace(ctx.ThirdActionLabel) && ctx.ThirdProb >= 0.03f
            ? $" | #3 {ctx.ThirdActionLabel} ({(int)MathF.Round(Math.Clamp(ctx.ThirdProb * 100f, 0f, 99f))}%)"
            : "";
        string netLine = !string.IsNullOrWhiteSpace(ctx.HumanActionLabel)
            ? $"{pwinPrefix}#1 {ctx.GmActionLabel} ({gmPct}%) | #2 {ctx.HumanActionLabel} ({humanPct}%{marginPart}){thirdPart}"
            : $"{pwinPrefix}#1 {ctx.GmActionLabel} ({gmPct}%)";

        string recentQ;
        if (hoverTier.HasValue)
        {
            recentQ = hoverTier.Value == HoverWhisperTier.GmPick
                ? $"Why is {ctx.GmActionLabel} the #1 move here?"
                : $"Why {ctx.GmActionLabel} over hovered {ctx.HumanActionLabel}?";
        }
        else if (deepMode)
        {
            recentQ = !string.IsNullOrWhiteSpace(ctx.HumanActionLabel)
                ? $"Give a 3-4 sentence Grandmaster breakdown: why {ctx.GmActionLabel} over {ctx.HumanActionLabel}, and what is the macro takeaway?"
                : $"Give a 3-4 sentence Grandmaster breakdown of why {ctx.GmActionLabel} is best here and the macro takeaway.";
        }
        else
        {
            recentQ = $"Why {ctx.GmActionLabel} instead of {ctx.HumanActionLabel}?";
        }

        return new SpireVoiceRequest
        {
            Mode = "TUTOR",
            Act = TutorSemanticsPolicy.DisplayActNumber(Math.Max(0, ctx.Act - 1)),
            Floor = Math.Max(1, ctx.Floor),
            Screen = screen,
            RoundNumber = ctx.RoundNumber,
            SpeakerSeat = ctx.Seat,
            Character = Config.FormatCharTitle(ctx.CharacterEntry),
            Personality = "Grandmaster",
            OceanTag = BotSoul.CanonicalOceanForPersonality("Grandmaster"),
            StateSummary = stateSummary,
            NetLine = netLine,
            PwinPct = pwinPct,
            DeltaPwinPp = deltaPp,
            RecentChat = recentQ,
            MaxTokens = deepMode ? 128 : 56,
            Temperature = 0.0f,
            TimeoutMs = deepMode ? 2400 : 1800,
        };
    }
}
