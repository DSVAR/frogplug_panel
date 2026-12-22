using System.Text.Json;

internal static class DashboardPublisher
{
    internal static async Task Run(string selection, CancellationToken stop)
    {
        const string output = "/run/frogplug-channel-metrics/snapshot.json";
        var seen = new Dictionary<int,long>();
        var switches = new Dictionary<int,int>();
        Comparison.Frame Read(string path) => JsonSerializer.Deserialize<Comparison.Frame>(File.ReadAllText(path))
            ?? throw new InvalidDataException("Missing snapshot");
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        long last = 0;
        int errors = 0;
        do
        {
            try
            {
                Comparison.Frame? legacy = selection == "both" ? null : Read("/run/frogplug-legacy/snapshot.json");
                bool New(int n) => selection == "both" || selection == n.ToString();
                Comparison.Frame Source(int n) => New(n) ? Read($"/run/frogplug-shadow-{n}/snapshot.json")
                    : new(legacy!.Time, legacy.Rows.Where(r => r.Node == n).ToArray());
                var nd = Source(3);
                var de = Source(4);
                var frame = Comparison.Merge(nd, de, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), New(3), New(4));
                foreach (var group in new[] { nd, de })
                {
                    int node = group.Rows[0].Node;
                    if (group.Time <= seen.GetValueOrDefault(node)) continue;
                    seen[node] = group.Time;
                    switches[node] = switches.GetValueOrDefault(node) + group.Rows.Single(r => r.Reserve).Switch;
                }
                if (frame.Time <= last) continue;
                var data = frame with { Rows = frame.Rows.Select(r =>
                    r with { Switch = r.Reserve ? switches[r.Node] : 0 }).ToArray() };
                await File.WriteAllTextAsync(output + ".tmp", JsonSerializer.Serialize(data), stop);
                File.Move(output + ".tmp", output, true);
                last = data.Time;
                switches[3] = switches[4] = errors = 0;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
            {
                if (errors++ % 30 == 0) Console.Error.WriteLine($"Publisher: {ex.GetType().Name}");
            }
        } while (await timer.WaitForNextTickAsync(stop));
    }
}
