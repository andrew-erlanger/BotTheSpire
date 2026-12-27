using System;
using System.Globalization;
using System.Text;
using BotTheSpire.Brain;

namespace BotTheSpire.Driver.Agency;

/// <summary>
/// Tactical directives issued by the human player that pass through Beat 3 negotiation.
/// </summary>
public enum DirectiveKind : byte
{
    UsePotions = 0,
    SavePotions = 1,
    FocusTarget = 2,
    GoAggressive = 3,
    PlaySafe = 4,
    BalancedStance = 5,
    MendMe = 6,
    MapRouteVeto = 7,
    ManualHold = 8,
}

/// <summary>
/// Outcome of Beat 3 per-seat directive negotiation.
/// </summary>
public enum NegotiationOutcome : byte
{
    Comply = 0,
    GrumbledComply = 1,
    Refuse = 2,
    CounterMend = 3,
}

/// <summary>
/// Short-term per-seat bargaining state tracked across the 18s pushback escalation window.
/// </summary>
public readonly struct PendingNegotiation
{
    public bool IsActive { get; init; }
    public int SeatIndex { get; init; }
    public DirectiveKind DirectiveKind { get; init; }
    public int AskCount { get; init; }
    public ulong FirstAskMs { get; init; }
    public ulong LastAskMs { get; init; }
    public string TargetContext { get; init; }
}

/// <summary>
/// Inputs for evaluating a single AI seat's compliance vs. pushback on a player directive.
/// </summary>
public readonly struct NegotiationRequest
{
    public int SeatIndex { get; init; }
    public DirectiveKind DirectiveKind { get; init; }
    public string BotName { get; init; }
    public string Personality { get; init; }
    public string OceanTag { get; init; }

    /// <summary>
    /// Optional explicit Agreeableness in [-1, +1] (low=-1, med=0, high=+1).
    /// When null, parsed automatically from <see cref="OceanTag"/> or <see cref="Personality"/>.
    /// </summary>
    public float? Agreeableness { get; init; }

    public string Quirk { get; init; }

    /// <summary>Directed affinity score from bot -&gt; human in [-5, +5] from BotRelationshipTracker.</summary>
    public float RelationshipScore { get; init; }

    /// <summary>Live tilt axis in [-1, +1] (higher = more tilted/stubborn).</summary>
    public float MoodTilt { get; init; }

    /// <summary>Situation urgency in [0, 1] (&gt;= 0.7f = lethal/low-HP emergency).</summary>
    public float Urgency { get; init; }

    /// <summary>BotSoul chaos tier (0=Off, 1=Subtle, 2=Spicy, 3=FullGremlin).</summary>
    public int ChaosLevel { get; init; }

    /// <summary>True when Safe Mode is active (automatically true when ChaosLevel &lt;= ChaosSubtle).</summary>
    public bool SafeMode { get; init; }

    /// <summary>Explicit bypass for QA / non-negotiable pause/reset controls.</summary>
    public bool ForceComply { get; init; }

    public int BotHp { get; init; }
    public int BotMaxHp { get; init; }
    public int HumanHp { get; init; }
    public int HumanMaxHp { get; init; }
    public string TargetContext { get; init; }
    public ulong NowMs { get; init; }
}

/// <summary>
/// Resolved Beat 3 decision for an AI seat, including mechanical enforcement flag,
/// deadpan in-character reply line, and SpireGPT v1.2 NEGOTIATE prompt context.
/// </summary>
public readonly struct NegotiationDecision
{
    public NegotiationOutcome Outcome { get; init; }
    public bool ApplyMechanicalDirective { get; init; }
    public bool CreatesMendDebt { get; init; }
    public int EscalationStep { get; init; }
    public float ComplianceProbability { get; init; }
    public bool WasSafeModeClamped { get; init; }
    public string ReplyLine { get; init; }
    public string PromptContext { get; init; }
}

