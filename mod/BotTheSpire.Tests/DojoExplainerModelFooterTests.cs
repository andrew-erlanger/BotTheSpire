using System;
using System.IO;
using BotTheSpire.PureCs;
using BotTheSpire.Ui;
using Xunit;

namespace BotTheSpire.Tests;

public sealed class DojoExplainerModelFooterTests
{
    [Fact]
    public void FormatFooter_SixSoloSpecialistsCataloged_ReturnsAutoRoutedTextWithoutStaleClaims()
    {
        var snap = new DojoExplainerModelSnapshot(
            SoloSpecialistCount: 6,
            ActiveSoloSpecialistModel: "",
            SoloUniversalModel: "SOLO-UNIVERSAL-exp5",
            FallbackModel: "IRONCLAD-COOP-exp3-v869",
            EngineLabel: "Local ONNX (FP16)",
            IsLoading: false,
            IsHeuristicFallback: false);

        string footer = DojoExplainerModelFooterHelper.FormatFooter(snap);

        Assert.Equal(
            "Powered 100% offline by 6 Solo Class Specialists (auto-routed per character) + deterministic tactical explanations.",
            footer);
        Assert.DoesNotContain("v869", footer, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SpireGPT", footer, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FormatFooter_SixSoloSpecialistsWithActiveSpecialist_IncludesActiveModelCleanly()
    {
        var snap = new DojoExplainerModelSnapshot(
            SoloSpecialistCount: 6,
            ActiveSoloSpecialistModel: "SOLO-IRONCLAD-S49-v41954.btsm (1P Solo)",
            SoloUniversalModel: "SOLO-UNIVERSAL-exp5",
            FallbackModel: "IRONCLAD-COOP-exp3-v869",
            EngineLabel: "Pure C# SIMD (In-Process)",
            IsLoading: false,
            IsHeuristicFallback: false);

        string footer = DojoExplainerModelFooterHelper.FormatFooter(snap);

        Assert.Equal(
            "Powered 100% offline by 6 Solo Class Specialists (active: SOLO-IRONCLAD-S49-v41954, auto-routed per character) + deterministic tactical explanations.",
            footer);
        Assert.DoesNotContain("v869", footer, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SpireGPT", footer, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FormatFooter_SingleSoloSpecialistNoActive_UsesSingularLabel()
    {
        var snap = new DojoExplainerModelSnapshot(
            SoloSpecialistCount: 1,
            ActiveSoloSpecialistModel: null,
            SoloUniversalModel: null,
            FallbackModel: null,
            EngineLabel: "Pure C# SIMD",
            IsLoading: false,
            IsHeuristicFallback: false);

        string footer = DojoExplainerModelFooterHelper.FormatFooter(snap);

        Assert.Equal(
            "Powered 100% offline by 1 Solo Class Specialist + deterministic tactical explanations.",
            footer);
        Assert.DoesNotContain("v869", footer, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SpireGPT", footer, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FormatFooter_ZeroSpecialistsWithSoloUniversal_ShowsSoloUniversalModel()
    {
        var snap = new DojoExplainerModelSnapshot(
            SoloSpecialistCount: 0,
            ActiveSoloSpecialistModel: null,
            SoloUniversalModel: "SOLO-UNIVERSAL-exp5.btsm (1P Solo)",
            FallbackModel: "IRONCLAD-COOP-exp3-v869",
            EngineLabel: "Pure C# SIMD",
            IsLoading: false,
            IsHeuristicFallback: false);

        string footer = DojoExplainerModelFooterHelper.FormatFooter(snap);

        Assert.Equal(
            "Powered 100% offline by SOLO-UNIVERSAL-exp5 + deterministic tactical explanations.",
            footer);
        Assert.DoesNotContain("v869", footer, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SpireGPT", footer, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FormatFooter_CoopFallbackOnly_ReflectsExactFallbackModelHonestly()
    {
        var snap = new DojoExplainerModelSnapshot(
            SoloSpecialistCount: 0,
            ActiveSoloSpecialistModel: null,
            SoloUniversalModel: null,
            FallbackModel: "IRONCLAD-COOP-exp3-v869.btsm (4P Co-op)",
            EngineLabel: "Local ONNX (FP16)",
            IsLoading: false,
            IsHeuristicFallback: false);

        string footer = DojoExplainerModelFooterHelper.FormatFooter(snap);

        Assert.Equal(
            "Powered 100% offline by IRONCLAD-COOP-exp3-v869 (fallback) + deterministic tactical explanations.",
            footer);
        Assert.DoesNotContain("SpireGPT", footer, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, null)]
    [InlineData(false, "")]
    [InlineData(false, "Built-in Heuristic (no neural weights)")]
    [InlineData(false, "No .btsm loaded")]
    [InlineData(false, "Standby (fallback)")]
    public void FormatFooter_HeuristicOrMissingInputs_ReturnsHeuristicFallbackText(bool isHeuristicFlag, string? fallbackModel)
    {
        var snap = new DojoExplainerModelSnapshot(
            SoloSpecialistCount: 0,
            ActiveSoloSpecialistModel: null,
            SoloUniversalModel: null,
            FallbackModel: fallbackModel,
            EngineLabel: "Heuristic",
            IsLoading: false,
            IsHeuristicFallback: isHeuristicFlag);

        string footer = DojoExplainerModelFooterHelper.FormatFooter(snap);

        Assert.Equal(
            "Heuristic fallback (no local .btsm model found) + deterministic tactical explanations.",
            footer);
        Assert.DoesNotContain("v869", footer, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SpireGPT", footer, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FormatFooter_LoadingState_ReturnsLoadingNotice()
    {
        var snap = new DojoExplainerModelSnapshot(
            SoloSpecialistCount: 0,
            ActiveSoloSpecialistModel: null,
            SoloUniversalModel: null,
            FallbackModel: null,
            EngineLabel: "Pure C# SIMD (loading...)",
            IsLoading: true,
            IsHeuristicFallback: false);

        string footer = DojoExplainerModelFooterHelper.FormatFooter(snap);

        Assert.Equal(
            "Loading offline SpireNet models + deterministic tactical explanations...",
            footer);
        Assert.DoesNotContain("v869", footer, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SpireGPT", footer, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FormatFooter_RemoteServer_OmitsOfflineClaim()
    {
        var snap = new DojoExplainerModelSnapshot(
            SoloSpecialistCount: 6,
            ActiveSoloSpecialistModel: null,
            SoloUniversalModel: null,
            FallbackModel: null,
            EngineLabel: "Remote Server (127.0.0.1:47801)",
            IsLoading: false,
            IsHeuristicFallback: false,
            IsRemoteServer: true);

        string footer = DojoExplainerModelFooterHelper.FormatFooter(snap);

        Assert.StartsWith("Powered by 6 Solo Class Specialists", footer, StringComparison.Ordinal);
        Assert.DoesNotContain("100% offline", footer, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("v869", footer, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SpireGPT", footer, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(null, "SpireNet (Heuristic)")]
    [InlineData("", "SpireNet (Heuristic)")]
    [InlineData("Built-in Heuristic (no neural weights)", "SpireNet (Heuristic)")]
    [InlineData("IRONCLAD-COOP-exp3-v869.btsm (4P Co-op)", "SpireNet v869")]
    [InlineData("IRONCLAD-COOP-exp3-v869 (v869)", "SpireNet v869")]
    [InlineData("SOLO-UNIVERSAL-exp5.btsm (1P Solo)", "SOLO-UNIVERSAL-exp5")]
    [InlineData("SOLO-IRONCLAD-S49-v41954.btsm (1P Solo)", "SOLO-IRONCLAD-S49-v41954")]
    [InlineData("Local ONNX (FP16)", "Local ONNX (FP16)")]
    public void FormatSpireNetBadge_HandlesCoopSoloAndHeuristicModels(string? rawModel, string expected)
    {
        Assert.Equal(expected, DojoExplainerModelFooterHelper.FormatSpireNetBadge(rawModel));
    }

    [Fact]
    public void ScanSoloCatalog_FindsSixSpecialistsAndSoloUniversalIgnoringCoop()
    {
        string tmpRoot = Path.Combine(Path.GetTempPath(), "bts_dojo_scan_" + Guid.NewGuid().ToString("N"));
        try
        {
            string modDir = Path.Combine(tmpRoot, "BotTheSpire");
            Directory.CreateDirectory(Path.Combine(modDir, "vocab"));
            Directory.CreateDirectory(Path.Combine(modDir, "models"));
            File.WriteAllText(Path.Combine(modDir, "vocab", "vocab.json"), "{}");

            string[] stems =
            {
                "IRONCLAD-COOP-exp3-v869",
                "SOLO-DEFECT-S48-v31332",
                "SOLO-FOOL-S44f-v186154",
                "SOLO-IRONCLAD-S49-v41954",
                "SOLO-NECROBINDER-S50-v43692",
                "SOLO-REGENT-S58-v8515",
                "SOLO-SILENT-S35v3-v133333",
                "SOLO-UNIVERSAL-exp5",
            };
            foreach (string s in stems)
            {
                File.WriteAllBytes(Path.Combine(modDir, "models", s + ".btsm"), Array.Empty<byte>());
            }

            var catalog = PureCsEngine.ScanSoloCatalog(modDir);

            Assert.Equal(6, catalog.SpecialistCount);
            Assert.Equal("SOLO-UNIVERSAL-exp5", catalog.SoloUniversalModelName);
            Assert.Equal(6, catalog.SpecialistStems.Length);
        }
        finally
        {
            try { Directory.Delete(tmpRoot, recursive: true); } catch { }
        }
    }
}
