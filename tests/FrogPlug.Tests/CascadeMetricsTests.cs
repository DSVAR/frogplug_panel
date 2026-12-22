extern alias AgentAssembly;
using AgentAssembly::FrogPlug.Agent.Cascade;

namespace FrogPlug.Tests;

public class CascadeMetricsTests
{
    [Fact]
    public void ParseAndDelta()
    {
        const string line = """users:(("ssh",pid=1234,fd=3)) rtt:53.955/9.734 bytes_sent:5000000000 bytes_received:400000 bytes_retrans:5000 backoff:2""";
        Assert.True(SocketCounters.TryParse(line, out int pid, out var s));
        Assert.Equal(1234, pid);
        Assert.Equal(new TcpSample(53.955,5000000000,400000,5000,2), s);
        var next = s with { Sent=s.Sent+100000, Received=800000, Retrans=6000 };
        Assert.Equal((2d,1d), SocketCounters.Delta(s, next, 2));
        Assert.Equal((0d,0d), SocketCounters.Delta(next, s, 2));
        Assert.Equal((0d,0d), SocketCounters.Delta(s, next, 31));
        Assert.False(SocketCounters.TryParse(line.Replace("ssh","sshd"), out _, out _));
    }

    [Fact]
    public async Task GenerationResetsVerificationAndCannotBindBackend()
    {
        var pool = new LoopbackPool([(28430, false)]);
        var current = pool.Start(28430,123);
        Assert.Throws<ArgumentOutOfRangeException>(() => new LoopbackListener(pool,1,TimeSpan.Zero,28430));
        var probe = new ChannelProbes(pool, (_,_) => Task.CompletedTask);
        await probe.CheckAsync(28430, default);
        Assert.True(pool.Status(28430).Verified);
        pool.Start(28430,456);
        pool.Stop(current);
        Assert.True(pool.Status(28430).Ready);
        Assert.False(pool.Status(28430).Verified);
    }
}