/// <summary>
/// Pure-C# Beat 3 Negotiated Agency gate:
/// evaluates logistic compliance from Agreeableness, Relationship(bot, human), MoodTilt,
/// Urgency, EscalationStep (18s pushback window), Brehm Reactance, ChaosLevel, and SafeMode.
/// Enforces the non-griefing Safe-Mode invariant: urgent/lethal requests in SafeMode NEVER refuse
/// (returning GrumbledComply instead of Refuse so personality friction stays 100% alive with 0% throws).
/// </summary>
public sealed class NegotiationGate
{
    public const int MaxSeats = 4;
    public const ulong EscalationWindowMs = 18_000UL;
    public const float UrgentThreshold = 0.70f;
    private const float ReactanceDecayTauSec = 30.0f;
    private const float ReactanceBumpPerAsk = 0.45f;
    private const float MaxReactance = 2.0f;

    private readonly object _gate = new object();
    private readonly PendingNegotiation[] _pending = new PendingNegotiation[MaxSeats];
    private readonly float[] _reactance = new float[MaxSeats];
    private readonly ulong[] _reactanceLastMs = new ulong[MaxSeats];

    /// <summary>Resets all per-seat bargaining and reactance state at run boundaries.</summary>
    public void ResetRun()
    {
        lock (_gate)
        {
            Array.Clear(_pending, 0, _pending.Length);
            Array.Clear(_reactance, 0, _reactance.Length);
            Array.Clear(_reactanceLastMs, 0, _reactanceLastMs.Length);
        }
    }

    /// <summary>Clears active per-combat pending negotiations while preserving decayed run state.</summary>
    public void ResetCombat()
    {
        lock (_gate)
        {
            Array.Clear(_pending, 0, _pending.Length);
        }
    }

    /// <summary>Returns the currently tracked <see cref="PendingNegotiation"/> for <paramref name="seat"/>.</summary>
    public PendingNegotiation GetPending(int seat)
    {
        if (seat < 0 || seat >= MaxSeats) return default;
        lock (_gate)
        {
            return _pending[seat];
        }
    }

    /// <summary>Returns the current decayed Brehm reactance level for <paramref name="seat"/>.</summary>
    public float GetReactance(int seat, ulong nowMs)
    {
        if (seat < 0 || seat >= MaxSeats) return 0f;
        lock (_gate)
        {
            return ComputeDecayedReactanceLocked(seat, nowMs);
        }
    }

