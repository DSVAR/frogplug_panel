using System.Text.RegularExpressions;
using FrogPlug.Core;

namespace FrogPlug.Agent.Services;

public sealed class NodeLogService
{
    public const string DirectoryPath = "/var/lib/frogplug/logs";
    public const long LimitBytes = 2L * 1024 * 1024 * 1024;
    private const int PerServiceLimit = 1024 * 1024 * 1024;
    private static readonly Regex Uuid = new(@"\b[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SensitiveJson = new(@"(?i)(privatekey|publickey|shortid|token|secret)\s*[:=]\s*[^\s,}]+", RegexOptions.Compiled);
    private readonly ICommandRunner _commands;

    public NodeLogService(ICommandRunner commands)
    {
        _commands = commands;
        EnsureDirectory();
    }

    public NodeLogsResponse Read(int lines)
    {
        Trim();
        var count = Math.Clamp(lines, 20, 300);
        return new NodeLogsResponse(
            Tail("xray-access.log", count) + Tail("xray-error.log", count),
            Tail("caddy-access.log", count),
            UsedBytes(),
            LimitBytes);
    }

    public void Trim()
    {
        EnsureDirectory();
        // Caddy rotates below 1 GiB. Xray keeps two files; trim each before total reaches 2 GiB.
        TrimFile("xray-access.log", PerServiceLimit / 2);
        TrimFile("xray-error.log", PerServiceLimit / 2);
        var files = new DirectoryInfo(DirectoryPath).EnumerateFiles("*.log*")
            .OrderBy(file => file.LastWriteTimeUtc).ToList();
        var used = UsedBytes();
        foreach (var file in files)
        {
            if (used <= LimitBytes) break;
            used -= file.Length;
            file.Delete();
        }
    }

    // The systemd agent runs as root and Xray runs as xray; distro Caddy uses caddy.
    // In the Docker image both services run as frogplug and chown is expected to
    // fail harmlessly, leaving the pre-owned mounted directory intact.
    private void EnsureDirectory()
    {
        Directory.CreateDirectory(DirectoryPath);
        try
        {
            _commands.RunAsync("chown", ["xray:caddy", DirectoryPath], TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            _commands.RunAsync("chmod", ["0770", DirectoryPath], TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();

            // Older installs may already contain log files created by root. Fix
            // those too: changing only the directory does not make them writable
            // by the unprivileged systemd Xray service.
            foreach (var name in new[] { "xray-access.log", "xray-error.log" })
            {
                var path = Path.Combine(DirectoryPath, name);
                if (!File.Exists(path)) continue;
                _commands.RunAsync("chown", ["xray:xray", path], TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
                _commands.RunAsync("chmod", ["0660", path], TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            }
        }
        catch
        {
            // In the Docker node the agent is already unprivileged and the directory is pre-owned.
        }
    }

    private static void TrimFile(string name, long limit)
    {
        var path = Path.Combine(DirectoryPath, name);
        if (!File.Exists(path) || new FileInfo(path).Length <= limit) return;
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        input.Seek(-limit, SeekOrigin.End);
        using var output = new FileStream(path + ".trim", FileMode.Create, FileAccess.Write, FileShare.Read);
        input.CopyTo(output);
        output.Close();
        File.Move(path + ".trim", path, true);
    }

    private static string Tail(string name, int lines)
    {
        var path = Path.Combine(DirectoryPath, name);
        if (!File.Exists(path)) return string.Empty;
        return string.Join('\n', File.ReadLines(path).TakeLast(lines).Select(Sanitize)) + '\n';
    }

    private static string Sanitize(string line) => SensitiveJson.Replace(Uuid.Replace(line, "[redacted]"), "$1=[redacted]");
    private static long UsedBytes() => Directory.Exists(DirectoryPath)
        ? new DirectoryInfo(DirectoryPath).EnumerateFiles("*.log*").Sum(file => file.Length) : 0;
}

public sealed class LogRetentionService(NodeLogService logs) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            logs.Trim();
            await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken);
        }
    }
}
