extern alias AgentAssembly;
using AgentAssembly::FrogPlug.Agent.Cascade;

namespace FrogPlug.Tests;

public class CascadeRuntimeTests
{
    [Fact]
    public async Task WatchdogCancelsStalledTaskAndPeers()
    {
        int stopped = 0;
        using var limit = new CancellationTokenSource(5000);
        var failure = await Assert.ThrowsAsync<TimeoutException>(() => CascadeRuntime.GuardAsync(new()
        {
            ["stalled"] = async (_, token) =>
            {
                try { await Task.Delay(Timeout.Infinite, token); }
                finally { Interlocked.Increment(ref stopped); }
            },
            ["peer"] = async (pulse, token) =>
            {
                try { while (true) { pulse(); await Task.Delay(10, token); } }
                finally { Interlocked.Increment(ref stopped); }
            }
        }, TimeSpan.FromMilliseconds(350), TimeSpan.FromMilliseconds(30), limit.Token));
        Assert.Contains("stalled", failure.Message);
        Assert.Equal(2, stopped);
    }

    [Fact]
    public async Task UnexpectedExitStopsGroup()
    {
        using var limit = new CancellationTokenSource(5000);
        await Assert.ThrowsAsync<InvalidOperationException>(() => CascadeRuntime.GuardAsync(new()
        {
            ["early"] = (_, _) => Task.CompletedTask
        }, TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(100), limit.Token));
    }

    [Fact]
    public async Task ProbeFailureDoesNotRestartPool()
    {
        var pool = new LoopbackPool([(26334, true)]);
        pool.Start(26334);
        using var limit = new CancellationTokenSource(4000);
        var attempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probes = new ChannelProbes(pool, (_, _) =>
        {
            attempted.TrySetResult();
            throw new IOException();
        });
        var runtime = new CascadeRuntime(pool, probes, []);
        var run = runtime.RunAsync(limit.Token);
        await attempted.Task.WaitAsync(limit.Token);
        await Task.Delay(50, limit.Token);
        Assert.False(run.IsCompleted);
        limit.Cancel();
        await run;
        Assert.Equal(new[] { 26334 }, pool.RankedPorts());
    }

    [Fact]
    public async Task MissingSupervisorRejected()
    {
        var pool = new LoopbackPool([(27435, false)]);
        var runtime = new CascadeRuntime(pool, ChannelProbes.Tls(pool, "localhost"), []);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.RunAsync(default));
    }
}
