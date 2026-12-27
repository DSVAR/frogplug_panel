using FrogPlug.Core;
using FrogPlug.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace FrogPlug.Server.Services;

/// <summary>
/// Опрашивает агентов нод: состояние, метрики и трафик пользователей (scoped, на один проход).
/// </summary>
public sealed class NodeMonitor(
    AppDbContext db,
    IAgentClient agent,
    TimeProvider time,
    ITelegramNotifier? notifier = null, SyncQueue? syncQueue = null)
{
    bool exceeded;
    public async Task CollectOnce(CancellationToken cancellationToken = default)
    {
        var nodes = await db.Nodes.Where(item => item.IsEnabled)
            .ToListAsync(cancellationToken);
        foreach (var node in nodes)
        {
            await CollectNode(node, cancellationToken);
        }

        await NotifyUserTransitions(cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        if (exceeded) syncQueue?.RequestAll();
        exceeded=false;
    }

    private async Task CollectNode(Node node, CancellationToken cancellationToken)
    {
        try
        {
            var status = await agent.GetStatus(node, cancellationToken);
            node.IsOnline = status is not null;
            if (status is not null)
            {
                node.LastSeenAt = UtcNow;
                node.XrayVersion = status.Xray.Version ?? node.XrayVersion;
                node.CpuPercent = status.CpuPercent;
                node.MemoryUsedPercent = status.MemoryUsedPercent;
            }

            var stats = await agent.GetStats(node, true, cancellationToken);
            if (stats is not null)
            {
                await ApplyStats(node, stats);
            }

            if (status is not null || stats is not null)
            {
                await RegisterSuccess(node, cancellationToken);
            }
            else
            {
                await RegisterFailure(node, cancellationToken);
            }
        }
        catch
        {
            node.IsOnline = false;
            await RegisterFailure(node, cancellationToken);
        }
    }

    private async Task ApplyStats(Node node, TrafficStats stats)
    {
        var date = UtcNow.Date;
        var daily = await db.NodeTrafficDaily.FirstOrDefaultAsync(item => item.NodeId == node.Id && item.Date == date);
        if (daily is null)
        {
            daily = new NodeTrafficDaily { NodeId = node.Id, Date = date };
            db.NodeTrafficDaily.Add(daily);
        }

        var hour = new DateTime(UtcNow.Year, UtcNow.Month, UtcNow.Day, UtcNow.Hour, 0, 0, DateTimeKind.Unspecified);
        var nextHour = hour.AddHours(1);
        // Один проход собирает статистику со всех нод до сохранения в БД.
        // Поэтому сначала учитываем строку, уже добавленную в текущий DbContext.
        var hourly = db.TrafficHourly.Local.FirstOrDefault(item => item.Date == hour)
            ?? await db.TrafficHourly.FirstOrDefaultAsync(item => item.Date >= hour && item.Date < nextHour);
        if (hourly is null)
        {
            hourly = new TrafficHourly { Date = hour };
            db.TrafficHourly.Add(hourly);
        }

        // Telegram counters are cumulative. Save checkpoints in the same transaction as usage.
        var updates = new Dictionary<string,TrafficStat>(stats.Users);
        if (stats.Telegram is {} totals)
        {
            foreach (var (name, value) in totals)
            {
                if (!TryGetUserId(name,out var id) || (name!=$"u{id}-mt" && name!=$"u{id}-web") ||
                    value.Up<0 || value.Down<0) continue;
                var key = $"TelegramTraffic:{node.Id}:{name}";
                var row = await db.Settings.FindAsync(key);
                var old = row?.Value?.Split(',') ?? [];
                long up=0, down=0, seen=0;
                if (old.Length==3)
                {
                    long.TryParse(old[0],out up);
                    long.TryParse(old[1],out down);
                    long.TryParse(old[2],out seen);
                }
                var diff=new TrafficStat(value.Up>=up ? value.Up-up : value.Up,
                    value.Down>=down ? value.Down-down : value.Down);
                if (diff.Up==0 && diff.Down==0 && up==value.Up && down==value.Down) continue;
                if (row==null) db.Settings.Add(row=new Setting {Key=key});
                if (diff.Up>0 || diff.Down>0) seen=UtcNow.Ticks;
                row.Value=$"{value.Up},{value.Down},{seen}";
                updates[name]=diff;
            }
        }
        if (stats.Hysteria is { Users: not null } usage && Guid.TryParseExact(usage.Epoch, "N", out var epoch))
        {
            foreach (var (name, value) in usage.Users)
            {
                if (!TryGetUserId(name, out var id) || id <= 0 || name != $"u{id}" ||
                    value is not { Up: >= 0, Down: >= 0 }) continue;
                var key = $"Hy2Traffic:{node.Id}:{epoch:N}:{name}";
                var checkpoint = await db.Settings.FindAsync(key);
                long up = 0, down = 0;
                if (checkpoint != null)
                {
                    var fields = checkpoint.Value?.Split(',');
                    if (fields is not { Length: 2 } || !long.TryParse(fields[0], out up) ||
                        !long.TryParse(fields[1], out down) || up < 0 || down < 0) continue;
                }
                // Ignore stale or repeated observations. A fresh ledger gets a new epoch.
                if (value.Up < up || value.Down < down || (value.Up == up && value.Down == down)) continue;
                if (checkpoint == null) db.Settings.Add(checkpoint = new Setting { Key = key });
                checkpoint.Value = $"{value.Up},{value.Down}";
                var main = updates.GetValueOrDefault(name, new TrafficStat(0, 0));
                updates[name] = new TrafficStat(main.Up + (value.Up - up), main.Down + (value.Down - down));
            }
        }
        foreach (var pair in updates)
        {
            if (!TryGetUserId(pair.Key, out var userId))
            {
                continue;
            }

            var user = await db.ClientUsers.FirstOrDefaultAsync(item => item.Id == userId);
            if (user is null)
            {
                continue;
            }

            var userDaily = db.UserTrafficDaily.Local.FirstOrDefault(
                item => item.UserId == userId && item.Date == date)
                ?? await db.UserTrafficDaily.FirstOrDefaultAsync(
                    item => item.UserId == userId && item.Date == date);
            if (userDaily is null)
            {
                userDaily = new UserTrafficDaily { UserId = userId, Date = date };
                db.UserTrafficDaily.Add(userDaily);
            }

            var wasActive=user.IsActiveAt(UtcNow);
            user.UsedUploadBytes += pair.Value.Up;
            user.UsedDownloadBytes += pair.Value.Down;
            if (wasActive && !user.IsActiveAt(UtcNow)) exceeded=true;
            if (pair.Value.Up > 0 || pair.Value.Down > 0)
            {
                user.LastActivityAt = UtcNow;
            }

            daily.UpBytes += pair.Value.Up;
            daily.DownBytes += pair.Value.Down;
            userDaily.UpBytes += pair.Value.Up;
            userDaily.DownBytes += pair.Value.Down;
            hourly.UpBytes += pair.Value.Up;
            hourly.DownBytes += pair.Value.Down;
        }

        var cutoff = UtcNow.AddDays(-7);
        var oldRows = await db.TrafficHourly.Where(item => item.Date < cutoff).ToListAsync();
        db.TrafficHourly.RemoveRange(oldRows);
    }

    private async Task RegisterFailure(Node node, CancellationToken cancellationToken)
    {
        node.ConsecutiveFailures++;

        if (node.ConsecutiveFailures < 3 || node.OfflineNotified)
        {
            return;
        }

        node.OfflineNotified = true;
        if (notifier is not null)
        {
            await notifier.Send($"Нет связи с агентом ноды: {node.Name}. Доступность VPN проверяется отдельно ядром Xray.", cancellationToken);
        }

    }

    private async Task RegisterSuccess(Node node, CancellationToken cancellationToken)
    {
        var wasOffline = node.OfflineNotified;
        node.ConsecutiveFailures = 0;
        node.OfflineNotified = false;

        if (wasOffline && notifier is not null)
        {
            await notifier.Send($"Нода снова доступна: {node.Name}", cancellationToken);
        }

    }

    private async Task NotifyUserTransitions(CancellationToken cancellationToken)
    {
        var localNow = time.GetLocalNow();
        if (localNow.Hour < 10 || notifier is null)
        {
            return;
        }

        var users = await db.ClientUsers.ToListAsync(cancellationToken);
        var newTransitions = new List<string>();
        foreach (var user in users)
        {
            var status = ClientUserService.GetStatus(user, UtcNow);
            if (status == ClientStatus.Expired && !user.ExpiredNotified)
            {
                user.ExpiredNotified = true;
                newTransitions.Add($"{user.Name}: срок истёк");
            }
            else if (status == ClientStatus.OverLimit && !user.OverLimitNotified)
            {
                user.OverLimitNotified = true;
                newTransitions.Add($"{user.Name}: лимит исчерпан");
            }
            else if (status == ClientStatus.Active)
            {
                user.ExpiredNotified = false;
                user.OverLimitNotified = false;
            }
        }

        if (newTransitions.Count > 0)
        {
            var list = string.Join("\n", newTransitions.Take(20));
            await notifier.Send($"Пользователи с новым ограничением ({newTransitions.Count}):\n{list}", cancellationToken);
        }
    }

    private DateTime UtcNow => time.GetUtcNow().UtcDateTime;

    private static bool TryGetUserId(string email, out int userId)
    {
        userId = 0;
        if (!email.StartsWith("u", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var value = email.AsSpan(1);
        var separator = value.IndexOf('-');
        if (separator >= 0)
        {
            value = value[..separator];
        }

        return int.TryParse(value, out userId);
    }
}
