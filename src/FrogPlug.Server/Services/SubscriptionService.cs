using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FrogPlug.Core;
using FrogPlug.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace FrogPlug.Server.Services;

public sealed class SubscriptionService(AppDbContext db, SettingsService settings, IConfiguration? configuration = null)
{
    public const string LinksFormat = "links";
    public const string BalanceFormat = "balance";

    public static string? SelectJsonFormat(string requested, string userAgent) => requested switch
    {
        LinksFormat or BalanceFormat => null,
        "singbox" or "xray" => requested,
        _ when userAgent.Contains("Hiddify", StringComparison.OrdinalIgnoreCase) => "singbox",
        _ => null
    };

    public async Task<string?> GetHappRoutingLink()
    {
        if (!await settings.GetHappRoutingEnabled())
        {
            return null;
        }

        return await settings.GetDirectRuOnDevice()
            ? HappRouting.BuildDirectRuProfile()
            : "happ://routing/off";
    }

    // Сборка подписки для Happ.
    public async Task<(ClientUser? User, string Body, string ProfileTitle, string? SupportUrl, int UpdateHours, string? PublicBaseUrl)> Build(string token, bool balanceOnly = false)
    {
        var user = await db.ClientUsers.FirstOrDefaultAsync(item => item.SubscriptionToken == token);
        var title = await settings.GetProfileTitle();
        if (balanceOnly) title += " · Balance";
        var support = await settings.GetSupportUrl();
        var hours = await settings.GetSubscriptionUpdateHours();
        var baseUrl = await settings.GetPublicBaseUrl();
        if (user is null)
        {
            return (null, string.Empty, title, support, hours, baseUrl);
        }

        user.LastSubscriptionAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        if (!user.IsActiveAt(DateTime.UtcNow))
        {
            const string inactive = "vless://00000000-0000-0000-0000-000000000000@0.0.0.0:1?encryption=none#Подписка неактивна";
            return (user, inactive, title, support, hours, baseUrl);
        }
        var links = await GetLinks(user, balanceOnly);
        if (balanceOnly)
        {
            links = links.Where(item => item.BalanceMember).ToArray();
        }
        var body = string.Join('\n', links.Select(item => item.Link));
        return (user, Convert.ToBase64String(Encoding.UTF8.GetBytes(body)), title, support, hours, baseUrl);
    }

    // Подписка для приложения OpenFlux.
    public Task<IReadOnlyList<SubscriptionLinkEntry>> GetLinks(ClientUser user) => GetLinks(user, false);

