extern alias AgentAssembly;
using System.Net;
using System.Net.Sockets;
using AgentAssembly::FrogPlug.Agent.Cascade;

namespace FrogPlug.Tests;

public class CascadeTests
{
    [Fact]
    public void HealthAndRecovery()
    {
        var c = new ChannelPolicy(1) { Ready = true };
        var backup = new ChannelPolicy(2, true) { Ready = true };
        ChannelPolicy First() => ChannelPolicy.Rank([c, backup], 0).First();
        c.Health(false);
        c.Health(false);
        Assert.Same(c, First());
        c.Health(false);
        Assert.Same(backup, First());
        c.Health(true);
        Assert.Same(backup, First());
        c.Health(true);
        Assert.Same(c, First());
        c.Ready = false;
        Assert.Same(backup, First());
        backup.Ready = false;
        Assert.Empty(ChannelPolicy.Rank([c, backup], 1));
    }

    [Theory]
    [InlineData(181, 0, 0)]
    [InlineData(60, 2, 0)]
    [InlineData(60, 0, 11000)]
    public void DegradationExpiresAndRecovers(int rtt, int backoff, int retrans)
    {
        var c = new ChannelPolicy(1) { Ready = true };
        var backup = new ChannelPolicy(2, true) { Ready = true };
        for (int i = 0; i <= 3; i++)
            c.Sample(i * 2, new(rtt, i * 100000, 0, i * retrans, backoff));
        Assert.True(c.Blocked);
        Assert.Same(backup, ChannelPolicy.Rank([c, backup], 13)[0]);
        Assert.Same(c, ChannelPolicy.Rank([c, backup], 14)[0]);
        for (int i = 4; i <= 7; i++)
            c.Sample(i * 2 + 8, new(50, i * 100000, 0, 3 * retrans, 0));
        Assert.False(c.Blocked);
    }

    [Fact]
    public void ReplayRejectsEmptyOrDivergentStream()
    {
        Assert.Equal(1, CascadeReplay.Run(new StringReader(""), TextWriter.Null));
        const string frame = """{"Time":1,"Channels":[{"Port":12345,"Ready":true}],"Expected":[]}""";
        Assert.Equal(1, CascadeReplay.Run(new StringReader(frame), TextWriter.Null));
    }

    static TcpListener Listen()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return l;
    }
    static int Port(TcpListener l) => ((IPEndPoint)l.LocalEndpoint).Port;

    [Fact]
    public async Task ParallelHalfCloseAndFailover()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = limit.Token;
        using var entry = Listen();
        using var backend = Listen();
        using var unavailable = Listen();
        int main = Port(unavailable), backup = Port(backend);
        unavailable.Stop();
        var pool = new LoopbackPool([(main, false), (backup, true)]);
        pool.Start(main);
        pool.Start(backup);
        async Task Transfer(int id)
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, Port(entry), token);
            byte[] data = new byte[131073];
            new Random(id).NextBytes(data);
            var stream = client.GetStream();
            await stream.WriteAsync(data, token);
            client.Client.Shutdown(SocketShutdown.Send);
            var result = new byte[data.Length];
            await stream.ReadExactlyAsync(result, token);
            Assert.True(result.AsSpan().SequenceEqual(data));
        }
        async Task Echo()
        {
            using var peer = await backend.AcceptTcpClientAsync(token);
            using var buffer = new MemoryStream();
            await peer.GetStream().CopyToAsync(buffer, token);
            await peer.GetStream().WriteAsync(buffer.ToArray(), token);
            peer.Client.Shutdown(SocketShutdown.Send);
        }
        var transfers = Enumerable.Range(0, 12).Select(Transfer).ToArray();
        var echoes = Enumerable.Range(0, 12).Select(_ => Echo()).ToArray();
        var forwards = new List<Task<int?>>();
        for (int i = 0; i < transfers.Length; i++)
            forwards.Add(pool.ForwardAsync(await entry.AcceptTcpClientAsync(token), token));
        await Task.WhenAll(transfers.Concat(echoes).Concat(forwards));
        Assert.Equal((0, 0L), pool.Counts(main));
        Assert.Equal((0, 12L), pool.Counts(backup));
    }

    [Fact]
    public async Task StaleGenerationAndCancellation()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
        using var entry = Listen();
        using var backend = Listen();
        int port = Port(backend);
        var pool = new LoopbackPool([(port, false)]);
        var old = pool.Start(port);
        pool.Start(port);
        pool.Stop(old);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, Port(entry), limit.Token);
        var task = pool.ForwardAsync(await entry.AcceptTcpClientAsync(limit.Token), stop.Token);
        using var peer = await backend.AcceptTcpClientAsync(limit.Token);
        Assert.Equal(1, pool.Counts(port).Active);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(limit.Token));
        Assert.Equal(0, pool.Counts(port).Active);
    }
}
