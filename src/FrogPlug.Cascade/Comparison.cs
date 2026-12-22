using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text.Json;

internal static class Comparison
{
    internal record Row(int Node, int Port, bool Reserve, string State, int Active, double Rtt,
        double Speed, double Retry, int Switch);
    internal record Frame(long Time, Row[] Rows);

    internal static Frame Merge(Frame nd, Frame de, long now, bool newNd = true, bool newDe = true)
    {
        foreach (var (data, node, count) in new[] { (nd,3,8), (de,4,4) })
        {
            if (data.Rows.Length != count+1 || now-data.Time is < -2 or > 35)
                throw new InvalidDataException("Stale or incomplete channel data");
            int first = (node == 3 ? newNd : newDe) ? 28400 : 27400;
            var ports = Enumerable.Range(first + node*10, count).Append(31043+node*100).ToHashSet();
            foreach (var r in data.Rows)
                if (r.Node != node || !ports.Remove(r.Port) || r.Reserve != (r.Port == 31043+node*100)
                    || r.State is not ("ok" or "slow" or "down") || r.Active < 0 || r.Rtt < 0 ||
                    r.Speed < 0 || r.Retry is < 0 or > 100 || r.Switch < 0)
                    throw new InvalidDataException("Invalid channel");
        }
        return new(Math.Min(nd.Time,de.Time), [..nd.Rows, ..de.Rows]);
    }

    internal static async Task<double?> Ping(int port, CancellationToken stop)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            long start = Stopwatch.GetTimestamp();
            using var tcp = new TcpClient(AddressFamily.InterNetwork);
            await tcp.ConnectAsync(IPAddress.Loopback, port, limit.Token);
            using var tls = new SslStream(tcp.GetStream());
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "dl.google.com",
                CertificateChainPolicy = new() { DisableCertificateDownloads = true,
                    RevocationMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck }
            }, limit.Token);
            return Math.Round(Stopwatch.GetElapsedTime(start).TotalMilliseconds, 2);
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException
            or System.Security.Authentication.AuthenticationException) { return null; }
    }

    static object? Resource(int node, bool shadow)
    {
        string dir = "/sys/fs/cgroup/system.slice/" + (shadow
            ? $@"system-frogplug\x2dshadow.slice/frogplug-shadow@{node}.service"
            : $"frogplug-cascade-pool-{node}.service");
        try
        {
            long cpu = long.Parse(File.ReadLines(dir + "/cpu.stat").First().Split()[1]);
            long memory = long.Parse(File.ReadAllText(dir + "/memory.current"));
            int fd = File.ReadAllLines(dir + "/cgroup.procs")
                .Sum(p => Directory.EnumerateFiles($"/proc/{int.Parse(p)}/fd").Count());
            return new { cpu, memory, fd };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static async Task Run(CancellationToken stop)
    {
        const string dir = "/var/lib/frogplug-observe/";
        Frame Read(int node) => JsonSerializer.Deserialize<Frame>(
            File.ReadAllText($"/run/frogplug-shadow-{node}/snapshot.json"))!;
        long last = 0, lastMinute = -1;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        do
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            try
            {
                Frame combined = Merge(Read(3),Read(4),now);
                if (combined.Time > last)
                {
                    File.WriteAllText(dir+"snapshot.tmp",JsonSerializer.Serialize(combined));
                    File.Move(dir+"snapshot.tmp",dir+"snapshot.json",true);
                    last = combined.Time;
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or UnauthorizedAccessException)
            {
                if (now % 60 < 5) Console.Error.WriteLine($"snapshot unavailable {ex.GetType().Name}");
            }
            if (now / 60 != lastMinute)
            {
                lastMinute = now / 60;
                var results = await Task.WhenAll(new[]{32343,32543,32443,32643}.Select(async port =>
                {
                    int node = port is 32343 or 32543 ? 3 : 4;
                    return new { port, ms = await Ping(port,stop), resource = Resource(node,port >= 32543) };
                }));
                if (!stop.IsCancellationRequested)
                    File.AppendAllText(dir+"measurements.jsonl", JsonSerializer.Serialize(new{ now, last, results })+"\n");
            }
        } while (await timer.WaitForNextTickAsync(stop));
    }
}
