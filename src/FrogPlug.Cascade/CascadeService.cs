using FrogPlug.Agent.Cascade;

internal static class CascadeService
{
    internal static async Task RunAsync(LoopbackPool pool, CascadeRuntime runtime,
        SystemdNotifier notifier, CancellationToken shutdown, int listenPort = 0, bool requireTls = false)
    {
        using var accept = new CancellationTokenSource();
        using var transport = new CancellationTokenSource();
        var listener = new LoopbackListener(pool, 256, TimeSpan.FromSeconds(10), listenPort);
        var bound = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = false;
        var carriers = runtime.RunAsync(transport.Token, () =>
        {
            if (Volatile.Read(ref ready)) notifier.Send("WATCHDOG=1");
        });
        var serving = Task.CompletedTask;
        try
        {
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
            startup.CancelAfter(TimeSpan.FromSeconds(30));
            while (!pool.RankedPorts().Any(p => !requireTls ||
                (pool.IsPrimary(p) && pool.Status(p) is { Verified: true, Down: false })))
            {
                if (carriers.IsCompleted)
                {
                    await carriers;
                    throw new IOException("Transport stopped before startup");
                }
                await Task.Delay(50, startup.Token);
            }
            serving = listener.RunAsync(p => bound.TrySetResult(p), accept.Token);
            if (await Task.WhenAny(bound.Task, serving, carriers).WaitAsync(startup.Token) != bound.Task)
            {
                await (serving.IsCompleted ? serving : carriers);
                throw new IOException("Startup interrupted");
            }
            int port = await bound.Task;
            startup.Token.ThrowIfCancellationRequested();
            notifier.Send($"READY=1\nSTATUS=Loopback port {port}");
            Volatile.Write(ref ready, true);
            var done = await Task.WhenAny(serving, carriers, Task.Delay(Timeout.Infinite, shutdown));
            if (!shutdown.IsCancellationRequested)
            {
                await done;
                throw new IOException("Unexpected service exit");
            }
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
        finally
        {
            bool wasReady = Volatile.Read(ref ready);
            Volatile.Write(ref ready, false);
            accept.Cancel();
            try
            {
                try
                {
                    if (wasReady) await listener.AcceptStopped.WaitAsync(TimeSpan.FromSeconds(3));
                    notifier.Send("STOPPING=1");
                }
                finally { await serving; }
            }
            finally
            {
                transport.Cancel();
                await carriers;
            }
        }
    }
}
