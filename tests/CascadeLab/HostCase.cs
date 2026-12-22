using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

static class HostCase
{
    [DllImport("libc")] static extern int kill(int pid, int signal);

    public static async Task WithFixture()
    {
        using var limit = new CancellationTokenSource(45000);
        var dir = Directory.CreateTempSubdirectory("fixture-");
        try
        {
            string path = Path.Combine(dir.FullName, "notify");
            using var notify = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified);
            notify.Bind(new UnixDomainSocketEndPoint(path));
            var start = new ProcessStartInfo(Environment.ProcessPath!, "--fixture");
            start.Environment["NOTIFY_SOCKET"] = path;
            start.Environment["TMPDIR"] = dir.FullName;
            using var fixture = Process.Start(start)!;
            try
            {
                var bytes = new byte[128];
                int n = await notify.ReceiveAsync(bytes, SocketFlags.None, limit.Token);
                Assert.Equal("READY=1", Encoding.UTF8.GetString(bytes, 0, n));
                var config = File.ReadAllLines(Path.Combine(dir.FullName, "fixture.env"))
                    .Select(x => x.Split('=', 2)).ToDictionary(x => x[0], x => x[1]);
                await Run(config["KEY_DIR"], null, int.Parse(config["ECHO_PORT"]));
                Assert.Equal(0, kill(fixture.Id, 15));
                await fixture.WaitForExitAsync(limit.Token);
                Assert.Equal(0, fixture.ExitCode);
                Assert.False(Directory.Exists(config["KEY_DIR"]));
                Console.WriteLine("Independent lab fixture startup and key cleanup passed");
            }
            finally
            {
                if (!fixture.HasExited) fixture.Kill(entireProcessTree: true);
                await fixture.WaitForExitAsync();
            }
        }
        finally { dir.Delete(true); }
    }

    public static async Task Run(string root, TcpListener? echo, int target)
    {
        using var limit = new CancellationTokenSource(30000);
        var token = limit.Token;
        var path = root + "/notify";
        using var notify = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified);
        notify.Bind(new UnixDomainSocketEndPoint(path));
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "FrogPlug.Cascade"));
        start.ArgumentList.Add("--lab");
        start.ArgumentList.Add(root);
        start.ArgumentList.Add(target.ToString());
        start.Environment["NOTIFY_SOCKET"] = path;
        using var service = Process.Start(start)!;
        var handlers = new List<Task>();
        async Task Reply(TcpClient peer)
        {
            using var owned = peer;
            var stream = peer.GetStream();
            var data = new byte[8192];
            while (true)
            {
                int n = await stream.ReadAsync(data, token);
                if (n == 0) break;
                await stream.WriteAsync(data.AsMemory(0, n), token);
            }
            peer.Client.Shutdown(SocketShutdown.Send);
        }
        async Task Accept()
        {
            if (echo != null)
                while (true) handlers.Add(Reply(await echo.AcceptTcpClientAsync(token)));
        }
        async Task<string> Message()
        {
            var bytes = new byte[512];
            var receive = notify.ReceiveAsync(bytes, SocketFlags.None, token).AsTask();
            if (await Task.WhenAny(receive, service.WaitForExitAsync(token)) != receive)
                throw new IOException("Host exited before notification");
            return Encoding.UTF8.GetString(bytes, 0, await receive);
        }
        var accept = Accept();
        try
        {
            string ready = await Message();
            Assert.StartsWith("READY=1\nSTATUS=Loopback port ", ready);
            int port = int.Parse(ready.Split(' ')[^1]);
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port, token);
            var stream = client.GetStream();
            async Task Transfer()
            {
                var data = System.Security.Cryptography.RandomNumberGenerator.GetBytes(8192);
                await stream.WriteAsync(data, token);
                var result = new byte[data.Length];
                await stream.ReadExactlyAsync(result, token);
                Assert.Equal(data, result);
            }
            await Transfer();
            Assert.Equal("WATCHDOG=1", await Message());
            Assert.Equal(0, kill(service.Id, 15));
            Assert.Equal("STOPPING=1", await Message());
            using var refused = new TcpClient();
            await Assert.ThrowsAsync<SocketException>(() => refused.ConnectAsync(IPAddress.Loopback, port, token).AsTask());
            await Transfer();
            client.Client.Shutdown(SocketShutdown.Send);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], token));
            await service.WaitForExitAsync(token);
            Assert.Equal(0, service.ExitCode);
            Console.WriteLine("Standalone host: READY WATCHDOG STOPPING, refused new and drained existing SSH session");
        }
        finally
        {
            if (!service.HasExited) service.Kill(entireProcessTree: true);
            await service.WaitForExitAsync();
            limit.Cancel();
            try { await accept; } catch (OperationCanceledException) { }
            foreach (var task in handlers)
                try { await task; } catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException) { }
        }
    }
}
