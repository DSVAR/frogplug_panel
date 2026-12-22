using System.Collections.Concurrent;
using FrogPlug.Core;

namespace FrogPlug.Server.Services;

public sealed class ResourceMonitor(AgentTunnelRegistry tunnels, ILogger<ResourceMonitor> logger) : BackgroundService
{
    private readonly ConcurrentDictionary<int, NodeResources> samples = new();

    public NodeResources? Get(int id) =>
        tunnels.IsConnected(id) && samples.TryGetValue(id, out var s)
        && DateTimeOffset.UtcNow.ToUnixTimeSeconds() - s.Time is >= -5 and < 35 ? s : null;

    protected override async Task ExecuteAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        do
        {
            foreach (var id in samples.Keys.Where(id => !tunnels.IsConnected(id)))
                samples.TryRemove(id, out _);
            await Task.WhenAll(tunnels.ConnectedNodes.Select(id => ReadAsync(id, token)));
        } while (await timer.WaitForNextTickAsync(token));
    }

    private async Task ReadAsync(int id, CancellationToken token)
    {
        try
        {
            var s = await tunnels.SendAsync<NodeResources>(id, "GET", "/resources", null, TimeSpan.FromSeconds(6), token);
            if (s is null) return;
            if (samples.TryAdd(id, s))
                logger.LogInformation("Node {Id} resources CPU {Cpu:F1}% RAM {Ram:F1}% {Nic} RX {Rx:F3} TX {Tx:F3} Mbps", id, s.Cpu, s.Ram, s.Nic, s.RxMbps, s.TxMbps);
            else samples[id] = s;
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            logger.LogDebug("Resource poll failed for node {Id} ({Type})", id, ex.GetType().Name);
        }
    }
}
