using System.Text.Json.Nodes;
using FrogPlug.Core;

namespace FrogPlug.Tests;

public sealed class ClientProfileBuilderTests
{
    [Fact]
    public void SingBox_profile_routes_ru_domains_direct_and_rest_to_proxy()
    {
        var node = new NodeSpec
        {
            Id = 1,
            Name = "MAIN",
            Address = "198.51.100.10",
            Roles = "Entry,RuExit",
            RealityEnabled = true,
            RealitySni = "example.com",
            RealityPublicKey = "pub-key",
            RealityShortId = "abcd1234",
            RealityFingerprint = "chrome"
        };
        var user = new UserSpec
        {
            Id = 7,
            Name = "alice",
            VlessUuid = Guid.Parse("11111111-1111-1111-1111-111111111111")
        };

        var json = ClientProfileBuilder.BuildSingBoxDirectRu([node], user);
        var doc = JsonNode.Parse(json)!;

        Assert.Equal("proxy", (string?)doc["route"]!["final"]);
        var rules = doc["route"]!["rules"]!.AsArray();
        Assert.Equal("direct", (string?)rules[0]!["outbound"]);
        Assert.Contains(".ru", rules[1]!["domain_suffix"]!.AsArray().Select(item => (string?)item));
        Assert.Contains("rknchecker.com", rules[1]!["domain_suffix"]!.AsArray().Select(item => (string?)item));
    }

    [Fact]
    public void Xray_profile_routes_ru_domains_and_geoip_direct()
    {
        var node = new NodeSpec
        {
            Id = 1,
            Name = "MAIN",
            Address = "198.51.100.10",
            Roles = "Entry,RuExit",
            RealityEnabled = true,
            RealitySni = "example.com",
            RealityPublicKey = "pub-key",
            RealityShortId = "abcd1234",
            RealityFingerprint = "chrome"
        };
        var user = new UserSpec
        {
            Id = 7,
            Name = "alice",
            VlessUuid = Guid.Parse("11111111-1111-1111-1111-111111111111")
        };

        var json = ClientProfileBuilder.BuildXrayDirectRu([node], user);
        var doc = JsonNode.Parse(json)!;

        var rules = doc["routing"]!["rules"]!.AsArray();
        Assert.Equal("direct", (string?)rules[0]!["outboundTag"]);
        Assert.Contains("geoip:ru", rules[0]!["ip"]!.AsArray().Select(item => (string?)item));
        Assert.Contains("geosite:category-ru", rules[1]!["domain"]!.AsArray().Select(item => (string?)item));
        Assert.Equal("proxy", (string?)rules[2]!["outboundTag"]);
        var outbounds = doc["outbounds"]!.AsArray();
        Assert.Contains(outbounds, item => (string?)item!["tag"] == "proxy-xhttp");
    }
}
