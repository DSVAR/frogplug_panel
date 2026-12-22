using System.Buffers;
using System.Net;
using System.Net.Sockets;

namespace FrogPlug.Agent.Cascade;

// Caller owns the listener. Only local clients and local forwarding ports are allowed.
public sealed class LoopbackPool
{
    readonly object gate = new();
    readonly Dictionary<int, ChannelPolicy> routes = new();
    readonly TimeProvider clock;
    readonly long origin;
    readonly TimeSpan halfCloseIdle;
    readonly Func<int[]>? preference;

    public LoopbackPool(IEnumerable<(int Port, bool Reserve)> ports, TimeProvider? clock = null,
        TimeSpan? halfCloseIdle = null, Func<int[]>? preference = null)
    {
        this.preference = preference;
        this.halfCloseIdle = halfCloseIdle ?? TimeSpan.FromMinutes(2);
        if (this.halfCloseIdle <= TimeSpan.Zero || this.halfCloseIdle > TimeSpan.FromDays(1))
            throw new ArgumentOutOfRangeException(nameof(halfCloseIdle));
        this.clock = clock ?? TimeProvider.System;
        origin = this.clock.GetTimestamp();
        foreach (var (port, reserve) in ports)
        {
            if (port is <= 1024 or > 65535) throw new ArgumentOutOfRangeException(nameof(ports));
            routes.Add(port, new ChannelPolicy(port, reserve));
        }
        if (routes.Count is < 1 or > 64 || routes.Values.Count(c => c.Reserve) > 1)
            throw new ArgumentException("Invalid route set", nameof(ports));
    }

    double Now => clock.GetElapsedTime(origin).TotalSeconds;

    // Identity of this handle fences off late completions from a previous SSH process.
    public sealed class Generation
    {
        internal ChannelPolicy Channel { get; }
        public int Pid { get; }
        internal Generation(ChannelPolicy channel, int pid = 0) => (Channel, Pid) = (channel, pid);
    }

    public Generation Start(int port, int pid = 0)
    {
        lock (gate)
        {
            var c = new ChannelPolicy(port, routes[port].Reserve) { Ready = true };
            return new Generation(routes[port] = c, pid);
        }
    }

    public void Observe(Generation handle, bool? success = null, TcpSample? sample = null)
    {
        lock (gate)
        {
            var c = handle.Channel;
            if (routes[c.Port] != c || !c.Ready) return;
            if (success is bool ok) c.Health(ok);
            if (sample is { } stats) c.Sample(Now, stats);
        }
    }

    public void Stop(Generation handle)
    {
        lock (gate) handle.Channel.Ready = false;
    }

    internal int[] Ports()
    {
        lock (gate) return routes.Keys.ToArray();
    }

    internal Generation? Capture(int port)
    {
        lock (gate) return routes[port].Ready ? new Generation(routes[port]) : null;
    }

    internal bool? RecordProbe(Generation generation, bool success)
    {
        lock (gate)
        {
            var channel = generation.Channel;
            if (!channel.Ready || routes[channel.Port] != channel) return null;
            channel.Health(success);
            if (success) channel.Verified = true;
            return channel.Down;
        }
    }

    IEnumerable<ChannelPolicy> Ordered()
    {
        if (preference == null) return ChannelPolicy.Rank(routes.Values, Now);
        return preference().Where(p => routes.TryGetValue(p, out var c) && c.Ready)
            .Distinct().Select(p => routes[p]);
    }

    public int[] RankedPorts()
    {
        lock (gate) return Ordered().Select(c => c.Port).ToArray();
    }

    public (bool Ready, bool Verified, bool Down, bool Slow, int Connected, long Activations) Status(int port)
    {
        lock (gate)
        {
            var c = routes[port];
            return (c.Ready, c.Verified, c.Down, c.Blocked, c.Connected, c.Activations);
        }
    }

    public (int Active, long Total) Counts(int port)
    {
        lock (gate) return (routes[port].Active, routes[port].Total);
    }

    internal bool IsBackend(int port) { lock (gate) return routes.ContainsKey(port); }
    internal bool IsPrimary(int port)
    {
        lock (gate) return routes.TryGetValue(port, out var c) && !c.Reserve;
    }

    public async Task<int?> ForwardAsync(TcpClient client, CancellationToken token)
    {
        using var owned = client;
        if (client.Client.RemoteEndPoint is not IPEndPoint remote || !IPAddress.IsLoopback(remote.Address)
            || client.Client.LocalEndPoint is not IPEndPoint local || !IPAddress.IsLoopback(local.Address)
            || IsBackend(local.Port))
            throw new ArgumentException("Expected a separate loopback listener", nameof(client));
        client.NoDelay = true;
        var attempted = new HashSet<int>();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            ChannelPolicy? c;
            lock (gate)
            {
                c = Ordered().FirstOrDefault(x => !attempted.Contains(x.Port));
                if (c is null) return null;
                attempted.Add(c.Port);
                c.Active++;
            }
            bool connected = false;
            try
            {
                using var upstream = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
                using (var limit = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    limit.CancelAfter(TimeSpan.FromMilliseconds(350));
                    try { await upstream.ConnectAsync(IPAddress.Loopback, c.Port, limit.Token); }
                    catch (Exception ex) when (ex is SocketException or OperationCanceledException)
                    {
                        token.ThrowIfCancellationRequested();
                        lock (gate) c.Health(false);
                        continue;
                    }
                }
                lock (gate)
                {
                    if (!c.Ready || routes[c.Port] != c) continue;
                    c.Total++;
                    if (c.Connected++ == 0) c.Activations++;
                    connected = true;
                }
                // Never replay payload after a successful connection.
                using var pair = CancellationTokenSource.CreateLinkedTokenSource(token);
                var inbound = client.GetStream();
                var outbound = upstream.GetStream();
                bool halfClosed = false;
                async Task Pump(NetworkStream source, NetworkStream destination, Socket target)
                {
                    var buffer = ArrayPool<byte>.Shared.Rent(65536);
                    try
                    {
                        while (true)
                        {
                            int count = await source.ReadAsync(buffer.AsMemory(0, 65536), pair.Token);
                            if (count == 0) break;
                            await destination.WriteAsync(buffer.AsMemory(0, count), pair.Token);
                            if (Volatile.Read(ref halfClosed)) pair.CancelAfter(halfCloseIdle);
                        }
                        Volatile.Write(ref halfClosed, true);
                        pair.CancelAfter(halfCloseIdle);
                        target.Shutdown(SocketShutdown.Send);
                    }
                    catch
                    {
                        pair.Cancel();
                        throw;
                    }
                    finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
                }
                await Task.WhenAll(Pump(inbound, outbound, upstream.Client), Pump(outbound, inbound, client.Client));
                return c.Port;
            }
            finally
            {
                lock (gate)
                {
                    if (connected) c.Connected--;
                    c.Active--;
                }
            }
        }
    }
}