    /// <summary>
    /// Evaluates compliance vs. pushback for a single AI seat, updating its per-seat
    /// <see cref="PendingNegotiation"/> and Brehm reactance state.
    /// </summary>
    public NegotiationDecision Evaluate(in NegotiationRequest req, Random? rng = null)
    {
        rng ??= Random.Shared;
        int seat = req.SeatIndex;
        bool validSeat = seat >= 0 && seat < MaxSeats;

        float agreeableness = req.Agreeableness.HasValue
            ? Math.Clamp(req.Agreeableness.Value, -1f, 1f)
            : ParseOceanTrait(req.OceanTag, req.Personality, 'A');
        float relNorm = Math.Clamp(req.RelationshipScore / 5f, -1f, 1f);
        float tilt = Math.Clamp(req.MoodTilt, -1f, 1f);
        float urgency = Math.Clamp(req.Urgency, 0f, 1f);
        int chaos = BotSoul.NormalizePersonalityChaos(req.ChaosLevel);
        bool isSafeMode = req.SafeMode || chaos <= BotSoul.ChaosSubtle;
        bool isUrgent = urgency >= UrgentThreshold;

        int escalationStep = 1;
        float reactance = 0f;

        lock (_gate)
        {
            if (validSeat)
            {
                reactance = ComputeDecayedReactanceLocked(seat, req.NowMs);
                PendingNegotiation prev = _pending[seat];
                bool withinWindow = prev.IsActive
                    && prev.DirectiveKind == req.DirectiveKind
                    && req.NowMs >= prev.LastAskMs
                    && (req.NowMs - prev.LastAskMs) <= EscalationWindowMs;

                escalationStep = withinWindow ? prev.AskCount + 1 : 1;
                ulong firstAsk = withinWindow ? prev.FirstAskMs : req.NowMs;

                _pending[seat] = new PendingNegotiation
                {
                    IsActive = true,
                    SeatIndex = seat,
                    DirectiveKind = req.DirectiveKind,
                    AskCount = escalationStep,
                    FirstAskMs = firstAsk,
                    LastAskMs = req.NowMs,
                    TargetContext = req.TargetContext ?? "",
                };

                // Brehm reactance: issuing orders bumps autonomy friction (decays over 30s).
                // On Step 2 escalation of the SAME request, don't double-penalize the current check;
                // apply the bump for subsequent rapid-fire orders.
                _reactance[seat] = MathF.Min(MaxReactance, reactance + ReactanceBumpPerAsk);
                _reactanceLastMs[seat] = req.NowMs;
            }
        }

        float pComply = ComputeComplianceProbability(
            req,
            agreeableness,
            relNorm,
            tilt,
            urgency,
            escalationStep,
            reactance,
            chaos);

        NegotiationOutcome outcome;
        bool applyMechanical;
        bool createsMendDebt = false;
        bool wasSafeClamped = false;

        if (req.ForceComply || req.DirectiveKind is DirectiveKind.ManualHold or DirectiveKind.BalancedStance)
        {
            outcome = NegotiationOutcome.Comply;
            applyMechanical = true;
            pComply = 1f;
        }
        else
        {
            double roll = rng.NextDouble();
            bool wouldComply = roll < pComply;

            if (wouldComply)
            {
                applyMechanical = true;
                if (escalationStep >= 2)
                {
                    if ((req.DirectiveKind == DirectiveKind.UsePotions || req.DirectiveKind == DirectiveKind.MendMe)
                        && (agreeableness < 0f || req.RelationshipScore <= -1f || HasQuirkConflict(req)))
                    {
                        outcome = NegotiationOutcome.CounterMend;
                        createsMendDebt = true;
                    }
                    else
                    {
                        outcome = NegotiationOutcome.GrumbledComply;
                    }
                }
                else if (pComply < 0.65f || HasQuirkConflict(req) || req.RelationshipScore <= -2f)
                {
                    outcome = NegotiationOutcome.GrumbledComply;
                }
                else
                {
                    outcome = NegotiationOutcome.Comply;
                }
            }
            else
            {
                // Raw roll wants to push back / refuse.
                // CRITICAL Safe-Mode Non-Griefing Invariant:
                //   1) When SafeMode (ChaosOff / ChaosSubtle) AND urgent/lethal (Urgency >= 0.7f),
                //      NEVER return Refuse — return GrumbledComply and execute immediately!
                //   2) In ChaosOff (Pure Grandmaster), never mechanically refuse directives either.
                //   3) When SafeMode AND the human insists (EscalationStep >= 2 within the 18s window),
                //      NEVER double down — Step-2 refusals are reserved for non-safe Spicy/FullGremlin.
                //      (Lean 4 `BotTheSpireSpec.Negotiation.safe_mode_second_insist_never_refuses`;
                //      Phase 2 closed a gap where a non-urgent Safe-Mode Step-2 ask could still roll Refuse.)
                if ((isSafeMode && (isUrgent || escalationStep >= 2)) || chaos == BotSoul.ChaosOff)
                {
                    outcome = NegotiationOutcome.GrumbledComply;
                    applyMechanical = true;
                    wasSafeClamped = true;
                }
                else
                {
                    outcome = NegotiationOutcome.Refuse;
                    applyMechanical = false;
                }
            }
        }

        // Clear pending negotiation once the seat agrees (or counter-mends); keep active on Refuse so Step 2 escalates!
        if (validSeat && outcome != NegotiationOutcome.Refuse)
        {
            lock (_gate)
            {
                _pending[seat] = default;
            }
        }

        string reply = BuildNegotiationReply(req, outcome, escalationStep);
        string promptCtx = FormatNegotiatePromptContext(req, outcome, escalationStep, pComply, wasSafeClamped);

        return new NegotiationDecision
        {
            Outcome = outcome,
            ApplyMechanicalDirective = applyMechanical,
            CreatesMendDebt = createsMendDebt,
            EscalationStep = escalationStep,
            ComplianceProbability = pComply,
            WasSafeModeClamped = wasSafeClamped,
            ReplyLine = reply,
            PromptContext = promptCtx,
        };
    }

