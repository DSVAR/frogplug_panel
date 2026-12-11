using System.Text.Json.Nodes;
using FrogPlug.Core;

namespace FrogPlug.Tests;

public sealed class XrayConfigBuilderTests
{
    private static NodeSpec Node(int id, string roles = "Entry", bool enabled = true) => new()
    {
        Id = id,
        Name = $"N{id}",
        Address = $"198.51.100.{id}",
        Country = "CZ",
        Roles = roles,
        IsEnabled = enabled,
        RealityServerName = "example.com",
        RealityDest = "example.com:443",
        RealityPrivateKey = "private",
        RealityPublicKey = "public",
        RealityShortId = "sid",
        CascadeUuid = Guid.Parse($"00000000-0000-0000-0000-{id:000000000000}")
    };

    private static JsonObject Config(NodeSpec self, IReadOnlyList<NodeSpec> nodes, IReadOnlyList<RuleSpec> rules)
    {
        return JsonNode.Parse(XrayConfigBuilder.Build(self, nodes, [], rules))!.AsObject();
    }

    private static JsonArray RoutingRules(JsonObject config)
    {
        return config["routing"]!["rules"]!.AsArray();
    }

    [Fact]
    public void Exit_cascade_works_when_user_xhttp_disabled()
    {
        var entry = Node(1, "Entry, RuExit");
        var exit = Node(2, "Exit") with
        {
            MaskMode = MaskMode.OwnDomain, Domain = "exit.example",
            XhttpEnabled = false, XhttpPath = "/svc", XhttpMode = "packet-up"
        };
        var users = new[] { new UserSpec { Id = 7, VlessUuid = Guid.NewGuid(), IsEnabled = true, AllowXhttp = true } };
        var config = JsonNode.Parse(XrayConfigBuilder.Build(exit, [entry, exit], users, []))!.AsObject();
        var inbounds = config["inbounds"]!.AsArray();
        var xhttp = Assert.Single(inbounds, item => (string?)item!["tag"] == "vless-xhttp")!;
        var client = Assert.Single(xhttp["settings"]!["clients"]!.AsArray())!;
        Assert.Equal("node1", (string?)client["email"]);
        Assert.Equal(entry.CascadeUuid.ToString(), (string?)client["id"]);
        Assert.Null(client["flow"]);
        Assert.Equal("packet-up", (string?)xhttp["streamSettings"]!["xhttpSettings"]!["mode"]);
        Assert.Equal(
            ProxyHeaders.TrustedXForwardedFor,
            xhttp["streamSettings"]!["sockopt"]!["trustedXForwardedFor"]![0]!.GetValue<string>());
        Assert.Equal(["node1"], Emails(inbounds, "vless-reality"));
        var cascadeRule = RoutingRules(config).Single(rule => rule!["user"] is not null)!;
        Assert.Equal("direct", (string?)cascadeRule["outboundTag"]);
    }

    [Fact]
    public void OwnDomain_outbound_xhttp_and_ForeignSite_outbound_reality()
    {
        var self = Node(1, "Entry, RuExit");
        var foreign = Node(2, "Exit") with { MaskMode = MaskMode.ForeignSite };
        var own = Node(3, "Exit") with
        {
            MaskMode = MaskMode.OwnDomain, Domain = "own.example", XhttpPath = "/svc", XhttpMode = "auto"
        };
        var outbounds = Config(self, [self, foreign, own], [])["outbounds"]!.AsArray();
        var ownOut = outbounds.Single(o => (string?)o!["tag"] == "node-3")!;
        var stream = ownOut["streamSettings"]!;
        var destination = ownOut["settings"]!["vnext"]![0]!;
        var user = destination["users"]![0]!;
        Assert.Equal("xhttp", (string?)stream["network"]);
        Assert.Equal("tls", (string?)stream["security"]);
        Assert.Equal("own.example", (string?)stream["tlsSettings"]!["serverName"]);
        Assert.Equal("h2", (string?)stream["tlsSettings"]!["alpn"]![0]);
        Assert.Equal("auto", (string?)stream["xhttpSettings"]!["mode"]);
        Assert.Equal(own.Address, (string?)destination["address"]);
        Assert.Equal(443, (int)destination["port"]!);
        Assert.Equal(self.CascadeUuid.ToString(), (string?)user["id"]);
        Assert.Null(user["flow"]);
        var other = outbounds.Single(o => (string?)o!["tag"] == "node-2")!;
        Assert.Equal("reality", (string?)other["streamSettings"]!["security"]);
        Assert.Null(other["settings"]!["vnext"]![0]!["users"]![0]!["flow"]);
        Assert.True((bool)other["mux"]!["enabled"]!);
    }

