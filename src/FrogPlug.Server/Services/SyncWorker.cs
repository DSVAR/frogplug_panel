using FrogPlug.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace FrogPlug.Server.Services;

/// <summary>
/// Применяет конфиги на ноды: при старте, после изменений (с паузой 5 с, чтобы склеить серию правок)
/// и раз в 30 минут. Ошибки логируются и не останавливают цикл.
/// </summary>
public sealed class SyncWorker(
    SyncQueue queue,
    IServiceScopeFactory scopeFactory,
    AgentTunnelRegistry tunnels,
    TimeProvider time,
    ILogger<SyncWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Debounce = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan FullSyncInterval = TimeSpan.FromMinutes(30);

    // Only the startup pass waits. An offline exit must not delay regular changes.
    public static async Task WaitForAgents(int[] enabled, Func<int,bool> connected,
        TimeProvider clock, CancellationToken token)
    {
        for (int i=0; i<30 && !enabled.All(connected); i++)
            await Task.Delay(TimeSpan.FromSeconds(3),clock,token);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Agents reconnect asynchronously after a panel restart. Applying before
        // their tunnels are registered produces a false "node is not connected"
        // error and leaves otherwise healthy nodes marked with an apply failure.
        await Task.Delay(StartupDelay, time, stoppingToken);
        try
        {
            int[] enabled;
            using (var scope = scopeFactory.CreateScope())
                enabled = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Nodes
                    .AsNoTracking().Where(n=>n.IsEnabled).Select(n=>n.Id).ToArrayAsync(stoppingToken);
            await WaitForAgents(enabled,tunnels.IsConnected,time,stoppingToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Не удалось проверить подключение агентов при старте: {Kind}",ex.GetType().Name);
        }
        await Sync(stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            var requested = await queue.WaitForRequest(FullSyncInterval, time, stoppingToken);
            if (requested)
            {
                await Task.Delay(Debounce, time, stoppingToken);
                queue.Drain();
            }

            await Sync(stoppingToken);
        }
    }

    private async Task Sync(CancellationToken cancellationToken)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var service = scope.ServiceProvider.GetRequiredService<NodeSyncService>();
            await service.SyncAll(cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "Ошибка синхронизации нод");
        }
    }
}
