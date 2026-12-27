using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using BotTheSpire.Net;
using Xunit;

namespace BotTheSpire.Tests;

/// <summary>
/// Regression tests for #39: multiplayer bot display name sanitization, BubbleSync
/// wire encoding/decoding, peer-ID scoping, and nameplate refresh targeting.
/// </summary>
public sealed class BotNameSyncTests
{
    [Theory]
    [InlineData(0UL, false, -1)]
    [InlineData(9000UL, false, -1)]
    [InlineData(9001UL, true, 0)]
    [InlineData(9002UL, true, 1)]
    [InlineData(9003UL, true, 2)]
    [InlineData(9004UL, false, -1)]
    [InlineData(76561198000000001UL, false, -1)]
    public void IsBotPeer_AndSlotIndex_StrictlyMatchVirtualBotRange(ulong peerId, bool expectedIsBot, int expectedSlot)
    {
        Assert.Equal(expectedIsBot, BotNameSyncHelper.IsBotPeer(peerId));
        Assert.Equal(expectedSlot, BotNameSyncHelper.BotSlotIndex(peerId));
    }

    [Fact]
    public void EncodeAndParseBotNamesJson_RoundTripsSanitizedBots_DropsHumansAndEmpties()
    {
        var raw = new Dictionary<ulong, string>
        {
            [76561198000000001UL] = "HumanHost",
            [9003UL] = "  [color=red]ClawKing[/color]  ",
            [9001UL] = "Stargazer",
            [9002UL] = "   ",
        };

        string json = BotNameSyncHelper.EncodeBotNamesJson(raw);
        Assert.Contains("\"op\":\"bot_names\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain("76561198000000001", json, StringComparison.Ordinal);
        Assert.DoesNotContain("HumanHost", json, StringComparison.Ordinal);
        Assert.DoesNotContain("[color=red]", json, StringComparison.Ordinal);
        Assert.DoesNotContain("9002", json, StringComparison.Ordinal);

        Assert.True(BotNameSyncHelper.TryParseBotNamesJson(Encoding.UTF8.GetBytes(json), out Dictionary<ulong, string> parsed));
        Assert.Equal(2, parsed.Count);
        Assert.Equal("Stargazer", parsed[9001UL]);
        Assert.Equal(BotNameGenerator.Sanitize(raw[9003UL]), parsed[9003UL]);
        Assert.False(parsed.ContainsKey(9002UL));
        Assert.False(parsed.ContainsKey(76561198000000001UL));
    }

    [Fact]
    public void TryParseBotNamesJson_RejectsWrongOpAndMalformedPayload()
    {
        Assert.False(BotNameSyncHelper.TryParseBotNamesJson(
            Encoding.UTF8.GetBytes("{\"op\":\"bubble\",\"names\":{\"9001\":\"Stargazer\"}}"), out _));
        Assert.False(BotNameSyncHelper.TryParseBotNamesJson(
            Encoding.UTF8.GetBytes("{\"op\":\"bot_names\",\"names\":\"invalid\"}"), out _));
        Assert.False(BotNameSyncHelper.TryParseBotNamesJson(
            Encoding.UTF8.GetBytes("{not json"), out _));

        // Legacy `t` op alias still supported, human peer IDs stripped, non-string values ignored
        string mixed = "{\"t\":\"bot_names\",\"names\":{\"9001\":\"BlockGoblin\",\"9002\":123,\"42\":\"Spoofed\",\"notnum\":\"Foo\"}}";
        Assert.True(BotNameSyncHelper.TryParseBotNamesJson(Encoding.UTF8.GetBytes(mixed), out Dictionary<ulong, string> decoded));
        Assert.Single(decoded);
        Assert.Equal("BlockGoblin", decoded[9001UL]);
    }

    [Fact]
    public void ShouldRefreshNameplate_MatchesOnlyTargetVirtualBotPeer()
    {
        Assert.True(BotNameSyncHelper.ShouldRefreshNameplate(9001UL, 9001UL));
        Assert.False(BotNameSyncHelper.ShouldRefreshNameplate(9002UL, 9001UL));
        Assert.False(BotNameSyncHelper.ShouldRefreshNameplate(null, 9001UL));
        Assert.False(BotNameSyncHelper.ShouldRefreshNameplate(76561198000000001UL, 76561198000000001UL));
    }

    [Fact]
    public void EncodeBotNamesJson_EmptyOrNullSnapshot_ProducesValidEmptyNamesObject()
    {
        string json = BotNameSyncHelper.EncodeBotNamesJson(null);
        using JsonDocument doc = JsonDocument.Parse(json);
        Assert.Equal("bot_names", doc.RootElement.GetProperty("op").GetString());
        Assert.Empty(doc.RootElement.GetProperty("names").EnumerateObject());
    }
}