    [Fact]
    public void No_api_outbound()
    {
        var config = Config(Node(1), [Node(1)], []);
        var outbounds = config["outbounds"]!.AsArray();
        Assert.DoesNotContain(outbounds, item => (string?)item!["tag"] == "api");
    }

    [Fact]
    public void Api_rule_targets_api_handler()
    {
        var routingRules = RoutingRules(Config(Node(1), [Node(1)], []));

        Assert.Equal("api", (string?)routingRules[0]!["inboundTag"]![0]);
        Assert.Equal("api", (string?)routingRules[0]!["outboundTag"]);
    }

    [Fact]
    public void Self_role_target_is_direct()
    {
        var rules = new[] { new RuleSpec { Kind = "Domain", Value = "x", Target = "role:Entry" } };
        var routingRules = RoutingRules(Config(Node(1), [Node(1)], rules));
        var rule = Assert.Single(routingRules, item => (string?)item!["domain"]?[0] == "domain:x")!;
        Assert.Equal("direct", (string?)rule["outboundTag"]);
    }

    [Fact]
    public void Missing_role_target_is_blocked()
    {
        var rules = new[] { new RuleSpec { Kind = "Domain", Value = "x", Target = "role:Exit" } };
        var routingRules = RoutingRules(Config(Node(1), [Node(1)], rules));
        var rule = Assert.Single(routingRules, item => (string?)item!["domain"]?[0] == "domain:x")!;
        Assert.Equal("block", (string?)rule["outboundTag"]);
    }

    [Fact]
    public void Exit_pool_balances_two_healthy_nodes()
    {
        var main = Node(1, "Entry, RuExit");
        var firstExit = Node(2, "Exit");
        var secondExit = Node(3, "Exit");
        var config = Config(main, [main, firstExit, secondExit], []);

        var balancer = config["routing"]!["balancers"]![0]!;
        Assert.Equal("balancer-exit", (string?)balancer["tag"]);
        Assert.Equal(["node-2", "node-3"], balancer["selector"]!.AsArray().Select(item => (string?)item).ToArray());
        Assert.Equal("roundRobin", (string?)balancer["strategy"]!["type"]);
        Assert.Equal("block", (string?)balancer["fallbackTag"]);
        Assert.Equal("balancer-exit", (string?)RoutingRules(config).Last()!["balancerTag"]);
        Assert.NotNull(config["burstObservatory"]);
    }

    [Fact]
    public void Ru_entry_accepts_direct_profile_and_routes_it_without_cascade()
    {
        var main = Node(1, "Entry, RuExit");
        var exit = Node(2, "Exit");
        var user = new UserSpec
        {
            Id = 7,
            VlessUuid = Guid.Parse("11111111-1111-1111-1111-111111111111"),
            AllowReality = true
        };

        var config = JsonNode.Parse(XrayConfigBuilder.Build(main, [main, exit], [user], []))!.AsObject();
        var inbounds = config["inbounds"]!.AsArray();
        var reality = inbounds.Single(item => (string?)item!["tag"] == "vless-reality")!;
        var directClient = reality["settings"]!["clients"]!.AsArray()
            .Single(item => (string?)item!["email"] == DirectProfile.UserEmail(user.Id))!;
        var directRule = RoutingRules(config)
            .Single(rule => rule!["user"] is JsonArray users && users.Any(value => (string?)value == DirectProfile.UserEmail(user.Id)))!;

        Assert.Equal(DirectProfile.UserUuid(user.VlessUuid).ToString(), (string?)directClient["id"]);
        Assert.Equal("direct", (string?)directRule["outboundTag"]);
        Assert.Equal("node-2", (string?)RoutingRules(config).Last()!["outboundTag"]);
    }

