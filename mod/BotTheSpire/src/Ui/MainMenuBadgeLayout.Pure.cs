using System;
using System.Collections.Generic;
using BotTheSpire.Net;

namespace BotTheSpire.Ui;

/// <summary>
/// Pure-C# obstacle-avoiding layout helper for the Main Menu BotTheSpire crest + version badge.
/// Keeps the badge tucked cleanly into an unobstructed corner (preferring top-right, then shifting
/// left/below top-right native widgets, then bottom-right above STS2's version/patch-notes controls)
/// across 1280×720, 1280×800, 1920×1080, and 2560×1440 with zero overlap.
/// Zero Godot or MegaCrit dependencies — linked directly into <c>BotTheSpire.Tests.csproj</c>.
/// </summary>
public static class MainMenuBadgeLayout
{
    /// <summary>
    /// Returns true when <paramref name="rect"/> represents a genuine visible Main Menu widget
    /// (menu buttons, profile button, patch notes button, run info, logo) rather than a full-screen
    /// background or empty node.
    /// </summary>
    public static bool IsObstacleCandidate(
        LobbyUiRect rect,
        float viewportW,
        float viewportH,
        float maxViewportAreaFraction = 0.40f)
    {
        if (rect.IsEmpty || viewportW <= 1f || viewportH <= 1f)
        {
            return false;
        }

        LobbyUiRect viewport = new LobbyUiRect(0f, 0f, viewportW, viewportH);
        if (rect.OverlapArea(viewport) <= 0f)
        {
            return false;
        }

        float vpArea = viewportW * viewportH;
        return rect.Area <= vpArea * maxViewportAreaFraction;
    }

