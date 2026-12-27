// Minimal test-only stubs allowing pure-C# mod files (BotRelationshipTracker, QuickDrawLibrary)
// to compile and run in offline Tier 1 xUnit without GodotSharp.dll or Log.cs.

namespace BotTheSpire
{
    internal static class Log
    {
        public static void Info(string _) { }
        public static void Warn(string _) { }
        public static void Error(string _) { }
    }
}

namespace Godot
{
    public readonly struct Vector2
    {
        public float X { get; }
        public float Y { get; }

        public Vector2(float x, float y)
        {
            X = x;
            Y = y;
        }
    }
}
