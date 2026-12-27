#if !WORKSHOP_BUILD
using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace BotTheSpire.DevApi;

public sealed class DevActionRefDto
{
    [JsonPropertyName("kind")] public string Kind { get; init; } = "None";
    [JsonPropertyName("index")] public int Index { get; init; } = -1;
    [JsonPropertyName("id")] public string? Id { get; init; }
    [JsonPropertyName("title")] public string? Title { get; init; }
    [JsonPropertyName("combat_id")] public uint? CombatId { get; init; }
    [JsonPropertyName("name")] public string? Name { get; init; }
    [JsonPropertyName("row")] public int? Row { get; init; }
    [JsonPropertyName("col")] public int? Col { get; init; }
    [JsonPropertyName("slot")] public int? Slot { get; init; }
}

public sealed class DevLegalActionDto
{
    [JsonPropertyName("index")] public int Index { get; init; }
    [JsonPropertyName("verb")] public string Verb { get; init; } = "";
    [JsonPropertyName("seat")] public int Seat { get; init; }
    [JsonPropertyName("label")] public string Label { get; init; } = "";
    [JsonPropertyName("source")] public DevActionRefDto Source { get; init; } = new DevActionRefDto();
    [JsonPropertyName("target")] public DevActionRefDto? Target { get; init; }
    [JsonPropertyName("aux")] public int Aux { get; init; }
    [JsonPropertyName("prob")] public float? Prob { get; init; }
    [JsonPropertyName("is_gm_top")] public bool? IsGmTop { get; init; }
}

public sealed class DevExecuteActionRequest
{
    [JsonPropertyName("action_index")] public int? ActionIndex { get; init; }
    [JsonPropertyName("index")] public int? Index { get; init; }
    [JsonPropertyName("verb")] public string? Verb { get; init; }
    [JsonPropertyName("seat")] public int? Seat { get; init; }
    [JsonPropertyName("card_index")] public int? CardIndex { get; init; }
    [JsonPropertyName("card_id")] public string? CardId { get; init; }
    [JsonPropertyName("target_index")] public int? TargetIndex { get; init; }
    [JsonPropertyName("target_combat_id")] public uint? TargetCombatId { get; init; }
    [JsonPropertyName("slot")] public int? Slot { get; init; }
    [JsonPropertyName("col")] public int? Col { get; init; }
    [JsonPropertyName("row")] public int? Row { get; init; }
    [JsonPropertyName("option_index")] public int? OptionIndex { get; init; }
    [JsonPropertyName("source_index")] public int? SourceIndex { get; init; }
    [JsonPropertyName("id")] public string? Id { get; init; }
    [JsonPropertyName("aux")] public int? Aux { get; init; }
    [JsonPropertyName("x")] public int? X { get; init; }
    [JsonPropertyName("y")] public int? Y { get; init; }
    [JsonPropertyName("expected_frame_seq")] public ulong? ExpectedFrameSeq { get; init; }
    [JsonPropertyName("expected_shape_hash")] public string? ExpectedShapeHash { get; init; }
    [JsonPropertyName("bypass_tutor")] public bool BypassTutor { get; init; } = true;
}

public sealed class DevActionMatchResult
{
    public bool Ok { get; init; }
    public int MatchedIndex { get; init; } = -1;
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
}