    /// <summary>
    /// Computes the raw logistic compliance probability in (0, 1) without mutating gate state.
    /// </summary>
    public static float ComputeComplianceProbability(
        in NegotiationRequest req,
        float agreeableness,
        float relNorm,
        float tilt,
        float urgency,
        int escalationStep,
        float reactance,
        int chaosLevel)
    {
        int kEsc = Math.Clamp(escalationStep - 1, 0, 2);
        float stubborn = ComputeStubbornness(req, tilt);

        float chaosFriction = BotSoul.NormalizePersonalityChaos(chaosLevel) switch
        {
            BotSoul.ChaosOff => -1.30f,
            BotSoul.ChaosSubtle => -0.35f,
            BotSoul.ChaosSpicy => 0.55f,
            _ => 1.15f,
        };

        // Logistic compliance score (docs/HUMAN_LIKE_MODELS.md §3 Beat 3)
        float logit = 0.35f
            + (1.35f * agreeableness)
            + (1.15f * relNorm)
            + (2.60f * urgency)
            + (2.35f * kEsc)
            - (1.65f * stubborn)
            - (0.75f * reactance)
            - chaosFriction;

        return Sigmoid(logit);
    }

    /// <summary>
    /// Formats compact structured prompt metadata ready for SpireGPT v1.2 NEGOTIATE mode.
    /// </summary>
    public static string FormatNegotiatePromptContext(
        in NegotiationRequest req,
        NegotiationOutcome outcome,
        int escalationStep,
        float complianceProbability,
        bool wasSafeModeClamped)
    {
        string outTok = outcome switch
        {
            NegotiationOutcome.Comply => "COMPLY",
            NegotiationOutcome.GrumbledComply => "GRUMBLE",
            NegotiationOutcome.CounterMend => "COUNTER_MEND",
            _ => "REFUSE",
        };
        string dirTok = req.DirectiveKind.ToString().ToUpperInvariant();
        string quirk = string.IsNullOrWhiteSpace(req.Quirk)
            ? "none"
            : req.Quirk.Replace('\n', ' ').Replace('|', '/').Trim();
        if (quirk.Length > 32) quirk = quirk.Substring(0, 32).TrimEnd();

        StringBuilder sb = new StringBuilder(140);
        sb.Append("NEGOTIATE: dir=").Append(dirTok);
        sb.Append(" | outcome=").Append(outTok);
        sb.Append(" | step=").Append(escalationStep.ToString(CultureInfo.InvariantCulture));
        sb.Append(" | rel=").Append(((int)MathF.Round(req.RelationshipScore)).ToString("+0;-0;0", CultureInfo.InvariantCulture));
        sb.Append(" | urg=").Append(Math.Clamp(req.Urgency, 0f, 1f).ToString("F2", CultureInfo.InvariantCulture));
        sb.Append(" | p=").Append(Math.Clamp(complianceProbability, 0f, 1f).ToString("F2", CultureInfo.InvariantCulture));
        if (wasSafeModeClamped) sb.Append(" | safe_clamped=1");
        if (quirk != "none") sb.Append(" | quirk=").Append(quirk);
        return sb.ToString();
    }

