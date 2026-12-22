using System.Net;
using System.Net.Sockets;

namespace FrogPlug.Agent.Cascade;

// Loopback only. Port zero selects a free port in the lab.
public sealed class LoopbackListener
{
    readonly LoopbackPool pool;
    readonly int capacity;
    readonly int listenPort;
    readonly TimeSpan drain;
    int started, active;
    long errors, unavailable;
    readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task AcceptStopped => closed.Task;

    public int Active => Volatile.Read(ref active);
    public long Errors => Interlocked.Read(ref errors);
    public long Unavailable => Interlocked.Read(ref unavailable);

    public LoopbackListener(LoopbackPool pool, int capacity, TimeSpan drain, int listenPort = 0)
    {
        ArgumentNullException.ThrowIfNull(pool);
        if (capacity is < 1 or > 4096) throw new ArgumentOutOfRangeException(nameof(capacity));
        if (drain < TimeSpan.Zero || drain > TimeSpan.FromMinutes(10))
            throw new ArgumentOutOfRangeException(nameof(drain));
        this.pool = pool;
        if (listenPort != 0 && (listenPort is <= 1024 or > 65535 || pool.IsBackend(listenPort)))
            throw new ArgumentOutOfRangeException(nameof(listenPort));
        this.listenPort = listenPort;
        this.capacity = capacity;
        this.drain = drain;
    }

    public async Task RunAsync(Action<int> ready, CancellationToken stop)
    {
        if (Interlocked.Exchange(ref started, 1) != 0)
            throw new InvalidOperationException("Listener already started");
        using var listener = new TcpListener(IPAddress.Loopback, listenPort);
        using var force = new CancellationTokenSource();
        var pending = new List<Task>(capacity);
        try
        {
            stop.ThrowIfCancellationRequested();
            listener.Start(capacity);
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            if (pool.IsBackend(port)) throw new InvalidOperationException("Port overlaps a backend");
            ready(port);
            while (!stop.IsCancellationRequested)
            {
                if (pending.Count == capacity)
                {
                    await Task.WhenAny(pending).WaitAsync(stop);
                    for (int i = pending.Count - 1; i >= 0; --i)
                        if (pending[i].IsCompleted)
                        {
                            await pending[i];
                            pending.RemoveAt(i);
                        }
                }
                var client = await listener.AcceptTcpClientAsync(stop);
                pending.Add(ServeAsync(client, force.Token));
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            listener.Stop();
            closed.TrySetResult();
            force.CancelAfter(drain);
            await Task.WhenAll(pending);
        }
    }

    async Task ServeAsync(TcpClient client, CancellationToken force)
    {
        Interlocked.Increment(ref active);
        try
        {
            if (await pool.ForwardAsync(client, force) is null)
                Interlocked.Increment(ref unavailable);
        }
        catch (OperationCanceledException) when (force.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
        {
            Interlocked.Increment(ref errors);
        }
        finally { Interlocked.Decrement(ref active); }
    }
}