    [Fact]
    public void Single_exit_is_used_without_balancer()
    {
        var main = Node(1, "Entry, RuExit");
        var exit = Node(2, "Exit");
        var config = Config(main, [main, exit], []);

        Assert.Null(config["routing"]!["balancers"]);
        Assert.Equal("node-2", (string?)RoutingRules(config).Last()!["outboundTag"]);
        Assert.Null(config["burstObservatory"]);
    }

    [Fact]
    public void Russian_main_blocks_foreign_traffic_without_exits()
    {
        var main = Node(1, "Entry, RuExit");
        var config = Config(main, [main], []);

        Assert.Equal("block", (string?)RoutingRules(config).Last()!["outboundTag"]);
    }

    [Fact]
    public void Disabled_node_has_no_outbound()
    {
        var rules = new[] { new RuleSpec { Kind = "Domain", Value = "x", Target = "node:2" } };
        var config = Config(Node(1), [Node(1), Node(2, enabled: false)], rules);
        Assert.DoesNotContain(config["outbounds"]!.AsArray(), item => (string?)item!["tag"] == "node-2");
    }

    [Fact]
    public void Control_plane_status_does_not_change_the_cascade_config()
    {
        var main = Node(1, "Entry, RuExit");
        var offline = Node(2, "Exit") with { IsOnline = false };
        var healthy = Node(3, "Exit");

        var offlineConfig = XrayConfigBuilder.Build(main, [main, offline, healthy], [], []);
        var onlineConfig = XrayConfigBuilder.Build(main, [main, offline with { IsOnline = true }, healthy], [], []);
        var config = JsonNode.Parse(offlineConfig)!.AsObject();

        Assert.Contains(config["outbounds"]!.AsArray(), item => (string?)item!["tag"] == "node-2");
        Assert.Equal(offlineConfig, onlineConfig);
    }

    [Fact]
    public void Reality_accepts_sing_box_client_versions()
    {
        var config = Config(Node(1), [Node(1)], []);
        var reality = Assert.Single(config["inbounds"]!.AsArray(),
            inbound => (string?)inbound!["tag"] == "vless-reality")!;

        Assert.Equal("1.0.0", (string?)reality["streamSettings"]!["realitySettings"]!["minClientVer"]);
    }

    [Fact]
    public void Xhttp_requires_domain()
    {
        var config = Config(Node(1), [Node(1)], []);
        Assert.DoesNotContain(config["inbounds"]!.AsArray(), item => (string?)item!["tag"] == "vless-xhttp");
    }

    [Fact]
    public void Xhttp_with_domain_is_present()
    {
        var node = Node(1) with { Domain = "vpn.example" };
        var config = Config(node, [node], []);
        Assert.Contains(config["inbounds"]!.AsArray(), item => (string?)item!["tag"] == "vless-xhttp");
    }

    [Fact]
    public void Issued_xhttp_link_matches_inbound_path_and_mode()
    {
        var node = Node(1) with
        {
            MaskMode = MaskMode.OwnDomain,
            Domain = "vpn.example",
            XhttpPath = "/service",
            XhttpMode = "stream-one"
        };
        var user = new UserSpec { Id = 7, VlessUuid = Guid.Parse("11111111-1111-1111-1111-111111111111"), AllowXhttp = true };
        var config = JsonNode.Parse(XrayConfigBuilder.Build(node, [node], [user], []))!.AsObject();
        var inbound = Assert.Single(config["inbounds"]!.AsArray(), item => (string?)item!["tag"] == "vless-xhttp")!;
        var settings = inbound["streamSettings"]!["xhttpSettings"]!;
        var link = VlessLinks.Xhttp(node, user, "test");

        Assert.Equal("/service", (string?)settings["path"]);
        Assert.Equal("stream-one", (string?)settings["mode"]);
        Assert.Contains("type=xhttp", link);
        Assert.Contains("path=%2Fservice", link);
        Assert.Contains("mode=stream-one", link);
        Assert.Contains("security=tls", link);
    }

