using System.ComponentModel.DataAnnotations;
using System.Net;
using FrogPlug.Core;
using FrogPlug.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace FrogPlug.Server.Services;

public sealed class SettingsService(AppDbContext db)
{
    public async Task<IReadOnlyDictionary<int, int>> GetCascadeMuxConcurrency(int sourceId)
    {
        var prefix = $"CascadeMuxConcurrency:{sourceId}:";
        var rows = await db.Settings.Where(s => s.Key.StartsWith(prefix) && s.Value != null).ToListAsync();
        var result = new Dictionary<int, int>();
        foreach (var row in rows)
        {
            if (!int.TryParse(row.Key[prefix.Length..], out var target) || target <= 0 || target == sourceId
                || !int.TryParse(row.Value, out var value) || value is < 1 or > 128)
                throw new ValidationException("Неверные параметры Mux каскада");
            result[target] = value;
        }
        return result;
    }

    public Task SetCascadeMuxConcurrency(int sourceId, int targetId, int? concurrency)
    {
        if (sourceId <= 0 || targetId <= 0 || sourceId == targetId || concurrency is < 1 or > 128)
            throw new ValidationException("Неверные параметры Mux каскада");
        return Set($"CascadeMuxConcurrency:{sourceId}:{targetId}", concurrency?.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    // Operator-managed carriers are source-specific and loopback-only. Public
    // node addresses/ports and subscription links remain unchanged.
    public async Task<IReadOnlyDictionary<int, IPEndPoint>> GetCascadeEndpoints(int sourceId)
    {
        var prefix = $"CascadeEndpoint:{sourceId}:";
        var rows = await db.Settings.Where(s => s.Key.StartsWith(prefix) && s.Value != null).ToListAsync();
        var result = new Dictionary<int, IPEndPoint>();
        foreach (var row in rows)
        {
            if (!int.TryParse(row.Key[prefix.Length..], out var targetId) || targetId <= 0)
                throw new ValidationException("Неверный id каскадного выхода");
            result[targetId] = ParseCascadeEndpoint(row.Value!);
        }
        return result;
    }

    public Task SetCascadeEndpoint(int sourceId, int targetId, string? endpoint)
    {
        if (sourceId <= 0 || targetId <= 0 || sourceId == targetId)
            throw new ValidationException("Неверные id каскадных нод");
        return Set($"CascadeEndpoint:{sourceId}:{targetId}", endpoint is null ? null : ParseCascadeEndpoint(endpoint).ToString());
    }

    private static IPEndPoint ParseCascadeEndpoint(string value)
    {
        if (!IPEndPoint.TryParse(value, out var endpoint) || !IPAddress.IsLoopback(endpoint.Address) || endpoint.Port == 0)
            throw new ValidationException("Внутренний каскад должен указывать на loopback IP и порт 1–65535");
        return endpoint;
    }

    public async Task<string?> GetPublicBaseUrl()
    {
        return await Get("PublicBaseUrl");
    }

    public Task<string?> GetPanelDomain()
    {
        return Get("PanelDomain");
    }

    public Task<string> GetProfileTitle()
    {
        return Get("ProfileTitle").ContinueWith(task =>
        {
            var title = task.Result;
            return string.IsNullOrWhiteSpace(title) || string.Equals(title, "VPN", StringComparison.OrdinalIgnoreCase)
                ? "Личное подключение"
                : title;
        });
    }

    public Task<string?> GetSupportUrl()
    {
        return Get("SupportUrl");
    }

    public Task<string?> GetDocsDomain() => Get("DocsDomain");

    public async Task<string> GetExitBalanceStrategy()
    {
        var value = await Get("ExitBalanceStrategy");
        return value is "leastLoad" or "leastPing" or "roundRobin" or "sticky" ? value : "leastLoad";
    }

    public async Task<int> GetSubscriptionUpdateHours()
    {
        var value = await Get("SubscriptionUpdateHours");
        return int.TryParse(value, out var hours) ? Math.Clamp(hours, 1, 168) : 12;
    }

    public async Task<bool> GetDirectRuOnDevice()
    {
        var value = await Get("DirectRuOnDevice");
        return !bool.TryParse(value, out var enabled) || enabled;
    }

    public Task SetDirectRuOnDevice(bool value) => Set("DirectRuOnDevice", value.ToString());

    public async Task<bool> GetHappRoutingEnabled()
    {
        var value = await Get("HappRoutingEnabled");
        return !bool.TryParse(value, out var enabled) || enabled;
    }

    public Task SetHappRoutingEnabled(bool value) => Set("HappRoutingEnabled", value.ToString());

    public Task<string?> GetTelegramBotToken()
    {
        return Get("TelegramBotToken");
    }

    public Task<string?> GetTelegramChatId()
    {
        return Get("TelegramChatId");
    }

    public async Task<string> GetOpenFluxRef()
    {
        return await Get("OpenFluxRef") ?? "v0.17.1";
    }

    public Task<string?> GetOpenFluxInstallerSha256()
    {
        return Get("OpenFluxInstallerSha256");
    }

    public async Task<string> GetMtgVersion()
    {
        return await Get("MtgVersion") ?? "v2.3.0";
    }

    public Task<string?> GetMtgSha256()
    {
        return Get("MtgSha256");
    }

    public Task<string?> GetMtgArm64Sha256()
    {
        return Get("MtgArm64Sha256");
    }

    public Task SetPublicBaseUrl(string? value) => Set("PublicBaseUrl", value);

    public Task SetPanelDomain(string? value) => Set("PanelDomain", value);

    public Task SetProfileTitle(string? value) => Set("ProfileTitle", value);

    public Task SetSupportUrl(string? value) => Set("SupportUrl", value);

    public Task SetDocsDomain(string? value) => Set("DocsDomain", value);

    public Task SetExitBalanceStrategy(string value) =>
        Set("ExitBalanceStrategy", value is "leastLoad" or "leastPing" or "roundRobin" or "sticky" ? value : "leastLoad");

    public Task SetTelegramBotToken(string? value) => Set("TelegramBotToken", value);

    public Task SetTelegramChatId(string? value) => Set("TelegramChatId", value);

    public Task SetOpenFluxRef(string? value) => Set("OpenFluxRef", value);

    public Task SetOpenFluxInstallerSha256(string? value) => Set("OpenFluxInstallerSha256", value);

    public Task SetMtgVersion(string? value) => Set("MtgVersion", value);

    public Task SetMtgSha256(string? value) => Set("MtgSha256", value);

    public Task SetMtgArm64Sha256(string? value) => Set("MtgArm64Sha256", value);

    public async Task<string> GetWhitelistSniSuggestions()
    {
        return await Get("WhitelistSniSuggestions") ?? WhitelistSniSuggestions.Default;
    }

    public Task SetWhitelistSniSuggestions(string? value) => Set("WhitelistSniSuggestions", value);

    public async Task SetSubscriptionUpdateHours(int value)
    {
        if (value is < 1 or > 168)
        {
            throw new ValidationException("Интервал обновления должен быть от 1 до 168 часов");
        }

        await Set("SubscriptionUpdateHours", value.ToString());
    }

    public Task<string?> TelegramGeneration(int id) => Get(TelegramAccess.Key(id));

    public async Task<Dictionary<string,(long Up,long Down,DateTime? Seen)>> TelegramTraffic()
    {
        var data=new Dictionary<string,(long Up,long Down,DateTime? Seen)>();
        var rows=await db.Settings.AsNoTracking().Where(s=>s.Key.StartsWith("TelegramTraffic:")).ToListAsync();
        foreach (var row in rows)
        {
            var name=row.Key.Split(':').Last();
            if(row.Value?.Split(',') is not [var a,var b,var c] ||
                !long.TryParse(a,out var up) || !long.TryParse(b,out var down) || !long.TryParse(c,out var ticks)
                || ticks<0 || ticks>DateTime.MaxValue.Ticks) continue;
            var old=data.GetValueOrDefault(name);
            data[name]=(up+old.Up,down+old.Down,ticks>(old.Seen?.Ticks ?? 0) ? new DateTime(ticks,DateTimeKind.Utc) : old.Seen);
        }
        return data;
    }

    private Task<string?> Get(string key)
    {
        return db.Settings.Where(item => item.Key == key).Select(item => item.Value).FirstOrDefaultAsync();
    }

    private async Task Set(string key, string? value)
    {
        var setting = await db.Settings.FindAsync(key);
        if (setting is null)
        {
            db.Settings.Add(new Setting { Key = key, Value = value });
        }
        else
        {
            setting.Value = value;
        }

        await db.SaveChangesAsync();
    }
}

