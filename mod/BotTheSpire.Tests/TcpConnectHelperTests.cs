using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using BotTheSpire.Brain;
using Xunit;

namespace BotTheSpire.Tests;

public sealed class TcpConnectHelperTests
{
    private static int GetUnusedLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    [Fact]
    public void TryConnectWithTimeout_ConnectionRefused_LeavesZeroUnobservedTaskExceptions()
    {
        var unobserved = new List<Exception>();
        EventHandler<UnobservedTaskExceptionEventArgs> handler = (_, args) =>
        {
            lock (unobserved)
            {
                unobserved.Add(args.Exception);
            }
            args.SetObserved();
        };

        TaskScheduler.UnobservedTaskException += handler;
        try
        {
            int closedPort = GetUnusedLoopbackPort();
            for (int i = 0; i < 8; i++)
            {
                TcpClient? client = TcpConnectHelper.TryConnectWithTimeout("127.0.0.1", closedPort, 150, out Exception? err);
                Assert.Null(client);
                Assert.NotNull(err);
            }

            // Force finalization so any faulted ValueTaskSourceAsTask would surface here.
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            GC.WaitForPendingFinalizers();

            lock (unobserved)
            {
                Assert.Empty(unobserved);
            }
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= handler;
        }
    }

    [Fact]
    public void TryConnectWithTimeout_LiveLoopbackListener_ConnectsCleanly()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using TcpClient? client = TcpConnectHelper.TryConnectWithTimeout("127.0.0.1", port, 1000, out Exception? err);
        Assert.NotNull(client);
        Assert.True(client!.Connected);
        Assert.Null(err);
    }
}
