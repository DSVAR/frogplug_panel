extern alias AgentAssembly;
using AgentAssembly::FrogPlug.Agent.Cascade;
using System.Net;
using System.Net.Sockets;

namespace FrogPlug.Tests;

public class CarrierSupervisorTests
{
    sealed class Fake(bool ready) : ICarrier
    {
        readonly TaskCompletionSource exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Exited => exited.Task;
        public bool Disposed { get; private set; }
        public bool FailCleanup { get; init; }
        public bool OwnsListener(int port) => ready;
        public void Exit() => exited.TrySetResult();
        public ValueTask DisposeAsync()
        {
            Disposed = true;
            Exit();
            if (FailCleanup) throw new IOException("Cleanup failed");
            return ValueTask.CompletedTask;
        }
    }

    static int FreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    [Fact]
    public void RefusesReserveAndUnknownPort()
    {
        var pool = new LoopbackPool([(32001, true)]);
        foreach (var port in new[] { 32001, 32002 })
            Assert.Throws<ArgumentOutOfRangeException>(() => new CarrierSupervisor(pool, port, _ => new Fake(true)));
    }

    [Fact]
    public async Task LinuxRestartAllowsTimeWait()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        using var peer = await listener.AcceptTcpClientAsync();
        peer.Close();
        Assert.Equal(0, await client.GetStream().ReadAsync(new byte[1]));
        client.Close();
        listener.Stop();
        var pool = new LoopbackPool([(port, false)]);
        var supervisor = new CarrierSupervisor(pool, port, _ => new Fake(true));
        using var stop = new CancellationTokenSource(3000);
        var events = new List<CarrierState>();
        supervisor.Changed += state => { events.Add(state); stop.Cancel(); };
        await supervisor.RunAsync(stop.Token);
        Assert.Equal(CarrierState.Starting, events[0]);
    }

    [Fact]
    public async Task OccupiedPortNeverLaunches()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        var pool = new LoopbackPool([(port, false)]);
        var s = new CarrierSupervisor(pool, port, _ => throw new InvalidOperationException());
        using var stop = new CancellationTokenSource(3000);
        var events = new List<CarrierState>();
        s.Changed += state => { events.Add(state); stop.Cancel(); };
        await s.RunAsync(stop.Token);
        Assert.Equal(new[] { CarrierState.Occupied, CarrierState.Stopped }, events);
        Assert.Null(s.Current);
    }

    [Fact]
    public async Task FailedLaunchAndHungStartupAreRetried()
    {
        int port = FreePort(), attempts = 0;
        var pool = new LoopbackPool([(port, false)]);
        var hung = new Fake(false);
        var healthy = new Fake(true);
        var s = new CarrierSupervisor(pool, port, _ => ++attempts switch
        {
            1 => throw new IOException(),
            2 => hung,
            _ => healthy
        }, startup: TimeSpan.FromMilliseconds(80), retry: TimeSpan.FromMilliseconds(30));
        using var stop = new CancellationTokenSource(5000);
        var events = new List<CarrierState>();
        s.Changed += state =>
        {
            events.Add(state);
            if (state == CarrierState.Ready)
            {
                Assert.True(hung.Disposed);
                stop.Cancel();
            }
        };
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await s.RunAsync(stop.Token);
        Assert.True(sw.ElapsedMilliseconds >= 150);
        Assert.Equal(3, attempts);
        Assert.Contains(CarrierState.StartFailed, events);
        Assert.Contains(CarrierState.TimedOut, events);
        Assert.True(healthy.Disposed);
        Assert.Null(s.Current);
    }

    [Fact]
    public async Task ReplacesExitedChildBeforeAcceptingNewObservations()
    {
        int port = FreePort();
        var pool = new LoopbackPool([(port, false)]);
        var children = new List<Fake>();
        var s = new CarrierSupervisor(pool, port, _ =>
        {
            Assert.All(children, c => Assert.True(c.Disposed));
            var child = new Fake(true);
            children.Add(child);
            return child;
        }, retry: TimeSpan.FromMilliseconds(25));
        LoopbackPool.Generation? previous = null;
        using var stop = new CancellationTokenSource(5000);
        s.Changed += state =>
        {
            if (state == CarrierState.Exited) Assert.Null(s.Current);
            if (state != CarrierState.Ready) return;
            Assert.NotNull(s.Current);
            if (previous == null)
            {
                previous = s.Current;
                children[0].Exit();
            }
            else
            {
                Assert.NotSame(previous, s.Current);
                pool.Observe(previous, false);
                stop.Cancel();
            }
        };
        await s.RunAsync(stop.Token);
        Assert.Equal(2, children.Count);
        Assert.True(children[1].Disposed);
        Assert.Null(s.Current);
    }

    [Fact]
    public async Task CleanupFailurePreventsRestart()
    {
        int port = FreePort(), launches = 0;
        var pool = new LoopbackPool([(port, false)]);
        var child = new Fake(true) { FailCleanup = true };
        var s = new CarrierSupervisor(pool, port, _ => { launches++; return child; });
        s.Changed += state => { if (state == CarrierState.Ready) child.Exit(); };
        using var stop = new CancellationTokenSource(3000);
        await Assert.ThrowsAsync<IOException>(() => s.RunAsync(stop.Token));
        Assert.Equal(1, launches);
        Assert.Null(s.Current);
    }
}