    private async Task<IReadOnlyList<SubscriptionLinkEntry>> GetLinks(ClientUser user, bool balanceOnly)
    {
        var nodes = await db.Nodes
            .Where(node => node.IsEnabled && node.Role.HasFlag(NodeRole.Entry))
            .OrderBy(node => node.Role.HasFlag(NodeRole.WhitelistEntry))
            .ThenBy(node => node.Name)
            .ToListAsync();
        var userSpec = new UserSpec { Id = user.Id, Name = user.Name, VlessUuid = user.VlessUuid };
        var links = new List<SubscriptionLinkEntry>();
        var balancePairAdded = false;
        var directRuOnDevice = await settings.GetDirectRuOnDevice();
        var entryCount = nodes.Count(node => node.RealityEnabled || node.XhttpEnabled);
        foreach (var node in nodes)
        {
            var whitelist = node.Role.HasFlag(NodeRole.WhitelistEntry);
            if (whitelist && !user.AllowWhitelist)
            {
                continue;
            }

            if (!whitelist && !user.AllowReality && !user.AllowXhttp)
            {
                continue;
            }

            var spec = ToSpec(node);
            var hasTls = !whitelist
                && node.MaskMode == MaskMode.OwnDomain
                && !string.IsNullOrWhiteSpace(node.Domain)
                && node.RealityEnabled
                && user.AllowReality;
            var xhttpFirst = node.MaskMode == MaskMode.OwnDomain
                && user.AllowXhttp && node.XhttpEnabled
                && !string.IsNullOrWhiteSpace(node.Domain);
            // Pick one complete pair on a single entry. Direct profiles use the
            // same protocol names but different credentials and routing.
            var balanceMember = !balancePairAdded && hasTls && xhttpFirst;

            if (!directRuOnDevice && !whitelist && node.Role.HasFlag(NodeRole.RuExit))
            {
                var directUser = userSpec with { VlessUuid = DirectProfile.UserUuid(user.VlessUuid) };
                if (hasTls)
                {
                    links.Add(new SubscriptionLinkEntry(
                        SubscriptionLinkProtocol.Tls,
                        node.Name,
                        node.Country,
                        VlessLinks.Tls(spec, directUser, NodeRemarks.Direct(spec, user.Name, entryCount > 1))));
                }
                else if (xhttpFirst)
                {
                    links.Add(new SubscriptionLinkEntry(
                        SubscriptionLinkProtocol.Xhttp,
                        node.Name,
                        node.Country,
                        VlessLinks.Xhttp(spec, directUser, NodeRemarks.Direct(spec, user.Name, entryCount > 1))));
                }
                else if (node.RealityEnabled && user.AllowReality)
                {
                    links.Add(new SubscriptionLinkEntry(
                        SubscriptionLinkProtocol.Reality,
                        node.Name,
                        node.Country,
                        VlessLinks.Reality(spec, directUser, NodeRemarks.Direct(spec, user.Name, entryCount > 1))));
                }
            }

            void AddReality(bool primary)
            {
                if (!node.RealityEnabled || !(whitelist || user.AllowReality))
                {
                    return;
                }
                links.Add(new SubscriptionLinkEntry(
                    SubscriptionLinkProtocol.Reality,
                    node.Name,
                    node.Country,
                    VlessLinks.Reality(spec, userSpec, NodeRemarks.Reality(spec, user.Name, entryCount > 1, primary))));
            }

            void AddXhttp(bool primary)
            {
                if (!user.AllowXhttp || !node.XhttpEnabled)
                {
                    return;
                }
                links.Add(new SubscriptionLinkEntry(
                    SubscriptionLinkProtocol.Xhttp,
                    node.Name,
                    node.Country,
                    VlessLinks.Xhttp(spec, userSpec, NodeRemarks.Xhttp(spec, user.Name, entryCount > 1, primary),
                        reuseSingleConnection: balanceOnly && balanceMember),
                    BalanceMember: balanceMember));
            }

            var hasHysteria = ProtocolAvailability.Hysteria2 && user.AllowHysteria && node.HysteriaEnabled;
            if (hasTls)
            {
                links.Add(new SubscriptionLinkEntry(
                    SubscriptionLinkProtocol.Tls,
                    node.Name,
                    node.Country,
                    VlessLinks.Tls(spec, userSpec, NodeRemarks.Reality(spec, user.Name, entryCount > 1, primary: true)),
                    BalanceMember: balanceMember));
                AddXhttp(false);
                balancePairAdded |= balanceMember;
            }
            else if (xhttpFirst)
            {
                AddXhttp(true);
                if (!hasHysteria)
                {
                    AddReality(false);
                }
            }
            else
            {
                AddReality(true);
                AddXhttp(false);
            }

            if (hasHysteria)
            {
                // Advertise the parallel listener without moving the agent-managed UDP service.
                var cascadePort = configuration?.GetValue<int?>($"HysteriaCascadePorts:{node.Id}");
                if (cascadePort is < 1024 or > 65535)
                    throw new InvalidOperationException($"Invalid Hysteria cascade port for node {node.Id}");
                links.Add(new SubscriptionLinkEntry(
                    SubscriptionLinkProtocol.Hysteria,
                    node.Name,
                    node.Country,
                    HysteriaLinks.Build(
                        user.Id.ToString(),
                        user.VlessUuid.ToString(),
                        node.Domain ?? node.Address,
                        cascadePort ?? node.HysteriaPort,
                        NodeRemarks.Hysteria(spec, user.Name, entryCount > 1),
                        // Узлы синхронизируются без salamander: ссылка должна повторять конфигурацию сервера.
                        null,
                        node.HysteriaPinSha256)));
            }
        }

        return links;
    }

