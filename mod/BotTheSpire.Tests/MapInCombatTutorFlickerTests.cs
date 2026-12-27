using System;
using System.IO;
using BotTheSpire.Tutor;
using Xunit;

namespace BotTheSpire.Tests;

public sealed class MapInCombatTutorFlickerTests
{
    private static readonly TutorOverlaySurfaceKind[] AllActiveSurfaces =
    [
        TutorOverlaySurfaceKind.Combat,
        TutorOverlaySurfaceKind.CardReward,
        TutorOverlaySurfaceKind.Shop,
        TutorOverlaySurfaceKind.Campfire,
        TutorOverlaySurfaceKind.Event,
        TutorOverlaySurfaceKind.Map,
        TutorOverlaySurfaceKind.Relic,
        TutorOverlaySurfaceKind.CardSelect,
        TutorOverlaySurfaceKind.Bundle,
        TutorOverlaySurfaceKind.Reward,
    ];

    [Fact]
    public void MapPeekInCombat_SuppressesBothCombatAndMap_ZeroPingPong()
    {
        TutorOverlayOcclusionSnapshot state = new()
        {
            IsInCombat = true,
            IsMapOpen = true,
            IsMapTravelEnabled = false,
            IsMapTraveling = false,
        };

        Assert.True(TutorOverlayOcclusionHelper.IsPeekOccluded(state));
        Assert.True(TutorOverlayOcclusionHelper.ShouldSuppressForPassiveMapOrModal(state));
        Assert.True(TutorOverlayOcclusionHelper.IsNonOverlaySurfaceOccluded(state));
        Assert.False(TutorOverlayOcclusionHelper.IsMapActiveForNavigation(state));
        Assert.False(TutorOverlayOcclusionHelper.IsSurfaceVisibleAndUnoccluded(TutorOverlaySurfaceKind.Combat, state));
        Assert.False(TutorOverlayOcclusionHelper.IsSurfaceVisibleAndUnoccluded(TutorOverlaySurfaceKind.Map, state));
    }

    [Fact]
    public void MapOpenInCombat_EvenWithTravelEnabled_SuppressesMapAndCombat()
    {
        TutorOverlayOcclusionSnapshot state = new()
        {
            IsInCombat = true,
            IsMapOpen = true,
            IsMapTravelEnabled = true,
            IsMapTraveling = false,
        };

        Assert.False(TutorOverlayOcclusionHelper.IsMapActiveForNavigation(state));
        Assert.True(TutorOverlayOcclusionHelper.ShouldSuppressForPassiveMapOrModal(state));
        Assert.False(TutorOverlayOcclusionHelper.IsSurfaceVisibleAndUnoccluded(TutorOverlaySurfaceKind.Combat, state));
        Assert.False(TutorOverlayOcclusionHelper.IsSurfaceVisibleAndUnoccluded(TutorOverlaySurfaceKind.Map, state));
    }

