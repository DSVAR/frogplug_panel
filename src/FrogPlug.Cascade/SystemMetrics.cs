using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Runtime.InteropServices;

internal static class SystemMetrics
{
    // On Linux x64 a zero-filled timex has modes=0 (query only).
    [DllImport("libc", EntryPoint = "adjtimex")]
    static extern int ReadClock([In, Out] byte[] timex);

    static string[] Fields(string text) => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    internal static Dictionary<string, Dictionary<string,long>> Counters(string path, params string[] groups)
    {
        var lines = File.ReadAllLines(path);
        var result = new Dictionary<string, Dictionary<string,long>>();
        for (int i = 0; i + 1 < lines.Length; i += 2)
        {
            var names = Fields(lines[i]);
            var values = Fields(lines[i+1]);
            if (names.Length == 0 || names.Length != values.Length || names[0] != values[0]) continue;
            var key = names[0].TrimEnd(':');
            if (!groups.Contains(key)) continue;
            var data = result[key] = new();
            for (int j = 1; j < names.Length; j++)
                if (long.TryParse(values[j], out var value)) data[names[j]] = value;
        }
        return result;
    }

    static async Task<string> Read(string program, string[] args, List<string> errors, CancellationToken stop)
    {
        var info = new ProcessStartInfo(program) { UseShellExecute = false, RedirectStandardOutput = true };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            using var child = Process.Start(info)!;
            try
            {
                var data = await child.StandardOutput.ReadToEndAsync(limit.Token);
                await child.WaitForExitAsync(limit.Token);
                if (child.ExitCode == 0 && data.Length <= 131072) return data;
            }
            finally
            {
                if (!child.HasExited) { child.Kill(); await child.WaitForExitAsync(); }
            }
        }
        catch (Exception ex) when (!stop.IsCancellationRequested &&
            ex is IOException or System.ComponentModel.Win32Exception or OperationCanceledException) { }
        errors.Add(Path.GetFileName(program));
        return "";
    }

    static async Task<byte[]> Snapshot(string role, bool slow, CancellationToken token)
    {
        var stamp = Stopwatch.GetTimestamp();
        var now = DateTimeOffset.UtcNow;
        var errors = new List<string>();
        var iface = role == "main" ? "eth0" : "ens192";
        (string Name,string Filter)[] targets = role == "main" ?
            [("nd","dst 45.147.227.177 and dport = :22"),("de","dst 152.234.194.239 and dport = :22")] :
            [("main","dst 78.17.98.73 and sport = :22")];
        var tcp = new Dictionary<string,object>();
        foreach (var (name,filter) in targets)
        {
            string dump = await Read("/usr/bin/ss", ["-HtinOe","state","established",filter],errors,token);
            tcp[name] = dump.Split('\n',StringSplitOptions.RemoveEmptyEntries)
                .Select(line => (line,f:Fields(line))).Where(x => x.f.Length >= 4)
                .Select(x => new { local=x.f[2], peer=x.f[3], socket_cookie=Regex.Match(x.line,@"\bsk:(\S+)").Groups[1].Value, ss=x.line }).ToArray();
        }
        var counters = Directory.GetFiles($"/sys/class/net/{iface}/statistics")
            .ToDictionary(f => Path.GetFileName(f), f => long.Parse(File.ReadAllText(f)));
        var q = await Read("/usr/sbin/tc",["-s","-j","qdisc","show","dev",iface],errors,token);
        var soft = File.ReadLines("/proc/net/softnet_stat").Select(Fields).ToArray();
        long Sum(int i) => soft.Sum(r => Convert.ToInt64(r[i],16));
        var row = new Dictionary<string,object?>
        {
            ["schema"]=1, ["role"]=role, ["boot_id"]=File.ReadAllText("/proc/sys/kernel/random/boot_id").Trim(),
            ["utc"]=now.ToString("O"), ["unix_s"]=now.ToUnixTimeMilliseconds()/1000d,
            ["monotonic_s"]=stamp/(double)Stopwatch.Frequency, ["tcp"]=tcp, ["errors"]=errors,
            ["interface"]=new { name=iface,counters }, ["qdisc"]=q.Length == 0 ? null : JsonSerializer.Deserialize<JsonElement>(q),
            ["snmp"]=Counters("/proc/net/snmp","Ip","Tcp","Udp"),
            ["netstat"]=Counters("/proc/net/netstat","TcpExt","IpExt"),
            ["cpu_ticks"]=Fields(File.ReadLines("/proc/stat").First()).Skip(1).Select(long.Parse),
            ["loadavg"]=Fields(File.ReadAllText("/proc/loadavg")).Take(3),
            ["memory_kib"]=File.ReadLines("/proc/meminfo").Select(Fields)
                .Where(r => r[0] is "MemAvailable:" or "MemTotal:" or "SwapTotal:" or "SwapFree:")
                .ToDictionary(r => r[0].TrimEnd(':'), r => long.Parse(r[1])),
            ["softnet"]=new { processed=Sum(0), dropped=Sum(1), time_squeeze=Sum(2) }
        };
        if (slow)
        {
            var driver = await Read("/usr/sbin/ethtool",["-S",iface],errors,token);
            var fields = new Dictionary<string,long>();
            foreach (var line in driver.Split('\n'))
            {
                int i = line.LastIndexOf(':');
                if (i > 0 && long.TryParse(line[(i+1)..],out var value)) fields[line[..i].Trim()] = value;
            }
            row["driver_counters"] = fields;
            int state = ReadClock(new byte[512]);
            if (state < 0) errors.Add("adjtimex");
            row["clock_sync"] = state switch
            {
                >= 0 and < 5 => "NTPSynchronized=yes\n",
                5 => "NTPSynchronized=no\n",
                _ => null
            };
        }
        row["collection_ms"] = Stopwatch.GetElapsedTime(stamp).TotalMilliseconds;
        return JsonSerializer.SerializeToUtf8Bytes(row);
    }

    internal static void Append(string directory, byte[] payload, DateTimeOffset now)
    {
        if (payload.Length > 262143) throw new InvalidDataException("Record too large");
        var bucket = now.UtcDateTime.AddMinutes(-(now.UtcDateTime.Minute % 10));
        string path = Path.Combine(directory, $"metrics-{bucket:yyyyMMddTHHmmZ}.jsonl.gz");
        if (new FileInfo(path).LinkTarget != null) throw new IOException("Unexpected symlink");
        using (var file = new FileStream(path,FileMode.Append,FileAccess.Write,FileShare.Read))
        using (var zip = new GZipStream(file,CompressionLevel.Fastest))
        {
            zip.Write(payload);
            zip.WriteByte(10);
        }
        long bytes = 0;
        foreach (var f in new DirectoryInfo(directory).EnumerateFiles("metrics-*.jsonl.gz").OrderByDescending(f => f.Name))
        {
            if (f.LinkTarget != null || !Regex.IsMatch(f.Name,@"^metrics-\d{8}T\d{4}Z\.jsonl\.gz$")) continue;
            if (!DateTime.TryParseExact(f.Name[8..22],"yyyyMMdd'T'HHmm'Z'",CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal|DateTimeStyles.AdjustToUniversal,out var created)) continue;
            bytes += f.Length;
            if (created <= now.UtcDateTime.AddHours(-48) || bytes > 64L*1024*1024) f.Delete();
        }
    }

    internal static async Task Run(string role, bool once, CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        int iteration = 0;
        do
        {
            var bytes = await Snapshot(role, iteration++ % 6 == 0, token);
            if (once) { await Console.OpenStandardOutput().WriteAsync(bytes,token); return; }
            Append("/var/log/frogplug-cascade-dotnet", bytes, DateTimeOffset.UtcNow);
        } while (await timer.WaitForNextTickAsync(token));
    }
}
