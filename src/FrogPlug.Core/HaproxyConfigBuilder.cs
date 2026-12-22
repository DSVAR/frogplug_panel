namespace FrogPlug.Core;

public static class HaproxyConfigBuilder
{
    // Маршрутизация 443 по SNI.
    public static string Build(bool mtprotoEnabled, string? mtprotoHost, string? tgWebHost = null)
    {
        var routeMtproto = mtprotoEnabled && !string.IsNullOrWhiteSpace(mtprotoHost);
        var lines = new List<string>
        {
            "global",
            "    daemon",
            "    maxconn 16384",
            string.Empty,
            "defaults",
            "    mode tcp",
            "    maxconn 16384",
            "    option tcpka",
            "    timeout connect 5s",
            "    timeout client 5m",
            "    timeout server 5m",
            "    timeout tunnel 10m",
            "    timeout client-fin 15s",
            string.Empty,
            "frontend frogplug-https",
            "    bind :443",
            "    tcp-request inspect-delay 5s",
            "    tcp-request content accept if { req_ssl_hello_type 1 }"
        };
        if (routeMtproto)
        {
            lines.Add($"    use_backend frogplug-mtproto if {{ req.ssl_sni -i {mtprotoHost!.Trim()} }}");
        }

        if (tgWebHost != null)
        {
            if (Uri.CheckHostName(tgWebHost) != UriHostNameType.Dns ||
                tgWebHost.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-' && c != '.') ||
                (routeMtproto && string.Equals(tgWebHost, mtprotoHost!.Trim(), StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("Invalid Telegram WEB hostname", nameof(tgWebHost));
            lines.Add($"    use_backend frogplug-tgweb if {{ req.ssl_sni -i {tgWebHost} }}");
        }
        lines.Add("    default_backend frogplug-reality");
        lines.Add(string.Empty);
        lines.Add("backend frogplug-reality");
        lines.Add("    mode tcp");
        lines.Add($"    server reality 127.0.0.1:{NodePorts.Reality} send-proxy-v2");
        if (routeMtproto)
        {
            lines.Add(string.Empty);
            lines.Add("backend frogplug-mtproto");
            lines.Add("    mode tcp");
            lines.Add($"    server mtproto 127.0.0.1:{NodePorts.Mtproto} send-proxy-v2");
        }

        if (tgWebHost != null)
        {
            lines.Add(string.Empty);
            lines.Add("backend frogplug-tgweb");
            lines.Add("    mode tcp");
            lines.Add($"    server web 127.0.0.1:{NodePorts.CaddyTls} send-proxy-v2");
        }
        return string.Join('\n', lines) + '\n';
    }
}
