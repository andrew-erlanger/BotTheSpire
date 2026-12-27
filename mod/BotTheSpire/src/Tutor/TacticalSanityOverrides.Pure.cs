using System;
using System.Collections.Generic;

namespace BotTheSpire.Tutor;

/// <summary>
/// Game-free card facts fed to <see cref="TacticalSanityOverrides.IsTrueAttackSetupCard"/>
/// so Smart Human Yield can be verified exhaustively offline without Godot or STS2 types.
/// </summary>
public readonly struct AttackSetupCardFacts
{
    public string CardId { get; init; }
    public string TargetType { get; init; }
    public IEnumerable<string>? DynamicVarKeys { get; init; }
    public string DescriptionLower { get; init; }
    /// <summary>True when the targeted enemy (or any alive enemy for AoE) currently has Artifact.</summary>
    public bool EnemyHasArtifact { get; init; }
    /// <summary>True when the card explicitly targets an ally or all allies.</summary>
    public bool TargetsAllyOrTeam { get; init; }
}

/// <summary>
/// Centralized, auditable pure-C# module (zero Godot / MegaCrit dependencies) housing ALL
/// deterministic "model-underfit / zero-tactical-advantage" overrides across Live Tutor, Golf Mode,
/// Loot Screen highlighting, and Smart Human Yield:
///
/// <list type="number">
///   <item><b>Rule 1 — End-Turn No-Op Pure-Block Grace:</b> delegates to <see cref="GolfNoOpEndTurnHelper"/>
///   so skipping a provably zero-effect Defend/Deflect/Leap is never penalized.</item>
///   <item><b>Rule 2 — Smart Human Yield Attack-Setup Filter:</b> Weak reduces an enemy's outgoing damage
///   on the <i>enemy</i> turn — it NEVER increases an ally's Attack damage this turn. Weak-only cards
///   (<c>Neutralize</c>, <c>Clothesline</c>, <c>Sucker Punch</c>, <c>Crippling Cloud</c>, <c>Intimidate</c>,
///   etc.) therefore MUST NEVER make an AI bot hold/yield its Attack. Only true damage-amplifying setups
///   (Vulnerable, Mark, Lock-On, Block-strip, Talk to the Hand / Choke / Strangle, Artifact-strip before
///   Vulnerable, or party Strength/Vigor/damage auras) justify yielding.</item>
///   <item><b>Rule 3 — Loot Screen Claimable-Before-Proceed:</b> delegates to <see cref="RewardTutorHelper"/>
///   so <c>Proceed</c> never outranks free Gold, Relics, open-slot Potions, or Card Rewards.</item>
/// </list>
/// </summary>
public static class TacticalSanityOverrides
{
    // ---- Rule 2: True Attack-Setup vs Weak-Only / Non-Amplifying Debuff tables ----

    private static readonly string[] TrueAmpCardIdTokens =
    {
        // Vulnerable appliers (incl. Shockwave & Uppercut which apply Weak AND Vulnerable!)
        "BASH", "SHOCKWAVE", "UPPERCUT", "TERROR", "TRIP", "THUNDERCLAP",
        "BEAM_CELL", "INDIGNATION", "CRUSH_JOINTS", "KNOCKDOWN", "DEBILITATE",
        "CRUELTY", "MOLTEN_FIST",
        // Lock-On / Mark / Attack-hit payoff / Block-strip
        "BULLSEYE", "LOCK_ON", "LOCKON",
        "TALK_TO_THE_HAND", "CHOKE", "STRANGLE", "MELTER",
    };

    private static readonly string[] TrueAmpVarTokens =
    {
        "VULNERABLE", "MARK", "LOCKON", "CHOK", "STRANGLE",
        "DEBILITATE", "CRUELTY", "KNOCKDOWN",
    };

    private static readonly string[] TrueAmpTextTokens =
    {
        "vulnerable", "mark", "lock-on", "lock on", "choke", "strangle",
        "debilitate", "cruelty", "knockdown",
    };

    private static readonly string[] BlockStripTextTokens =
    {
        "remove all block", "removes all block",
        "remove all [gold]block", "removes all [gold]block",
    };

    // Debuffs that do NOT amplify an ally's Attack this turn (only justify yield when stripping Artifact).
    private static readonly string[] NonAmpDebuffCardIdTokens =
    {
        "NEUTRALIZE", "SUCKER", "CLOTHESLINE", "BLIND", "DISARM", "INTIMIDATE",
        "PIERCING_WAIL", "MALAISE", "CRIPPLING", "BOUNCING_FLASK", "DEADLY_POISON",
        "NOXIOUS", "CORPSE_EXPLOSION", "GO_FOR_THE_EYES", "SASH_WHIP",
        "WAVE_OF_THE_HAND", "DARK_SHACKLES", "DOOM",
    };

