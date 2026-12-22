namespace FrogPlug.Agent.Cascade;

// Drives one exit. A finished TLS attempt is progress, including a failed handshake.
// Never restart a carrier just because the external probe target stopped responding.
public sealed class CascadeRuntime(LoopbackPool pool, ChannelProbes probes, CarrierSupervisor[] supervisors)
{
    public Task RunAsync(CancellationToken stop, Action? healthyTick = null)
    {
        if (!ReferenceEquals(probes.Pool, pool) || supervisors.Any(s => !ReferenceEquals(s.Pool, pool))
            || !supervisors.Select(s => s.Port).Order().SequenceEqual(pool.Ports().Where(pool.IsPrimary).Order()))
            throw new InvalidOperationException("Expected one supervisor per main channel in this pool");
        var jobs = new Dictionary<string, Func<Action, CancellationToken, Task>>();
        foreach (var s in supervisors)
            jobs.Add($"carrier-{s.Port}", (pulse, token) => s.RunAsync(token, pulse));
        foreach (var (port, i) in pool.Ports().Select((p, i) => (p, i)))
            jobs.Add($"probe-{port}", (pulse, token) => probes.WatchAsync(port, i, token, pulse));
        return GuardAsync(jobs, TimeSpan.FromSeconds(55), TimeSpan.FromSeconds(4), stop, healthyTick);
    }

    public static async Task GuardAsync(Dictionary<string, Func<Action, CancellationToken, Task>> jobs,
        TimeSpan timeout, TimeSpan check, CancellationToken stop, Action? healthyTick = null)
    {
        if (jobs.Count == 0 || check <= TimeSpan.Zero || timeout <= check)
            throw new ArgumentException("Invalid watchdog settings");
        using var group = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var tasks = new List<Task>();
        var pulses = new System.Collections.Concurrent.ConcurrentDictionary<string, long>();
        foreach (var (name, job) in jobs)
        {
            void Pulse() => pulses[name] = Environment.TickCount64;
            Pulse();
            tasks.Add(Task.Run(async () =>
            {
                try
                {
                    await job(Pulse, group.Token);
                    if (!group.IsCancellationRequested)
                        throw new InvalidOperationException($"Unexpected exit of {name}");
                }
                catch (OperationCanceledException) when (group.IsCancellationRequested) { }
                finally { group.Cancel(); }
            }));
        }
        try
        {
            while (!group.IsCancellationRequested)
            {
                await Task.Delay(check, group.Token);
                foreach (var (name, last) in pulses)
                    if (Environment.TickCount64 - last > timeout.TotalMilliseconds)
                        throw new TimeoutException($"No progress from {name}");
                if (!group.IsCancellationRequested) healthyTick?.Invoke();
            }
        }
        catch (OperationCanceledException) when (group.IsCancellationRequested) { }
        finally
        {
            group.Cancel();
            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(15));
        }
    }
}
