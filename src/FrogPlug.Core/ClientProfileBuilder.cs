using System.Text.Json;

namespace FrogPlug.Core;

public static class ClientProfileBuilder
{
    private static readonly string[] DirectDomainSuffixes =
    [
        ".ru",
        ".su",
        ".xn--p1ai",
        ".tatar",
        "rknchecker.com",
        "rknchecker.org",
        "yandex.com",
        "vk.com",
        "vk.me",
        "userapi.com",
        "ok.ru",
        "mail.ru",
        "ozon.ru",
        "wildberries.ru",
        "wb.ru",
        "avito.ru",
        "gosuslugi.ru",
        "2ip.ru",
        "2ip.io",
        "sypexgeo.net"
    ];

    public static string BuildSingBoxDirectRu(
        IReadOnlyList<NodeSpec> nodes,
        UserSpec user,
        IReadOnlyList<string>? extraDirectDomains = null)
    {
        var outbounds = new List<object>();
        var proxyTags = new List<string>();

        foreach (var node in nodes)
        {
            if (node.RealityEnabled && (user.AllowReality || (node.HasRole("WhitelistEntry") && user.AllowWhitelist)))
            {
                var tag = $"reality-{node.Id}";
                proxyTags.Add(tag);
                var serverName = node.MaskMode == MaskMode.OwnDomain
                    ? (node.Domain ?? string.Empty)
                    : node.RealitySni;
                outbounds.Add(new
                {
                    type = "vless",
                    tag,
                    server = node.Address,
                    server_port = NodePorts.Public,
                    uuid = user.VlessUuid.ToString(),
                    flow = "xtls-rprx-vision",
                    tls = new
                    {
                        enabled = true,
                        server_name = serverName,
                        utls = new
                        {
                            enabled = true,
                            fingerprint = node.RealityFingerprint
                        },
                        reality = new
                        {
                            enabled = true,
                            public_key = node.RealityPublicKey,
                            short_id = node.RealityShortId
                        }
                    }
                });
            }
        }

        if (proxyTags.Count == 0)
        {
            return string.Empty;
        }

        var selectorOutbounds = new List<string> { "auto" };
        selectorOutbounds.AddRange(proxyTags);

        outbounds.Insert(0, new
        {
            type = "selector",
            tag = "proxy",
            outbounds = selectorOutbounds,
            @default = "auto"
        });
        outbounds.Insert(1, new
        {
            type = "urltest",
            tag = "auto",
            outbounds = proxyTags,
            url = "https://cp.cloudflare.com/generate_204",
            interval = "3m"
        });
        outbounds.Add(new { type = "direct", tag = "direct" });
        outbounds.Add(new { type = "block", tag = "block" });

        var domainSuffixes = DirectDomainSuffixes
            .Concat(extraDirectDomains ?? [])
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Select(d => d.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var config = new
        {
            inbounds = new object[]
            {
                new
                {
                    type = "tun",
                    tag = "tun-in",
                    inet4_address = "172.19.0.1/30",
                    auto_route = true,
                    strict_route = true,
                    sniff = true
                }
            },
            outbounds,
            route = new
            {
                auto_detect_interface = true,
                rules = new object[]
                {
                    new { ip_is_private = true, outbound = "direct" },
                    new { domain_suffix = domainSuffixes, outbound = "direct" }
                },
                final = "proxy"
            }
        };

        return JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true });
    }

    public static string BuildXrayDirectRu(
        IReadOnlyList<NodeSpec> nodes,
        UserSpec user,
        IReadOnlyList<string>? extraDirectDomains = null)
    {
        var primary = nodes.FirstOrDefault(node =>
            (node.RealityEnabled && (user.AllowReality || (node.HasRole("WhitelistEntry") && user.AllowWhitelist)))
            || (node.XhttpEnabled && user.AllowXhttp));
        if (primary is null)
        {
            return string.Empty;
        }

        var serverName = primary.MaskMode == MaskMode.OwnDomain
            ? (primary.Domain ?? string.Empty)
            : primary.RealitySni;

        var hasReality = primary.RealityEnabled && (user.AllowReality || (primary.HasRole("WhitelistEntry") && user.AllowWhitelist));
        var hasXhttp = primary.XhttpEnabled && user.AllowXhttp;
        var outbounds = new List<object>();

        if (hasReality)
        {
            outbounds.Add(new
            {
                tag = "proxy",
                protocol = "vless",
                settings = new
                {
                    vnext = new[]
                    {
                        new
                        {
                            address = primary.Address,
                            port = NodePorts.Public,
                            users = new[]
                            {
                                new
                                {
                                    id = user.VlessUuid.ToString(),
                                    encryption = "none",
                                    flow = "xtls-rprx-vision"
                                }
                            }
                        }
                    }
                },
                streamSettings = new
                {
                    network = "tcp",
                    security = "reality",
                    realitySettings = new
                    {
                        serverName,
                        fingerprint = primary.RealityFingerprint,
                        publicKey = primary.RealityPublicKey,
                        shortId = primary.RealityShortId
                    }
                }
            });
        }

        if (hasXhttp)
        {
            object xhttpStream = primary.MaskMode == MaskMode.OwnDomain
                ? new
                {
                    network = "xhttp",
                    security = "tls",
                    tlsSettings = new
                    {
                        serverName,
                        alpn = new[] { "h2" },
                        fingerprint = primary.RealityFingerprint
                    },
                    xhttpSettings = new
                    {
                        path = primary.XhttpPath,
                        mode = string.IsNullOrWhiteSpace(primary.XhttpMode) ? "auto" : primary.XhttpMode
                    }
                }
                : new
                {
                    network = "xhttp",
                    security = "reality",
                    realitySettings = new
                    {
                        serverName,
                        fingerprint = primary.RealityFingerprint,
                        publicKey = primary.RealityPublicKey,
                        shortId = primary.RealityShortId
                    },
                    xhttpSettings = new
                    {
                        path = primary.XhttpPath,
                        mode = string.IsNullOrWhiteSpace(primary.XhttpMode) ? "auto" : primary.XhttpMode
                    }
                };

            outbounds.Add(new
            {
                tag = hasReality ? "proxy-xhttp" : "proxy",
                protocol = "vless",
                settings = new
                {
                    vnext = new[]
                    {
                        new
                        {
                            address = primary.Address,
                            port = NodePorts.Public,
                            users = new[]
                            {
                                new
                                {
                                    id = user.VlessUuid.ToString(),
                                    encryption = "none"
                                }
                            }
                        }
                    }
                },
                streamSettings = xhttpStream
            });
        }

        outbounds.Add(new { tag = "direct", protocol = "freedom" });
        outbounds.Add(new { tag = "block", protocol = "blackhole" });

        var config = new
        {
            inbounds = new object[]
            {
                new
                {
                    tag = "socks",
                    port = 10808,
                    listen = "127.0.0.1",
                    protocol = "socks",
                    settings = new { auth = "noauth", udp = true },
                    sniffing = new { enabled = true, destOverride = new[] { "http", "tls", "quic" } }
                }
            },
            outbounds,
            routing = new
            {
                domainStrategy = "IPIfNonMatch",
                rules = new object[]
                {
                    new { type = "field", ip = new[] { "geoip:private", "geoip:ru" }, outboundTag = "direct" },
                    new
                    {
                        type = "field",
                        domain = new[]
                        {
                            "geosite:category-ru",
                            "geosite:yandex",
                            "geosite:vk",
                            "geosite:mailru",
                            "domain:ru",
                            "domain:su",
                            "domain:xn--p1ai",
                            "domain:tatar",
                            "domain:rknchecker.com",
                            "domain:rknchecker.org",
                            "domain:2ip.ru",
                            "domain:2ip.io",
                            "domain:sypexgeo.net",
                            "domain:gosuslugi.ru"
                        }
                        .Concat((extraDirectDomains ?? [])
                            .Where(d => !string.IsNullOrWhiteSpace(d))
                            .Select(d => $"domain:{d.Trim()}"))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray(),
                        outboundTag = "direct"
                    },
                    new { type = "field", port = "0-65535", outboundTag = "proxy" }
                }
            }
        };

        return JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true });
    }
}
