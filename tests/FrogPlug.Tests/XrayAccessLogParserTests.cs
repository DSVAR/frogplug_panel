using FrogPlug.Core;

namespace FrogPlug.Tests;

public sealed class XrayAccessLogParserTests
{
    [Fact]
    public void Parses_accepted_domains_ignores_api_and_ips()
    {
        const string log = """
            2026/12/02 15:09:28.509917 from 127.0.0.1:59138 accepted tcp:127.0.0.1:10085 [api -> api]
            2026/12/02 15:10:39.681345 from 92.255.251.145:41766 accepted tcp:149.154.167.51:443 [vless-reality -> node-4] email: u5
            2026/12/02 15:10:54.422287 from tcp:92.255.251.145:41776 accepted udp:graph.instagram.com:443 [vless-reality -> node-3] email: u5
            2026/12/02 15:11:01.407345 from 92.255.251.145:41780 accepted tcp:antifraud.bank.com:443 [vless-reality -> node-3] email: u5
            2026/12/02 15:11:04.791257 from tcp:92.255.251.145:41796 accepted udp:graph.instagram.com:443 [vless-reality -> node-3] email: u5
            """;

        var domains = XrayAccessLogParser.ParseDomains(log);

        Assert.Equal(2, domains.Count);
        Assert.Equal("graph.instagram.com", domains[0].Domain);
        Assert.Equal(2, domains[0].Count);
        Assert.Equal("node-3", domains[0].LastRoute);
        Assert.Equal("antifraud.bank.com", domains[1].Domain);
        Assert.Equal(1, domains[1].Count);
        Assert.True(XrayAccessLogParser.IsPopularNoise("graph.instagram.com"));
        Assert.True(XrayAccessLogParser.IsPopularNoise("rr1---sn-4g5e6nsz.googlevideo.com"));
        Assert.True(XrayAccessLogParser.IsPopularNoise("cdn.iads.unity3d.com"));
        Assert.True(XrayAccessLogParser.IsPopularNoise("cqohtp.inapps.appsflyersdk.com"));
        Assert.True(XrayAccessLogParser.IsPopularNoise("ru-comonrt-stsdk.vivoglobal.com"));
        Assert.True(XrayAccessLogParser.IsPopularNoise("gql-fed.reddit.com"));
        Assert.False(XrayAccessLogParser.IsPopularNoise("antifraud.bank.com"));
        Assert.False(XrayAccessLogParser.IsPopularNoise("sentry2.tattelecom.digital"));
        Assert.False(XrayAccessLogParser.IsPopularNoise("api-common.web-cabinet-online.com"));
    }
}