    [Fact]
    public void ClosingMapInCombat_RestoresCombatImmediatelyOnNextFrame()
    {
        TutorOverlayOcclusionSnapshot combatLive = new()
        {
            IsInCombat = true,
            IsMapOpen = false,
        };
        TutorOverlayOcclusionSnapshot mapPeekInCombat = combatLive with
        {
            IsMapOpen = true,
            IsMapTravelEnabled = false,
        };

        bool wasPeekOccluded = false;
        bool overlayVisible = true;
        int showCount = 0;
        int hideCount = 0;
        ulong lastPollMs = 1000UL;
        ulong nowMs = 1000UL;

        // Frame 0: Open Map during Combat. Run 100 frames (1.6 s) covering ten 160 ms controller poll intervals.
        for (int frame = 0; frame < 100; frame++)
        {
            nowMs += 16UL;
            bool nowPeek = TutorOverlayOcclusionHelper.IsPeekOccluded(mapPeekInCombat);
            bool forceRefresh = TutorOverlayOcclusionHelper.ShouldForceRefreshOnPeekClose(wasPeekOccluded, nowPeek);
            wasPeekOccluded = nowPeek;

            // Controller tick (160 ms throttled unless forced)
            if (TutorScreenRefreshHelper.ShouldAllowPoll(lastPollMs, nowMs, TutorScreenRefreshHelper.DefaultPollIntervalMs, forceRefresh))
            {
                lastPollMs = nowMs;
                if (TutorOverlayOcclusionHelper.ShouldSuppressForPassiveMapOrModal(mapPeekInCombat)
                    || !TutorOverlayOcclusionHelper.IsSurfaceVisibleAndUnoccluded(TutorOverlaySurfaceKind.Combat, mapPeekInCombat))
                {
                    if (overlayVisible) { overlayVisible = false; hideCount++; }
                }
                else if (!overlayVisible)
                {
                    overlayVisible = true;
                    showCount++;
                }
            }

            // Overlay tick (every frame)
            if (!TutorOverlayOcclusionHelper.IsSurfaceVisibleAndUnoccluded(TutorOverlaySurfaceKind.Combat, mapPeekInCombat))
            {
                if (overlayVisible) { overlayVisible = false; hideCount++; }
            }
        }

        Assert.False(overlayVisible);
        Assert.Equal(0, showCount);
        Assert.Equal(1, hideCount);

        // Next frame (only +16 ms after last poll — well inside 160 ms throttle!): close Map during Combat.
        nowMs = lastPollMs + 16UL;
        bool afterClosePeek = TutorOverlayOcclusionHelper.IsPeekOccluded(combatLive);
        bool afterCloseForce = TutorOverlayOcclusionHelper.ShouldForceRefreshOnPeekClose(wasPeekOccluded, afterClosePeek);
        Assert.True(afterCloseForce);
        Assert.True(TutorScreenRefreshHelper.ShouldAllowPoll(lastPollMs, nowMs, TutorScreenRefreshHelper.DefaultPollIntervalMs, afterCloseForce));
        Assert.False(TutorOverlayOcclusionHelper.ShouldSuppressForPassiveMapOrModal(combatLive));
        Assert.True(TutorOverlayOcclusionHelper.IsSurfaceVisibleAndUnoccluded(TutorOverlaySurfaceKind.Combat, combatLive));
        Assert.False(TutorOverlayOcclusionHelper.IsSurfaceVisibleAndUnoccluded(TutorOverlaySurfaceKind.Map, combatLive));
    }

    [Fact]
    public void NormalMapNavigation_ShowsMapAndSuppressesUnderlyingRooms()
    {
        TutorOverlayOcclusionSnapshot state = new()
        {
            IsInCombat = false,
            IsMapOpen = true,
            IsMapTravelEnabled = true,
            IsMapTraveling = false,
            IsTerminalRewardsTop = true,
            IsRewardsTop = true,
            HasBlockingOverlay = true,
        };

        Assert.True(TutorOverlayOcclusionHelper.IsMapActiveForNavigation(state));
        Assert.False(TutorOverlayOcclusionHelper.ShouldSuppressForPassiveMapOrModal(state));
        Assert.True(TutorOverlayOcclusionHelper.IsSurfaceVisibleAndUnoccluded(TutorOverlaySurfaceKind.Map, state));

        foreach (TutorOverlaySurfaceKind surface in AllActiveSurfaces)
        {
            if (surface == TutorOverlaySurfaceKind.Map) continue;
            Assert.False(TutorOverlayOcclusionHelper.IsSurfaceVisibleAndUnoccluded(surface, state));
        }
    }

    [Fact]
    public void MapWhileTraveling_SuppressesMapPills()
    {
        TutorOverlayOcclusionSnapshot state = new()
        {
            IsInCombat = false,
            IsMapOpen = true,
            IsMapTravelEnabled = true,
            IsMapTraveling = true,
        };

        Assert.False(TutorOverlayOcclusionHelper.IsMapActiveForNavigation(state));
        Assert.True(TutorOverlayOcclusionHelper.ShouldSuppressForPassiveMapOrModal(state));
        Assert.False(TutorOverlayOcclusionHelper.IsSurfaceVisibleAndUnoccluded(TutorOverlaySurfaceKind.Map, state));
    }

