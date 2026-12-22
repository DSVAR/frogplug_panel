using System.Diagnostics;
using System.Text.Json;
using FrogPlug.Agent.Cascade;

internal sealed class ExitMetrics(int node, LoopbackPool pool, CarrierSupervisor[] supervisors,
    int reserve, string directory)
{
    readonly Dictionary<int, (int Pid, long Stamp, TcpSample Sample)> previous = new();
    LoopbackPool.Generation? standby;
    long activations;
    record Row(int Node, int Port, bool Reserve, string State, int Active, double Rtt,
        double Speed, double Retry, long Switch, bool Verified);

    static async Task<Dictionary<int,TcpSample>> ReadAsync(CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromMilliseconds(1500));
        using var process = Process.Start(new ProcessStartInfo("/usr/bin/ss")
        {
            ArgumentList = { "-HtinOp", "state", "established", "dport = :22" },
            RedirectStandardOutput = true, UseShellExecute = false
        }) ?? throw new IOException("Cannot sample TCP");
        try
        {
            string dump = await process.StandardOutput.ReadToEndAsync(limit.Token);
            await process.WaitForExitAsync(limit.Token);
            if (process.ExitCode != 0) throw new IOException("ss failed");
            var result = new Dictionary<int, TcpSample>();
            foreach (var line in dump.Split('\n'))
                if (SocketCounters.TryParse(line, out int pid, out var sample)) result[pid] = sample;
            return result;
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill();
                await process.WaitForExitAsync();
            }
        }
    }

    int ReserveOwner(IEnumerable<int> pids)
    {
        foreach (int pid in pids)
        {
            try
            {
                if (File.ReadAllLines($"/proc/{pid}/cgroup").Any(l =>
                    l.EndsWith($"/frogplug-cascade-{node}.service", StringComparison.Ordinal)) &&
                    LinuxCarrier.OwnsListener(pid, reserve)) return pid;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return 0;
    }

    async Task SampleAsync(bool publish, CancellationToken token)
    {
        var sockets = await ReadAsync(token);
        int owner = ReserveOwner(sockets.Keys);
        if ((standby?.Pid ?? 0) != owner)
        {
            if (standby != null) pool.Stop(standby);
            standby = owner == 0 ? null : pool.Start(reserve, owner);
            activations = 0;
        }
        var rows = new List<Row>();
        long stamp = Stopwatch.GetTimestamp();
        foreach (int port in pool.Ports())
        {
            var generation = port == reserve ? standby : supervisors.Single(s => s.Port == port).Current;
            int pid = generation?.Pid ?? 0;
            bool valid = sockets.TryGetValue(pid, out var sample);
            if (generation != null && valid && port != reserve) pool.Observe(generation, sample: sample);
            if (!publish) continue;
            var state = pool.Status(port);
            var (speed, retry) = valid && previous.TryGetValue(port, out var last) && last.Pid == pid
                ? SocketCounters.Delta(last.Sample, sample, Stopwatch.GetElapsedTime(last.Stamp, stamp).TotalSeconds)
                : (0d, 0d);
            if (valid) previous[port] = (pid, stamp, sample);
            else previous.Remove(port);
            var status = !state.Ready || state.Down ? "down" :
                !state.Verified || !valid || state.Slow || sample.Rtt > 180 || sample.Backoff >= 2 ? "slow" : "ok";
            rows.Add(new(node, port, port == reserve, status, state.Connected, Math.Round(sample.Rtt, 1),
                speed, retry, port == reserve ? Math.Max(0, state.Activations - activations) : 0, state.Verified));
        }
        if (!publish) return;
        string path = Path.Combine(directory, "snapshot.json");
        await File.WriteAllTextAsync(path + ".tmp", JsonSerializer.Serialize(new
            { Time = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Rows = rows }), token);
        File.Move(path + ".tmp", path, true);
        activations += rows.Single(r => r.Reserve).Switch;
    }

    public async Task RunAsync(CancellationToken token)
    {
        int tick = 0;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        try
        {
            do
            {
                try { await SampleAsync(tick++ % 5 == 0, token); }
                catch (Exception ex) when (!token.IsCancellationRequested &&
                    ex is IOException or OperationCanceledException or UnauthorizedAccessException)
                {
                    if (tick % 30 == 1) Console.Error.WriteLine($"Counters: {ex.GetType().Name}");
                }
            } while (await timer.WaitForNextTickAsync(token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { if (standby != null) pool.Stop(standby); }
    }
}
