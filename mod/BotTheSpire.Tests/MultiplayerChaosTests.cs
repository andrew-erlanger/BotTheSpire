using System.Diagnostics;
using System.Text.Json;
using BotTheSpire.DevApi;
using BotTheSpire.Net;
using Xunit;

namespace BotTheSpire.Tests;

public sealed class MultiplayerChaosTests
{
    [Fact]
    public void ChaosNetBroker_600SeededSchedules_ZeroDeadlocksOrphansOrDoubleSyncs_Under2s()
    {
        var sw = Stopwatch.StartNew();
        int totalChoicesReserved = 0;
        int totalChoicesSynced = 0;
        int totalBrbToggles = 0;
        int totalDisconnects = 0;
        int totalDupesSuppressed = 0;

        for (int seed = 1; seed <= 600; seed++)
        {
            var opts = new ChaosSimOptions
            {
                PeerCount = 2 + (seed % 3), // 2P, 3P, 4P
                BotSeatMask = (seed % 4) switch
                {
                    0 => 0b0000, // all human remote peers
                    1 => 0b1000, // hybrid 3 humans + 1 bot
                    2 => 0b1100, // hybrid 2 humans + 2 bots
                    _ => 0b1110, // solo + 3 bots
                },
                MaxTicks = 400,
                MaxLatencyTicks = 1 + (seed % 16),
                InjectCrossChannelReorder = true,
                InjectDuplicateChoices = true,
                InjectMidSelectBrbToggle = true,
                InjectMidTurnDisconnect = true,
                EnforceAfkChoiceSync = true,
                EnforceDisconnectCleanup = true,
                EnforceSingleClaimGuard = true,
            };

            ChaosSimResult r = ChaosNetBroker.RunSeed(seed, opts);
            Assert.True(
                r.AllInvariantsPassed,
                $"Seed {seed} failed invariants: completed={r.TurnCompleted}, deadlock={r.DeadlockDetected}, " +
                $"orphaned={r.OrphanedReservedChoiceIds}, doubleSync={r.DoubleSyncCount}, " +
                $"waiters={r.PendingWaitersRemaining}, discLeaks={r.DisconnectedPeerLeaks}, badRange={r.InvalidSelectionRanges}");

            totalChoicesReserved += r.ChoicesReserved;
            totalChoicesSynced += r.ChoicesSynced;
            totalBrbToggles += r.BrbToggles;
            totalDisconnects += r.PeersDisconnected;
            totalDupesSuppressed += r.DuplicateCompletionsSuppressed;
        }

        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 2000, $"600 chaos seeds took {sw.ElapsedMilliseconds}ms (budget: < 2000ms).");
        Assert.True(totalChoicesReserved > 600, "Chaos schedules should exercise reserved choices non-vacuously.");
        Assert.True(totalChoicesSynced > 400, "Chaos schedules should sync choices non-vacuously.");
        Assert.True(totalBrbToggles > 600, "Chaos schedules should toggle BRB mid-turn/mid-select.");
        Assert.True(totalDisconnects > 50, "Chaos schedules should exercise peer disconnects.");
        Assert.True(totalDupesSuppressed > 100, "Chaos schedules should suppress duplicate choice completions.");
    }

    [Fact]
    public void ChaosNetBroker_IsBitDeterministic_ForSameSeed()
    {
        var opts = new ChaosSimOptions { PeerCount = 4, BotSeatMask = 0b1100 };
        ChaosSimResult a = ChaosNetBroker.RunSeed(1337, opts);
        ChaosSimResult b = ChaosNetBroker.RunSeed(1337, opts);

        Assert.Equal(a.TraceHash, b.TraceHash);
        Assert.Equal(a.FinalTick, b.FinalTick);
        Assert.Equal(a.ChoicesReserved, b.ChoicesReserved);
        Assert.Equal(a.ChoicesSynced, b.ChoicesSynced);
        Assert.Equal(a.DuplicateCompletionsSuppressed, b.DuplicateCompletionsSuppressed);
        Assert.Equal(a.CardsPlayed, b.CardsPlayed);
    }

    [Fact]
    public void ChaosNetBroker_NegativeControl_DetectsMissingAfkChoiceSyncBug()
    {
        bool sawDeadlock = false;
        bool sawOrphan = false;
        for (int seed = 1; seed <= 80; seed++)
        {
            ChaosSimResult r = ChaosNetBroker.RunSeed(seed, new ChaosSimOptions
            {
                PeerCount = 3,
                InjectMidSelectBrbToggle = true,
                InjectMidTurnDisconnect = false,
                EnforceAfkChoiceSync = false,
            });
            if (r.DeadlockDetected) sawDeadlock = true;
            if (r.OrphanedReservedChoiceIds > 0) sawOrphan = true;
        }
        Assert.True(sawDeadlock, "Negative control MUST detect deadlock when AFK local choice omits SyncLocalChoice.");
        Assert.True(sawOrphan, "Negative control MUST detect orphaned reserved choice IDs when AFK local choice omits SyncLocalChoice.");
    }

    [Fact]
    public void ChaosNetBroker_NegativeControl_DetectsMissingDisconnectCleanupBug()
    {
        bool sawDeadlock = false;
        for (int seed = 1; seed <= 80; seed++)
        {
            ChaosSimResult r = ChaosNetBroker.RunSeed(seed, new ChaosSimOptions
            {
                PeerCount = 4,
                InjectMidTurnDisconnect = true,
                EnforceDisconnectCleanup = false,
            });
            if (r.DeadlockDetected) sawDeadlock = true;
        }
        Assert.True(sawDeadlock, "Negative control MUST detect deadlock when disconnected peer is not cleared from barriers.");
    }

    [Fact]
    public void ChaosNetBroker_NegativeControl_DetectsDoubleSyncWithoutSingleClaimGuard()
    {
        bool sawDoubleSync = false;
        for (int seed = 1; seed <= 80; seed++)
        {
            ChaosSimResult r = ChaosNetBroker.RunSeed(seed, new ChaosSimOptions
            {
                PeerCount = 4,
                InjectDuplicateChoices = true,
                InjectMidTurnDisconnect = false,
                EnforceSingleClaimGuard = false,
            });
            if (r.DoubleSyncCount > 0) sawDoubleSync = true;
        }
        Assert.True(sawDoubleSync, "Negative control MUST detect double-sync when TryClaimCompletion guard is disabled.");
    }

    [Fact]
    public void DevApi_NetRoute_And_OpenApiSchema_And_DataDirOverride()
    {
        DevApiRouteMatch getNet = DevApiRouter.Match("GET", "/v1/net");
        Assert.Equal(DevApiRouteId.Net, getNet.Route);
        Assert.Equal(DevApiRouteId.MethodNotAllowed, DevApiRouter.Match("POST", "/v1/net").Route);

        string specJson = DevApiOpenApi.BuildSpecJson("http://127.0.0.1:47805", "0.2.2", "v0.115.0");
        using JsonDocument doc = JsonDocument.Parse(specJson);
        Assert.True(doc.RootElement.GetProperty("paths").TryGetProperty("/v1/net", out _));
        JsonElement launchProps = doc.RootElement
            .GetProperty("components")
            .GetProperty("schemas")
            .GetProperty("SessionLaunchRequest")
            .GetProperty("properties");
        Assert.True(launchProps.TryGetProperty("enet_port", out _));
        Assert.True(launchProps.TryGetProperty("auto_ready", out _));

        string custom = Path.Combine(Path.GetTempPath(), "bts_custom_data_dir");
        Assert.Equal("/explicit/entry", DevApiSessionInfo.ResolveDataDir("/explicit/entry", custom, "/default/dir"));
        Assert.Equal(Path.GetFullPath(custom), DevApiSessionInfo.ResolveDataDir("", $"  {custom}  ", "/default/dir"));
        Assert.Equal("/default/dir", DevApiSessionInfo.ResolveDataDir(null, "   ", "/default/dir"));
    }
}
