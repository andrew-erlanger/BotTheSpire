#if WORKSHOP_BUILD
namespace SpireHost.Engine;

/// <summary>
/// Pure managed no-op replacement for SpireHost.Core.Engine.HostProfile in Workshop builds.
/// Eliminates the upstream Linux libc.so.6 P/Invoke and Process.GetCurrentProcess() calls
/// that are only used for offline CLI profiling in SpireHost.
/// </summary>
public static class HostProfile
{
    public static bool On => false;
    public static string[] EncNames { get; set; } = System.Array.Empty<string>();
    public static void EncLapStart() { }
    public static void EncLap(int section) { }
}
#endif
