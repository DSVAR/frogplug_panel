using FrogPlug.Server.Services;
using Microsoft.Extensions.Time.Testing;

namespace FrogPlug.Tests;

public class SyncStartupTests
{
    [Fact]
    public async Task WaitsForEveryEnabledAgent()
    {
        var clock=new FakeTimeProvider();
        var nodes=new HashSet<int> {1,3};
        var wait=SyncWorker.WaitForAgents([1,3,4],nodes.Contains,clock,CancellationToken.None);
        Assert.False(wait.IsCompleted);
        nodes.Add(4);
        clock.Advance(TimeSpan.FromSeconds(3));
        await wait.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task OfflineAgentDoesNotBlockStartupForever()
    {
        var clock=new FakeTimeProvider();
        var wait=SyncWorker.WaitForAgents([4],_=>false,clock,CancellationToken.None);
        for(int i=0;i<30;i++) clock.Advance(TimeSpan.FromSeconds(3));
        await wait.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task StopCancelsPendingStartup()
    {
        using var cts=new CancellationTokenSource();
        var task=SyncWorker.WaitForAgents([4],_=>false,new FakeTimeProvider(),cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>task);
    }
}