    [Fact]
    public void Entry_to_own_domain_exit_uses_the_exit_xhttp_contract()
    {
        var entry = Node(1, "Entry, RuExit");
        var exit = Node(2, "Exit") with
        {
            MaskMode = MaskMode.OwnDomain,
            Domain = "exit.example",
            XhttpPath = "/exit-path",
            XhttpMode = "stream-up"
        };
        var user = new UserSpec { Id = 7, VlessUuid = Guid.NewGuid(), AllowReality = true, AllowXhttp = true };

        var entryConfig = JsonNode.Parse(XrayConfigBuilder.Build(entry, [entry, exit], [user], []))!.AsObject();
        var outbound = Assert.Single(entryConfig["outbounds"]!.AsArray(), item => (string?)item!["tag"] == "node-2")!;
        Assert.Equal("xhttp", (string?)outbound["streamSettings"]!["network"]);
        Assert.Equal("exit.example", (string?)outbound["streamSettings"]!["tlsSettings"]!["serverName"]);
        Assert.Equal("/exit-path", (string?)outbound["streamSettings"]!["xhttpSettings"]!["path"]);
        Assert.Equal("stream-up", (string?)outbound["streamSettings"]!["xhttpSettings"]!["mode"]);
        Assert.Equal(entry.CascadeUuid.ToString(), (string?)outbound["settings"]!["vnext"]![0]!["users"]![0]!["id"]);

        var exitConfig = JsonNode.Parse(XrayConfigBuilder.Build(exit, [entry, exit], [user], []))!.AsObject();
        var inbound = Assert.Single(exitConfig["inbounds"]!.AsArray(), item => (string?)item!["tag"] == "vless-xhttp")!;
        Assert.Equal("/exit-path", (string?)inbound["streamSettings"]!["xhttpSettings"]!["path"]);
        Assert.Equal("stream-up", (string?)inbound["streamSettings"]!["xhttpSettings"]!["mode"]);
        Assert.Contains(inbound["settings"]!["clients"]!.AsArray(), item => (string?)item!["id"] == entry.CascadeUuid.ToString());
    }

    [Fact]
    public void Xhttp_only_entry_keeps_reality_transport_without_reality_users()
    {
        var node = Node(1) with
        {
            MaskMode = MaskMode.OwnDomain,
            Domain = "vpn.example",
            RealityEnabled = false
        };
        var user = new UserSpec { Id = 1, VlessUuid = Guid.NewGuid(), AllowXhttp = true };
        var config = JsonNode.Parse(XrayConfigBuilder.Build(node, [node], [user], []))!;
        var inbounds = config["inbounds"]!.AsArray();
        var transport = Assert.Single(inbounds, item => (string?)item!["tag"] == "vless-reality")!;

        Assert.Empty(transport["settings"]!["clients"]!.AsArray());
        Assert.Equal(NodePorts.CaddyTls, (int)transport["settings"]!["fallbacks"]![0]!["dest"]!);
        Assert.Equal(1, (int)transport["settings"]!["fallbacks"]![0]!["xver"]!);
        Assert.Equal(["u1"], Emails(inbounds, "vless-xhttp"));
    }

    [Fact]
    public void Foreign_site_xhttp_fallback_stays_on_the_internal_xhttp_port()
    {
        var node = Node(1) with
        {
            MaskMode = MaskMode.ForeignSite,
            Domain = null,
            RealitySni = "mask.example"
        };
        var user = new UserSpec { Id = 1, VlessUuid = Guid.NewGuid(), AllowXhttp = true };

        var config = JsonNode.Parse(XrayConfigBuilder.Build(node, [node], [user], []))!.AsObject();
        var transport = Assert.Single(config["inbounds"]!.AsArray(), item => (string?)item!["tag"] == "vless-reality")!;

        Assert.Equal(NodePorts.Xhttp, (int)transport["settings"]!["fallbacks"]![0]!["dest"]!);
        Assert.Null(transport["settings"]!["fallbacks"]![0]!["xver"]);
    }

    [Fact]
    public void Cascade_rule_precedes_regular_rule()
    {
        var rules = new[]
        {
            new RuleSpec { Order = 1, Kind = "Domain", Value = "ads", Target = "block" },
            new RuleSpec { Order = 2, Kind = "Domain", Value = "x", Target = "node:2" }
        };
        var config = Config(Node(1), [Node(1), Node(2)], rules);
        var routingRules = RoutingRules(config);
        Assert.Equal("api", (string?)routingRules[0]!["outboundTag"]);
        Assert.Equal("block", (string?)routingRules[1]!["outboundTag"]);
        var regularRule = Assert.Single(routingRules, item => (string?)item!["domain"]?[0] == "domain:x")!;
        Assert.Equal("node-2", (string?)regularRule["outboundTag"]);
    }

