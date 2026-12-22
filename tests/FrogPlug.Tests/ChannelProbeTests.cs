extern alias AgentAssembly;
using AgentAssembly::FrogPlug.Agent.Cascade;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace FrogPlug.Tests;

public class ChannelProbeTests
{
    const int Main = 22441, Backup = 22442;
    static LoopbackPool Pair()
    {
        var pool = new LoopbackPool([(Main, false), (Backup, true)]);
        pool.Start(Main);
        pool.Start(Backup);
        return pool;
    }

    [Fact]
    public async Task SwitchesOnThirdMissAndRecoversOnSecondSuccess()
    {
        var pool = Pair();
        bool fail = true;
        var probes = new ChannelProbes(pool, (_, _) =>
            fail ? Task.FromException(new IOException()) : Task.CompletedTask);
        for (int i = 0; i < 2; i++)
            Assert.Equal(ProbeOutcome.Miss, await probes.CheckAsync(Main, default));
        Assert.Equal(Main, pool.RankedPorts()[0]);
        Assert.Equal(ProbeOutcome.Down, await probes.CheckAsync(Main, default));
        Assert.Equal(Backup, pool.RankedPorts()[0]);
        fail = false;
        Assert.Equal(ProbeOutcome.Recovering, await probes.CheckAsync(Main, default));
        Assert.Equal(Backup, pool.RankedPorts()[0]);
        Assert.Equal(ProbeOutcome.Healthy, await probes.CheckAsync(Main, default));
        Assert.Equal(Main, pool.RankedPorts()[0]);
        Assert.Equal(20, ChannelProbes.Interval(ProbeOutcome.Healthy).TotalSeconds);
        Assert.Equal(3, ChannelProbes.Interval(ProbeOutcome.Recovering).TotalSeconds);
    }

    [Fact]
    public async Task SharedFailureKeepsAllReadyChannelsAvailable()
    {
        var pool = Pair();
        var probes = new ChannelProbes(pool, (_, _) => throw new AuthenticationException());
        for (int i = 0; i < 4; i++)
            foreach (var port in new[] { Main, Backup }) await probes.CheckAsync(port, default);
        Assert.Equal(new[] { Main, Backup }, pool.RankedPorts());
    }

    [Fact]
    public async Task ReplacedGenerationIgnoresLateResult()
    {
        var pool = Pair();
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probes = new ChannelProbes(pool, (_, _) => finish.Task);
        var pending = probes.CheckAsync(Main, default);
        var current = pool.Start(Main);
        pool.Observe(current, false);
        pool.Observe(current, false);
        finish.SetException(new IOException());
        Assert.Equal(ProbeOutcome.Superseded, await pending);
        Assert.Equal(Main, pool.RankedPorts()[0]);
        pool.Stop(current);
        Assert.Equal(ProbeOutcome.NotReady, await probes.CheckAsync(Main, default));
    }

    [Fact]
    public async Task ShutdownDoesNotCountAsMiss()
    {
        var pool = Pair();
        var gen = pool.Start(Main);
        pool.Observe(gen, false);
        pool.Observe(gen, false);
        using var stop = new CancellationTokenSource(3000);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probes = new ChannelProbes(pool, (_, token) =>
        {
            entered.TrySetResult();
            return Task.Delay(Timeout.Infinite, token);
        });
        var running = probes.RunAsync(stop.Token);
        await entered.Task.WaitAsync(stop.Token);
        stop.Cancel();
        await running.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(Main, pool.RankedPorts()[0]);
    }

    [Fact]
    public async Task SilentPeerTimesOut()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var pool = new LoopbackPool([(port, false)]);
        pool.Start(port);
        using var stop = new CancellationTokenSource(5000);
        var probe = ChannelProbes.Tls(pool, "localhost", timeout: TimeSpan.FromMilliseconds(350));
        var pending = probe.CheckAsync(port, stop.Token);
        using var peer = await listener.AcceptTcpClientAsync(stop.Token);
        Assert.Equal(ProbeOutcome.Miss, await pending);
    }

    [Fact]
    public async Task RealHandshakeChecksChainAndName()
    {
        using var issuer = RSA.Create(2048);
        var ca = new CertificateRequest("CN=Cascade lab root", issuer, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        ca.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        ca.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        using var root = ca.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        using var leaf = request.Create(root, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1), new byte[] { 1 });
        using var ephemeral = leaf.CopyWithPrivateKey(key);
        // Windows Schannel requires a key container for server credentials.
        using var cert = X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pfx), null);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var pool = new LoopbackPool([(port, false)]);
        pool.Start(port);
        using var stop = new CancellationTokenSource(15000);
        async Task<ProbeOutcome> Attempt(string host, X509Certificate2? trust)
        {
            var pending = ChannelProbes.Tls(pool, host, trust).CheckAsync(port, stop.Token);
            using var peer = await listener.AcceptTcpClientAsync(stop.Token);
            using var tls = new SslStream(peer.GetStream());
            try
            {
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    { ServerCertificate = cert }, stop.Token);
            }
            catch (Exception ex) when ((host != "localhost" || trust == null) && ex is IOException or AuthenticationException)
            {
                peer.Close();
            }
            return await pending;
        }
        Assert.Equal(ProbeOutcome.Healthy, await Attempt("localhost", root));
        Assert.Equal(ProbeOutcome.Miss, await Attempt("other.invalid", root));
        Assert.Equal(ProbeOutcome.Miss, await Attempt("localhost", null));
    }
}
