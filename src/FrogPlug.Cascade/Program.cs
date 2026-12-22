using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using FrogPlug.Agent.Cascade;

if (OperatingSystem.IsLinux() && args is ["--live", "3" or "4"] && Environment.UserName == "frogplug-cascade")
{
    using var end = new CancellationTokenSource();
    using var signal = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; end.Cancel(); });
    try { await LiveExit.Run(int.Parse(args[1]), end.Token); }
    catch (OperationCanceledException) when (end.IsCancellationRequested) { }
    return 0;
}

if (OperatingSystem.IsLinux() && args is ["--transport-trial"] && Environment.UserName == "frogplug-cascade")
{
    using var end = new CancellationTokenSource();
    using var signal = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; end.Cancel(); });
    try { await TransportTrial.Run(end.Token); }
    catch (OperationCanceledException) when (end.IsCancellationRequested) { }
    return 0;
}

if (OperatingSystem.IsLinux() && args is ["--publish", "legacy" or "3" or "4" or "both"] &&
    Environment.UserName == "frogplug-cascade")
{
    using var end = new CancellationTokenSource();
    using var signal = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; end.Cancel(); });
    try { await DashboardPublisher.Run(args[1], end.Token); }
    catch (OperationCanceledException) when (end.IsCancellationRequested) { }
    return 0;
}

if (OperatingSystem.IsLinux() && args is ["--metrics" or "--metrics-once", "main" or "nd"])
{
    using var end = new CancellationTokenSource();
    using var signal = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; end.Cancel(); });
    try { await SystemMetrics.Run(args[1], args[0] == "--metrics-once", end.Token); }
    catch (OperationCanceledException) when (end.IsCancellationRequested) { }
    return 0;
}

if (OperatingSystem.IsLinux() && args is ["--observe"] && Environment.UserName == "frogplug-cascade")
{
    using var end = new CancellationTokenSource();
    using var signal = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; end.Cancel(); });
    try { await Comparison.Run(end.Token); }
    catch (OperationCanceledException) when (end.IsCancellationRequested) { }
    return 0;
}

if (OperatingSystem.IsLinux() && args is ["--shadow", "3" or "4"] &&
    Environment.UserName == "frogplug-cascade")
{
    using var end = new CancellationTokenSource();
    using var signal = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; end.Cancel(); });
    try { await ShadowExit.Run(int.Parse(args[1]), end.Token); return 0; }
    catch (Exception ex) { Console.Error.WriteLine($"Shadow stopped: {ex.GetType().Name}"); return 1; }
}

if (OperatingSystem.IsLinux() && args.Length > 0 && args[0] is "--local-lab" or "--echo")
{
    using var end = new CancellationTokenSource();
    using var signal = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; end.Cancel(); });
    await LocalLab.Run(args, end.Token);
    return 0;
}

if (!OperatingSystem.IsLinux() || args is not ["--lab" or "--lab-pool", var dir, var portText] ||
    !int.TryParse(portText, out int target) || target is <= 1024 or > 65535 ||
    !Path.IsPathFullyQualified(dir) || dir.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not ('/' or '_' or '-' or '.')) ||
    Environment.UserName != "frogplug" ||
    NetworkInterface.GetAllNetworkInterfaces().Any(n => n.NetworkInterfaceType != NetworkInterfaceType.Loopback))
{
    Console.Error.WriteLine("Expected isolated Linux lab: --lab <key-directory> <echo-port>");
    return 2;
}

using var stop = new CancellationTokenSource();
void Cancel(PosixSignalContext ctx) { ctx.Cancel = true; stop.Cancel(); }
using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Cancel);
using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Cancel);
using var notifier = new SystemdNotifier(Environment.GetEnvironmentVariable("NOTIFY_SOCKET") ?? "");
int[] channels = args[0] == "--lab-pool" ? [22229, 22230] : [22229];
var pool = new LoopbackPool(channels.Select(p => (p, false)));
ICarrier Launch(int port)
{
    var info = new ProcessStartInfo("/usr/bin/ssh");
    foreach (var arg in new[] {
        "-N", "-n", "-F", "/dev/null", "-o", "BatchMode=yes", "-o", "ExitOnForwardFailure=yes",
        "-o", "IdentitiesOnly=yes", "-o", "IdentityAgent=none", "-o", "StrictHostKeyChecking=yes",
        "-o", "UserKnownHostsFile=" + dir + "/known", "-o", "GlobalKnownHostsFile=/dev/null",
        "-i", dir + "/client", "-L", $"127.0.0.1:{port}:127.0.0.1:{target}",
        "-p", "22228", "frogplug@127.0.0.1" })
        info.ArgumentList.Add(arg);
    info.Environment.Remove("NOTIFY_SOCKET");
    return new LinuxCarrier(info);
}
var supervisors = channels.Select(p => new CarrierSupervisor(pool, p, Launch)).ToArray();
var runtime = new CascadeRuntime(pool, ChannelProbes.Tls(pool, "localhost"), supervisors);
await CascadeService.RunAsync(pool, runtime, notifier, stop.Token);
return 0;