    [Fact]
    public void Disabled_users_are_not_in_inbound_clients()
    {
        var active = new UserSpec { Id = 1, VlessUuid = Guid.NewGuid() };
        var disabled = new UserSpec { Id = 2, VlessUuid = Guid.NewGuid(), IsEnabled = false };
        var config = JsonNode.Parse(XrayConfigBuilder.Build(Node(1), [Node(1)], [active, disabled], []))!.AsObject();
        var clients = config["inbounds"]![1]!["settings"]!["clients"]!.AsArray();
        Assert.Contains(clients, item => (string?)item!["email"] == "u1");
        Assert.DoesNotContain(clients, item => (string?)item!["email"] == "u2");
    }

    [Fact]
    public void Users_are_added_only_to_allowed_inbounds()
    {
        var self = Node(1) with { Domain = "cz.example.com", XhttpPath = "/x" };
        UserSpec[] users =
        [
            new() { Id = 1, VlessUuid = Guid.NewGuid(), AllowReality = true, AllowXhttp = false },
            new() { Id = 2, VlessUuid = Guid.NewGuid(), AllowReality = false, AllowXhttp = true }
        ];

        var json = XrayConfigBuilder.Build(self, [self], users, []);
        var inbounds = JsonNode.Parse(json)!["inbounds"]!.AsArray();

        Assert.Equal(["u1"], Emails(inbounds, "vless-reality"));
        Assert.Equal(["u2"], Emails(inbounds, "vless-xhttp"));
    }

    [Fact]
    public void Reality_off_omits_user_clients()
    {
        var self = Node(1) with { RealityEnabled = false };
        var user = new UserSpec { Id = 1, VlessUuid = Guid.NewGuid() };

        var inbounds = JsonNode.Parse(XrayConfigBuilder.Build(self, [self], [user], []))!["inbounds"]!.AsArray();

        Assert.DoesNotContain(inbounds, item => (string?)item!["tag"] == "vless-reality");
    }

    [Fact]
    public void Reality_off_keeps_cascade_inbound_without_user_clients()
    {
        var exit = Node(1, "Exit") with { RealityEnabled = false };
        var entry = Node(2);
        var user = new UserSpec { Id = 1, VlessUuid = Guid.NewGuid() };
        var rules = new[] { new RuleSpec { Kind = "Domain", Value = "example.com", Target = "node:1" } };

        var inbounds = JsonNode.Parse(XrayConfigBuilder.Build(exit, [exit, entry], [user], rules))!["inbounds"]!.AsArray();

        Assert.Equal(["node2"], Emails(inbounds, "vless-reality"));
    }

    [Fact]
    public void Xhttp_off_omits_inbound()
    {
        var self = Node(1) with { Domain = "cz.example.com", XhttpEnabled = false };

        var inbounds = JsonNode.Parse(XrayConfigBuilder.Build(self, [self], [], []))!["inbounds"]!.AsArray();

        Assert.DoesNotContain(inbounds, item => (string?)item!["tag"] == "vless-xhttp");
    }

    [Fact]
    public void Whitelist_entry_routes_users_to_its_exit()
    {
        var entry = Node(1, "Entry, WhitelistEntry") with { WhitelistExitNodeId = 2 };
        var exit = Node(2, "Exit");
        var config = Config(entry, [entry, exit], []);

        Assert.Contains(config["outbounds"]!.AsArray(), item => (string?)item!["tag"] == "node-2");
        Assert.Equal("node-2", (string?)RoutingRules(config).Last()!["outboundTag"]);
    }

    [Fact]
    public void Exit_accepts_whitelist_entry_cascade_uuid()
    {
        var entry = Node(1, "Entry, WhitelistEntry") with { WhitelistExitNodeId = 2 };
        var exit = Node(2, "Exit");
        var inbounds = JsonNode.Parse(XrayConfigBuilder.Build(exit, [entry, exit], [], []))!["inbounds"]!.AsArray();

        Assert.Contains(Emails(inbounds, "vless-reality"), email => email == "node1");
    }

    private static string?[] Emails(JsonArray inbounds, string tag)
    {
        var inbound = inbounds.Single(item => (string?)item!["tag"] == tag)!;
        return inbound["settings"]!["clients"]!.AsArray().Select(item => (string?)item!["email"]).ToArray();
    }
}
