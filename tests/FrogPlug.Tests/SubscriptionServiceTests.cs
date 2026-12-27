using FrogPlug.Core;
using FrogPlug.Server.Data;
using FrogPlug.Server.Services;
using Microsoft.Extensions.Configuration;

namespace FrogPlug.Tests;

public sealed class SubscriptionServiceTests
{
    [Fact]
    public async Task Cascade_port_changes_only_the_advertised_hysteria_endpoint()
    {
        await using var fixture = await ServiceFixture.CreateAsync();
        var node = await CreateEntryNode(fixture);
        node.Role |= NodeRole.RuExit;
        node.HysteriaEnabled = true;
        node.HysteriaPort = 8443;
        await fixture.Db.SaveChangesAsync();
        var user = await fixture.Clients.Create(new ClientUserInput("parallel", null, AllowHysteria: true));
        var config = new ConfigurationManager();
        var service = new SubscriptionService(fixture.Db, fixture.Settings, config);
        var original = await service.GetLinks(user);
        var pair = await service.Build(user.SubscriptionToken, true);
        Assert.Contains(original, link => link.Link.StartsWith("hysteria2://") && link.Link.Contains(":8443/?"));
        config[$"HysteriaCascadePorts:{node.Id}"] = "18443";
        var updated = await service.GetLinks(user);
        Assert.Equal(original.Select(l => l.Link.Replace(":8443/?", ":18443/?")), updated.Select(l => l.Link));
        Assert.Equal(pair.Body, (await service.Build(user.SubscriptionToken, true)).Body);
        Assert.Equal(8443, node.HysteriaPort);
    }

