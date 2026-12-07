using System.Text;
using System.Text.Json.Nodes;
using FrogPlug.Core;

namespace FrogPlug.Tests;

public sealed class HappRoutingTests
{
    [Fact]
    public void Direct_ru_profile_is_a_valid_onadd_deeplink()
    {
        var link = HappRouting.BuildDirectRuProfile();
        const string prefix = "happ://routing/onadd/";

        Assert.StartsWith(prefix, link);
        var json = Encoding.UTF8.GetString(Convert.FromBase64String(link[prefix.Length..]));
        var profile = JsonNode.Parse(json)!;

        Assert.Equal("true", (string?)profile["GlobalProxy"]);
        Assert.Equal("77.88.8.8", (string?)profile["DomesticDNSIP"]);
        Assert.Contains("geosite:category-ru", profile["DirectSites"]!.AsArray().Select(item => (string?)item));
        Assert.Contains("regexp:.*\\.ru$", profile["DirectSites"]!.AsArray().Select(item => (string?)item));
        Assert.Contains("geoip:ru", profile["DirectIp"]!.AsArray().Select(item => (string?)item));
    }
}