    /// <summary>
    /// Computes an unobtrusive <c>(X, Y)</c> top-left position inside the viewport margins for the
    /// BotTheSpire Main Menu crest + version badge, returning the first zero-overlap candidate or
    /// the minimum-overlap fallback if every slot is partially blocked.
    /// </summary>
    public static (float X, float Y) ResolvePosition(
        float badgeW,
        float badgeH,
        IReadOnlyList<LobbyUiRect>? obstacles,
        float viewportW,
        float viewportH,
        float margin = 20f,
        float gap = 12f,
        float maxObstacleViewportFraction = 0.40f)
    {
        float safeVpW = Math.Max(1f, viewportW);
        float safeVpH = Math.Max(1f, viewportH);
        float safeW = Math.Max(1f, badgeW);
        float safeH = Math.Max(1f, badgeH);
        float safeMargin = Math.Max(0f, margin);
        float safeGap = Math.Max(0f, gap);

        float minX = Math.Min(safeMargin, Math.Max(0f, (safeVpW - safeW) * 0.5f));
        float minY = Math.Min(safeMargin, Math.Max(0f, (safeVpH - safeH) * 0.5f));
        float maxX = Math.Max(minX, safeVpW - safeW - safeMargin);
        float maxY = Math.Max(minY, safeVpH - safeH - safeMargin);

        if (obstacles == null || obstacles.Count == 0)
        {
            return (maxX, minY);
        }

        List<LobbyUiRect> obs = new List<LobbyUiRect>(obstacles.Count);
        for (int i = 0; i < obstacles.Count; i++)
        {
            if (IsObstacleCandidate(obstacles[i], safeVpW, safeVpH, maxObstacleViewportFraction))
            {
                obs.Add(obstacles[i]);
            }
        }

        if (obs.Count == 0)
        {
            return (maxX, minY);
        }

        List<(float X, float Y)> candidates = new List<(float X, float Y)>(16);

        // 1. Primary anchor: crisp top-right corner
        AddUnique(candidates, maxX, minY, minX, maxX, minY, maxY);

        // 2. Shift left of any obstacle overlapping the top-right band
        LobbyUiRect topRightProbe = new LobbyUiRect(maxX, minY, safeW, safeH);
        List<float> topLeftShifts = new List<float>(obs.Count);
        List<float> topBelowShifts = new List<float>(obs.Count);
        for (int i = 0; i < obs.Count; i++)
        {
            if (obs[i].OverlapArea(topRightProbe) > 0f)
            {
                topLeftShifts.Add(obs[i].X - safeW - safeGap);
                topBelowShifts.Add(obs[i].Bottom + safeGap);
            }
        }
        topLeftShifts.Sort((a, b) => b.CompareTo(a));
        for (int i = 0; i < topLeftShifts.Count; i++)
        {
            AddUnique(candidates, topLeftShifts[i], minY, minX, maxX, minY, maxY);
        }

        // 3. Tuck right beneath a top-right obstacle if still inside upper 40% of viewport
        topBelowShifts.Sort();
        float upperBandLimit = safeVpH * 0.40f;
        for (int i = 0; i < topBelowShifts.Count; i++)
        {
            if (topBelowShifts[i] + safeH <= upperBandLimit)
            {
                AddUnique(candidates, maxX, topBelowShifts[i], minX, maxX, minY, maxY);
            }
        }

        // 4. Secondary anchor: crisp bottom-right corner
        AddUnique(candidates, maxX, maxY, minX, maxX, minY, maxY);

        // 5. Shift above or left of any obstacle overlapping the bottom-right band (e.g. version / patch notes)
        LobbyUiRect bottomRightProbe = new LobbyUiRect(maxX, maxY, safeW, safeH);
        List<float> botAboveShifts = new List<float>(obs.Count);
        List<float> botLeftShifts = new List<float>(obs.Count);
        for (int i = 0; i < obs.Count; i++)
        {
            if (obs[i].OverlapArea(bottomRightProbe) > 0f)
            {
                botAboveShifts.Add(obs[i].Y - safeH - safeGap);
                botLeftShifts.Add(obs[i].X - safeW - safeGap);
            }
        }
        botAboveShifts.Sort((a, b) => b.CompareTo(a));
        for (int i = 0; i < botAboveShifts.Count; i++)
        {
            AddUnique(candidates, maxX, botAboveShifts[i], minX, maxX, minY, maxY);
        }
        botLeftShifts.Sort((a, b) => b.CompareTo(a));
        for (int i = 0; i < botLeftShifts.Count; i++)
        {
            AddUnique(candidates, botLeftShifts[i], maxY, minX, maxX, minY, maxY);
        }

        // 6. Sweep additional clear anchors adjacent to every obstacle along top/bottom right edges
        for (int i = 0; i < obs.Count; i++)
        {
            LobbyUiRect o = obs[i];
            if (o.OverlapsColumn(maxX, maxX + safeW))
            {
                AddUnique(candidates, maxX, o.Bottom + safeGap, minX, maxX, minY, maxY);
                AddUnique(candidates, maxX, o.Y - safeH - safeGap, minX, maxX, minY, maxY);
            }
            if (o.Y <= minY + safeH + safeGap)
            {
                AddUnique(candidates, o.X - safeW - safeGap, minY, minX, maxX, minY, maxY);
                AddUnique(candidates, o.Right + safeGap, minY, minX, maxX, minY, maxY);
            }
        }

        (float X, float Y) best = candidates[0];
        double bestScore = double.MaxValue;

        for (int ci = 0; ci < candidates.Count; ci++)
        {
            var cand = candidates[ci];
            LobbyUiRect placed = new LobbyUiRect(cand.X, cand.Y, safeW, safeH);
            float overlap = 0f;
            for (int i = 0; i < obs.Count; i++)
            {
                overlap += placed.OverlapArea(obs[i]);
            }

            if (overlap <= 0f)
            {
                return cand;
            }

            double score = overlap + ci * 0.5;
            if (score < bestScore)
            {
                bestScore = score;
                best = cand;
            }
        }

        return best;
    }

    private static void AddUnique(
        List<(float X, float Y)> list,
        float rawX,
        float rawY,
        float minX,
        float maxX,
        float minY,
        float maxY)
    {
        float x = Math.Clamp(rawX, minX, maxX);
        float y = Math.Clamp(rawY, minY, maxY);
        for (int i = 0; i < list.Count; i++)
        {
            if (Math.Abs(list[i].X - x) < 2f && Math.Abs(list[i].Y - y) < 2f)
            {
                return;
            }
        }
        list.Add((x, y));
    }
}
