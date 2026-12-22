using System.Text.Json;

namespace FrogPlug.Server.Services;

public record ChannelRow(int Node, int Port, bool Reserve, string State, int Active,
    double Rtt, double Speed, double Retry, int Switch);
public record ChannelSnapshot(long Time, ChannelRow[] Rows);
public record ChannelEvent(long Time, string Message);

public sealed class ChannelMonitor(IServiceScopeFactory scopes, ILogger<ChannelMonitor> logger) : BackgroundService
{
    const string Source = "/data/channels/snapshot.json";
    const string History = "/data/channel-history";
    readonly object gate = new();
    readonly List<ChannelSnapshot> samples = [];
    readonly List<ChannelEvent> events = [];
    readonly Dictionary<int, string> states = [];
    readonly Dictionary<int, (string State, int Count)> pending = [];
    public bool TelegramReady { get; private set; }
    public bool? LastDelivery { get; private set; }
    public ChannelSnapshot? Latest { get; private set; }
    public (ChannelSnapshot[], ChannelEvent[]) Read(int hours)
    {
        long cutoff = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - hours * 3600L;
        lock (gate) return (samples.Where(x => x.Time >= cutoff).ToArray(),
            events.Where(x => x.Time >= cutoff).TakeLast(12).Reverse().ToArray());
    }
    public static string Status(ChannelRow row) => row.State == "down" ? "Недоступен" :
        row.Reserve && row.Active > 0 ? "Работает резерв" :
        row.State == "slow" ? "Деградация" : row.Reserve ? "В ожидании" : "В работе";

    public static string NodeStatus(IEnumerable<ChannelRow> rows)
    {
        var main = rows.Where(x => !x.Reserve).ToArray();
        var backup = rows.Single(x => x.Reserve);
        if (main.All(x => x.State == "down") && backup.State == "down") return "Нет связи";
        if (backup.Active > 0) return "Работает резерв";
        if (main.All(x => x.State == "down")) return "Основные каналы недоступны";
        if (main.Any(x => x.State != "ok")) return "Деградация";
        if (backup.State != "ok") return "Проблема резерва";
        return "Норма";
    }

    public string? Transition(int id, string next)
    {
        var old = states.GetValueOrDefault(id, "Норма");
        var prior = pending.GetValueOrDefault(id);
        var count = prior.State == next ? prior.Count + 1 : 1;
        pending[id] = (next, count);
        if (old == next || count < (next is "Работает резерв" or "Нет связи" ? 1 : 3)) return null;
        states[id] = next;
        return (id == 3 ? "ND" : "DE") + " · " + (next == "Норма" ? "Связь восстановлена" : next);
    }

    protected override async Task ExecuteAsync(CancellationToken token)
    {
        if (!Directory.Exists("/data")) return;
        try
        {
            Directory.CreateDirectory(History);
            var cutoff = DateTimeOffset.UtcNow.ToUnixTimeSeconds()-172800;
            foreach (var file in Directory.GetFiles(History,"*.jsonl").Order())
                foreach (var line in File.ReadLines(file))
                    try
                    {
                        var frame = JsonSerializer.Deserialize<ChannelSnapshot>(line);
                        if (frame is { Rows.Length: 14 } && frame.Time >= cutoff)
                            lock (gate) samples.Add(frame);
                    }
                    catch (JsonException) { }
        }
        catch (IOException) { logger.LogWarning("Не удалось прочитать историю каналов"); }
        long last = 0, lastSaved = samples.LastOrDefault()?.Time ?? 0;
        var switches = new Dictionary<int,int>();
        while (!token.IsCancellationRequested)
        {
            try
            {
                if (File.Exists(Source))
                {
                    var snap = JsonSerializer.Deserialize<ChannelSnapshot>(await File.ReadAllTextAsync(Source,token));
                    if (snap is { Rows.Length: 14 } && snap.Time > last &&
                        DateTimeOffset.UtcNow.ToUnixTimeSeconds()-snap.Time < 40)
                    {
                        last = snap.Time;
                        Latest = snap;
                        using var scope = scopes.CreateScope();
                        var settings = scope.ServiceProvider.GetRequiredService<SettingsService>();
                        TelegramReady = !string.IsNullOrWhiteSpace(await settings.GetTelegramBotToken())
                            && !string.IsNullOrWhiteSpace(await settings.GetTelegramChatId());
                        foreach (var group in snap.Rows.GroupBy(x => x.Node))
                        {
                            var message = Transition(group.Key, NodeStatus(group));
                            if (message is null) continue;
                            lock (gate)
                            {
                                events.Add(new(last,message));
                                if (events.Count > 200) events.RemoveAt(0);
                            }
                            logger.LogWarning("FrogPlug {Message}",message);
                            if (TelegramReady)
                                LastDelivery = await scope.ServiceProvider.GetRequiredService<ITelegramNotifier>()
                                    .Send("FrogPlug · " + message,token);
                        }
                        foreach (var row in snap.Rows)
                            switches[row.Port] = switches.GetValueOrDefault(row.Port)+row.Switch;
                        if (last/60 != lastSaved/60)
                        {
                            var minute = snap with { Rows = snap.Rows.Select(x => x with {Switch=switches[x.Port]}).ToArray() };
                            switches.Clear();
                            lock (gate)
                            {
                                samples.Add(minute);
                                samples.RemoveAll(x => x.Time < last-172800);
                            }
                            lastSaved = last;
                            await File.AppendAllTextAsync(Path.Combine(History,$"{last/3600}.jsonl"),
                                JsonSerializer.Serialize(minute)+"\n",token);
                            foreach (var f in Directory.GetFiles(History,"*.jsonl"))
                                if (long.TryParse(Path.GetFileNameWithoutExtension(f),out var hour) && hour < last/3600-48)
                                    File.Delete(f);
                        }
                    }
                }
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                logger.LogWarning("Ошибка мониторинга каналов {Kind}",ex.GetType().Name);
            }
            await Task.Delay(5000,token);
        }
    }
}
