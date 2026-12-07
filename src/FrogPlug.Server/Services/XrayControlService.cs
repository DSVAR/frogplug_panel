using FrogPlug.Core;
using FrogPlug.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace FrogPlug.Server.Services;

public sealed class XrayControlService(AppDbContext db, IAgentClient agent, AuditService audit)
{
    public async Task<IReadOnlyList<XrayNodeStatus>> List(CancellationToken cancellationToken = default)
    {
        var nodes = await db.Nodes.AsNoTracking().OrderBy(item => item.Name).ToListAsync(cancellationToken);
        return await Task.WhenAll(nodes.Select(node => ReadStatus(node, cancellationToken)));
    }

    private async Task<XrayNodeStatus> ReadStatus(Node node, CancellationToken cancellationToken)
    {
        try
        {
            var status = await agent.GetStatus(node, cancellationToken);
            return new XrayNodeStatus(
                node.Id,
                node.Name,
                status is not null,
                status?.Xray.Active == true,
                status?.Xray.Version ?? node.XrayVersion,
                node.LastSeenAt,
                null);
        }
        catch (Exception exception)
        {
            return new XrayNodeStatus(
                node.Id,
                node.Name,
                false,
                false,
                node.XrayVersion,
                node.LastSeenAt,
                exception.Message);
        }
    }

    public async Task<ComponentStatus> Restart(int nodeId, CancellationToken cancellationToken = default)
    {
        var node = await db.Nodes.SingleAsync(item => item.Id == nodeId, cancellationToken);
        try
        {
            var status = await agent.RestartXray(node, cancellationToken)
                ?? throw new InvalidOperationException("Агент не вернул состояние Xray после перезапуска");
            if (!status.Active)
            {
                throw new InvalidOperationException("Xray не запустился после перезапуска");
            }

            node.XrayVersion = status.Version ?? node.XrayVersion;
            node.LastSeenAt = DateTime.UtcNow;
            await db.SaveChangesAsync(cancellationToken);
            await audit.Write(AuditActions.NodeXrayRestart, $"{node.Name}: успешно");
            return status;
        }
        catch (Exception exception)
        {
            await audit.Write(AuditActions.NodeXrayRestart, $"{node.Name}: ошибка — {exception.Message}");
            throw;
        }
    }
}

public sealed record XrayNodeStatus(
    int NodeId,
    string NodeName,
    bool AgentOnline,
    bool Active,
    string? Version,
    DateTime? LastSeenAt,
    string? Error);