    [Fact]
    public async Task Balance_keeps_one_regular_pair_without_direct_or_emergency_links()
    {
        await using var fixture = await ServiceFixture.CreateAsync();
        var node = await CreateEntryNode(fixture);
        node.Role |= NodeRole.RuExit;
        node.HysteriaEnabled = true;
        await fixture.Db.SaveChangesAsync();
        await fixture.Settings.SetDirectRuOnDevice(false);
        await fixture.Nodes.Create(new NodeInput("second", "198.51.100.15", "NL", NodeRole.Entry, Domain: "second.example.com"));
        var user = await fixture.Clients.Create(new ClientUserInput("pair", null, AllowHysteria: true));
        var service = new SubscriptionService(fixture.Db, fixture.Settings);

        var full = await service.Build(user.SubscriptionToken);
        var balance = await service.Build(user.SubscriptionToken, balanceOnly: true);
        var all = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(full.Body)).Split('\n');
        var pair = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(balance.Body)).Split('\n');
        Assert.Equal(full.ProfileTitle + " · Balance", balance.ProfileTitle);
        Assert.Contains(all, line => line.StartsWith("hysteria2://"));
        Assert.Contains(all, line => line.Contains(DirectProfile.UserUuid(user.VlessUuid).ToString()));
        Assert.Equal(2, pair.Length);
        Assert.Contains("type=tcp", pair[0]);
        Assert.Contains("type=xhttp", pair[1]);
        Assert.Contains(pair[0], all);
        Assert.DoesNotContain(all, line => line.Contains("&extra="));
        var extra = Assert.Single(new Uri(pair[1]).Query.Split('&').Where(p => p.StartsWith("extra=")));
        Assert.Equal("""{"xmux":{"maxConnections":1,"hMaxRequestTimes":800,"hMaxReusableSecs":1200}}""",
            Uri.UnescapeDataString(extra["extra=".Length..]));
        Assert.Contains(pair[1].Replace("&" + extra, ""), all);
        Assert.All(pair, line =>
        {
            Assert.StartsWith($"vless://{user.VlessUuid}@{node.Address}:", line);
            Assert.Contains("security=tls", line);
        });
    }

    [Theory]
    [InlineData(false, true, MaskMode.OwnDomain)]
    [InlineData(true, false, MaskMode.OwnDomain)]
    [InlineData(true, true, MaskMode.ForeignSite)]
    public async Task Balance_never_substitutes_an_incomplete_or_reality_pair(bool tls, bool xhttp, MaskMode mode)
    {
        await using var fixture = await ServiceFixture.CreateAsync();
        var node = await CreateEntryNode(fixture);
        node.MaskMode = mode;
        await fixture.Db.SaveChangesAsync();
        var user = await fixture.Clients.Create(new ClientUserInput("limited", null, AllowReality: tls, AllowXhttp: xhttp));
        var service = new SubscriptionService(fixture.Db, fixture.Settings);
        var result = await service.Build(user.SubscriptionToken, balanceOnly: true);
        Assert.Empty(result.Body);
        Assert.NotEmpty((await service.Build(user.SubscriptionToken)).Body);
    }

    [Fact]
    public async Task Balance_respects_disabled_users_and_unknown_tokens()
    {
        await using var fixture = await ServiceFixture.CreateAsync();
        await CreateEntryNode(fixture);
        var user = await fixture.Clients.Create(new ClientUserInput("inactive", null));
        user.IsEnabled = false;
        await fixture.Db.SaveChangesAsync();
        var service = new SubscriptionService(fixture.Db, fixture.Settings);
        Assert.Null((await service.Build("bad-token", balanceOnly: true)).User);
        var result = await service.Build(user.SubscriptionToken, balanceOnly: true);
        Assert.DoesNotContain(user.VlessUuid.ToString(), result.Body);
        Assert.Contains("Подписка неактивна", result.Body);
    }

    [Fact]
    public async Task Happ_routing_uses_existing_subscription_switches()
    {
        await using var fixture = await ServiceFixture.CreateAsync();
        var service = new SubscriptionService(fixture.Db, fixture.Settings);

        Assert.StartsWith("happ://routing/onadd/", await service.GetHappRoutingLink());

        await fixture.Settings.SetDirectRuOnDevice(false);
        Assert.Equal("happ://routing/off", await service.GetHappRoutingLink());

        await fixture.Settings.SetHappRoutingEnabled(false);
        Assert.Null(await service.GetHappRoutingLink());
    }

    [Fact]
    public async Task Unknown_token_returns_no_user()
    {
        await using var fixture = await ServiceFixture.CreateAsync();
        var service = new SubscriptionService(fixture.Db, fixture.Settings);

        var result = await service.Build("missing-token");

        Assert.Null(result.User);
        Assert.Equal(string.Empty, result.Body);
    }

    [Fact]
    public async Task Links_include_both_protocols_by_default()
    {
        await using var fixture = await ServiceFixture.CreateAsync();
        await CreateEntryNode(fixture);
        var user = await fixture.Clients.Create(new ClientUserInput("alice", null));
        var service = new SubscriptionService(fixture.Db, fixture.Settings);

        var links = await service.GetLinks(user);

        Assert.Equal(
            [SubscriptionLinkProtocol.Tls, SubscriptionLinkProtocol.Xhttp],
            links.Select(item => item.Protocol));
        Assert.All(links, item => Assert.StartsWith("vless://" + user.VlessUuid, item.Link));
        Assert.All(links, item => Assert.Equal("CZ", item.CountryCode));
    }

    [Fact]
    public async Task Ru_exit_entry_adds_a_separate_direct_reality_profile()
    {
        await using var fixture = await ServiceFixture.CreateAsync();
        var node = await CreateEntryNode(fixture);
        node.Role |= NodeRole.RuExit;
        var user = await fixture.Clients.Create(new ClientUserInput("fast", null));
        await fixture.Db.SaveChangesAsync();
        await fixture.Settings.SetDirectRuOnDevice(false);
        var service = new SubscriptionService(fixture.Db, fixture.Settings);

        var links = await service.GetLinks(user);

        Assert.Equal(3, links.Count);
        Assert.StartsWith($"vless://{DirectProfile.UserUuid(user.VlessUuid)}@", links[0].Link);
        Assert.Contains(Uri.EscapeDataString("Быстрый RU"), links[0].Link);
        Assert.StartsWith($"vless://{user.VlessUuid}@", links[1].Link);
    }

    [Theory]
    [InlineData(true, true, MaskMode.OwnDomain, new[] { "Tls", "Xhttp" })]
    [InlineData(true, false, MaskMode.OwnDomain, new[] { "Tls" })]
    [InlineData(false, true, MaskMode.OwnDomain, new[] { "Tls" })]
    [InlineData(true, true, MaskMode.ForeignSite, new[] { "Reality", "Xhttp" })]
    public async Task Entry_order_preserves_allowed_protocols(
        bool allowXhttp, bool nodeXhttpEnabled, MaskMode maskMode, string[] expected)
    {
        await using var fixture = await ServiceFixture.CreateAsync();
        var node = await CreateEntryNode(fixture);
        node.MaskMode = maskMode;
        node.XhttpEnabled = nodeXhttpEnabled;
        await fixture.Db.SaveChangesAsync();
        var user = await fixture.Clients.Create(new ClientUserInput(
            "order", null, AllowReality: true, AllowXhttp: allowXhttp));
        var service = new SubscriptionService(fixture.Db, fixture.Settings);

        var links = await service.GetLinks(user);

        Assert.Equal(expected, links.Select(link => link.Protocol.ToString()));
        Assert.Contains(Uri.EscapeDataString("· Основной"), links[0].Link);
        if (links.Count > 1)
        {
            Assert.Contains(Uri.EscapeDataString("· Резервный"), links[1].Link);
        }
        Assert.Equal(links.Count, links.Select(link => link.Protocol).Distinct().Count());
        if (allowXhttp && nodeXhttpEnabled && maskMode == MaskMode.OwnDomain)
        {
            Assert.Contains("security=tls", links[0].Link);
        }
    }

    [Fact]
    public async Task Links_skip_disallowed_protocols()
    {
        await using var fixture = await ServiceFixture.CreateAsync();
        await CreateEntryNode(fixture);
        var input = new ClientUserInput("bob", null, AllowReality: false, AllowXhttp: true);
        var user = await fixture.Clients.Create(input);
        var service = new SubscriptionService(fixture.Db, fixture.Settings);

        var links = await service.GetLinks(user);

        var link = Assert.Single(links);
        Assert.Equal(SubscriptionLinkProtocol.Xhttp, link.Protocol);
        Assert.Contains("type=xhttp", link.Link);
    }

    [Fact]
    public async Task Xhttp_link_uses_the_mode_selected_on_the_node()
    {
        await using var fixture = await ServiceFixture.CreateAsync();
        var node = await CreateEntryNode(fixture);
        node.XhttpMode = "stream-up";
        await fixture.Db.SaveChangesAsync();
        var user = await fixture.Clients.Create(new ClientUserInput("xhttp-mode", null));
        var service = new SubscriptionService(fixture.Db, fixture.Settings);

        var link = Assert.Single((await service.GetLinks(user))
            .Where(item => item.Protocol == SubscriptionLinkProtocol.Xhttp));

        Assert.Contains("mode=stream-up", link.Link);
    }

    [Fact]
    public async Task Reality_and_xhttp_links_use_the_fingerprint_selected_on_the_node()
    {
        await using var fixture = await ServiceFixture.CreateAsync();
        var node = await CreateEntryNode(fixture);
        node.RealityFingerprint = "firefox";
        await fixture.Db.SaveChangesAsync();
        var user = await fixture.Clients.Create(new ClientUserInput("fingerprint", null));
        var service = new SubscriptionService(fixture.Db, fixture.Settings);

        var links = await service.GetLinks(user);

        Assert.Equal(2, links.Count);
        Assert.All(links, link => Assert.Contains("&fp=firefox&", link.Link));
    }

    [Fact]
    public async Task Hysteria_only_user_receives_no_link_while_protocol_is_disabled()
    {
        await using var fixture = await ServiceFixture.CreateAsync();
        var node = await CreateEntryNode(fixture);
        node.HysteriaEnabled = true;
        await fixture.Db.SaveChangesAsync();
        var user = await fixture.Clients.Create(new ClientUserInput(
            "hysteria-only", null, AllowReality: false, AllowXhttp: false, AllowHysteria: true));
        var service = new SubscriptionService(fixture.Db, fixture.Settings);

        Assert.Empty(await service.GetLinks(user));
    }

    [Fact]
    public async Task Build_returns_base64_with_only_allowed_links()
    {
        await using var fixture = await ServiceFixture.CreateAsync();
        await CreateEntryNode(fixture);
        var input = new ClientUserInput("carol", null, AllowReality: true, AllowXhttp: false);
        var user = await fixture.Clients.Create(input);
        var service = new SubscriptionService(fixture.Db, fixture.Settings);

        var result = await service.Build(user.SubscriptionToken);

        var body = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(result.Body));
        var line = Assert.Single(body.Split('\n'));
        Assert.Contains("security=tls", line);
    }

    [Fact]
    public async Task Links_skip_protocols_disabled_on_node()
    {
        await using var fixture = await ServiceFixture.CreateAsync();
        var node = await CreateEntryNode(fixture);
        node.RealityEnabled = false;
        node.XhttpEnabled = false;
        await fixture.Db.SaveChangesAsync();
        var user = await fixture.Clients.Create(new ClientUserInput("dora", null));
        var service = new SubscriptionService(fixture.Db, fixture.Settings);

        var links = await service.GetLinks(user);

        Assert.Empty(links);
    }

    [Fact]
    public async Task Whitelist_links_are_ordered_and_limited_to_whitelist_users()
    {
        await using var fixture = await ServiceFixture.CreateAsync();
        await CreateEntryNode(fixture);
        var exit = await fixture.Nodes.Create(new NodeInput("exit", "198.51.100.11", "DE", NodeRole.Exit));
        await fixture.Nodes.Create(new NodeInput("ru-1", "198.51.100.12", "RU", NodeRole.Entry | NodeRole.WhitelistEntry,
            MaskMode: FrogPlug.Core.MaskMode.ForeignSite, RealitySni: "cdn.mos.ru", WhitelistExitNodeId: exit.Id));
        var whitelistOnly = await fixture.Clients.Create(new ClientUserInput("white", null, AllowReality: false, AllowXhttp: false, AllowWhitelist: true));
        var both = await fixture.Clients.Create(new ClientUserInput("both", null, AllowWhitelist: true));
        var service = new SubscriptionService(fixture.Db, fixture.Settings);

        var onlyLinks = await service.GetLinks(whitelistOnly);
        var links = await service.GetLinks(both);

        var only = Assert.Single(onlyLinks);
        Assert.Contains(Uri.EscapeDataString("🇷🇺 white · ru-1 · Основной"), only.Link);
        Assert.Contains(Uri.EscapeDataString("🇨🇿 both · cz-1 · Основной"), links[0].Link);
        Assert.Contains(Uri.EscapeDataString("🇷🇺 both · ru-1 · Резервный"), links.Last().Link);
    }

    [Fact]
    public async Task Openflux_subscription_filters_profiles_by_transport()
    {
        await using var fixture = await ServiceFixture.CreateAsync();
        var node = await fixture.Nodes.Create(new NodeInput("flux", "198.51.100.10", "CZ", NodeRole.Exit));
        fixture.Db.OpenFluxChannels.Add(new OpenFluxChannel
        {
            NodeId = node.Id,
            Name = "telemost",
            Key = new string('a', 64),
            Port = 8445,
            TelemostUrl = "https://telemost.yandex.ru/j/123456"
        });
        fixture.Db.OpenFluxChannels.Add(new OpenFluxChannel
        {
            NodeId = node.Id,
            Name = "mailru",
            Key = new string('b', 64),
            Port = 8446,
            MailruUrl = "https://cloud.mail.ru/public/ab/cdef"
        });
        await fixture.Db.SaveChangesAsync();
        var user = await fixture.Clients.Create(new ClientUserInput("white", null, AllowWhitelist: true));
        var service = new SubscriptionService(fixture.Db, fixture.Settings);

        var result = await service.BuildOpenFlux(user.SubscriptionToken, new HashSet<string> { "telemost" });

        Assert.Contains("\"status\":\"active\"", result.Body);
        Assert.Contains("\"id\":\"channel-1\"", result.Body);
        Assert.DoesNotContain("mailru", result.Body);
    }

    [Fact]
    public async Task Openflux_subscription_returns_expired_status_without_profiles()
    {
        await using var fixture = await ServiceFixture.CreateAsync();
        var user = await fixture.Clients.Create(new ClientUserInput(
            "expired",
            null,
            ExpiresAt: fixture.Clock.GetUtcNow().UtcDateTime.AddMinutes(-1),
            AllowWhitelist: true));
        var service = new SubscriptionService(fixture.Db, fixture.Settings);

        var result = await service.BuildOpenFlux(user.SubscriptionToken, new HashSet<string> { "telemost" });

        Assert.Contains("\"status\":\"expired\"", result.Body);
        Assert.Contains("\"profiles\":[]", result.Body);
    }
    private static async Task<Node> CreateEntryNode(ServiceFixture fixture)
    {
        var input = new NodeInput("cz-1", "198.51.100.10", "CZ", NodeRole.Entry, Domain: "cz.example.com");
        return await fixture.Nodes.Create(input);
    }
}
