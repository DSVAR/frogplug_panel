using FrogPlug.Agent.Cascade;

internal static class ShadowExit
{
    internal static async Task Run(int node, CancellationToken stop)
    {
        var (first, count, reserve, listen) = node switch
        {
            3 => (28430, 8, 31343, 32543),
            4 => (28440, 4, 31443, 32643),
            _ => throw new ArgumentOutOfRangeException(nameof(node))
        };
        var ports = Enumerable.Range(first, count).ToArray();
        var pool = new LoopbackPool(ports.Select(p => (p, false)).Append((reserve, true)));
        var supervisors = ports.Select(port =>
        {
            var supervisor = new CarrierSupervisor(pool, port, p => LinuxCarrier.OpenSsh(node, p));
            supervisor.Changed += state => Console.WriteLine($"channel {port} {state}");
            return supervisor;
        }).ToArray();
        var runtime = new CascadeRuntime(pool, ChannelProbes.Tls(pool, "dl.google.com"), supervisors);
        using var notify = new SystemdNotifier(Environment.GetEnvironmentVariable("NOTIFY_SOCKET") ?? "");
        using var group = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var metrics = new ExitMetrics(node, pool, supervisors, reserve, $"/run/frogplug-shadow-{node}");
        var sampling = metrics.RunAsync(group.Token);
        var serving = CascadeService.RunAsync(pool, runtime, notify, group.Token, listen, requireTls: true);
        await Task.WhenAny(sampling, serving);
        group.Cancel();
        await Task.WhenAll(sampling, serving);
    }
}