    /// <summary>
    /// Builds a deadpan, in-character negotiation reply (0% sycophancy, 0% apologies, 0% engine jargon).
    /// </summary>
    public static string BuildNegotiationReply(in NegotiationRequest req, NegotiationOutcome outcome, int escalationStep)
    {
        string pers = NormalizePersonality(req.Personality);
        string target = string.IsNullOrWhiteSpace(req.TargetContext) ? "that target" : req.TargetContext.Trim();
        bool stoic = pers == "Stoic";
        bool clown = pers == "Clown";

        if (clown)
        {
            return BuildClownNegotiationReply(req, outcome, escalationStep, target);
        }

        switch (outcome)
        {
            case NegotiationOutcome.Comply:
                return req.DirectiveKind switch
                {
                    DirectiveKind.UsePotions => stoic ? "Using potion." : pers == "Gremlin" ? "Say less, popping the juice!" : "Popping potions this fight.",
                    DirectiveKind.SavePotions => stoic ? "Holding potions." : "Holding potions for later.",
                    DirectiveKind.FocusTarget => stoic ? $"Targeting {target}." : $"Locked on {target}.",
                    DirectiveKind.GoAggressive => stoic ? "Full offense." : pers == "Gremlin" ? "Now we're talking — full send!" : "Going aggressive.",
                    DirectiveKind.PlaySafe => stoic ? "Playing defensive." : "Stacking block, playing it safe.",
                    DirectiveKind.MendMe => stoic ? "Will mend." : "Got you at the campfire.",
                    DirectiveKind.MapRouteVeto => stoic ? "Rerouting." : "Fine, switching route.",
                    _ => stoic ? "Copy." : "On it.",
                };

            case NegotiationOutcome.GrumbledComply:
                if (stoic)
                {
                    return req.DirectiveKind switch
                    {
                        DirectiveKind.UsePotions => "Fine. Using the potion.",
                        DirectiveKind.SavePotions => "Fine. Keeping potions.",
                        DirectiveKind.FocusTarget => $"Fine. Switching to {target}.",
                        DirectiveKind.GoAggressive => "Fine. Pushing damage.",
                        DirectiveKind.PlaySafe => "Fine. Blocking.",
                        DirectiveKind.MendMe => "Fine. Mending you.",
                        _ => "Fine. Doing it.",
                    };
                }
                return req.DirectiveKind switch
                {
                    DirectiveKind.UsePotions => escalationStep >= 2
                        ? "...fine, burning my good potion on you. Don't waste it."
                        : "Ugh fine, wasting my good potion on you.",
                    DirectiveKind.SavePotions => "Fine, sitting on my potions — don't complain if this gets ugly.",
                    DirectiveKind.FocusTarget => $"Fine, swapping onto {target}. Better be worth it.",
                    DirectiveKind.GoAggressive => "Fine, full send — if we eat 20 I'm blaming you.",
                    DirectiveKind.PlaySafe => pers == "Gremlin"
                        ? "Ugh fine, clicking Defend like a coward."
                        : "Fine, turtling up. Happy now?",
                    DirectiveKind.MendMe => "Fine, burning my campfire on you. Stay upright.",
                    DirectiveKind.MapRouteVeto => "Fine, skipping the fun node. Boring route it is.",
                    _ => "Ugh fine, have it your way.",
                };

            case NegotiationOutcome.CounterMend:
                if (stoic)
                {
                    return req.DirectiveKind == DirectiveKind.UsePotions
                        ? "Fine. Burning the potion. You owe a Mend."
                        : "Fine. Complying. You owe a Mend.";
                }
                return req.DirectiveKind switch
                {
                    DirectiveKind.UsePotions => "...fine, burning the pot. You owe me a Mend at the next campfire.",
                    DirectiveKind.MendMe => "Fine, I'll Mend you — next campfire is mine though.",
                    _ => "...fine, doing it. You owe me a campfire Mend for this.",
                };

            case NegotiationOutcome.Refuse:
            default:
                if (escalationStep >= 2)
                {
                    // Doubled down on Step 2+ (only occurs in Spicy/FullGremlin at high rivalry/gremlin & non-safe!)
                    if (stoic) return "No. Handle it.";
                    return req.DirectiveKind switch
                    {
                        DirectiveKind.UsePotions => "Still no. Skill issue, draw block.",
                        DirectiveKind.PlaySafe => "Still no — draw block, I'm swinging.",
                        DirectiveKind.MendMe => req.BotMaxHp > 0
                            ? $"Still no, I'm at {req.BotHp}/{req.BotMaxHp} HP. Mend yourself."
                            : "Still no, I need this campfire.",
                        _ => "Still no. Skill issue, draw block.",
                    };
                }

                if (stoic)
                {
                    return req.DirectiveKind switch
                    {
                        DirectiveKind.UsePotions => "No. Saving it for the boss.",
                        DirectiveKind.SavePotions => "No. Using it when it matters.",
                        DirectiveKind.FocusTarget => $"No. Ignoring {target} for now.",
                        DirectiveKind.PlaySafe => "No. Damage ends the fight.",
                        DirectiveKind.GoAggressive => "No. Holding block.",
                        DirectiveKind.MendMe => req.BotMaxHp > 0
                            ? $"No. At {req.BotHp}/{req.BotMaxHp} HP."
                            : "No. Need the rest.",
                        _ => "No.",
                    };
                }

                return req.DirectiveKind switch
                {
                    DirectiveKind.UsePotions => "Nah, saving it for the boss.",
                    DirectiveKind.SavePotions => "Nah, potions exist to be drunk.",
                    DirectiveKind.FocusTarget => $"Nah, {target} can wait — I have a better line.",
                    DirectiveKind.PlaySafe => "Nah, block is optional — I'm swinging.",
                    DirectiveKind.GoAggressive => "Nah, I'm not throwing my HP bar for that.",
                    DirectiveKind.MendMe => req.BotMaxHp > 0
                        ? $"Nah, I'm at {req.BotHp}/{req.BotMaxHp} HP — mend yourself."
                        : "Nah, I need this campfire for myself.",
                    DirectiveKind.MapRouteVeto => "Nah, I'm clicking the Elite anyway.",
                    _ => "Nah, I'm doing my own line.",
                };
        }
    }

