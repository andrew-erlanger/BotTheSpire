using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using BotTheSpire.PureCs.Tokenizer;

namespace BotTheSpire.PureCs;

/// <summary>What a SpireNet model file was trained for, inferred from its file stem.</summary>
public enum ModelFileRole
{
    /// <summary><c>SOLO-UNIVERSAL*</c>: one 1P model for all 6 classes (Exp 5). Never serves a co-op seat.</summary>
    SoloUniversal,
    /// <summary><c>&lt;CHAR&gt;-*</c> / <c>SOLO-&lt;CHAR&gt;-*</c> without a COOP marker: a per-character 1P specialist. Never serves a co-op seat.</summary>
    SoloSpecialist,
    /// <summary>Stem carries a <c>COOP</c> token (e.g. <c>IRONCLAD-COOP-exp3-v869</c>): a 2P–4P party model.</summary>
    Coop,
    /// <summary>Unmarked legacy universal (e.g. <c>spirenet-v869</c>): pre-Exp 5 co-op-era model, eligible for any party size.</summary>
    Generic,
}

/// <summary>Which loaded slot serves a request.</summary>
public enum ModelRouteSlot
{
    None,
    SoloUniversal,
    SoloSpecialist,
    CoopCharacter,
    CoopPrimary,
    Generic,
}

public readonly record struct ModelFileClass(ModelFileRole Role, string? Character);

/// <summary>Which roles are installed. Built by <see cref="PureCsEngine"/> at load time (or by tests).</summary>
public sealed class ModelInventory
{
    public bool HasSoloUniversal { get; init; }
    public bool HasCoopPrimary { get; init; }
    public bool HasGeneric { get; init; }
    public IReadOnlyCollection<string> SoloSpecialistCharacters { get; init; } = Array.Empty<string>();
    public IReadOnlyCollection<string> CoopCharacters { get; init; } = Array.Empty<string>();

    internal bool HasSoloSpecialist(string ch) => Contains(SoloSpecialistCharacters, ch);
    internal bool HasCoopFor(string ch) => Contains(CoopCharacters, ch);

