using FrogPlug.Core;
using Xunit;

namespace FrogPlug.Tests;

public sealed class XrayClientDiffTests
{
    [Theory]
    [InlineData("sticky")]
    [InlineData("leastLoad")]
    public void Membership_and_rekeys_are_dynamic_but_not_policy_changes(string strategy)
    {
        var entry = new NodeSpec { Id=1, Roles="Entry, RuExit", Name="main", Address="192.0.2.1",
            Domain="main.example.org", CascadeUuid=Guid.NewGuid(), XhttpPath="/test" };
        var nodes = new[] { entry, entry with { Id=3, Roles="Exit", Address="192.0.2.3" },
            entry with { Id=4, Roles="Exit", Address="192.0.2.4" } };
        var users = Enumerable.Range(1,10).Select(i => new UserSpec { Id=i, VlessUuid=Guid.NewGuid() }).ToArray();
        string Build(UserSpec[] u) => XrayConfigBuilder.Build(entry, nodes, u, [], strategy);
        var before = Build(users);
        var after = Build(users[..9]);
        foreach (var update in new[] { XrayClientDiff.Compare(before, after), XrayClientDiff.Compare(after, before) })
        {
            Assert.True(update.IsClientOnlyChange);
            Assert.True(update.UpdateRoutes);
            Assert.Equal(3, update.Changes.Count);
        }
        var rekey = XrayClientDiff.Compare(before, Build([..users[..9], users[9] with { VlessUuid=Guid.NewGuid() }]));
        Assert.True(rekey.IsClientOnlyChange);
        Assert.False(rekey.UpdateRoutes);
        Assert.All(rekey.Changes, change =>
        {
            Assert.Contains("u10", change.RemovedEmails);
            Assert.Contains(change.AddedClients, c => (string?)c["email"] == "u10");
        });
        Assert.False(XrayClientDiff.Compare(before, after.Replace("geoip:private", "geoip:ru")).IsClientOnlyChange);
    }

    [Fact]
    public void Finds_added_and_removed_clients_per_inbound()
    {
        var current = Config(["u1", "u2"], ["node1"]);
        var next = Config(["u2", "u3"], ["node1", "node2"]);

        var result = XrayClientDiff.Compare(current, next);

        Assert.True(result.IsClientOnlyChange);
        Assert.Equal(["u1"], result.Changes.Single(item => item.Tag == "vless-reality").RemovedEmails);
        Assert.Equal(["u3"], result.Changes.Single(item => item.Tag == "vless-reality").AddedClients
            .Select(item => item["email"]!.GetValue<string>()));
        Assert.Equal(["node2"], result.Changes.Single(item => item.Tag == "cascade").AddedClients
            .Select(item => item["email"]!.GetValue<string>()));
    }

    [Fact]
    public void Non_client_change_requires_full_restart()
    {
        var current = Config(["u1"], []);
        var next = Config(["u1"], []).Replace(
            "\"port\": 443",
            "\"port\": 444",
            StringComparison.Ordinal);

        var result = XrayClientDiff.Compare(current, next);

        Assert.False(result.IsClientOnlyChange);
    }

    private static string Config(string[] reality, string[] cascade)
    {
        return $$"""
        {
          "inbounds": [
            {
              "tag": "vless-reality",
              "port": 443,
              "settings": {
                "clients": [
        {{string.Join(",\n", reality.Select(email => $$"""{"email":"{{email}}","id":"{{email}}"}"""))}}
                ]
              }
            },
            {
              "tag": "cascade",
              "settings": {
                "clients": [
        {{string.Join(",\n", cascade.Select(email => $$"""{"email":"{{email}}","id":"{{email}}"}"""))}}
                ]
              }
            }
          ]
        }
        """;
    }
}