    [Theory]
    [InlineData(true, false, false)] // Deck view / Draw-Discard-Exhaust pile / Pause / Settings (NCapstoneContainer)
    [InlineData(false, true, false)] // Card/Relic inspect modal (NGame.InspectCardScreen / InspectRelicScreen)
    [InlineData(false, false, true)] // Generic NOverlayStack blocking modal
    public void PeekingModalsDuringCombat_SuppressCombatCleanly(
        bool isCapstoneOpen,
        bool isInspectOpen,
        bool hasBlockingOverlay)
    {
        TutorOverlayOcclusionSnapshot state = new()
        {
            IsInCombat = true,
            IsCapstoneOpen = isCapstoneOpen,
            IsInspectOverlayOpen = isInspectOpen,
            HasBlockingOverlay = hasBlockingOverlay,
        };

        Assert.True(TutorOverlayOcclusionHelper.IsNonOverlaySurfaceOccluded(state));
        Assert.False(TutorOverlayOcclusionHelper.IsSurfaceVisibleAndUnoccluded(TutorOverlaySurfaceKind.Combat, state));
        Assert.False(TutorOverlayOcclusionHelper.IsSurfaceVisibleAndUnoccluded(TutorOverlaySurfaceKind.Map, state));

        if (isCapstoneOpen || isInspectOpen)
        {
            Assert.True(TutorOverlayOcclusionHelper.IsPeekOccluded(state));
            Assert.True(TutorOverlayOcclusionHelper.ShouldSuppressForPassiveMapOrModal(state));
            Assert.True(TutorOverlayOcclusionHelper.ShouldForceRefreshOnPeekClose(true, false));
        }
    }

    [Fact]
    public void CapstoneOrInspectDuringNormalMapNavigation_SuppressesMapUntilClosed()
    {
        TutorOverlayOcclusionSnapshot deckOverMap = new()
        {
            IsInCombat = false,
            IsMapOpen = true,
            IsMapTravelEnabled = true,
            IsCapstoneOpen = true,
        };
        TutorOverlayOcclusionSnapshot inspectOverMap = deckOverMap with
        {
            IsCapstoneOpen = false,
            IsInspectOverlayOpen = true,
        };

        Assert.False(TutorOverlayOcclusionHelper.IsMapActiveForNavigation(deckOverMap));
        Assert.True(TutorOverlayOcclusionHelper.ShouldSuppressForPassiveMapOrModal(deckOverMap));
        Assert.False(TutorOverlayOcclusionHelper.IsSurfaceVisibleAndUnoccluded(TutorOverlaySurfaceKind.Map, deckOverMap));

        Assert.False(TutorOverlayOcclusionHelper.IsMapActiveForNavigation(inspectOverMap));
        Assert.True(TutorOverlayOcclusionHelper.ShouldSuppressForPassiveMapOrModal(inspectOverMap));
        Assert.False(TutorOverlayOcclusionHelper.IsSurfaceVisibleAndUnoccluded(TutorOverlaySurfaceKind.Map, inspectOverMap));
    }

    [Fact]
    public void PassiveMapPeek_SuppressesEveryDecisionSurface_AndCapstoneSuppressesEverySurface()
    {
        TutorOverlayOcclusionSnapshot baseAllOpen = new()
        {
            IsInCombat = true,
            IsHandInCardSelection = false,
            IsCardRewardTop = true,
            IsBundleTop = true,
            IsCardSelectTop = true,
            IsChooseRelicTop = true,
            IsRewardsTop = true,
            IsTerminalRewardsTop = false,
            IsTreasureRelicCollectionOpen = true,
        };

        TutorOverlayOcclusionSnapshot withMapPeek = baseAllOpen with
        {
            IsMapOpen = true,
            IsMapTravelEnabled = false,
        };
        TutorOverlayOcclusionSnapshot withCapstone = baseAllOpen with
        {
            IsCapstoneOpen = true,
        };
        TutorOverlayOcclusionSnapshot withInspect = baseAllOpen with
        {
            IsInspectOverlayOpen = true,
        };

        foreach (TutorOverlaySurfaceKind surface in AllActiveSurfaces)
        {
            Assert.False(TutorOverlayOcclusionHelper.IsSurfaceVisibleAndUnoccluded(surface, withMapPeek));
            Assert.False(TutorOverlayOcclusionHelper.IsSurfaceVisibleAndUnoccluded(surface, withCapstone));
            Assert.False(TutorOverlayOcclusionHelper.IsSurfaceVisibleAndUnoccluded(surface, withInspect));
        }
    }