    public async Task<OpenFluxSubscriptionResult> BuildOpenFlux(
        string token,
        IReadOnlySet<string> supportedTransports)
    {
        var user = await db.ClientUsers.FirstOrDefaultAsync(item => item.SubscriptionToken == token);
        var title = await settings.GetProfileTitle();
        var support = await settings.GetSupportUrl();
        var updateHours = await settings.GetSubscriptionUpdateHours();
        if (user is null)
        {
            return new OpenFluxSubscriptionResult(null, string.Empty);
        }

        user.LastSubscriptionAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        var status = GetOpenFluxStatus(user, DateTime.UtcNow);
        var profiles = status == "active" && user.AllowWhitelist
            ? await GetOpenFluxProfiles(supportedTransports)
            : [];
        var document = new OpenFluxSubscriptionDocument(
            1,
            title,
            status,
            ToUnixTimeSeconds(user.ExpiresAt),
            updateHours,
            support,
            string.Empty,
            profiles);
        return new OpenFluxSubscriptionResult(
            user,
            JsonSerializer.Serialize(document));
    }

    private async Task<OpenFluxSubscriptionProfile[]> GetOpenFluxProfiles(
        IReadOnlySet<string> supportedTransports)
    {
        var channels = await db.OpenFluxChannels
            .Include(item => item.Node)
            .Where(item => item.IsEnabled && item.Node!.IsEnabled)
            .OrderBy(item => item.Name)
            .ToListAsync();
        return channels
            .Where(channel => SupportsTransport(channel, supportedTransports))
            .Select(channel => ToOpenFluxProfile(channel, supportedTransports))
            .ToArray();
    }

    private static OpenFluxSubscriptionProfile ToOpenFluxProfile(
        OpenFluxChannel channel,
        IReadOnlySet<string> supportedTransports)
    {
        var transports = OpenFluxService.GetTransports(channel)
            .Where(transport => supportedTransports.Contains(transport.Type))
            .ToArray();
        var direct = new OpenFluxTransport(
            "direct",
            Dial: $"{channel.Node!.Address}:{channel.Port}");
        var config = new OpenFluxShareConfig(
            channel.Name,
            true,
            null,
            channel.Key,
            transports.FirstOrDefault()?.Url,
            new[] { direct }.Concat(transports).ToArray());
        return new OpenFluxSubscriptionProfile(
            $"channel-{channel.Id}",
            ChannelName(channel),
            OpenFluxShare.Encode(config));
    }

    private static bool SupportsTransport(
        OpenFluxChannel channel,
        IReadOnlySet<string> supportedTransports)
    {
        return OpenFluxService.GetTransports(channel)
            .Any(transport => supportedTransports.Contains(transport.Type));
    }

    private static string ChannelName(OpenFluxChannel channel)
    {
        return string.IsNullOrWhiteSpace(channel.Node?.Name)
            ? channel.Name
            : $"{channel.Name} · {channel.Node.Name}";
    }

    private static string GetOpenFluxStatus(ClientUser user, DateTime nowUtc)
    {
        if (!user.IsEnabled || user.TrafficLimitBytes is { } limit
            && user.UsedUploadBytes + user.UsedDownloadBytes >= limit)
        {
            return "revoked";
        }

        return user.ExpiresAt is { } expires && expires <= nowUtc
            ? "expired"
            : "active";
    }

    private static long ToUnixTimeSeconds(DateTime? value)
    {
        return value is { } expires
            ? new DateTimeOffset(expires).ToUnixTimeSeconds()
            : 0;
    }

