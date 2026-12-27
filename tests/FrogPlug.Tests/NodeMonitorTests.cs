extern alias AgentAssembly;
using Agent = AgentAssembly::FrogPlug.Agent;
using FrogPlug.Core;
using FrogPlug.Server.Data;
using FrogPlug.Server.Services;
using Microsoft.EntityFrameworkCore;

namespace FrogPlug.Tests;

public sealed class NodeMonitorTests
{
    private sealed class EmptyMainXray : Agent.ICommandRunner
    {
        public Task<Agent.CommandResult> RunAsync(string binary, IReadOnlyList<string> args,
            TimeSpan timeout, CancellationToken token = default)
        {
            Assert.Contains("statsquery", args);
            return Task.FromResult(new Agent.CommandResult(0, "{}", ""));
        }
    }

    [Fact]
    public async Task Isolated_listener_ledger_flows_through_agent_and_panel_exactly_once()
    {
        var path = Path.GetTempFileName();
        try
        {
            // Same totals as the 20-change test. Only synthetic identifiers.
            await File.WriteAllTextAsync(path, """
                {"Epoch":"12345678901234567890123456789012","Users":{"u2":{"Up":3160,"Down":5247460}}}
                """);
            var manager = new Agent.Services.XrayManager(
                Microsoft.Extensions.Options.Options.Create(new Agent.AgentOptions { HysteriaUsagePath=path }),
                new EmptyMainXray(), new Agent.PhysicalFileSystem());
            await using var f = await ServiceFixture.CreateAsync();
            var other = AddUser(f, "one");
            var owner = AddUser(f, "two");
            var node = AddNode(f, "entry");
            await f.Db.SaveChangesAsync();
            var agent = new FakeAgentClient();
            var json = System.Text.Json.JsonSerializerOptions.Web;
            for (int i = 0; i < 3; i++)
            {
                var totals = await manager.GetStatsAsync(true, CancellationToken.None);
                var payload = System.Text.Json.JsonSerializer.Serialize(totals, json);
                agent.Stats[node.Name] = System.Text.Json.JsonSerializer.Deserialize<TrafficStats>(payload, json)!;
                await new NodeMonitor(f.Db, agent, f.Clock).CollectOnce();
            }
            Assert.Equal(0, other.UsedDownloadBytes);
            Assert.Equal(5_247_460, owner.UsedDownloadBytes);
            Assert.Equal(3_160, owner.UsedUploadBytes);
            Assert.Equal(5_247_460, (await f.Db.TrafficHourly.SingleAsync()).DownBytes);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Hysteria_checkpoint_survives_replay_missing_poll_and_quota_crossing()
    {
        await using var f = await ServiceFixture.CreateAsync();
        var user = AddUser(f, "one");
        user.TrafficLimitBytes = 500;
        var node = AddNode(f, "entry");
        await f.Db.SaveChangesAsync();
        var client = new FakeAgentClient();
        var epoch = Guid.NewGuid().ToString("N");
        var usage = new HysteriaUsage(epoch, new() {
            ["u1"] = new(25, 100), ["u1-direct"] = new(150, 100), ["node3"] = new(11, 12) });
        async Task Poll(HysteriaUsage? snapshot, long tcp = 0)
        {
            client.Stats[node.Name] = new TrafficStats(new() { ["u1"] = new(0, tcp) }, Hysteria: snapshot);
            await new NodeMonitor(f.Db, client, f.Clock).CollectOnce();
        }
        await Poll(usage, 40);
        await Poll(usage);
        await Poll(null);
        Assert.Equal(25, user.UsedUploadBytes);
        Assert.Equal(140, user.UsedDownloadBytes);
        usage.Users["u1"] = new(20, 90);
        await Poll(usage);
        usage.Users["u1"] = new(50, 400);
        await Poll(usage);
        Assert.True(user.IsActiveAt(f.Clock.GetUtcNow().UtcDateTime));
        var fresh = new HysteriaUsage(Guid.NewGuid().ToString("N"), new() { ["u1"] = new(1, 9) });
        await Poll(fresh);
        await Poll(usage);
        await Poll(fresh);
        Assert.False(user.IsActiveAt(f.Clock.GetUtcNow().UtcDateTime));
        Assert.Equal(51, user.UsedUploadBytes);
        Assert.Equal(449, user.UsedDownloadBytes);
        Assert.Equal(449, (await f.Db.NodeTrafficDaily.SingleAsync()).DownBytes);
        Assert.Equal(449, (await f.Db.UserTrafficDaily.SingleAsync()).DownBytes);
        Assert.Equal(51, (await f.Db.TrafficHourly.SingleAsync()).UpBytes);
    }

    [Fact]
    public async Task Telegram_counters_are_per_user_and_not_counted_twice()
    {
        await using var f=await ServiceFixture.CreateAsync();
        var a=AddUser(f,"one");
        var b=AddUser(f,"two");
        var n=AddNode(f,"exit");
        await f.Db.SaveChangesAsync();
        var agent=new FakeAgentClient();
        var totals=new Dictionary<string,TrafficStat>{{"u1-mt",new(10,20)},{"u1-web",new(5,7)},{"u2-web",new(22,33)}};
        agent.Stats[n.Name]=new TrafficStats(new(),totals);
        var monitor=new NodeMonitor(f.Db,agent,f.Clock);
        await monitor.CollectOnce();
        await monitor.CollectOnce();
        Assert.Equal(15,a.UsedUploadBytes);
        Assert.Equal(27,a.UsedDownloadBytes);
        Assert.Equal(22,b.UsedUploadBytes);
        Assert.NotNull(a.LastActivityAt);
        totals["u1-web"]=new(8,10);
        await monitor.CollectOnce();
        Assert.Equal(18,a.UsedUploadBytes);
        Assert.Equal(30,a.UsedDownloadBytes);
        Assert.Equal(33,b.UsedDownloadBytes);
        Assert.Equal(8,(await f.Settings.TelegramTraffic())["u1-web"].Up);
    }

    [Fact]
    public async Task Collect_updates_user_traffic_and_activity()
    {
        await using var fixture = await ServiceFixture.CreateAsync();
        var user1 = AddUser(fixture, "one");
        var user2 = AddUser(fixture, "two");
        var node = AddNode(fixture, "node1");
        await fixture.Db.SaveChangesAsync();
        var agent = new FakeAgentClient();
        agent.Stats[node.Name] = new TrafficStats(new Dictionary<string, TrafficStat>
        {
            ["u1"] = new(100, 200), ["u2"] = new(0, 0), ["node2"] = new(5, 5)
        });
        await new NodeMonitor(fixture.Db, agent, fixture.Clock).CollectOnce();
        Assert.Equal(100, user1.UsedUploadBytes);
        Assert.Equal(200, user1.UsedDownloadBytes);
        Assert.Equal(0, user2.UsedUploadBytes + user2.UsedDownloadBytes);
        Assert.Equal(fixture.Clock.GetUtcNow().UtcDateTime, user1.LastActivityAt);
        Assert.Null(user2.LastActivityAt);
    }

    [Fact]
    public async Task Unknown_and_node_emails_are_ignored()
    {
        await using var fixture = await ServiceFixture.CreateAsync();
        var user = AddUser(fixture, "one");
        var node = AddNode(fixture, "node1");
        await fixture.Db.SaveChangesAsync();
        var agent = new FakeAgentClient();
        agent.Stats[node.Name] = new TrafficStats(new Dictionary<string, TrafficStat>
        {
            ["node2"] = new(10, 10), ["u999"] = new(20, 20)
        });
        await new NodeMonitor(fixture.Db, agent, fixture.Clock).CollectOnce();
        Assert.Equal(0, user.UsedUploadBytes + user.UsedDownloadBytes);
        var daily = await fixture.Db.NodeTrafficDaily.SingleAsync();
        Assert.Equal(0, daily.UpBytes + daily.DownBytes);
    }

    [Fact]
    public async Task Daily_rows_accumulate_and_roll_over_by_date()
    {
        await using var fixture = await ServiceFixture.CreateAsync();
        var user = AddUser(fixture, "one");
        var node = AddNode(fixture, "node1");
        await fixture.Db.SaveChangesAsync();
        var agent = new FakeAgentClient();
        agent.Stats[node.Name] = new TrafficStats(new Dictionary<string, TrafficStat> { ["u1"] = new(1, 2) });
        var monitor = new NodeMonitor(fixture.Db, agent, fixture.Clock);
        await monitor.CollectOnce();
        await monitor.CollectOnce();
        fixture.Clock.SetUtcNow(fixture.Clock.GetUtcNow().AddDays(1));
        await monitor.CollectOnce();
        var rows = await fixture.Db.NodeTrafficDaily.OrderBy(item => item.Date).ToListAsync();
        Assert.Equal(2, rows.Count);
        Assert.Equal((long)2, rows[0].UpBytes);
        Assert.Equal((long)4, rows[0].DownBytes);
        Assert.Equal((long)1, rows[1].UpBytes);
        Assert.Equal((long)2, rows[1].DownBytes);
        Assert.Equal(3, user.UsedUploadBytes);
        var userRows = await fixture.Db.UserTrafficDaily.OrderBy(item => item.Date).ToListAsync();
        Assert.Equal(2, userRows.Count);
        Assert.Equal((long)2, userRows[0].UpBytes);
        Assert.Equal((long)4, userRows[0].DownBytes);
        Assert.Equal((long)1, userRows[1].UpBytes);
        var hourlyRows = await fixture.Db.TrafficHourly.OrderBy(item => item.Date).ToListAsync();
        Assert.Equal(2, hourlyRows.Count);
        Assert.Equal((long)2, hourlyRows[0].UpBytes);
        Assert.Equal((long)4, hourlyRows[0].DownBytes);
    }

    [Fact]
    public async Task Multiple_nodes_share_one_hourly_and_user_daily_row()
    {
        await using var fixture = await ServiceFixture.CreateAsync();
        var user = AddUser(fixture, "one");
        var first = AddNode(fixture, "first");
        var second = AddNode(fixture, "second");
        await fixture.Db.SaveChangesAsync();
        var agent = new FakeAgentClient();
        agent.Stats[first.Name] = new TrafficStats(new Dictionary<string, TrafficStat> { ["u1"] = new(10, 20) });
        agent.Stats[second.Name] = new TrafficStats(new Dictionary<string, TrafficStat> { ["u1"] = new(30, 40) });

        await new NodeMonitor(fixture.Db, agent, fixture.Clock).CollectOnce();

        var hourly = await fixture.Db.TrafficHourly.SingleAsync();
        var userDaily = await fixture.Db.UserTrafficDaily.SingleAsync();
        Assert.Equal(40, hourly.UpBytes);
        Assert.Equal(60, hourly.DownBytes);
        Assert.Equal(40, userDaily.UpBytes);
        Assert.Equal(60, userDaily.DownBytes);
        Assert.Equal(40, user.UsedUploadBytes);
        Assert.Equal(60, user.UsedDownloadBytes);
    }

    [Fact]
    public async Task Status_is_saved_and_marks_node_online()
    {
        await using var fixture = await ServiceFixture.CreateAsync();
        var node = AddNode(fixture, "node1");
        var old = fixture.Clock.GetUtcNow().UtcDateTime.AddHours(-1);
        node.LastSeenAt = old;
        await fixture.Db.SaveChangesAsync();
        var agent = new FakeAgentClient();
        agent.Statuses[node.Name] = Status("1.2.3", 12.5, 34.5);
        await new NodeMonitor(fixture.Db, agent, fixture.Clock).CollectOnce();
        Assert.True(node.IsOnline);
        Assert.Equal("1.2.3", node.XrayVersion);
        Assert.Equal(12.5, node.CpuPercent);
        Assert.Equal(34.5, node.MemoryUsedPercent);
        Assert.Equal(fixture.Clock.GetUtcNow().UtcDateTime, node.LastSeenAt);
    }

    [Fact]
    public async Task Failed_node_does_not_stop_other_nodes()
    {
        await using var fixture = await ServiceFixture.CreateAsync();
        var first = AddNode(fixture, "A");
        var second = AddNode(fixture, "B");
        first.LastSeenAt = fixture.Clock.GetUtcNow().UtcDateTime.AddHours(-1);
        await fixture.Db.SaveChangesAsync();
        var agent = new FakeAgentClient();
        agent.ThrowOnStatus.Add(first.Name);
        agent.Statuses[second.Name] = Status("ok", 1, 2);
        await new NodeMonitor(fixture.Db, agent, fixture.Clock).CollectOnce();
        Assert.False(first.IsOnline);
        Assert.Equal(fixture.Clock.GetUtcNow().UtcDateTime.AddHours(-1), first.LastSeenAt);
        Assert.True(second.IsOnline);
    }

    [Fact]
    public async Task Connected_transport_does_not_require_certificate_configuration()
    {
        await using var fixture = await ServiceFixture.CreateAsync();
        var connected = AddNode(fixture, "missing", cert: null);
        AddNode(fixture, "disabled", enabled: false);
        await fixture.Db.SaveChangesAsync();
        var agent = new FakeAgentClient();
        await new NodeMonitor(fixture.Db, agent, fixture.Clock).CollectOnce();
        Assert.Equal([connected.Name], agent.StatusCalls);
        Assert.Equal([connected.Name], agent.StatsCalls);
    }

    private static ClientUser AddUser(ServiceFixture fixture, string name)
    {
        var user = new ClientUser { Name = name, SubscriptionToken = $"token-{name}", CreatedAt = fixture.Clock.GetUtcNow().UtcDateTime };
        fixture.Db.ClientUsers.Add(user);
        return user;
    }

    private static Node AddNode(ServiceFixture fixture, string name, bool enabled = true, string? cert = "cert")
    {
        var keys = RealityKeys.Generate();
        var node = new Node
        {
            Name = name, Address = "127.0.0.1", Country = "RU", Role = NodeRole.Entry, IsEnabled = enabled,
            RealityPrivateKey = keys.PrivateKey,
            RealityPublicKey = keys.PublicKey,
            RealityShortId = "abcdef12",
            AgentUrl = "https://localhost",
            AgentToken = "token",
            AgentCertSha256 = cert,
        };
        fixture.Db.Nodes.Add(node);
        return node;
    }

    private static AgentStatus Status(string version, double cpu, double memory)
    {
        var component = new ComponentStatus(true, true, version);
        return new AgentStatus(version, "host", 1, 0, 1, 1, component, component, component, new OpenFluxStatus(false, []), cpu, memory);
    }
}
