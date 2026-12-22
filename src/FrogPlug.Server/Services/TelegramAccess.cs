using System.Security.Cryptography;
using System.Text;
using FrogPlug.Core;
using FrogPlug.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace FrogPlug.Server.Services;

public static class TelegramAccess
{
    internal const string Prefix = "TelegramGeneration:";
    public static string Key(int id) => Prefix + id;
    public static string Secret(Node node, ClientUser user, bool web, string? generation)
    {
        var master = node.MtprotoSecret ?? throw new InvalidOperationException("Не задан ключ ноды");
        var protocol = web ? "web" : "mt";
        var data = Encoding.UTF8.GetBytes($"frogplug-v1/{node.Id}/{user.Id}/{protocol}/{master}/{generation}");
        var key = HMACSHA256.HashData(Encoding.UTF8.GetBytes(user.SubscriptionToken), data);
        return "ee" + Convert.ToHexStringLower(key.AsSpan(0,16)) + master[34..];
    }

    public static async Task<TelegramAccount[]> Accounts(AppDbContext db, Node node, bool web, DateTime now, CancellationToken token)
    {
        var users = await db.ClientUsers.AsNoTracking().Where(u=>web ? u.AllowTgWeb : u.AllowMtproto)
            .OrderBy(u=>u.Id).ToListAsync(token);
        var versions = await db.Settings.AsNoTracking().Where(x=>x.Key.StartsWith(Prefix))
            .ToDictionaryAsync(x=>x.Key,x=>x.Value,token);
        return users.Where(u=>u.IsActiveAt(now)).Select(u=>new TelegramAccount("u"+u.Id,
            Secret(node,u,web,versions.GetValueOrDefault(Key(u.Id))),
            u.ExpiresAt is {} until ? new DateTimeOffset(DateTime.SpecifyKind(until, DateTimeKind.Utc)).ToUnixTimeSeconds() : 0)).ToArray();
    }
}
