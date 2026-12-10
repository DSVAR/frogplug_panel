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
    ITelegramNotifier? notifier = null,
    ExitHealthTracker? exitHealth = null,
    SyncQueue? syncQueue = null)
{
    public async Task CollectOnce(CancellationToken cancellationToken = default)
    {
        var nodes = await db.Nodes.Where(item => item.IsEnabled)
            .ToListAsync(cancellationToken);
        var syncNeeded = false;
        foreach (var node in nodes)
        {
            if (await CollectNode(node, nodes, cancellationToken))
            {
                syncNeeded = true;
            }
        }

        await NotifyUserTransitions(cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        if (syncNeeded)
        {
            syncQueue?.RequestAll();
        }
    }

    private async Task<bool> CollectNode(Node node, List<Node> allEnabledNodes, CancellationToken cancellationToken)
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
                return await RegisterSuccess(node, cancellationToken);
            }
            else
            {
                return await RegisterFailure(node, allEnabledNodes, cancellationToken);
            }
        }
        catch
        {
            node.IsOnline = false;
            return await RegisterFailure(node, allEnabledNodes, cancellationToken);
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

        foreach (var pair in stats.Users)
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

            user.UsedUploadBytes += pair.Value.Up;
            user.UsedDownloadBytes += pair.Value.Down;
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

    private async Task<bool> RegisterFailure(Node node, List<Node> allEnabledNodes, CancellationToken cancellationToken)
    {
        node.ConsecutiveFailures++;
        var quarantinedNow = false;
        if (exitHealth is not null && IsExitOnly(node))
        {
            var otherHealthyExits = allEnabledNodes.Any(other =>
                other.Id != node.Id &&
                other.Role.HasFlag(NodeRole.Exit) &&
                !exitHealth.IsQuarantined(other.Id));
            quarantinedNow = exitHealth.RecordFailure(node.Id, UtcNow, otherHealthyExits);
            if (quarantinedNow && notifier is not null)
            {
                await notifier.Send($"Нода {node.Name} выведена в карантин на 15 мин из-за сбоев", cancellationToken);
            }
        }

        if (node.ConsecutiveFailures < 3 || node.OfflineNotified)
        {
            return quarantinedNow;
        }

        node.OfflineNotified = true;
        if (notifier is not null)
        {
            await notifier.Send($"Нода недоступна: {node.Name}", cancellationToken);
        }

        return quarantinedNow;
    }

    private async Task<bool> RegisterSuccess(Node node, CancellationToken cancellationToken)
    {
        var wasOffline = node.OfflineNotified;
        node.ConsecutiveFailures = 0;
        node.OfflineNotified = false;
        var recovered = false;
        if (exitHealth is not null && IsExitOnly(node))
        {
            recovered = exitHealth.RecordSuccess(node.Id, UtcNow);
            if (recovered && notifier is not null)
            {
                await notifier.Send($"Нода {node.Name} вышла из карантина и возвращена в балансировщик", cancellationToken);
            }
        }

        if (wasOffline && notifier is not null)
        {
            await notifier.Send($"Нода снова доступна: {node.Name}", cancellationToken);
        }

        return recovered;
    }

    private static bool IsExitOnly(Node node) =>
        node.Role.HasFlag(NodeRole.Exit) && !node.Role.HasFlag(NodeRole.Entry);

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