    /// <summary>
    /// Parses a Big Five trait (<c>'O'</c>, <c>'C'</c>, <c>'E'</c>, <c>'A'</c>, <c>'N'</c>) from
    /// a canonical OCEAN string into <c>-1f</c> (low), <c>0f</c> (med), or <c>+1f</c> (high).
    /// </summary>
    public static float ParseOceanTrait(string? oceanTag, string? fallbackPersonality, char trait)
    {
        string normalized = BotSoul.NormalizeOcean(oceanTag, fallbackPersonality);
        char target = char.ToUpperInvariant(trait);
        string prefix = target + ":";
        int idx = normalized.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return 0f;

        int start = idx + 2;
        int end = normalized.IndexOf(' ', start);
        string lvl = (end < 0 ? normalized.Substring(start) : normalized.Substring(start, end - start))
            .Trim()
            .ToLowerInvariant();

        return lvl switch
        {
            "high" => 1f,
            "low" => -1f,
            _ => 0f,
        };
    }

    private float ComputeDecayedReactanceLocked(int seat, ulong nowMs)
    {
        float cur = _reactance[seat];
        if (cur <= 0.0001f) return 0f;
        ulong last = _reactanceLastMs[seat];
        if (nowMs <= last) return cur;
        float dtSec = (nowMs - last) / 1000f;
        return cur * MathF.Exp(-dtSec / ReactanceDecayTauSec);
    }

