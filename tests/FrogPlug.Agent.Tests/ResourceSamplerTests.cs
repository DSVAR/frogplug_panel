using FrogPlug.Agent.Services;
using Xunit;
using static FrogPlug.Agent.Services.ResourceSampler;

namespace FrogPlug.Agent.Tests;

public class ResourceSamplerTests
{
    [Fact]
    public void ReadsLowestMetricDefaultAndExcludesGuest()
    {
        var c = Parse("cpu 50 0 10 30 10 0 0 0 20 1",
            "eth1 00000000 0 0003 0 0 200 00000000\neth0 00000000 0 0003 0 0 10 00000000",
            "lo: 600 0 0 0 0 0 0 0 700\neth0: 12 0 0 0 0 0 0 0 15\neth1: 80 0 0 0 0 0 0 0 90");
        Assert.Equal(new Counters(100, 40, "eth0", 12, 15), c);
    }

    [Fact]
    public void RatesAndWindowUseDeltas()
    {
        List<Minute> minutes = [new(10, 999, 10), new(86400, 50, 10)];
        var prev = new History("a", 86400, new(100, 40, "eth0", 50, 10), minutes);
        var s = Measure(prev, "a", 86410, new(200, 120, "eth0", 1000050, 2000010), 400, 100, minutes, 10);
        Assert.Equal(20d, s.Cpu);
        Assert.Equal(25d, s.Ram);
        Assert.Equal(0.8, s.RxMbps);
        Assert.Equal(1.6, s.TxMbps);
        Assert.Equal(3000050L, s.Traffic);
        Assert.Equal(20L, s.Coverage);
        Assert.Single(minutes);
    }

    [Theory]
    [InlineData("a", "eth0", 0)]
    [InlineData("b", "eth0", 500)]
    [InlineData("a", "eth1", 500)]
    public void CounterResetRebootOrNicChangeSkipInterval(string boot, string nic, long rx)
    {
        var prev = new History("a", 10, new(100, 40, "eth0", 50, 10), []);
        var s = Measure(prev, boot, 20, new(100, 40, nic, rx, 100), 0, 0, [], 10);
        Assert.Null(s.RxMbps);
        Assert.Null(s.TxMbps);
        Assert.Null(s.Traffic);
        Assert.Null(s.Cpu);
        Assert.Null(s.Ram);
    }
}
