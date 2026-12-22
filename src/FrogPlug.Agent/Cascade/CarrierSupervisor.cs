using System.ComponentModel;
using System.Net;
using System.Net.Sockets;

namespace FrogPlug.Agent.Cascade;

public interface ICarrier : IAsyncDisposable
{
    Task Exited { get; }
    bool OwnsListener(int port);
}

public enum CarrierState { Starting, Ready, Exited, Occupied, TimedOut, StartFailed, Stopped }

// One supervisor per main channel. Never start a replacement until cleanup succeeds.
public sealed class CarrierSupervisor
{
    readonly LoopbackPool pool;
    readonly int port;
    readonly Func<int, ICarrier> launch;
    readonly TimeProvider clock;
    readonly TimeSpan startup;
    readonly TimeSpan retry;
    int started;
    volatile LoopbackPool.Generation? current;
    public LoopbackPool.Generation? Current => current;
    internal LoopbackPool Pool => pool;
    internal int Port => port;
    public event Action<CarrierState>? Changed;

    public CarrierSupervisor(LoopbackPool pool, int port, Func<int, ICarrier> launch,
        TimeProvider? clock = null, TimeSpan? startup = null, TimeSpan? retry = null)
    {
        if (!pool.IsPrimary(port)) throw new ArgumentOutOfRangeException(nameof(port));
        this.pool = pool;
        this.port = port;
        this.launch = launch ?? throw new ArgumentNullException(nameof(launch));
        this.clock = clock ?? TimeProvider.System;
        this.startup = startup ?? TimeSpan.FromSeconds(15);
        this.retry = retry ?? TimeSpan.FromSeconds(3);
        if (this.startup <= TimeSpan.Zero || this.startup > TimeSpan.FromMinutes(2))
            throw new ArgumentOutOfRangeException(nameof(startup));
        if (this.retry < TimeSpan.FromMilliseconds(20) || this.retry > TimeSpan.FromSeconds(30))
            throw new ArgumentOutOfRangeException(nameof(retry));
    }

    ICarrier? TryStart()
    {
        try
        {
            using var check = new TcpListener(IPAddress.Loopback, port);
            check.ExclusiveAddressUse = true;
            check.Start(1);
        }
        catch (SocketException)
        {
            Changed?.Invoke(CarrierState.Occupied);
            return null;
        }
        Changed?.Invoke(CarrierState.Starting);
        try { return launch(port); }
        catch (Exception ex) when (ex is IOException or Win32Exception or UnauthorizedAccessException)
        {
            Changed?.Invoke(CarrierState.StartFailed);
            return null;
        }
    }

    async Task MonitorAsync(ICarrier child, CancellationToken stop, Action? pulse)
    {
        var begin = clock.GetTimestamp();
        while (!child.Exited.IsCompleted)
        {
            pulse?.Invoke();
            stop.ThrowIfCancellationRequested();
            if (clock.GetElapsedTime(begin) >= startup)
            {
                Changed?.Invoke(CarrierState.TimedOut);
                return;
            }
            if (child.OwnsListener(port))
            {
                if (child.Exited.IsCompleted) break;
                stop.ThrowIfCancellationRequested();
                current = pool.Start(port, child is LinuxCarrier ssh ? ssh.Pid : 0);
                try
                {
                    Changed?.Invoke(CarrierState.Ready);
                    while (!child.Exited.IsCompleted)
                    {
                        stop.ThrowIfCancellationRequested();
                        pulse?.Invoke();
                        await Task.WhenAny(child.Exited, Task.Delay(TimeSpan.FromSeconds(4), clock, stop));
                    }
                }
                finally
                {
                    pool.Stop(current);
                    current = null;
                }
                break;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(50), clock, stop);
        }
        await child.Exited;
        Changed?.Invoke(CarrierState.Exited);
    }

    public async Task RunAsync(CancellationToken stop, Action? pulse = null)
    {
        if (Interlocked.Exchange(ref started, 1) != 0)
            throw new InvalidOperationException("Supervisor already started");
        int failures = 0;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                pulse?.Invoke();
                var begin = clock.GetTimestamp();
                await using (var child = TryStart())
                    if (child != null) await MonitorAsync(child, stop, pulse);
                pulse?.Invoke();
                if (clock.GetElapsedTime(begin) >= TimeSpan.FromMinutes(1)) failures = 0;
                var wait = Math.Min(30, retry.TotalSeconds * (1 << failures));
                failures = Math.Min(11, failures + 1);
                await Task.Delay(TimeSpan.FromSeconds(wait), clock, stop);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally { Changed?.Invoke(CarrierState.Stopped); }
    }
}
