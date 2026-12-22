extern alias AgentAssembly;
using AgentAssembly::FrogPlug.Agent.Cascade;
using FrogPlug.Tests;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;

if (args is ["--fixture"])
{
    await SshCase.Run(fixture: true);
    return;
}

if (args is ["--local-child" or "--stuck-child", var portText])
{
    using var signal = PosixSignalRegistration.Create(PosixSignal.SIGTERM,
        c => c.Cancel = args[0] == "--stuck-child");
    using var local = new TcpListener(IPAddress.Loopback, int.Parse(portText));
    local.Start();
    await Task.Delay(TimeSpan.FromSeconds(15));
    return;
}

Console.WriteLine(RuntimeInformation.OSDescription);
int passed = 0;
foreach (object suite in new object[] { new CascadeTests(), new CascadeListenerTests(), new CarrierSupervisorTests(), new ChannelProbeTests(), new CascadeRuntimeTests() })
foreach (var method in suite.GetType().GetMethods().Where(m => m.GetCustomAttribute<FactAttribute>() != null))
{
    var cases = method.GetCustomAttributes<InlineDataAttribute>().SelectMany(a => a.GetData(method));
    foreach (var values in cases.DefaultIfEmpty([]))
    {
        Console.WriteLine(method.Name);
        if (method.Invoke(suite, values) is Task task) await task;
        passed++;
    }
}
Console.WriteLine($"Passed {passed}");
Assert.True(passed >= 28);
if (OperatingSystem.IsLinux())
{
    using var unrelated = new TcpListener(IPAddress.Loopback, 0);
    unrelated.Start();
    using var free = new TcpListener(IPAddress.Loopback, 0);
    free.Start();
    int port = ((IPEndPoint)free.LocalEndpoint).Port;
    free.Stop();
    var childPool = new LoopbackPool([(port, false)]);
    LinuxCarrier? child = null;
    var supervisor = new CarrierSupervisor(childPool, port, p =>
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!);
        start.ArgumentList.Add("--local-child");
        start.ArgumentList.Add(p.ToString());
        return child = new LinuxCarrier(start);
    });
    bool ready = false;
    using var quit = new CancellationTokenSource(10000);
    supervisor.Changed += state =>
    {
        if (state != CarrierState.Ready) return;
        ready = true;
        Assert.False(child!.OwnsListener(((IPEndPoint)unrelated.LocalEndpoint).Port));
        quit.Cancel();
    };
    await supervisor.RunAsync(quit.Token);
    Assert.True(ready);
    Assert.True(child!.Exited.IsCompletedSuccessfully);
    Assert.False(child.Forced);
    Assert.Null(supervisor.Current);
    using var reclaimed = new TcpListener(IPAddress.Loopback, port);
    reclaimed.Start();
    Console.WriteLine("Linux child ownership and cleanup passed");
    reclaimed.Stop();
    var stubborn = new ProcessStartInfo(Environment.ProcessPath!);
    stubborn.ArgumentList.Add("--stuck-child");
    stubborn.ArgumentList.Add(port.ToString());
    var stuck = new LinuxCarrier(stubborn, TimeSpan.FromMilliseconds(250));
    await using (stuck)
    {
        using var limitChild = new CancellationTokenSource(6000);
        while (!stuck.OwnsListener(port)) await Task.Delay(50, limitChild.Token);
    }
    Assert.True(stuck.Forced);
    Console.WriteLine("Forced cleanup passed");
    await SshCase.Run();
    if (Environment.GetEnvironmentVariable("CASCADE_LAB_HOST") == "1")
        await HostCase.WithFixture();
}
if (args.Length == 0) return;
int rounds = int.Parse(args[0]);
Assert.InRange(rounds, 1, 120);
using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15 + rounds * 5));
var token = limit.Token;
using var echo = new TcpListener(IPAddress.Loopback, 0);
echo.Start(64);
int dest = ((IPEndPoint)echo.LocalEndpoint).Port;
var pool = new LoopbackPool([(dest, false)]);
pool.Start(dest);
var server = new LoopbackListener(pool, 16, TimeSpan.FromSeconds(2));
using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
int entry = 0;
var running = server.RunAsync(p => entry = p, stop.Token);
const int batch = 64;
async Task Respond()
{
    using var peer = await echo.AcceptTcpClientAsync(token);
    using var stream = peer.GetStream();
    await stream.CopyToAsync(stream, 8192, token);
    peer.Client.Shutdown(SocketShutdown.Send);
}
async Task<double> Exchange(int seed)
{
    using var client = new TcpClient();
    var payload = new byte[16384];
    new Random(seed).NextBytes(payload);
    var result = new byte[payload.Length];
    var start = Stopwatch.GetTimestamp();
    await client.ConnectAsync(IPAddress.Loopback, entry, token);
    var stream = client.GetStream();
    await stream.WriteAsync(payload, token);
    client.Client.Shutdown(SocketShutdown.Send);
    await stream.ReadExactlyAsync(result, token);
    Assert.True(result.AsSpan().SequenceEqual(payload));
    return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
}
using var self = Process.GetCurrentProcess();
int Descriptors() => OperatingSystem.IsLinux()
    ? Directory.EnumerateFileSystemEntries("/proc/self/fd").Count() : self.HandleCount;
var times = new List<double>(rounds * batch);
int baseline = 0, end = 0;
try
{
    for (int round = 0; round <= rounds; round++)
    {
        var responders = Enumerable.Range(0, batch).Select(_ => Respond()).ToArray();
        for (int group = 0; group < batch; group += 8)
        {
            var elapsed = await Task.WhenAll(Enumerable.Range(round * batch + group, 8).Select(Exchange));
            if (round > 0) times.AddRange(elapsed);
        }
        await Task.WhenAll(responders);
        while (server.Active > 0) await Task.Delay(5, token);
        Assert.Equal(0, pool.Counts(dest).Active);
        Assert.Equal(0, server.Errors + server.Unavailable);
        if (round == 0 || round % 10 == 0 || round == rounds)
        {
            self.Refresh();
            end = Descriptors();
            if (round == 0) baseline = end;
            Console.WriteLine($"round={round} fd={end} rssMiB={self.WorkingSet64 / 1048576} heapMiB={GC.GetTotalMemory(false) / 1048576}");
        }
        if (round < rounds) await Task.Delay(1000, token);
    }
}
finally
{
    stop.Cancel();
    await running.WaitAsync(TimeSpan.FromSeconds(4));
}
times.Sort();
double P(double p) => times[(int)Math.Ceiling(p * times.Count) - 1];
Console.WriteLine($"n={times.Count} p50={P(.50):F2} p95={P(.95):F2} p99={P(.99):F2} ms fdDelta={end-baseline} errors={server.Errors} unavailable={server.Unavailable}");
Assert.Equal((0, (rounds + 1L) * batch), pool.Counts(dest));
Assert.True(end <= baseline + 8);