    private static float ComputeStubbornness(in NegotiationRequest req, float tilt)
    {
        float s = 0f;
        if (HasQuirkConflict(req))
        {
            s += 0.55f;
        }
        if (tilt > 0f)
        {
            s += 0.35f * tilt;
        }

        string pers = NormalizePersonality(req.Personality);
        if (pers == "Gremlin" && req.DirectiveKind is DirectiveKind.PlaySafe or DirectiveKind.SavePotions or DirectiveKind.MapRouteVeto)
        {
            s += 0.30f;
        }
        else if (pers == "Tryhard" && req.DirectiveKind == DirectiveKind.GoAggressive && req.BotMaxHp > 0 && (float)req.BotHp / req.BotMaxHp < 0.45f)
        {
            s += 0.30f;
        }

        if (req.DirectiveKind == DirectiveKind.MendMe && req.BotMaxHp > 0 && (float)req.BotHp / req.BotMaxHp < 0.35f)
        {
            s += 0.50f;
        }

        return Math.Clamp(s, 0f, 1.35f);
    }

    private static bool HasQuirkConflict(in NegotiationRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.Quirk)) return false;
        string q = req.Quirk.ToLowerInvariant();
        return req.DirectiveKind switch
        {
            DirectiveKind.UsePotions => q.Contains("hoards potions", StringComparison.Ordinal) || q.Contains("potion", StringComparison.Ordinal),
            DirectiveKind.PlaySafe => q.Contains("block is optional", StringComparison.Ordinal) || q.Contains("greed-clicks", StringComparison.Ordinal) || q.Contains("upgrades attacks", StringComparison.Ordinal),
            DirectiveKind.MendMe => q.Contains("hates resting", StringComparison.Ordinal),
            DirectiveKind.MapRouteVeto => q.Contains("greed-clicks elites", StringComparison.Ordinal) || q.Contains("left-side", StringComparison.Ordinal) || q.Contains("never skips a shop", StringComparison.Ordinal),
            _ => false,
        };
    }

    private static float Sigmoid(float x) => 1f / (1f + MathF.Exp(-Math.Clamp(x, -16f, 16f)));

    private static string BuildClownNegotiationReply(in NegotiationRequest req, NegotiationOutcome outcome, int escalationStep, string target)
    {
        switch (outcome)
        {
            case NegotiationOutcome.Comply:
                return req.DirectiveKind switch
                {
                    DirectiveKind.UsePotions => "the jester bows to management. popping the mystery juice.",
                    DirectiveKind.SavePotions => "the jester bows to management. keeping the flasks corked.",
                    DirectiveKind.FocusTarget => $"the jester bows to management. spotlight on {target}.",
                    DirectiveKind.GoAggressive => "bold of you to assume i have a plan. full send.",
                    DirectiveKind.PlaySafe => "the jester bows to management. raising the circus tent.",
                    DirectiveKind.MendMe => "the jester bows to management. campfire patch-up incoming.",
                    DirectiveKind.MapRouteVeto => "bold of you to assume i have a plan. fine, rerouting.",
                    _ => "the jester bows to management.",
                };

            case NegotiationOutcome.GrumbledComply:
                return req.DirectiveKind switch
                {
                    DirectiveKind.PlaySafe => "bold of you to assume i have a plan. fine.",
                    DirectiveKind.UsePotions => "the jester bows to management. burning the good juice.",
                    DirectiveKind.MapRouteVeto => "bold of you to assume i have a plan. fine, skipping the circus.",
                    _ => escalationStep >= 2
                        ? "the jester bows to management."
                        : "bold of you to assume i have a plan. fine.",
                };

            case NegotiationOutcome.CounterMend:
                return req.DirectiveKind == DirectiveKind.UsePotions
                    ? "the jester bows to management — burning the pot, you owe me a Mend."
                    : "bold of you to assume i have a plan. fine — next campfire Mend is mine.";

            case NegotiationOutcome.Refuse:
            default:
                return escalationStep >= 2
                    ? "honk. next question."
                    : req.DirectiveKind switch
                    {
                        DirectiveKind.PlaySafe => "the bit required it. swinging anyway.",
                        DirectiveKind.UsePotions => "trust the circus. saving the potion.",
                        DirectiveKind.MapRouteVeto => "honk. next question. clicking that node anyway.",
                        _ => "honk. next question.",
                    };
        }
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
}
