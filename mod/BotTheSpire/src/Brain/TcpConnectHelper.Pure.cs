#if !WORKSHOP_BUILD
using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace BotTheSpire.Brain;

/// <summary>
/// Synchronous-timeout TCP connect helper that always observes cancellation and
/// socket faults (such as <c>SocketException (61): Connection refused</c>) so no
/// faulted <c>ValueTaskSourceAsTask</c> leaks into <c>TaskScheduler.UnobservedTaskException</c>.
/// </summary>
public static class TcpConnectHelper
{
    public static TcpClient? TryConnectWithTimeout(string host, int port, int timeoutMs, out Exception? error)
    {
        error = null;
        TcpClient tc = new TcpClient { NoDelay = true };
        using CancellationTokenSource cts = new CancellationTokenSource(Math.Max(1, timeoutMs));
        try
        {
            if (IPAddress.TryParse(host, out IPAddress? ip))
            {
                tc.ConnectAsync(ip, port, cts.Token).AsTask().GetAwaiter().GetResult();
            }
            else
            {
                tc.ConnectAsync(host, port, cts.Token).AsTask().GetAwaiter().GetResult();
            }

            if (!tc.Connected)
            {
                try { tc.Dispose(); } catch { }
                return null;
            }
            return tc;
        }
        catch (Exception ex)
        {
            error = ex;
            try { tc.Dispose(); } catch { }
            return null;
        }
    }
}
#endif