    private static NodeSpec ToSpec(Node node) => new()
    {
        Id = node.Id,
        Name = node.Name,
        Address = node.Address,
        Country = node.Country,
        Roles = node.Role.ToString(),
        IsEnabled = node.IsEnabled,
        Domain = node.Domain,
        RealityEnabled = node.RealityEnabled,
        RealityPort = node.RealityPort,
        MaskMode = node.MaskMode,
        RealitySni = node.RealitySni ?? string.Empty,
        RealityFingerprint = node.RealityFingerprint,
        WhitelistExitNodeId = node.WhitelistExitNodeId,
        RealityPrivateKey = node.RealityPrivateKey,
        RealityPublicKey = node.RealityPublicKey,
        RealityShortId = node.RealityShortId,
        RealityServerName = node.RealityServerName,
        RealityDest = node.RealityDest,
        XhttpPath = node.XhttpPath,
        // Режим XHTTP должен попасть в ссылку подписки, иначе клиент получит значение auto.
        XhttpMode = node.XhttpMode,
        XhttpEnabled = node.XhttpEnabled,
        CascadeUuid = node.CascadeUuid
    };

    public async Task<string?> BuildClientJsonProfile(string token, string format)
    {
        if (!await settings.GetDirectRuOnDevice())
        {
            return null;
        }

        var user = await db.ClientUsers.FirstOrDefaultAsync(item => item.SubscriptionToken == token);
        if (user is null || !user.IsActiveAt(DateTime.UtcNow))
        {
            return null;
        }

        var nodes = await db.Nodes
            .Where(node => node.IsEnabled && node.Role.HasFlag(NodeRole.Entry))
            .OrderBy(node => node.Role.HasFlag(NodeRole.WhitelistEntry))
            .ThenBy(node => node.Name)
            .ToListAsync();

        var specs = nodes
            .Where(node => !node.Role.HasFlag(NodeRole.WhitelistEntry) || user.AllowWhitelist)
            .Select(ToSpec)
            .ToArray();
        var userSpec = new UserSpec { Id = user.Id, Name = user.Name, VlessUuid = user.VlessUuid };

        var extraDirectDomains = await db.RoutingRules
            .Where(rule => rule.IsEnabled
                && (rule.Target == "direct" || rule.Target == "role:RuExit")
                && (rule.MatchType == RoutingMatchType.Domain || rule.MatchType == RoutingMatchType.Full))
            .Select(rule => rule.Value)
            .ToListAsync();

        var json = format.Equals("xray", StringComparison.OrdinalIgnoreCase)
            ? ClientProfileBuilder.BuildXrayDirectRu(specs, userSpec, extraDirectDomains)
            : ClientProfileBuilder.BuildSingBoxDirectRu(specs, userSpec, extraDirectDomains);

        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        user.LastSubscriptionAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        return json;
    }

    private static string Remark(NodeSpec node, bool whitelist)
    {
        return whitelist
            ? $"🛡 Белые списки — {node.Name}"
            : $"🌍 {node.Country} {node.Name}";
    }

}

public enum SubscriptionLinkProtocol
{
    Reality,
    Tls,
    Xhttp,
    Hysteria
}

public sealed record SubscriptionLinkEntry(
    SubscriptionLinkProtocol Protocol,
    string NodeName,
    string CountryCode,
    string Link,
    bool BalanceMember = false);

public sealed record OpenFluxSubscriptionResult(
    ClientUser? User,
    string Body);

public sealed record OpenFluxSubscriptionDocument(
    [property: JsonPropertyName("version")]
    int Version,
    [property: JsonPropertyName("title")]
    string Title,
    [property: JsonPropertyName("status")]
    string Status,
    [property: JsonPropertyName("expires")]
    long Expires,
    [property: JsonPropertyName("updateHours")]
    int UpdateHours,
    [property: JsonPropertyName("support")]
    string? Support,
    [property: JsonPropertyName("announce")]
    string Announce,
    [property: JsonPropertyName("profiles")]
    IReadOnlyList<OpenFluxSubscriptionProfile> Profiles);

public sealed record OpenFluxSubscriptionProfile(
    [property: JsonPropertyName("id")]
    string Id,
    [property: JsonPropertyName("name")]
    string Name,
    [property: JsonPropertyName("link")]
    string Link);