    private static readonly string[] NonAmpDebuffVarTokens =
    {
        "WEAK", "FRAIL", "POISON", "DOOM", "SICEM",
        "WASTEAWAY", "MINDROT", "LULLABY", "SLOTH", "SAPPING", "STRENGTHLOSS",
    };

    private static readonly string[] NonAmpDebuffTextTokens =
    {
        "weak", "frail", "poison", "doom", "strength",
    };

    private static readonly string[] TeamTextTokens =
    {
        "all players", "all allies", "another player", "an ally", "allies gain", "allies ", "teammate",
    };

    private static readonly string[] PartyDamageBuffTokens =
    {
        "strength", "vigor", "damage", "vulnerable", "double", "triple",
    };

    // =========================================================================
    //  RULE 1: END-TURN NO-OP PURE-BLOCK GRACE (delegates to GolfNoOpEndTurnHelper)
    // =========================================================================

    public static bool IsWhitelistedPureBlockCardId(string? cardId) =>
        GolfNoOpEndTurnHelper.IsWhitelistedPureBlockCardId(cardId);

    public static NoOpEndTurnDecision EvaluateNoOpEndTurn(
        IReadOnlyList<NoOpEndTurnMove>? moves,
        NoOpEndTurnBoard? board) =>
        GolfNoOpEndTurnHelper.Evaluate(moves, board);

    public static TutorGolfGradeInput ApplyEndTurnForgiveness(
        TutorGolfGradeInput input,
        NoOpEndTurnDecision? decision) =>
        GolfNoOpEndTurnHelper.ApplyForgiveness(input, decision);

    public static string FormatEndTurnForgiveLogLine(
        NoOpEndTurnDecision decision,
        NoOpEndTurnBoard? board,
        string mode) =>
        GolfNoOpEndTurnHelper.FormatForgiveLogLine(decision, board, mode);

    public static string BuildEndTurnForgiveExplanation(
        NoOpEndTurnDecision decision,
        NoOpEndTurnBoard? board) =>
        GolfNoOpEndTurnHelper.BuildForgiveExplanation(decision, board);

    public static string? FindNoOpEndTurnBoardBlocker(NoOpEndTurnBoard? board) =>
        GolfNoOpEndTurnHelper.FindBoardBlocker(board);

    // =========================================================================
    //  RULE 2: SMART HUMAN YIELD ATTACK-SETUP FILTER
    // =========================================================================

    /// <summary>
    /// True ONLY when <paramref name="facts"/> describes a card that genuinely amplifies an ally's
    /// follow-up Attack this turn (Vulnerable, Mark, Lock-On, Block-strip, Choke/Strangle/Talk to the Hand,
    /// stripping Artifact via a debuff so an ally can land Vulnerable, or a party Strength/Vigor/damage aura).
    ///
    /// <para>Weak-only cards (<c>Neutralize</c>, <c>Clothesline</c>, <c>Sucker Punch</c>, <c>Crippling Cloud</c>,
    /// <c>Intimidate</c>, <c>Blind</c>, etc.) ALWAYS return <c>false</c> when <see cref="AttackSetupCardFacts.EnemyHasArtifact"/>
    /// is <c>false</c>.</para>
    /// </summary>
    public static bool IsTrueAttackSetupCard(in AttackSetupCardFacts facts, out string reason)
    {
        if (facts.TargetsAllyOrTeam)
        {
            reason = "ally_target";
            return true;
        }

        string targetType = (facts.TargetType ?? "").Trim();
        if (string.Equals(targetType, "AnyAlly", StringComparison.OrdinalIgnoreCase)
            || string.Equals(targetType, "AllAllies", StringComparison.OrdinalIgnoreCase))
        {
            reason = "ally_target";
            return true;
        }

        string text = (facts.DescriptionLower ?? "").Trim();
        if (text.Length > 0 && ContainsAny(text, TeamTextTokens) && ContainsAny(text, PartyDamageBuffTokens))
        {
            reason = "party_damage_aura";
            return true;
        }

        // Pure Self-targeted cards never affect enemies or allies (unless caught as party aura above).
        if (string.Equals(targetType, "Self", StringComparison.OrdinalIgnoreCase))
        {
            reason = "self_only";
            return false;
        }

        string id = GolfNoOpEndTurnHelper.NormalizeId(facts.CardId);

        // 1. Direct Block-strip (Melter / "remove all block") immediately amplifies ally Attack HP damage.
        if (text.Length > 0 && ContainsAny(text, BlockStripTextTokens))
        {
            reason = "block_strip";
            return true;
        }

        // 2. True damage-amplifying card IDs (Vulnerable, Mark, Lock-On, Talk to the Hand, Choke, Strangle, Melter, ...).
        if (id.Length > 0 && ContainsCardIdToken(id, TrueAmpCardIdTokens))
        {
            reason = "attack_amp_card";
            return true;
        }

        // 3. True damage-amplifying dynamic vars (never includes WEAK / FRAIL / POISON / DOOM / STRENGTHLOSS!).
        if (facts.DynamicVarKeys != null)
        {
            foreach (string rawKey in facts.DynamicVarKeys)
            {
                if (string.IsNullOrWhiteSpace(rawKey)) continue;
                string ku = rawKey.ToUpperInvariant();
                if (ContainsAny(ku, TrueAmpVarTokens))
                {
                    reason = "attack_amp_var";
                    return true;
                }
            }
        }

        // 4. Description check strictly for damage-amplifying debuffs (ignores Weak/Frail/Poison/Doom!).
        if (text.Length > 0
            && text.Contains("apply ", StringComparison.Ordinal)
            && ContainsAny(text, TrueAmpTextTokens))
        {
            reason = "attack_amp_text";
            return true;
        }

        // 5. Exception: when an enemy currently has Artifact, ANY debuff card (even Neutralize / Weak)
        //    strips an Artifact charge so teammates can land Vulnerable next.
        if (facts.EnemyHasArtifact && AppliesAnyEnemyDebuff(id, facts.DynamicVarKeys, text))
        {
            reason = "strip_artifact";
            return true;
        }

        // Weak-only / Frail / Poison / Strength-loss / vanilla attacks have ZERO same-turn ally Attack amp.
        reason = AppliesAnyEnemyDebuff(id, facts.DynamicVarKeys, text)
            ? "non_amplifying_debuff"
            : "self_only_independent";
        return false;
    }

