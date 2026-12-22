using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace FrogPlug.Agent.Cascade;

public enum ProbeOutcome { NotReady, Superseded, Healthy, Miss, Down, Recovering }

// Observe transport health without restarting SSH on a shared TLS target failure.
public sealed class ChannelProbes
{
    readonly LoopbackPool pool;
    readonly Func<int, CancellationToken, Task> handshake;
    readonly TimeSpan timeout;
    int running;
    internal LoopbackPool Pool => pool;

    public ChannelProbes(LoopbackPool pool, Func<int, CancellationToken, Task> handshake,
        TimeSpan? timeout = null)
    {
        this.pool = pool ?? throw new ArgumentNullException(nameof(pool));
        this.handshake = handshake ?? throw new ArgumentNullException(nameof(handshake));
        this.timeout = timeout ?? TimeSpan.FromMilliseconds(2500);
        if (this.timeout <= TimeSpan.Zero || this.timeout > TimeSpan.FromSeconds(30))
            throw new ArgumentOutOfRangeException(nameof(timeout));
    }

    public static ChannelProbes Tls(LoopbackPool pool, string name, X509Certificate2? trustRoot = null,
        TimeSpan? timeout = null)
    {
        if (Uri.CheckHostName(name) != UriHostNameType.Dns)
            throw new ArgumentException("Expected a TLS server name", nameof(name));
        return new ChannelProbes(pool, async (port, token) =>
        {
            using var tcp = new TcpClient(AddressFamily.InterNetwork);
            await tcp.ConnectAsync(IPAddress.Loopback, port, token);
            using var tls = new SslStream(tcp.GetStream());
            var options = new SslClientAuthenticationOptions { TargetHost = name, AllowRenegotiation = false };
            var chain = new X509ChainPolicy { DisableCertificateDownloads = true, RevocationMode = X509RevocationMode.NoCheck };
            if (trustRoot != null)
            {
                chain.TrustMode = X509ChainTrustMode.CustomRootTrust;
                chain.CustomTrustStore.Add(trustRoot);
            }
            options.CertificateChainPolicy = chain;
            await tls.AuthenticateAsClientAsync(options, token);
        }, timeout);
    }

    public async Task<ProbeOutcome> CheckAsync(int port, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        var generation = pool.Capture(port);
        if (generation == null) return ProbeOutcome.NotReady;
        bool success = false;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(timeout);
        try
        {
            await handshake(port, limit.Token);
            success = !limit.IsCancellationRequested;
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or SocketException or AuthenticationException) { }
        stop.ThrowIfCancellationRequested();
        return pool.RecordProbe(generation, success) switch
        {
            null => ProbeOutcome.Superseded,
            true => success ? ProbeOutcome.Recovering : ProbeOutcome.Down,
            false => success ? ProbeOutcome.Healthy : ProbeOutcome.Miss
        };
    }

    public static TimeSpan Interval(ProbeOutcome outcome) => TimeSpan.FromSeconds(outcome switch
    {
        ProbeOutcome.Healthy => 20,
        ProbeOutcome.NotReady or ProbeOutcome.Superseded => 1,
        _ => 3
    });

    internal async Task WatchAsync(int port, int index, CancellationToken token, Action? pulse = null)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(700 * index), token);
        while (!token.IsCancellationRequested)
        {
            pulse?.Invoke();
            var outcome = await CheckAsync(port, token);
            pulse?.Invoke();
            await Task.Delay(Interval(outcome), token);
        }
    }

    public async Task RunAsync(CancellationToken stop)
    {
        if (Interlocked.Exchange(ref running, 1) != 0)
            throw new InvalidOperationException("Probes already running");
        using var group = CancellationTokenSource.CreateLinkedTokenSource(stop);
        async Task Watch(int port, int index)
        {
            try
            {
                await WatchAsync(port, index, group.Token);
            }
            catch (OperationCanceledException) when (group.IsCancellationRequested) { }
            finally { group.Cancel(); }
        }
        try { await Task.WhenAll(pool.Ports().Select(Watch)); }
        finally { Volatile.Write(ref running, 0); }
    }
}