/// <summary>
/// Pure-C# selector matcher for <c>POST /v1/actions/execute</c>.
/// Matches either an explicit <c>action_index</c> OR structured semantic fields such as
/// <c>{verb:"PlayCard", card_index:0, target_index:0}</c>, <c>{verb:"EndTurn"}</c>,
/// <c>{verb:"Travel", col:2, row:1}</c>, <c>{verb:"ShopOpen"}</c>, <c>{verb:"ChooseOption", index:0}</c>,
/// or <c>{verb:"Proceed"}</c>.
/// </summary>
public static class DevActionSelector
{
    public static DevActionMatchResult Match(
        DevExecuteActionRequest req,
        IReadOnlyList<DevLegalActionDto> legal,
        ulong currentFrameSeq,
        string currentShapeHash)
    {
        if (req == null)
        {
            return Fail(DevApiErrorCodes.InvalidArgument, "Request payload is required.");
        }
        if (req.ExpectedFrameSeq.HasValue && req.ExpectedFrameSeq.Value != currentFrameSeq)
        {
            return Fail(
                DevApiErrorCodes.StaleFrame,
                $"Expected frame_seq {req.ExpectedFrameSeq.Value}, but live frame_seq is {currentFrameSeq}.");
        }
        if (!string.IsNullOrWhiteSpace(req.ExpectedShapeHash)
            && !string.Equals(req.ExpectedShapeHash.Trim(), currentShapeHash, StringComparison.OrdinalIgnoreCase))
        {
            return Fail(
                DevApiErrorCodes.StaleFrame,
                $"Expected shape_hash '{req.ExpectedShapeHash}', but live shape_hash is '{currentShapeHash}'.");
        }

        if (legal == null || legal.Count == 0)
        {
            return Fail(DevApiErrorCodes.ActionNotLegal, "No legal actions are currently available.");
        }

        int? explicitIdx = req.ActionIndex ?? (string.IsNullOrWhiteSpace(req.Verb) ? req.Index : null);
        if (explicitIdx.HasValue)
        {
            int idx = explicitIdx.Value;
            if (idx < 0 || idx >= legal.Count)
            {
                return Fail(
                    DevApiErrorCodes.ActionNotLegal,
                    $"action_index {idx} is out of range [0, {legal.Count - 1}].");
            }
            if (!string.IsNullOrWhiteSpace(req.Verb)
                && !string.Equals(legal[idx].Verb, req.Verb.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return Fail(
                    DevApiErrorCodes.ActionNotLegal,
                    $"action_index {idx} has verb '{legal[idx].Verb}', not '{req.Verb}'.");
            }
            return new DevActionMatchResult { Ok = true, MatchedIndex = idx };
        }

        if (string.IsNullOrWhiteSpace(req.Verb))
        {
            return Fail(
                DevApiErrorCodes.InvalidArgument,
                "Provide either 'action_index' or 'verb' (e.g., PlayCard, EndTurn, Travel, ChooseOption, Proceed).");
        }

        string verb = req.Verb.Trim();
        int? requestedOptIndex = req.OptionIndex ?? req.SourceIndex ?? req.Index;

        for (int i = 0; i < legal.Count; i++)
        {
            DevLegalActionDto a = legal[i];
            if (!string.Equals(a.Verb, verb, StringComparison.OrdinalIgnoreCase)) continue;
            if (req.Seat.HasValue && a.Seat != req.Seat.Value) continue;
            if (req.Aux.HasValue && a.Aux != req.Aux.Value) continue;

            if (string.Equals(verb, "PlayCard", StringComparison.OrdinalIgnoreCase))
            {
                if (req.CardIndex.HasValue && a.Source.Index != req.CardIndex.Value) continue;
                if (!string.IsNullOrWhiteSpace(req.CardId)
                    && !string.Equals(a.Source.Id, req.CardId.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
                if (!MatchesTarget(req, a)) continue;
                return new DevActionMatchResult { Ok = true, MatchedIndex = i };
            }

            if (string.Equals(verb, "UsePotion", StringComparison.OrdinalIgnoreCase)
                || string.Equals(verb, "DiscardPotion", StringComparison.OrdinalIgnoreCase))
            {
                int? slotReq = req.Slot ?? requestedOptIndex;
                if (slotReq.HasValue && (a.Source.Slot ?? a.Source.Index) != slotReq.Value) continue;
                if (!string.IsNullOrWhiteSpace(req.Id)
                    && !string.Equals(a.Source.Id, req.Id.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
                if (!MatchesTarget(req, a)) continue;
                return new DevActionMatchResult { Ok = true, MatchedIndex = i };
            }

            if (string.Equals(verb, "Travel", StringComparison.OrdinalIgnoreCase))
            {
                if (req.Row.HasValue && a.Source.Row != req.Row.Value) continue;
                if (req.Col.HasValue && a.Source.Col != req.Col.Value) continue;
                if (requestedOptIndex.HasValue && a.Source.Index != requestedOptIndex.Value) continue;
                return new DevActionMatchResult { Ok = true, MatchedIndex = i };
            }

            if (string.Equals(verb, "CrystalClick", StringComparison.OrdinalIgnoreCase))
            {
                if (req.Col.HasValue && a.Source.Col != req.Col.Value) continue;
                if (req.Row.HasValue && a.Source.Row != req.Row.Value) continue;
                if (req.X.HasValue && a.Source.Col != req.X.Value) continue;
                if (req.Y.HasValue && a.Source.Row != req.Y.Value) continue;
                if (requestedOptIndex.HasValue && a.Source.Index != requestedOptIndex.Value) continue;
                return new DevActionMatchResult { Ok = true, MatchedIndex = i };
            }

            if (requestedOptIndex.HasValue && a.Source.Index != requestedOptIndex.Value) continue;
            if (!string.IsNullOrWhiteSpace(req.Id)
                && !string.Equals(a.Source.Id, req.Id.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
            if (!MatchesTarget(req, a)) continue;
            return new DevActionMatchResult { Ok = true, MatchedIndex = i };
        }

        return Fail(
            DevApiErrorCodes.ActionNotLegal,
            $"No currently legal action matches verb='{verb}'. Inspect GET /v1/actions for exact legal candidates.");
    }

    private static bool MatchesTarget(DevExecuteActionRequest req, DevLegalActionDto a)
    {
        if (req.TargetCombatId.HasValue)
        {
            if (a.Target == null || a.Target.CombatId != req.TargetCombatId.Value) return false;
        }
        if (req.TargetIndex.HasValue)
        {
            if (a.Target == null) return false;
            // Support either enemy-relative 0-based index (when available) or Creature ordinal index.
            // Wait: we set Target.Index cleanly in DevActionBridge; if caller passes enemy-ordinal vs creature-ordinal,
            // let's check both Target.Slot (enemy 0-based index) OR Target.Index (creature ordinal)!
            bool matchesEnemySlot = a.Target.Slot.HasValue && a.Target.Slot.Value == req.TargetIndex.Value;
            bool matchesCreatureOrd = a.Target.Index == req.TargetIndex.Value;
            if (!matchesEnemySlot && !matchesCreatureOrd) return false;
        }
        return true;
    }

    private static DevActionMatchResult Fail(string code, string msg) =>
        new DevActionMatchResult { Ok = false, ErrorCode = code, ErrorMessage = msg };
}
#endif
