using System.Diagnostics;
using System.Runtime.InteropServices;

namespace FrogPlug.Agent.Cascade;

// Linux process adapter. Use only from the dedicated unprivileged service.
public sealed class LinuxCarrier : ICarrier
{
    readonly Process process;
    readonly TimeSpan grace;
    internal bool Forced { get; private set; }
    public Task Exited { get; }
    public int Pid => process.Id;

    public static LinuxCarrier OpenSsh(int node, int port)
    {
        if (!OperatingSystem.IsLinux() || GetEuid() == 0 || Environment.UserName != "frogplug-cascade")
            throw new InvalidOperationException("Requires the dedicated Linux cascade account");
        var target = node switch
        {
            3 when port is >= 27430 and <= 27437 or >= 28430 and <= 28437 => "45.147.227.177",
            4 when port is >= 27440 and <= 27443 or >= 28440 and <= 28443 => "152.234.194.239",
            _ => throw new ArgumentOutOfRangeException(nameof(port))
        };
        const string root = "/var/lib/frogplug-cascade";
        var info = new ProcessStartInfo("/usr/bin/ssh");
        foreach (var arg in new[] {
            "-F", "/dev/null", "-n", "-T", "-L", $"127.0.0.1:{port}:127.0.0.1:443",
            "-i", root + "/id_ed25519", "-o", "IdentitiesOnly=yes", "-o", "IdentityAgent=none",
            "-o", "BatchMode=yes", "-o", "ExitOnForwardFailure=yes", "-o", "ConnectTimeout=10",
            "-o", "ServerAliveInterval=10", "-o", "ServerAliveCountMax=2",
            "-o", "StrictHostKeyChecking=yes", "-o", $"UserKnownHostsFile={root}/known_hosts_{node}",
            "-o", "GlobalKnownHostsFile=/dev/null", "-o", "UpdateHostKeys=no", "-o", "IPQoS=none",
            "-o", "ControlMaster=no", "-o", "ControlPath=none",
            "frogplug-cascade@" + target, "frogplug-cascade-hold" })
            info.ArgumentList.Add(arg);
        return new LinuxCarrier(info);
    }

    internal LinuxCarrier(ProcessStartInfo info, TimeSpan? grace = null)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        this.grace = grace ?? TimeSpan.FromSeconds(5);
        if (this.grace <= TimeSpan.Zero || this.grace > TimeSpan.FromMinutes(1))
            throw new ArgumentOutOfRangeException(nameof(grace));
        info.UseShellExecute = false;
        info.Environment.Remove("NOTIFY_SOCKET");
        process = Process.Start(info) ?? throw new IOException("Child did not start");
        Exited = process.WaitForExitAsync();
    }

    public bool OwnsListener(int port)
    {
        if (Exited.IsCompleted) return false;
        return OwnsListener(process.Id, port) && !Exited.IsCompleted;
    }

    internal static bool OwnsListener(int pid, int port)
    {
        // A successful TCP connect alone cannot identify the listener after a bind race.
        string root = $"/proc/{pid}";
        string endpoint = $"0100007F:{port:X4}";
        try
        {
            foreach (var line in File.ReadLines(root + "/net/tcp"))
            {
                var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length < 10 || fields[1] != endpoint || fields[3] != "0A") continue;
                string socket = $"socket:[{fields[9]}]";
                foreach (string fd in Directory.EnumerateFiles(root + "/fd"))
                    if (new FileInfo(fd).LinkTarget == socket) return true;
            }
        }
        catch (IOException) { return false; }
        return false;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (!process.HasExited && RequestStop())
                await Task.WhenAny(Exited, Task.Delay(grace));
            if (!process.HasExited)
            {
                Forced = true;
                try { process.Kill(); }
                catch (InvalidOperationException) when (process.HasExited) { }
            }
            await Exited.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { process.Dispose(); }
    }

    // Signal only this process, even if its numeric PID is subsequently recycled.
    bool RequestStop()
    {
        try
        {
            int fd = pidfd_open(process.Id, 0);
            if (fd < 0) return false;
            try { return !process.HasExited && pidfd_send_signal(fd, 15, IntPtr.Zero, 0) == 0; }
            finally { close(fd); }
        }
        catch (EntryPointNotFoundException) { return false; }
    }

    [DllImport("libc")] static extern int pidfd_open(int pid, uint flags);
    [DllImport("libc")] static extern int pidfd_send_signal(int fd, int signal, IntPtr info, uint flags);
    [DllImport("libc")] static extern int close(int fd);

    [DllImport("libc", EntryPoint = "geteuid")]
    static extern uint GetEuid();
}