    [Fact]
    public void HandCardSelectionInCombat_SuppressesCombatAndAllowsCardSelectOnlyWhenUnoccluded()
    {
        TutorOverlayOcclusionSnapshot handSelect = new()
        {
            IsInCombat = true,
            IsHandInCardSelection = true,
        };
        Assert.False(TutorOverlayOcclusionHelper.IsSurfaceVisibleAndUnoccluded(TutorOverlaySurfaceKind.Combat, handSelect));
        Assert.True(TutorOverlayOcclusionHelper.IsSurfaceVisibleAndUnoccluded(TutorOverlaySurfaceKind.CardSelect, handSelect));

        TutorOverlayOcclusionSnapshot handSelectUnderMap = handSelect with { IsMapOpen = true };
        Assert.False(TutorOverlayOcclusionHelper.IsSurfaceVisibleAndUnoccluded(TutorOverlaySurfaceKind.CardSelect, handSelectUnderMap));

        TutorOverlayOcclusionSnapshot handSelectUnderOverlay = handSelect with { HasBlockingOverlay = true };
        Assert.False(TutorOverlayOcclusionHelper.IsSurfaceVisibleAndUnoccluded(TutorOverlaySurfaceKind.CardSelect, handSelectUnderOverlay));
    }

    [Fact]
    public void ShouldForceRefreshOnPeekClose_OnlyTriggersOnTrueToFalseEdge()
    {
        Assert.False(TutorOverlayOcclusionHelper.ShouldForceRefreshOnPeekClose(false, false));
        Assert.False(TutorOverlayOcclusionHelper.ShouldForceRefreshOnPeekClose(false, true));
        Assert.False(TutorOverlayOcclusionHelper.ShouldForceRefreshOnPeekClose(true, true));
        Assert.True(TutorOverlayOcclusionHelper.ShouldForceRefreshOnPeekClose(true, false));
    }

    [Fact]
    public void ControllerAndOverlay_ShareOcclusionHelper_AndGuardDisposedHitboxes()
    {
        string repoRoot = FindRepoRoot();
        string controller = File.ReadAllText(Path.Combine(repoRoot, "mod", "BotTheSpire", "src", "Tutor", "TutorWhatIfController.cs"));
        string overlay = File.ReadAllText(Path.Combine(repoRoot, "mod", "BotTheSpire", "src", "Ui", "AutopilotProbOverlay.cs"));

        Assert.Contains("TutorOverlayOcclusionHelper.ShouldSuppressForPassiveMapOrModal(", controller);
        Assert.Contains("TutorOverlayOcclusionHelper.IsSurfaceVisibleAndUnoccluded(", controller);
        Assert.Contains("TutorOverlayOcclusionHelper.ShouldForceRefreshOnPeekClose(", controller);
        Assert.Contains("TutorOverlayOcclusionHelper.IsMapActiveForNavigation(", controller);

        Assert.Contains("TutorOverlayOcclusionHelper.IsSurfaceVisibleAndUnoccluded(", overlay);
        Assert.Contains("NCapstoneContainer.Instance", overlay);
        Assert.Contains("InspectCardScreen", overlay);
        Assert.Contains("InspectRelicScreen", overlay);
        Assert.Contains("if (c == null || !GodotObject.IsInstanceValid(c)) return default;", overlay);
    }

    private static string FindRepoRoot()
    {
        DirectoryInfo? dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "mod", "BotTheSpire", "src", "Ui", "AutopilotProbOverlay.cs")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate BotTheSpire repo root from " + AppContext.BaseDirectory);
    }
}
