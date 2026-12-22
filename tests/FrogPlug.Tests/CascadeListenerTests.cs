extern alias AgentAssembly;
using System.Net;
using System.Net.Sockets;
using AgentAssembly::FrogPlug.Agent.Cascade;

namespace FrogPlug.Tests;

public sealed class CascadeListenerTests
{
    static TcpListener Listen()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return listener;
    }

    static int Port(TcpListener listener) => ((IPEndPoint)listener.LocalEndpoint).Port;

    static async Task Exercise(LoopbackPool pool, Func<int, LoopbackListener, CancellationTokenSource,
        CancellationToken, Task> test, int drainMs = 500)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
        var listener = new LoopbackListener(pool, 1, TimeSpan.FromMilliseconds(drainMs));
        int port = 0;
        var running = listener.RunAsync(p => port = p, stop.Token);
        try
        {
            if (running.IsCompleted) await running;
            Assert.InRange(port, 1025, 65535);
            await test(port, listener, stop, limit.Token);
        }
        finally
        {
            stop.Cancel();
            await running.WaitAsync(TimeSpan.FromSeconds(4));
        }
        Assert.Equal(0, listener.Active);
    }

    static async Task Idle(LoopbackListener listener, CancellationToken token)
    {
        while (listener.Active > 0) await Task.Delay(10, token);
    }

    [Fact]
    public async Task CapacityAndDrainPreserveAcceptedConnection()
    {
        using var backend = Listen();
        int dest = Port(backend);
        var pool = new LoopbackPool([(dest, false)]);
        pool.Start(dest);
        await Exercise(pool, async (port, server, stop, token) =>
        {
            using var first = new TcpClient();
            using var queued = new TcpClient();
            await first.ConnectAsync(IPAddress.Loopback, port, token);
            using var peer = await backend.AcceptTcpClientAsync(token);
            await queued.ConnectAsync(IPAddress.Loopback, port, token);
            await Task.Delay(60, token);
            Assert.Equal(1, server.Active);
            Assert.False(backend.Pending());
            stop.Cancel();
            await server.AcceptStopped.WaitAsync(token);
            Assert.Equal(1, server.Active);
            using var refused = new TcpClient();
            // Windows can take longer than the drain interval to report refusal.
            var rejection = Assert.ThrowsAsync<SocketException>(() => refused.ConnectAsync(IPAddress.Loopback, port, token).AsTask());
            await peer.GetStream().WriteAsync(new byte[] { 42 }, token);
            var b = new byte[1];
            await first.GetStream().ReadExactlyAsync(b, token);
            Assert.Equal(42, b[0]);
            first.Client.Shutdown(SocketShutdown.Send);
            peer.Client.Shutdown(SocketShutdown.Send);
            Assert.Equal(SocketError.ConnectionRefused, (await rejection).SocketErrorCode);
            await Idle(server, token);
            Assert.Equal(0, server.Errors);
        }, 2000);
        Assert.Equal((0, 1L), pool.Counts(dest));
    }

    [Fact]
    public async Task ForceStopCancelsBothDirections()
    {
        using var backend = Listen();
        var pool = new LoopbackPool([(Port(backend), false)]);
        pool.Start(Port(backend));
        await Exercise(pool, async (port, server, stop, token) =>
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port, token);
            using var peer = await backend.AcceptTcpClientAsync(token);
            stop.Cancel();
            await Idle(server, token);
            Assert.Equal(0, server.Errors);
        }, 80);
        Assert.Equal(0, pool.Counts(Port(backend)).Active);
    }

    [Fact]
    public async Task HalfClosedTimeoutOnlyAfterIdle()
    {
        using var backend = Listen();
        var pool = new LoopbackPool([(Port(backend), false)], halfCloseIdle: TimeSpan.FromMilliseconds(600));
        pool.Start(Port(backend));
        await Exercise(pool, async (port, server, _, token) =>
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port, token);
            using var peer = await backend.AcceptTcpClientAsync(token);
            var stream = client.GetStream();
            var upstream = peer.GetStream();
            client.Client.Shutdown(SocketShutdown.Send);
            var b = new byte[1];
            Assert.Equal(0, await upstream.ReadAsync(b, token));
            for (byte i = 1; i <= 5; i++)
            {
                await Task.Delay(160, token);
                await upstream.WriteAsync(new byte[] { i }, token);
                await stream.ReadExactlyAsync(b, token);
                Assert.Equal(i, b[0]);
            }
            await Idle(server, token);
            Assert.Equal(1, server.Errors);
        });
    }

    [Fact]
    public async Task ResetDoesNotReplayOnBackup()
    {
        using var main = Listen();
        using var backup = Listen();
        var pool = new LoopbackPool([(Port(main), false), (Port(backup), true)]);
        pool.Start(Port(main));
        pool.Start(Port(backup));
        await Exercise(pool, async (port, server, _, token) =>
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port, token);
            using (var peer = await main.AcceptTcpClientAsync(token))
            {
                await client.GetStream().WriteAsync(new byte[64], token);
                await peer.GetStream().ReadExactlyAsync(new byte[64], token);
                peer.Client.LingerState = new LingerOption(true, 0);
                peer.Client.Close(0);
            }
            await Idle(server, token);
            Assert.Equal(1, server.Errors);
            Assert.False(backup.Pending());
            Assert.Equal((0, 0L), pool.Counts(Port(backup)));
        });
    }

    [Fact]
    public async Task AllBackendsRefuseThenOneRecovers()
    {
        using var main = Listen();
        using var backup = Listen();
        int a = Port(main), b = Port(backup);
        var pool = new LoopbackPool([(a, false), (b, true)]);
        pool.Start(a);
        pool.Start(b);
        await Exercise(pool, async (port, server, _, token) =>
        {
            main.Stop();
            backup.Stop();
            using var failed = new TcpClient();
            await failed.ConnectAsync(IPAddress.Loopback, port, token);
            Assert.Equal(0, await failed.GetStream().ReadAsync(new byte[1], token));
            await Idle(server, token);
            Assert.Equal(1, server.Unavailable);
            Assert.Equal((0, 0L), pool.Counts(a));
            Assert.Equal((0, 0L), pool.Counts(b));
            using var recovered = new TcpListener(IPAddress.Loopback, b);
            recovered.Start();
            using var next = new TcpClient();
            await next.ConnectAsync(IPAddress.Loopback, port, token);
            using var peer = await recovered.AcceptTcpClientAsync(token);
            await next.GetStream().WriteAsync(new byte[] { 17 }, token);
            var data = new byte[1];
            await peer.GetStream().ReadExactlyAsync(data, token);
            Assert.Equal(17, data[0]);
        });
        Assert.Equal((0, 1L), pool.Counts(b));
    }

    [Fact]
    public async Task NoReadyRoutesReleaseCapacityRepeatedly()
    {
        using var backend = Listen();
        var pool = new LoopbackPool([(Port(backend), false)]);
        await Exercise(pool, async (port, server, _, token) =>
        {
            for (int i = 0; i < 100; i++)
            {
                using var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, port, token);
                Assert.Equal(0, await client.GetStream().ReadAsync(new byte[1], token));
            }
            await Idle(server, token);
            Assert.Equal(100, server.Unavailable);
            Assert.False(backend.Pending());
        });
    }
}