    private static bool Contains(IReadOnlyCollection<string> set, string ch)
    {
        if (string.IsNullOrEmpty(ch)) return false;
        foreach (string s in set)
            if (string.Equals(s, ch, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}

/// <summary>
/// Pure party-size-aware SpireNet model routing shared by <see cref="PureCsEngine"/>, the Local ONNX
/// <c>TcpBrain</c> solo lane and (mirrored 1:1) <c>server/onnx_brain_server.py</c>.
/// <list type="bullet">
/// <item><c>partySize == 1</c>: per-character solo specialist → SOLO-UNIVERSAL (all 6 classes) → co-op → legacy generic.</item>
/// <item><c>partySize ≥ 2</c>: co-op only (per-character co-op → primary co-op → legacy generic). A 1P model
/// (SOLO-UNIVERSAL or a solo specialist) is never returned; with no co-op-capable model the route is <see cref="ModelRouteSlot.None"/>.</item>
/// <item><c>partySize</c> unknown (0): legacy pre-Exp 5 ordering (co-op first), so malformed frames keep old behaviour.</item>
/// </list>
/// </summary>
public static class ModelRoutingSelector
{
    public const int MaxPartySize = 4;
    public const int UnknownPartySize = 0;
    public const string SoloUniversalPrefix = "SOLO-UNIVERSAL";

    public static readonly string[] KnownCharacters =
        { "IRONCLAD", "SILENT", "DEFECT", "NECROBINDER", "REGENT", "FOOL" };

    /// <summary>Classifies a model file stem (no extension), case-insensitively. Separators '-' and '_' are equivalent.</summary>
    public static ModelFileClass Classify(string? fileStem)
    {
        string s = (fileStem ?? "").Trim().ToUpperInvariant().Replace('_', '-');
        if (s.StartsWith(SoloUniversalPrefix, StringComparison.Ordinal))
            return new ModelFileClass(ModelFileRole.SoloUniversal, null);

        bool soloPrefix = s.StartsWith("SOLO-", StringComparison.Ordinal);
        string body = soloPrefix ? s.Substring(5) : s;
        string? ch = LeadingCharacter(body);

        if (!soloPrefix && HasToken(s, "COOP"))
            return new ModelFileClass(ModelFileRole.Coop, ch);
        if (ch != null)
            return new ModelFileClass(ModelFileRole.SoloSpecialist, ch);
        return soloPrefix
            ? new ModelFileClass(ModelFileRole.SoloUniversal, null) // "SOLO-<anything>" with no class prefix is a universal 1P model
            : new ModelFileClass(ModelFileRole.Generic, null);
    }

    /// <summary>Clamps a party size to 1..4; anything &lt;= 0 is <see cref="UnknownPartySize"/>.</summary>
    public static int NormalizePartySize(int partySize) =>
        partySize <= 0 ? UnknownPartySize : Math.Min(partySize, MaxPartySize);

    /// <summary>Reads global <c>n_seats</c> from an SPOB frame (written by the encoder from <c>run.Players.Count</c>).</summary>
    public static int ReadPartySizeFromFrame(byte[]? frameBytes)
    {
        const int off = (Schema.GlobalWord0 + Schema.GNSeats) * Schema.Word;
        if (frameBytes == null || frameBytes.Length < off + Schema.Word) return UnknownPartySize;
        if (BinaryPrimitives.ReadInt32LittleEndian(frameBytes.AsSpan(0, Schema.Word)) != Schema.FrameMagic) return UnknownPartySize;
        return NormalizePartySize(BinaryPrimitives.ReadInt32LittleEndian(frameBytes.AsSpan(off, Schema.Word)));
    }

    /// <summary>Explicit party size (e.g. <c>run.Players.Count</c>) wins; otherwise the frame's own <c>n_seats</c>.</summary>
    public static int ResolvePartySize(int explicitPartySize, byte[]? frameBytes)
    {
        int p = NormalizePartySize(explicitPartySize);
        return p != UnknownPartySize ? p : ReadPartySizeFromFrame(frameBytes);
    }

    public static string NormalizeCharacter(string? character) => (character ?? "").Trim().ToUpperInvariant();

    /// <summary>Selects the slot that serves (<paramref name="character"/>, <paramref name="partySize"/>).</summary>
    public static ModelRouteSlot Select(int partySize, string? character, ModelInventory inv)
    {
        string ch = NormalizeCharacter(character);
        int p = NormalizePartySize(partySize);

        if (p == 1)
        {
            if (inv.HasSoloSpecialist(ch)) return ModelRouteSlot.SoloSpecialist;
            if (inv.HasSoloUniversal) return ModelRouteSlot.SoloUniversal;
            if (inv.HasCoopFor(ch)) return ModelRouteSlot.CoopCharacter;
            if (inv.HasCoopPrimary) return ModelRouteSlot.CoopPrimary;
            return inv.HasGeneric ? ModelRouteSlot.Generic : ModelRouteSlot.None;
        }

        if (inv.HasCoopFor(ch)) return ModelRouteSlot.CoopCharacter;
        if (inv.HasCoopPrimary) return ModelRouteSlot.CoopPrimary;
        if (inv.HasGeneric) return ModelRouteSlot.Generic;
        if (p >= 2) return ModelRouteSlot.None; // co-op seat with only 1P models installed: refuse, caller falls back to heuristic

        // Unknown party size: never fail a decision that used to succeed.
        if (inv.HasSoloSpecialist(ch)) return ModelRouteSlot.SoloSpecialist;
        return inv.HasSoloUniversal ? ModelRouteSlot.SoloUniversal : ModelRouteSlot.None;
    }

    /// <summary>
    /// True when a per-seat re-query for <paramref name="character"/> would hit a different model than the joint
    /// <c>IRONCLAD</c> coordinator query. Co-op seats (partySize ≥ 2) only ever compare co-op slots, so a 1P
    /// specialist can never hijack them.
    /// </summary>
    public static bool HasDistinctSeatModel(int partySize, string? character, ModelInventory inv)
    {
        // The coordinator query itself is keyed IRONCLAD; any other class differs only via a character-keyed slot.
        if (string.Equals(NormalizeCharacter(character), "IRONCLAD", StringComparison.Ordinal)) return false;
        ModelRouteSlot seat = Select(partySize, character, inv);
        return seat == ModelRouteSlot.CoopCharacter || seat == ModelRouteSlot.SoloSpecialist;
    }

    /// <summary>
    /// TCP / Local ONNX equivalent of <see cref="HasDistinctSeatModel"/> where only the server's advertised
    /// character keys are known: never true for a co-op seat (consensus §Routing: <c>HasSpecialistFor(ch, p&gt;1) == false</c>).
    /// </summary>
    public static bool ServerHasSoloSpecialist(int partySize, string? character, IReadOnlyCollection<string> serverKeys)
    {
        if (NormalizePartySize(partySize) != 1 || serverKeys.Count <= 1) return false;
        string ch = NormalizeCharacter(character);
        foreach (string k in serverKeys)
            if (string.Equals(k, ch, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>
    /// Local ONNX solo lane: a 1P request goes to the in-process SOLO-UNIVERSAL .btsm when it is loaded and the
    /// sidecar does not already serve a SOLO-UNIVERSAL model itself. Co-op requests always stay on the sidecar.
    /// </summary>
    public static bool ShouldUseInProcessSoloLane(int partySize, bool soloLaneReady, bool serverHasSoloUniversal) =>
        NormalizePartySize(partySize) == 1 && soloLaneReady && !serverHasSoloUniversal;

    public static bool IsSoloUniversalStem(string? fileStem) => Classify(fileStem).Role == ModelFileRole.SoloUniversal;

    /// <summary>True for any 1P solo model stem (<c>SOLO-UNIVERSAL*</c> or any per-class solo specialist).</summary>
    public static bool IsSoloStem(string? fileStem)
    {
        ModelFileRole role = Classify(fileStem).Role;
        return role == ModelFileRole.SoloUniversal || role == ModelFileRole.SoloSpecialist;
    }

    /// <summary>True for companion Workshop pack files prefixed with <c>SOLO-</c> (specialists or universal).</summary>
    public static bool IsSoloPackStem(string? fileStem)
    {
        string s = (fileStem ?? "").Trim().ToUpperInvariant().Replace('_', '-');
        return s.StartsWith("SOLO-", StringComparison.Ordinal) && IsSoloStem(s);
    }

    /// <summary>
    /// True for explicit <c>SOLO-&lt;CHAR&gt;-*</c> per-class specialists that <see cref="PureCsEngine"/> catalogs
    /// lazily (0 MB RAM until first 1P request for that character, capped at 1 resident specialist).
    /// Legacy unprefixed <c>&lt;CHAR&gt;-*</c> stems remain eagerly loaded for backwards compatibility.
    /// </summary>
    public static bool IsLazySoloSpecialistStem(string? fileStem)
    {
        string s = (fileStem ?? "").Trim().ToUpperInvariant().Replace('_', '-');
        return s.StartsWith("SOLO-", StringComparison.Ordinal) && Classify(s).Role == ModelFileRole.SoloSpecialist;
    }

    private static string? LeadingCharacter(string s)
    {
        foreach (string c in KnownCharacters)
            if (s.StartsWith(c, StringComparison.Ordinal)) return c;
        return null;
    }

    private static bool HasToken(string s, string token)
    {
        int i = 0;
        while ((i = s.IndexOf(token, i, StringComparison.Ordinal)) >= 0)
        {
            bool startOk = i == 0 || !char.IsLetter(s[i - 1]);
            int end = i + token.Length;
            bool endOk = end >= s.Length || !char.IsLetter(s[end]);
            if (startOk && endOk) return true;
            i = end;
        }
        return false;
    }
}
