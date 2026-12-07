using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FrogPlug.Core;

public static class HappRouting
{
    private const string OnAddPrefix = "happ://routing/onadd/";

    public static string BuildDirectRuProfile()
    {
        var profile = new HappRoutingProfile(
            "FrogPlug · RU напрямую",
            "true",
            "DoH",
            "https://cloudflare-dns.com/dns-query",
            "1.1.1.1",
            "DoU",
            string.Empty,
            "77.88.8.8",
            "https://github.com/runetfreedom/russia-v2ray-rules-dat/releases/latest/download/geoip.dat",
            "https://github.com/runetfreedom/russia-v2ray-rules-dat/releases/latest/download/geosite.dat",
            string.Empty,
            new Dictionary<string, string>
            {
                ["cloudflare-dns.com"] = "1.1.1.1"
            },
            [
                "geosite:category-ru",
                "geosite:yandex",
                "geosite:vk",
                "geosite:mailru",
                "regexp:.*\\.ru$",
                "regexp:.*\\.su$",
                "regexp:.*\\.xn--p1ai$",
                "regexp:.*\\.tatar$",
                "domain:gosuslugi.ru",
                "domain:2ip.ru",
                "domain:2ip.io",
                "domain:sypexgeo.net",
                "domain:rknchecker.com",
                "domain:rknchecker.ru",
                "domain:rknchecker.org",
                "domain:ozon.ru",
                "domain:wildberries.ru",
                "domain:wb.ru",
                "domain:avito.ru",
                "domain:sberbank.ru",
                "domain:tbank.ru"
            ],
            [
                "geoip:ru",
                "10.0.0.0/8",
                "172.16.0.0/12",
                "192.168.0.0/16",
                "169.254.0.0/16",
                "224.0.0.0/4",
                "255.255.255.255"
            ],
            [],
            [],
            [],
            [],
            "IPIfNonMatch",
            "false");
        var json = JsonSerializer.Serialize(profile);
        return OnAddPrefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
    }

    private sealed record HappRoutingProfile(
        [property: JsonPropertyName("Name")] string Name,
        [property: JsonPropertyName("GlobalProxy")] string GlobalProxy,
        [property: JsonPropertyName("RemoteDNSType")] string RemoteDnsType,
        [property: JsonPropertyName("RemoteDNSDomain")] string RemoteDnsDomain,
        [property: JsonPropertyName("RemoteDNSIP")] string RemoteDnsIp,
        [property: JsonPropertyName("DomesticDNSType")] string DomesticDnsType,
        [property: JsonPropertyName("DomesticDNSDomain")] string DomesticDnsDomain,
        [property: JsonPropertyName("DomesticDNSIP")] string DomesticDnsIp,
        [property: JsonPropertyName("Geoipurl")] string GeoIpUrl,
        [property: JsonPropertyName("Geositeurl")] string GeoSiteUrl,
        [property: JsonPropertyName("LastUpdated")] string LastUpdated,
        [property: JsonPropertyName("DnsHosts")] IReadOnlyDictionary<string, string> DnsHosts,
        [property: JsonPropertyName("DirectSites")] IReadOnlyList<string> DirectSites,
        [property: JsonPropertyName("DirectIp")] IReadOnlyList<string> DirectIp,
        [property: JsonPropertyName("ProxySites")] IReadOnlyList<string> ProxySites,
        [property: JsonPropertyName("ProxyIp")] IReadOnlyList<string> ProxyIp,
        [property: JsonPropertyName("BlockSites")] IReadOnlyList<string> BlockSites,
        [property: JsonPropertyName("BlockIp")] IReadOnlyList<string> BlockIp,
        [property: JsonPropertyName("DomainStrategy")] string DomainStrategy,
        [property: JsonPropertyName("FakeDNS")] string FakeDns);
}
