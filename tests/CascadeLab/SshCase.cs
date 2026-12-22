extern alias AgentAssembly;
using AgentAssembly::FrogPlug.Agent.Cascade;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

static class SshCase
{
    static ProcessStartInfo Command(string name, params string[] args)
    {
        var info = new ProcessStartInfo(name) { UseShellExecute = false };
        info.Environment.Remove("NOTIFY_SOCKET");
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return info;
    }

    static async Task Key(string file, CancellationToken token)
    {
        using var key = Process.Start(Command("/usr/bin/ssh-keygen", "-q", "-t", "ed25519", "-N", "", "-f", file))!;
        await key.WaitForExitAsync(token);
        Assert.Equal(0, key.ExitCode);
    }

    public static async Task Run(bool fixture = false)
    {
        if (Environment.GetEnvironmentVariable("CASCADE_LAB_SSH") != "1") return;
        if (!OperatingSystem.IsLinux() || Environment.UserName != "frogplug" ||
            System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                .Any(n => n.NetworkInterfaceType != System.Net.NetworkInformation.NetworkInterfaceType.Loopback))
            throw new InvalidOperationException("Requires isolated lab container");
        using var stop = new CancellationTokenSource(25000);
        var token = stop.Token;
        var path = Directory.CreateTempSubdirectory("fp-lab-");
        try
        {
            string root = path.FullName;
            await Key(root + "/host", token);
            await Key(root + "/client", token);
            using var echo = new TcpListener(IPAddress.Loopback, 0);
            echo.Start();
            int target = ((IPEndPoint)echo.LocalEndpoint).Port;
            const int daemonPort = 22228, channel = 22229;
            File.WriteAllText(root + "/known", $"[127.0.0.1]:{daemonPort} " + File.ReadAllText(root + "/host.pub"));
            File.WriteAllText(root + "/config", $"""
                ListenAddress 127.0.0.1
                Port {daemonPort}
                HostKey {root}/host
                PidFile {root}/pid
                AuthorizedKeysFile {root}/client.pub
                AllowUsers frogplug
                AuthenticationMethods publickey
                PasswordAuthentication no
                KbdInteractiveAuthentication no
                AllowTcpForwarding local
                PermitOpen 127.0.0.1:{target}
                MaxSessions 0
                """);
            await using var daemon = new LinuxCarrier(Command("/usr/sbin/sshd", "-D", "-e", "-f", root + "/config"));
            while (!daemon.OwnsListener(daemonPort))
            {
                if (daemon.Exited.IsCompleted) throw new IOException("Lab sshd exited");
                await Task.Delay(50, token);
            }
            if (fixture)
            {
                stop.CancelAfter(Timeout.Infinite);
                await ServeFixture(root, echo, target, daemon, stop);
                return;
            }
            var pool = new LoopbackPool([(channel, false)]);
            LinuxCarrier? client = null;
            var supervisor = new CarrierSupervisor(pool, channel, p =>
                client = new LinuxCarrier(Command("/usr/bin/ssh", "-N", "-n", "-F", "/dev/null",
                    "-o", "BatchMode=yes", "-o", "ExitOnForwardFailure=yes",
                    "-o", "IdentitiesOnly=yes", "-o", "StrictHostKeyChecking=yes",
                    "-o", "UserKnownHostsFile=" + root + "/known", "-o", "GlobalKnownHostsFile=/dev/null",
                    "-i", root + "/client", "-L", $"127.0.0.1:{p}:127.0.0.1:{target}",
                    "-p", daemonPort.ToString(), "frogplug@127.0.0.1")));
            var running = supervisor.RunAsync(token);
            try
            {
                while (supervisor.Current == null)
                {
                    if (running.IsCompleted) throw new IOException("Lab supervisor exited");
                    await Task.Delay(50, token);
                }
                using var entry = new TcpListener(IPAddress.Loopback, 0);
                entry.Start();
                using var sender = new TcpClient();
                await sender.ConnectAsync((IPEndPoint)entry.LocalEndpoint, token);
                var forward = pool.ForwardAsync(await entry.AcceptTcpClientAsync(token), token);
                using var receiver = await echo.AcceptTcpClientAsync(token);
                byte[] payload = System.Security.Cryptography.RandomNumberGenerator.GetBytes(8192);
                var copy = new byte[payload.Length];
                var tx = sender.GetStream();
                var rx = receiver.GetStream();
                await tx.WriteAsync(payload, token);
                await rx.ReadExactlyAsync(copy, token);
                Assert.Equal(payload, copy);
                await rx.WriteAsync(copy, token);
                await tx.ReadExactlyAsync(copy, token);
                Assert.Equal(payload, copy);
                sender.Client.Shutdown(SocketShutdown.Send);
                receiver.Client.Shutdown(SocketShutdown.Send);
                Assert.Equal(channel, await forward.WaitAsync(token));
            }
            finally
            {
                stop.Cancel();
                await running;
            }
            Assert.False(client!.Forced);
            Console.WriteLine("Isolated OpenSSH round trip and SIGTERM passed");
            if (Environment.GetEnvironmentVariable("CASCADE_LAB_HOST") == "1")
                await HostCase.Run(root, echo, target);
        }
        finally { path.Delete(true); }
    }

    static async Task ServeFixture(string root, TcpListener echo, int port, LinuxCarrier daemon,
        CancellationTokenSource stop)
    {
        using var term = System.Runtime.InteropServices.PosixSignalRegistration.Create(
            System.Runtime.InteropServices.PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; stop.Cancel(); });
        var address = Environment.GetEnvironmentVariable("NOTIFY_SOCKET") ?? throw new InvalidOperationException();
        if (address.StartsWith('@')) address = "\0" + address[1..];
        using var notify = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(root)!, "fixture.env"),
            $"ECHO_PORT={port}\nKEY_DIR={root}\n");
        notify.SendTo("READY=1"u8, new UnixDomainSocketEndPoint(address));
        async Task Echo()
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    using var client = await echo.AcceptTcpClientAsync(stop.Token);
                    var stream = client.GetStream();
                    try { await stream.CopyToAsync(stream, stop.Token); }
                    catch (IOException) { }
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
        var workers = Enumerable.Range(0, 16).Select(_ => Echo()).ToArray();
        var echoes = Task.WhenAll(workers);
        await Task.WhenAny(echoes, daemon.Exited);
        stop.Cancel();
        await echoes;
        if (daemon.Exited.IsCompleted) throw new IOException("Fixture sshd stopped");
    }
}