    /// <summary>True when <paramref name="textLower"/> describes a team-affecting card effect (allies/teammates).</summary>
    public static bool HasTeamEffectText(string? textLower) =>
        !string.IsNullOrEmpty(textLower) && ContainsAny(textLower, TeamTextTokens);

    private static bool AppliesAnyEnemyDebuff(
        string idUpper,
        IEnumerable<string>? varKeys,
        string textLower)
    {
        if (idUpper.Length > 0 && ContainsCardIdToken(idUpper, NonAmpDebuffCardIdTokens))
            return true;

        if (varKeys != null)
        {
            foreach (string rawKey in varKeys)
            {
                if (string.IsNullOrWhiteSpace(rawKey)) continue;
                string ku = rawKey.ToUpperInvariant();
                if (ContainsAny(ku, NonAmpDebuffVarTokens))
                    return true;
            }
        }

        if (textLower.Length > 0)
        {
            if (textLower.Contains("apply ", StringComparison.Ordinal) && ContainsAny(textLower, NonAmpDebuffTextTokens))
                return true;
            if (textLower.Contains("lose [gold]strength", StringComparison.Ordinal)
                || textLower.Contains("loses [gold]strength", StringComparison.Ordinal)
                || textLower.Contains("enemy loses", StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    // =========================================================================
    //  RULE 3: LOOT SCREEN CLAIMABLE-BEFORE-PROCEED (delegates to RewardTutorHelper)
    // =========================================================================

    public static int NormalizeRewardProbs(
        IReadOnlyList<RewardItemKind> kinds,
        float[]? modelProbs,
        float[] outProbs) =>
        RewardTutorHelper.NormalizeRewardProbs(kinds, modelProbs, outProbs);

    public static int NormalizeRewardProbs(
        IReadOnlyList<RewardItemKind> kinds,
        float[]? modelProbs,
        IReadOnlyList<RewardItemHints>? hints,
        float[] outProbs) =>
        RewardTutorHelper.NormalizeRewardProbs(kinds, modelProbs, hints, outProbs);

    private static bool ContainsCardIdToken(string idUpper, string[] tokens)
    {
        if (string.IsNullOrEmpty(idUpper)) return false;
        for (int i = 0; i < tokens.Length; i++)
        {
            string tok = tokens[i];
            if (tok.Length <= 4)
            {
                if (string.Equals(idUpper, tok, StringComparison.Ordinal)
                    || idUpper.StartsWith(tok + "_", StringComparison.Ordinal)
                    || idUpper.EndsWith("_" + tok, StringComparison.Ordinal)
                    || idUpper.Contains("_" + tok + "_", StringComparison.Ordinal))
                {
                    return true;
                }
            }
            else if (idUpper.Contains(tok, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private static bool ContainsAny(string haystack, string[] needles)
    {
        for (int i = 0; i < needles.Length; i++)
        {
            if (haystack.Contains(needles[i], StringComparison.Ordinal))
                return true;
        }
        return false;
    }
}
