using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using FrogPlug.Agent.Cascade;

internal static class LocalLab
{
    internal static async Task Run(string[] args, CancellationToken token)
    {
        if (Environment.UserName != "frogplug" || NetworkInterface.GetAllNetworkInterfaces()
            .Any(n => n.NetworkInterfaceType != NetworkInterfaceType.Loopback))
            throw new InvalidOperationException("Requires isolated lab namespace");
        if (args is ["--echo", "22229" or "22230"])
        {
            using var listener = new TcpListener(IPAddress.Loopback, int.Parse(args[1]));
            listener.Start(128);
            async Task Worker()
            {
                while (!token.IsCancellationRequested)
                {
                    using var client = await listener.AcceptTcpClientAsync(token);
                    try
                    {
                        var stream = client.GetStream();
                        await stream.CopyToAsync(stream, token);
                    }
                    catch (IOException) { }
                }
            }
            try { await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => Worker())); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            return;
        }
        if (args is not ["--local-lab"]) throw new ArgumentException();
        using var notifier = new SystemdNotifier(Environment.GetEnvironmentVariable("NOTIFY_SOCKET") ?? "");
        var pool = new LoopbackPool([(22229, false), (22230, false)]);
        var carriers = pool.Ports().Select(p => new CarrierSupervisor(pool, p,
            port => new LinuxCarrier(new ProcessStartInfo(Environment.ProcessPath!, $"--echo {port}")))).ToArray();
        var probes = new ChannelProbes(pool, async (p, t) =>
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, p, t);
            var buffer = new byte[] { 1 };
            await tcp.GetStream().WriteAsync(buffer, t);
            buffer[0] = 0;
            await tcp.GetStream().ReadExactlyAsync(buffer, t);
            if (buffer[0] != 1) throw new IOException();
        });
        await CascadeService.RunAsync(pool, new CascadeRuntime(pool, probes, carriers), notifier, token);
    }
}
