using System;
using System.IO;
using System.Threading;
using Godot;

namespace BotTheSpire;

public static class Log
{
    private static readonly object Gate = new object();
    private static StreamWriter? _writer;
    private static long _errorCount;
    private static long _warnCount;

    public static long ErrorCount => Interlocked.Read(ref _errorCount);
    public static long WarnCount => Interlocked.Read(ref _warnCount);

    public static void Open(string dataDir)
    {
        try
        {
            Directory.CreateDirectory(dataDir);
            string path = Path.Combine(dataDir, "BotTheSpire.log");
            string prevPath = Path.Combine(dataDir, "BotTheSpire.prev.log");
            lock (Gate)
            {
                _writer?.Dispose();
                _writer = null;
                Interlocked.Exchange(ref _errorCount, 0);
                Interlocked.Exchange(ref _warnCount, 0);

                // Preserve prior session / crash log before truncating (best-effort so IO errors never crash boot)
                try
                {
                    if (File.Exists(path))
                    {
                        File.Copy(path, prevPath, overwrite: true);
                    }
                }
                catch { }

                _writer = new StreamWriter(path, append: false) { AutoFlush = true };
            }
        }
        catch { }
    }

    public static void Info(string msg) => Write("INFO", msg);

    public static void Warn(string msg)
    {
        Interlocked.Increment(ref _warnCount);
        Write("WARN", msg);
    }

    public static void Error(string msg)
    {
        Interlocked.Increment(ref _errorCount);
        Write("ERROR", msg);
    }

    private static void Write(string level, string msg)
    {
        string line = $"[{DateTime.Now:HH:mm:ss.fff}] [BotTheSpire] [{level}] {msg}";
        try { GD.Print(line); } catch { }
        lock (Gate)
        {
            try { _writer?.WriteLine(line); } catch { }
        }
    }

    public static void Close()
    {
        lock (Gate)
        {
            try { _writer?.Dispose(); } catch { }
            _writer = null;
        }
    }
}
