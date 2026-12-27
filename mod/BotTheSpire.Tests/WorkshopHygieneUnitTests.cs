using System.Xml.Linq;
using Xunit;

namespace BotTheSpire.Tests;

public sealed class WorkshopHygieneUnitTests
{
    private static string FindModRoot()
    {
        DirectoryInfo? dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            string candidate = Path.Combine(dir.FullName, "mod", "BotTheSpire", "BotTheSpire.csproj");
            if (File.Exists(candidate))
            {
                return Path.Combine(dir.FullName, "mod");
            }
            string direct = Path.Combine(dir.FullName, "BotTheSpire", "BotTheSpire.csproj");
            if (File.Exists(direct))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new FileNotFoundException($"Could not locate mod/BotTheSpire/BotTheSpire.csproj walking up from {AppContext.BaseDirectory}");
    }

    [Fact]
    public void BotTheSpireCsproj_DisablesUnsafeBlocksUnderWorkshopBuild()
    {
        string csprojPath = Path.Combine(FindModRoot(), "BotTheSpire", "BotTheSpire.csproj");
        var doc = XDocument.Load(csprojPath);

        var allowUnsafeElements = doc.Descendants("AllowUnsafeBlocks").ToList();
        Assert.Contains(
            allowUnsafeElements,
            el => string.Equals(el.Value.Trim(), "false", StringComparison.OrdinalIgnoreCase)
                  && (el.Attribute("Condition")?.Value ?? "").Contains("'$(WorkshopBuild)' == 'true'", StringComparison.Ordinal));

        var defineConstants = doc.Descendants("DefineConstants").ToList();
        Assert.Contains(
            defineConstants,
            el => el.Value.Contains("WORKSHOP_BUILD", StringComparison.Ordinal)
                  && (el.Attribute("Condition")?.Value ?? "").Contains("'$(WorkshopBuild)' == 'true'", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("DebugScreenshotOverlay.cs")]
    [InlineData("DebugScreenshotAnnotator.Pure.cs")]
    [InlineData("HttpLlmVoice.cs")]
    [InlineData("HostProfile.cs")]
    [InlineData("VocabExport.cs")]
    [InlineData("SlotNameScan.cs")]
    public void BotTheSpireCsproj_ExcludesDevAndNetworkFilesUnderWorkshopBuild(string forbiddenFileName)
    {
        string csprojPath = Path.Combine(FindModRoot(), "BotTheSpire", "BotTheSpire.csproj");
        var doc = XDocument.Load(csprojPath);

        var workshopRemovals = doc.Descendants("Compile")
            .Where(el => el.Attribute("Remove") != null
                         && (el.Attribute("Condition")?.Value ?? "").Contains("'$(WorkshopBuild)' == 'true'", StringComparison.Ordinal))
            .Select(el => el.Attribute("Remove")!.Value)
            .ToList();

        Assert.Contains(
            workshopRemovals,
            path => path.EndsWith(forbiddenFileName, StringComparison.Ordinal));
    }

    [Fact]
    public void BotTheSpireCsproj_ExcludesDevApiDirectoryUnderWorkshopBuild()
    {
        string csprojPath = Path.Combine(FindModRoot(), "BotTheSpire", "BotTheSpire.csproj");
        var doc = XDocument.Load(csprojPath);

        var workshopRemovals = doc.Descendants("Compile")
            .Where(el => el.Attribute("Remove") != null
                         && (el.Attribute("Condition")?.Value ?? "").Contains("'$(WorkshopBuild)' == 'true'", StringComparison.Ordinal))
            .Select(el => el.Attribute("Remove")!.Value.Replace('\\', '/'))
            .ToList();

        Assert.Contains(
            workshopRemovals,
            path => string.Equals(path, "src/DevApi/**/*.cs", StringComparison.Ordinal));
    }

    [Fact]
    public void DevApiFiles_AreGuardedWithNotWorkshopBuild_AndRespectFormalNamingGate()
    {
        string devApiDir = Path.Combine(FindModRoot(), "BotTheSpire", "src", "DevApi");
        Assert.True(Directory.Exists(devApiDir), $"Expected directory: {devApiDir}");
        string[] files = Directory.GetFiles(devApiDir, "*.cs", SearchOption.AllDirectories);
        Assert.NotEmpty(files);

        foreach (string file in files)
        {
            string fileName = Path.GetFileName(file);
            Assert.False(fileName.EndsWith("Policy.cs", StringComparison.Ordinal), $"{fileName} violates Lean CI *Policy.cs gate");
            Assert.False(fileName.EndsWith("Gate.cs", StringComparison.Ordinal), $"{fileName} violates Lean CI *Gate.cs gate");
            Assert.False(fileName.EndsWith("ScopeState.cs", StringComparison.Ordinal), $"{fileName} violates Lean CI *ScopeState.cs gate");

            string[] lines = File.ReadAllLines(file);
            string? first = lines.FirstOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim();
            string? last = lines.LastOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim();
            Assert.Equal("#if !WORKSHOP_BUILD", first);
            Assert.Equal("#endif", last);
        }
    }

    [Fact]
    public void PureCsCsproj_AlwaysDisablesUnsafeBlocks()
    {
        string csprojPath = Path.Combine(FindModRoot(), "BotTheSpire.PureCs", "BotTheSpire.PureCs.csproj");
        var doc = XDocument.Load(csprojPath);

        var allowUnsafe = doc.Descendants("AllowUnsafeBlocks").SingleOrDefault();
        Assert.NotNull(allowUnsafe);
        Assert.Equal("false", allowUnsafe!.Value.Trim(), ignoreCase: true);
    }
}
