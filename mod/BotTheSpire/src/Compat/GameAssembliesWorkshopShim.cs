#if WORKSHOP_BUILD
namespace SpireHost.Boot;

/// <summary>
/// Workshop-build minimal replacement for <c>SpireHost.Boot.GameAssemblies</c>.
/// Exposes only the static version constant consumed by <c>VocabSet</c>, keeping
/// <c>System.Runtime.Loader.AssemblyLoadContext.LoadFromAssemblyPath</c> and
/// <c>SHA256.HashData</c> completely out of Steam Workshop DLLs without modifying
/// vendored <c>HostSrc</c>.
/// </summary>
public static class GameAssemblies
{
    /// <summary>release_info.json version of the pinned reference build.</summary>
    public const string PinnedVersion = "v0.114.0";
}
#endif
