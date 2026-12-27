using System.Text.Json;
using System.Text.Json.Serialization;

namespace FrogPlug.Core;

public static class XrayConfigBuilder
{
    public static string Build(
        NodeSpec self,
        IReadOnlyList<NodeSpec> allNodes,
        IReadOnlyList<UserSpec> activeUsers,
        IReadOnlyList<RuleSpec> rules,
        string exitBalanceStrategy = "leastLoad")
    {
        // IsOnline — кратковременное состояние управляющего туннеля, а не
        // доступность data plane. Не включаем его в конфиг: иначе любой reconnect
        // меняет JSON и перезапускает Xray на всех нодах.
        var enabledNodes = allNodes.Where(node => node.IsEnabled).ToArray();
        var cascadeNodes = enabledNodes
            .Where(node => node.Id != self.Id)
            .Where(node => CascadesTo(node, self, rules, enabledNodes))
            .ToArray();
        var inbounds = new List<object>
        {
            new { tag = "api", listen = "127.0.0.1", port = NodePorts.Api, protocol = "dokodemo-door", settings = new { address = "127.0.0.1" } }
        };
        // Настройка входа Reality.
        var hasUserRealityInbound = self.RealityEnabled && self.HasRole("Entry");
        var userXhttp = self.XhttpEnabled && self.HasRole("Entry") &&
            (self.MaskMode == MaskMode.ForeignSite || !string.IsNullOrWhiteSpace(self.Domain));
        var cascadeNeedsXhttp = self.MaskMode == MaskMode.OwnDomain
            && !string.IsNullOrWhiteSpace(self.Domain) && cascadeNodes.Length > 0;
        var xhttpInbound = userXhttp || cascadeNeedsXhttp;
        var xhttpClients = new List<object>();
        if (userXhttp)
        {
            xhttpClients.AddRange(activeUsers
                .Where(user => user.IsEnabled && user.AllowXhttp)
                .Select(user => new { id = user.VlessUuid, email = $"u{user.Id}" }));
            if (self.HasRole("RuExit") && !self.HasRole("WhitelistEntry"))
            {
                xhttpClients.AddRange(activeUsers
                    .Where(user => user.IsEnabled && user.AllowXhttp)
                    .Select(user => new
                    {
                        id = DirectProfile.UserUuid(user.VlessUuid),
                        email = DirectProfile.UserEmail(user.Id)
                    }));
            }
        }
        if (cascadeNeedsXhttp)
        {
            xhttpClients.AddRange(cascadeNodes
                .Select(node => new { id = node.CascadeUuid, email = $"node{node.Id}" }));
        }
        var realityClients = new List<object>();
        if (hasUserRealityInbound)
        {
            realityClients.AddRange(activeUsers
                .Where(user => user.IsEnabled && (user.AllowReality || (self.HasRole("WhitelistEntry") && user.AllowWhitelist)))
                .Select(user => new { id = user.VlessUuid, email = $"u{user.Id}", flow = "xtls-rprx-vision" }));
            if (self.HasRole("RuExit") && !self.HasRole("WhitelistEntry"))
            {
                realityClients.AddRange(activeUsers
                    .Where(user => user.IsEnabled && user.AllowReality)
                    .Select(user => new
                    {
                        id = DirectProfile.UserUuid(user.VlessUuid),
                        email = DirectProfile.UserEmail(user.Id),
                        flow = "xtls-rprx-vision"
                    }));
            }
        }

        // Каскад на другие ноды (без flow, т.к. исходящий каскад использует mux).
        realityClients.AddRange(cascadeNodes
            .Select(node => new { id = node.CascadeUuid, email = $"node{node.Id}" }));

        // XHTTP использует Reality-транспорт и при отключённом протоколе Reality.
        if (hasUserRealityInbound || xhttpInbound || cascadeNodes.Length > 0)
        {
            // XHTTP внутри Reality через fallback.
            // TLS-XHTTP на own-domain должен сначала попасть в Caddy: он снимает TLS и проксирует h2c на XHTTP.
            var fallbackPort = self.MaskMode == MaskMode.OwnDomain
                ? NodePorts.CaddyTls
                : NodePorts.Xhttp;
            // Caddy accepts only loopback PROXY protocol connections.  Xray's
            // fallback needs its own xver flag; realitySettings.xver applies to
            // the camouflage destination, not to this fallback hop.
            var fallback = self.MaskMode == MaskMode.OwnDomain
                ? new Dictionary<string, object> { ["dest"] = fallbackPort, ["xver"] = 1 }
                : new Dictionary<string, object> { ["dest"] = fallbackPort };
            object realitySettingsBlock = xhttpInbound
                ? new { clients = realityClients, decryption = "none", fallbacks = new[] { fallback } }
                : new { clients = realityClients, decryption = "none" };
            inbounds.Add(new
            {
                tag = "vless-reality",
                listen = "127.0.0.1",
                port = NodePorts.Reality,
                protocol = "vless",
                settings = realitySettingsBlock,
                streamSettings = new
                {
                    network = "tcp",
                    security = "reality",
                    sockopt = new { acceptProxyProtocol = true },
                    realitySettings = new
                    {
                        dest = RealityDestination(self),
                        xver = self.MaskMode == MaskMode.OwnDomain ? 1 : 0,
                        // Совместимость Reality с клиентами sing-box.
                        minClientVer = "1.0.0",
                        serverNames = new[] { RealityServerName(self) },
                        privateKey = self.RealityPrivateKey,
                        shortIds = new[] { self.RealityShortId }
                    }
                },
                sniffing = new { enabled = true, destOverride = new[] { "http", "tls", "quic" }, routeOnly = true }
            });
            if (xhttpInbound)
            {
                inbounds.Add(new
                {
                    tag = "vless-xhttp",
                    listen = "127.0.0.1",
                    port = NodePorts.Xhttp,
                    protocol = "vless",
                    settings = new
                    {
                        clients = xhttpClients,
                        decryption = "none"
                    },
                    streamSettings = new
                    {
                        network = "xhttp",
                        security = "none",
                        // The inbound is loopback-only. Caddy overwrites this marker before proxying,
                        // so Xray can safely use the client address from X-Forwarded-For.
                        sockopt = new { trustedXForwardedFor = new[] { ProxyHeaders.TrustedXForwardedFor } },
                        // Входящий XHTTP обязан совпадать с режимом ссылки и каскада.
                        xhttpSettings = new
                        {
                            path = self.XhttpPath,
                            mode = string.IsNullOrWhiteSpace(self.XhttpMode) ? "auto" : self.XhttpMode
                        }
                    },
                    sniffing = new { enabled = true, destOverride = new[] { "http", "tls", "quic" }, routeOnly = true }
                });
            }
        }

        if (self.HasRole("Entry") && self.MaskMode == MaskMode.OwnDomain && !string.IsNullOrWhiteSpace(self.Domain))
        {
            var tlsClients = new List<object>();
            tlsClients.AddRange(activeUsers
                .Where(user => user.IsEnabled && (user.AllowReality || user.AllowXhttp || (self.HasRole("WhitelistEntry") && user.AllowWhitelist)))
                .Select(user => new { id = user.VlessUuid, email = $"u{user.Id}" }));
            if (self.HasRole("RuExit") && !self.HasRole("WhitelistEntry"))
            {
                tlsClients.AddRange(activeUsers
                    .Where(user => user.IsEnabled && (user.AllowReality || user.AllowXhttp))
                    .Select(user => new
                    {
                        id = DirectProfile.UserUuid(user.VlessUuid),
                        email = DirectProfile.UserEmail(user.Id)
                    }));
            }
            if (tlsClients.Count > 0)
            {
                inbounds.Add(new
                {
                    tag = "vless-tls",
                    listen = "0.0.0.0",
                    port = NodePorts.VlessTls,
                    protocol = "vless",
                    settings = new
                    {
                        clients = tlsClients,
                        decryption = "none"
                    },
                    streamSettings = new
                    {
                        network = "tcp",
                        security = "tls",
                        tlsSettings = new
                        {
                            alpn = new[] { "http/1.1" },
                            certificates = new[]
                            {
                                new
                                {
                                    certificateFile = $"/var/lib/frogplug/.local/share/caddy/certificates/acme-v02.api.letsencrypt.org-directory/{self.Domain}/{self.Domain}.crt",
                                    keyFile = $"/var/lib/frogplug/.local/share/caddy/certificates/acme-v02.api.letsencrypt.org-directory/{self.Domain}/{self.Domain}.key"
                                }
                            }
                        }
                    },
                    sniffing = new { enabled = true, destOverride = new[] { "http", "tls", "quic" }, routeOnly = true }
                });
            }
        }

        inbounds.Add(new
        {
            tag = "socks-local",
            listen = "127.0.0.1",
            port = NodePorts.Socks,
            protocol = "socks",
            settings = new { auth = "noauth", udp = true },
            sniffing = new { enabled = true, destOverride = new[] { "http", "tls", "quic" } }
        });

        // Xray-balancer pools.
        var useExitPoolByDefault = self.HasRole("Entry") && self.HasRole("RuExit") && !self.HasRole("WhitelistEntry");
        var rolePools = BuildRolePools(self, enabledNodes, rules, useExitPoolByDefault);
        var targets = rules.Where(rule => rule.IsEnabled)
            .SelectMany(rule => NodesForTarget(rule.Target, self, enabledNodes))
            .Append(WhitelistExitTarget(self, enabledNodes))
            .Where(target => target.StartsWith("node-", StringComparison.Ordinal))
            .Concat(rolePools.Values.SelectMany(pool => pool.Select(node => $"node-{node.Id}")))
            .Distinct()
            .ToArray();
        // Bound unacknowledged cascade data: Linux's default can retain a dead
        // mux connection for ~15 minutes. Do not apply this to users' direct traffic.
        var cascadeSockopt = new { tcpNoDelay = true, tcpKeepAliveInterval = 30, tcpUserTimeout = 15000 };
        var outbounds = new List<object>
        {
            new
            {
                tag = "direct",
                protocol = "freedom",
                settings = new { domainStrategy = "UseIPv4" },
                streamSettings = new { sockopt = new { tcpNoDelay = true, tcpKeepAliveInterval = 30 } }
            },
            new { tag = "block", protocol = "blackhole" }
        };
        var mediaOutbounds = new Dictionary<string, object>();
        foreach (var target in targets)
        {
            var id = int.Parse(target[5..]);
            var node = enabledNodes.First(item => item.Id == id);
            // Служебный XHTTP-каскад.
            if (node.MaskMode == MaskMode.OwnDomain && !string.IsNullOrWhiteSpace(node.Domain))
            {
                outbounds.Add(new
                {
                    tag = target,
                    protocol = "vless",
                    settings = new
                    {
                        vnext = new[]
                        {
                            new
                            {
                                address = node.CascadeAddress ?? node.Address,
                                port = node.CascadePort,
                                users = new[] { new { id = self.CascadeUuid, encryption = "none" } }
                            }
                        }
                    },
                    streamSettings = new
                    {
                        network = "xhttp",
                        security = "tls",
                        sockopt = cascadeSockopt,
                        tlsSettings = new
                        {
                            serverName = node.Domain,
                            alpn = new[] { "h2" },
                            fingerprint = node.RealityFingerprint
                        },
                        // Каскад обязан использовать тот же режим, что и входящий XHTTP ноды.
                        xhttpSettings = new { path = node.XhttpPath, mode = node.XhttpMode }
                    }
                });
                continue;
            }
            var cascade = new
            {
                tag = target,
                protocol = "vless",
                settings = new
                {
                    vnext = new[]
                    {
                        new
                        {
                            address = node.CascadeAddress ?? node.Address,
                            port = node.CascadePort,
                            users = new[] { new { id = self.CascadeUuid, encryption = "none" } }
                        }
                    }
                },
                mux = new
                {
                    enabled = true,
                    // A pool can isolate bulk TCP streams while retaining warm mux connections.
                    concurrency = node.CascadeMuxConcurrency is >= 1 and <= 128
                        ? node.CascadeMuxConcurrency
                        : throw new ArgumentOutOfRangeException(nameof(node.CascadeMuxConcurrency)),
                    xudpConcurrency = 8
                },
                streamSettings = new
                {
                    network = "tcp",
                    security = "reality",
                    sockopt = cascadeSockopt,
                    realitySettings = new
                    {
                        serverName = RealityServerName(node),
                        password = node.RealityPublicKey,
                        shortId = node.RealityShortId,
                        fingerprint = node.RealityFingerprint
                    }
                }
            };
            outbounds.Add(cascade);
            mediaOutbounds[target] = new
            {
                tag = "ig-" + target, cascade.protocol, cascade.settings, cascade.streamSettings,
                mux = new { cascade.mux.enabled, cascade.mux.concurrency, cascade.mux.xudpConcurrency, xudpProxyUDP443 = "allow" }
            };
        }

        var stickyGroups = BuildStickyExitGroups(exitBalanceStrategy, rolePools, activeUsers);
        var balancers = rolePools
            .Where(pair => pair.Value.Count > 1)
            .SelectMany(pair =>
            {
                if (stickyGroups.Length > 0 && string.Equals(pair.Key, "Exit", StringComparison.OrdinalIgnoreCase))
                {
                    return stickyGroups.Select(group => new
                    {
                        tag = group.Tag,
                        selector = new[] { $"node-{group.Primary.Id}" },
                        fallbackTag = $"node-{group.Fallback.Id}",
                        strategy = BalanceStrategy("leastLoad", 1)
                    });
                }

                return
                [
                    new
                    {
                        tag = BalancerTag(pair.Key),
                        selector = pair.Value.Select(node => $"node-{node.Id}").ToArray(),
                        fallbackTag = "block",
                        strategy = BalanceStrategy(exitBalanceStrategy)
                    }
                ];
            })
            .ToArray();

        // Routing rules.
        var routingRules = new List<object>
        {
            new { type = "field", inboundTag = new[] { "api" }, outboundTag = "api" },
            new { type = "field", ip = new[] { "geoip:private" }, outboundTag = "block" }
        };
        var blockRules = rules.Where(rule => rule.IsEnabled && string.Equals(rule.Target, "block", StringComparison.OrdinalIgnoreCase))
            .OrderBy(rule => rule.Order);
        routingRules.AddRange(CompactExactDomains(blockRules.Select(rule => ToRoutingRule(rule, RouteDestination.Outbound("block")))));
        var cascadeEmails = cascadeNodes.Select(node => $"node{node.Id}").ToArray();
        if (cascadeEmails.Length > 0)
        {
            routingRules.Add(new { type = "field", user = cascadeEmails, outboundTag = "direct" });
        }
        if (self.HasRole("Entry") && self.HasRole("RuExit") && !self.HasRole("WhitelistEntry"))
        {
            var directEmails = activeUsers
                .Where(user => user.IsEnabled && (user.AllowReality || user.AllowXhttp))
                .Select(user => DirectProfile.UserEmail(user.Id))
                .ToArray();
            if (directEmails.Length > 0)
            {
                routingRules.Add(new { type = "field", user = directEmails, outboundTag = "direct" });
            }
        }
        var nonBlockRules = rules.Where(rule => rule.IsEnabled &&
            !string.Equals(rule.Target, "block", StringComparison.OrdinalIgnoreCase));
        if (self.HasRole("WhitelistEntry"))
        {
            nonBlockRules = nonBlockRules.Where(rule => string.Equals(rule.Target, "direct", StringComparison.OrdinalIgnoreCase));
        }

        routingRules.AddRange(CompactExactDomains(nonBlockRules
            .OrderBy(rule => rule.Order)
            .Select(rule => ToRoutingRule(rule, ResolveRouteTarget(rule.Target, self, enabledNodes, rolePools))))
            .SelectMany(rule => ExpandStickyExitRule(rule, stickyGroups)));
        var whitelistExit = WhitelistExitTarget(self, enabledNodes);
        if (whitelistExit.StartsWith("node-", StringComparison.Ordinal))
        {
            routingRules.Add(new { type = "field", inboundTag = new[] { "vless-reality", "vless-xhttp", "vless-tls" }, outboundTag = whitelistExit });
        }
        else if (useExitPoolByDefault)
        {
            routingRules.AddRange(ExpandStickyExitRule(ToDefaultExitRule(ResolveRouteTarget("role:Exit", self, enabledNodes, rolePools)), stickyGroups));
        }
        else if (self.HasRole("Entry") && !self.HasRole("WhitelistEntry"))
        {
            // Для Entry-нод без RuExit тоже отправляем оставшийся клиентский трафик в Exit-пул.
            routingRules.AddRange(ExpandStickyExitRule(ToDefaultExitRule(ResolveRouteTarget("role:Exit", self, enabledNodes, rolePools)), stickyGroups));
        }

        // Separate tags keep the default UDP/443 policy on all non-Instagram destinations.
        // Keep the original rule order, user affinity and fallback on both exits.
        if (stickyGroups.Length > 0 && stickyGroups.All(g =>
            mediaOutbounds.ContainsKey($"node-{g.Primary.Id}") && mediaOutbounds.ContainsKey($"node-{g.Fallback.Id}")))
        {
            var stickyTags = stickyGroups.Select(g => g.Tag).ToHashSet();
            var hasInstagram = routingRules.OfType<RoutingObject>().Any(r =>
                r.balancerTag != null && stickyTags.Contains(r.balancerTag) && r.domain?.Any(IsInstagramDomain) == true);
            if (hasInstagram)
            {
                var mediaPools = balancers.Where(b => stickyTags.Contains(b.tag)).Select(b => new
                {
                    tag = "ig-" + b.tag,
                    selector = b.selector.Select(tag => "ig-" + tag).ToArray(),
                    fallbackTag = "ig-" + b.fallbackTag,
                    b.strategy
                }).ToArray();
                balancers = [.. balancers, .. mediaPools];
                foreach (var tag in mediaPools.SelectMany(b => b.selector.Append(b.fallbackTag)).Distinct())
                    outbounds.Add(mediaOutbounds[tag[3..]]);
                for (int i = routingRules.Count - 1; i >= 0; i--)
                {
                    if (routingRules[i] is not RoutingObject r || r.balancerTag == null || !stickyTags.Contains(r.balancerTag))
                        continue;
                    var domains = r.domain?.Where(IsInstagramDomain).ToArray();
                    if (r.port?.Split(',').Contains("443") == true || r.inboundTag != null)
                        domains = InstagramQuicDomains;
                    if (domains is { Length: > 0 })
                    {
                        routingRules.Insert(i, r with { network = "udp", port = "443", domain = domains, balancerTag = "ig-" + r.balancerTag });
                        if (r.port?.Split(',').Contains("443") == true || r.inboundTag != null)
                            routingRules.Insert(i + 1, r with { network = "udp", port = "443", domain = null, ip = InstagramQuicIps, balancerTag = "ig-" + r.balancerTag });
                    }
                }
            }
        }

        var routing = new Dictionary<string, object>
        {
            ["domainStrategy"] = "IPIfNonMatch",
            ["rules"] = routingRules
        };
        if (balancers.Length > 0)
        {
            routing["balancers"] = balancers;
        }
        var config = new Dictionary<string, object>
        {
            // Журналы ротационно ограничиваются агентом; ключи и конфиг в них не пишем.
            ["log"] = new
            {
                loglevel = "warning",
                access = "/var/lib/frogplug/logs/xray-access.log",
                error = "/var/lib/frogplug/logs/xray-error.log"
            },
            // Статистика трафика и API ядра.
            ["api"] = new { tag = "api", services = new[] { "StatsService", "HandlerService", "RoutingService" } },
            ["stats"] = new { },
            ["policy"] = new
            {
                levels = new Dictionary<string, object>
                {
                    ["0"] = new { connIdle = 300, statsUserUplink = true, statsUserDownlink = true }
                },
                system = new
                {
                    statsInboundUplink = true,
                    statsInboundDownlink = true,
                    statsOutboundUplink = true,
                    statsOutboundDownlink = true
                }
            },
            ["inbounds"] = inbounds,
            ["outbounds"] = outbounds,
            ["routing"] = routing
        };
        if (balancers.Length > 0)
        {
            config["burstObservatory"] = new
            {
                subjectSelector = balancers.SelectMany(item => item.selector).ToArray(),
                pingConfig = new
                {
                    destination = "https://cp.cloudflare.com/generate_204",
                    interval = "15s",
                    sampling = 4,
                    timeout = "5s"
                }
            };
        }
        return JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true });
    }

    private static object BalanceStrategy(string strategy, int expected = 2) => strategy switch
    {
        "roundRobin" or "leastPing" => new { type = strategy },
        // leastPing ignores failed samples when calculating latency. A fast but
        // failing exit must not win over a stable one. Keep both qualified exits
        // available, but exclude >25% probe failures or RTT >=3 seconds.
        _ => new
        {
            type = "leastLoad",
            settings = new { expected, maxRTT = "3s", tolerance = 0.25 }
        }
    };

    private static Dictionary<string, List<NodeSpec>> BuildRolePools(
        NodeSpec self,
        IReadOnlyList<NodeSpec> nodes,
        IReadOnlyList<RuleSpec> rules,
        bool useExitPoolByDefault)
    {
        var roles = rules.Where(rule => rule.IsEnabled && rule.Target.StartsWith("role:", StringComparison.OrdinalIgnoreCase))
            .Select(rule => rule.Target[5..])
            .Append(useExitPoolByDefault ? "Exit" : string.Empty)
            .Where(role => !string.IsNullOrWhiteSpace(role))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        return roles.ToDictionary(
            role => role,
            role => NodesForRole(role, self, nodes).ToList(),
            StringComparer.OrdinalIgnoreCase);
    }

    private static RouteDestination ResolveRouteTarget(
        string target,
        NodeSpec self,
        IReadOnlyList<NodeSpec> nodes,
        IReadOnlyDictionary<string, List<NodeSpec>> rolePools)
    {
        if (string.Equals(target, "direct", StringComparison.OrdinalIgnoreCase))
        {
            return RouteDestination.Outbound("direct");
        }
        if (target.StartsWith("role:", StringComparison.OrdinalIgnoreCase))
        {
            var role = target[5..];
            var pool = rolePools.GetValueOrDefault(role) ?? [];
            if (pool.Count > 1)
            {
                return RouteDestination.Balancer(BalancerTag(role));
            }
            if (pool.Count == 1)
            {
                return RouteDestination.Outbound($"node-{pool[0].Id}");
            }
            return self.HasRole(role) ? RouteDestination.Outbound("direct") : RouteDestination.Outbound("block");
        }
        if (target.StartsWith("node:", StringComparison.OrdinalIgnoreCase) && int.TryParse(target[5..], out var id))
        {
            if (id == self.Id)
            {
                return RouteDestination.Outbound("direct");
            }

            if (nodes.Any(item => item.Id == id))
            {
                return RouteDestination.Outbound($"node-{id}");
            }

            return RouteDestination.Outbound("block");
        }
        if (string.Equals(target, "block", StringComparison.OrdinalIgnoreCase))
        {
            return RouteDestination.Outbound("block");
        }

        return RouteDestination.Outbound("block");
    }

    private static string RealityServerName(NodeSpec node)
    {
        return node.MaskMode == MaskMode.OwnDomain
            ? node.Domain ?? string.Empty
            : node.RealitySni;
    }

    private static string RealityDestination(NodeSpec node)
    {
        return node.MaskMode == MaskMode.OwnDomain
            ? $"127.0.0.1:{NodePorts.CaddyTls}"
            : $"{node.RealitySni}:443";
    }

    private static bool CascadesTo(
        NodeSpec source,
        NodeSpec destination,
        IReadOnlyList<RuleSpec> rules,
        IReadOnlyList<NodeSpec> nodes)
    {
        // MAIN: не-RU трафик по умолчанию идёт в зарубежный Exit.
        if (source.HasRole("Entry") && source.HasRole("RuExit") && destination.HasRole("Exit"))
        {
            return true;
        }

        if (source.HasRole("WhitelistEntry") && source.WhitelistExitNodeId == destination.Id)
        {
            return true;
        }

        return rules.Where(rule => rule.IsEnabled)
            .SelectMany(rule => NodesForTarget(rule.Target, source, nodes))
            .Any(target => target == $"node-{destination.Id}");
    }

    private static string WhitelistExitTarget(NodeSpec self, IReadOnlyList<NodeSpec> nodes)
    {
        return self.HasRole("WhitelistEntry") && self.WhitelistExitNodeId is { } id && nodes.Any(node => node.Id == id)
            ? $"node-{id}"
            : "direct";
    }

    private static IEnumerable<string> NodesForTarget(string target, NodeSpec self, IReadOnlyList<NodeSpec> nodes)
    {
        if (target.StartsWith("role:", StringComparison.OrdinalIgnoreCase))
        {
            return NodesForRole(target[5..], self, nodes).Select(node => $"node-{node.Id}");
        }
        if (target.StartsWith("node:", StringComparison.OrdinalIgnoreCase) && int.TryParse(target[5..], out var id) && id != self.Id && nodes.Any(node => node.Id == id))
        {
            return [$"node-{id}"];
        }
        return [];
    }

    private static IEnumerable<NodeSpec> NodesForRole(string role, NodeSpec self, IReadOnlyList<NodeSpec> nodes)
    {
        var pool = nodes.Where(node => node.Id != self.Id && node.HasRole(role));
        if (role.Equals("GoogleExit", StringComparison.OrdinalIgnoreCase) && !pool.Any())
        {
            pool = nodes.Where(node => node.Id != self.Id && node.HasRole("Exit"));
        }
        return pool;
    }

    private static string BalancerTag(string role) => $"balancer-{role.ToLowerInvariant()}";

    // Merge only adjacent exact-host rules with the same destination. Never cross
    // a different target, a broader match, or the built-in user/private guards.
    private static IEnumerable<RoutingObject> CompactExactDomains(IEnumerable<RoutingObject> rules)
    {
        RoutingObject? pending = null;
        var domains = new List<string>();
        foreach (var rule in rules)
        {
            var exact = rule.domain is { Length: 1 } && rule.domain[0].StartsWith("full:", StringComparison.Ordinal);
            if (pending is not null && (!exact || pending.outboundTag != rule.outboundTag || pending.balancerTag != rule.balancerTag))
            {
                pending.domain = domains.ToArray();
                yield return pending;
                pending = null;
                domains.Clear();
            }
            if (exact)
            {
                pending ??= rule;
                domains.Add(rule.domain![0]);
            }
            else
            {
                yield return rule;
            }
        }
        if (pending is not null)
        {
            pending.domain = domains.ToArray();
            yield return pending;
        }
    }

    private static RoutingObject ToRoutingRule(RuleSpec rule, RouteDestination destination)
    {
        var field = new RoutingObject { type = "field", outboundTag = destination.OutboundTag, balancerTag = destination.BalancerTag };
        switch (rule.Kind.ToLowerInvariant())
        {
            case "geosite":
                field.domain = new[] { $"geosite:{rule.Value}" };
                break;
            case "geoip":
                field.ip = new[] { $"geoip:{rule.Value}" };
                break;
            case "domain":
                field.domain = new[] { $"domain:{rule.Value}" };
                break;
            case "full":
                field.domain = new[] { $"full:{rule.Value}" };
                break;
            case "ip":
                field.ip = new[] { rule.Value };
                break;
            case "port":
                field.port = rule.Value;
                break;
            case "protocol":
                field.protocol = new[] { rule.Value };
                break;
        }
        return field;
    }

    private static StickyExitGroup[] BuildStickyExitGroups(
        string strategy,
        IReadOnlyDictionary<string, List<NodeSpec>> rolePools,
        IReadOnlyList<UserSpec> activeUsers)
    {
        if (!string.Equals(strategy, "sticky", StringComparison.OrdinalIgnoreCase) ||
            !rolePools.TryGetValue("Exit", out var exitPool) ||
            exitPool.Count < 2)
        {
            return [];
        }

        var enabledUsers = activeUsers.Where(user => user.IsEnabled).OrderBy(user => user.Id).ToArray();
        if (enabledUsers.Length == 0)
        {
            return [];
        }

        var groups = new List<StickyExitGroup>(exitPool.Count);
        for (var i = 0; i < exitPool.Count; i++)
        {
            var primary = exitPool[i];
            var fallback = exitPool[(i + 1) % exitPool.Count];
            var users = enabledUsers
                .Where(user => Math.Abs(user.Id) % exitPool.Count == i)
                .Select(user => $"u{user.Id}")
                .ToArray();
            if (users.Length > 0)
            {
                groups.Add(new StickyExitGroup($"balancer-exit-prefer-{primary.Id}", primary, fallback, users));
            }
        }

        return groups.ToArray();
    }

    private static IEnumerable<RoutingObject> ExpandStickyExitRule(RoutingObject rule, StickyExitGroup[] stickyGroups)
    {
        if (stickyGroups.Length == 0 || !string.Equals(rule.balancerTag, "balancer-exit", StringComparison.Ordinal))
        {
            yield return rule;
            yield break;
        }

        foreach (var group in stickyGroups)
        {
            yield return rule with { balancerTag = group.Tag, user = group.Users };
        }
    }

    private static RoutingObject ToDefaultExitRule(RouteDestination destination) => new()
    {
        type = "field",
        inboundTag = new[] { "vless-reality", "vless-xhttp", "vless-tls" },
        outboundTag = destination.OutboundTag,
        balancerTag = destination.BalancerTag
    };

    private sealed record StickyExitGroup(string Tag, NodeSpec Primary, NodeSpec Fallback, string[] Users);

    // Keep hostnames scoped to Instagram media and the shared Graph API.
    // Generic Facebook CDNs and netseer telemetry retain their existing policy.
    private static readonly string[] InstagramQuicDomains =
    [
        "domain:instagram.com",
        "domain:cdninstagram.com",
        "full:graph.facebook.com",
        "regexp:^instagram-[a-z0-9-]+[.]fbcdn[.]net$",
        "regexp:^scontent(-[a-z0-9-]+)?[.]xx[.]fbcdn[.]net$",
        "regexp:^edge-ig-[a-z0-9-]+[.]facebook[.]com$",
    ];

    // Use geoip:facebook from geoip.dat so raw Meta video CDN IPs stay covered when QUIC SNI sniffing misses.
    private static readonly string[] InstagramQuicIps =
    [
        "geoip:facebook",
    ];

    private static bool IsInstagramDomain(string pattern)
    {
        if (!pattern.StartsWith("full:") && !pattern.StartsWith("domain:")) return false;
        var host = pattern[(pattern.IndexOf(':') + 1)..].TrimEnd('.').ToLowerInvariant();
        return InstagramQuicDomains.Any(rule =>
            rule.StartsWith("regexp:", StringComparison.Ordinal)
                ? System.Text.RegularExpressions.Regex.IsMatch(host, rule[7..], System.Text.RegularExpressions.RegexOptions.NonBacktracking)
                : rule.StartsWith("full:", StringComparison.Ordinal)
                    ? pattern.StartsWith("full:", StringComparison.Ordinal) && host == rule[5..]
                    : host == rule[7..] || host.EndsWith("." + rule[7..], StringComparison.Ordinal));
    }

    private sealed record RoutingObject
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? network { get; init; }
        public string type { get; init; } = "field";
        public string? outboundTag { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? balancerTag { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string[]? user { get; init; }
        public string[]? domain { get; set; }
        public string[]? ip { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string[]? protocol { get; set; }
        public string? port { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string[]? inboundTag { get; init; }
    }

    private sealed record RouteDestination(string? OutboundTag, string? BalancerTag)
    {
        public static RouteDestination Outbound(string tag) => new(tag, null);
        public static RouteDestination Balancer(string tag) => new(null, tag);
    }
}
