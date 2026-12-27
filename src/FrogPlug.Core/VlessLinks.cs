namespace FrogPlug.Core;

public static class VlessLinks
{
    public static string Reality(NodeSpec node, UserSpec user, string remark)
    {
        var sni = Uri.EscapeDataString(RealitySni(node));
        return $"vless://{user.VlessUuid}@{node.Address}:{NodePorts.Public}?encryption=none&flow=xtls-rprx-vision&security=reality"
            + $"&sni={sni}&fp={Uri.EscapeDataString(node.RealityFingerprint)}&pbk={Uri.EscapeDataString(node.RealityPublicKey)}"
            + $"&sid={Uri.EscapeDataString(node.RealityShortId)}&type=tcp#{Uri.EscapeDataString(remark)}";
    }

    public static string Tls(NodeSpec node, UserSpec user, string remark)
    {
        var domain = Uri.EscapeDataString(node.Domain ?? string.Empty);
        return $"vless://{user.VlessUuid}@{node.Address}:{NodePorts.VlessTls}?security=tls"
            + $"&sni={domain}&alpn=http/1.1&fp={Uri.EscapeDataString(node.RealityFingerprint)}"
            + $"&type=tcp&packetEncoding=xudp&encryption=none#{Uri.EscapeDataString(remark)}";
    }

    // XHTTP: свой домен использует TLS, чужой — Reality.
    public static string Xhttp(NodeSpec node, UserSpec user, string remark, bool reuseSingleConnection = false)
    {
        if (node.MaskMode == MaskMode.OwnDomain)
        {
            var domain = Uri.EscapeDataString(node.Domain ?? string.Empty);
            // Balance reuses a single HTTP/2 connection and rotates it on either limit.
            const string xmux = """{"xmux":{"maxConnections":1,"hMaxRequestTimes":800,"hMaxReusableSecs":1200}}""";
            var extra = reuseSingleConnection ? "&extra=" + Uri.EscapeDataString(xmux) : "";
            return $"vless://{user.VlessUuid}@{node.Address}:{NodePorts.Public}?encryption=none&security=tls"
                + $"&sni={domain}&alpn=h2&fp={Uri.EscapeDataString(node.RealityFingerprint)}"
                + $"&type=xhttp&path={Uri.EscapeDataString(node.XhttpPath)}&mode={Uri.EscapeDataString(node.XhttpMode)}{extra}#{Uri.EscapeDataString(remark)}";
        }
        var sni = Uri.EscapeDataString(RealitySni(node));
        return $"vless://{user.VlessUuid}@{node.Address}:{NodePorts.Public}?encryption=none&security=reality"
            + $"&sni={sni}&fp={Uri.EscapeDataString(node.RealityFingerprint)}&pbk={Uri.EscapeDataString(node.RealityPublicKey)}"
            + $"&sid={Uri.EscapeDataString(node.RealityShortId)}"
            + $"&type=xhttp&path={Uri.EscapeDataString(node.XhttpPath)}&mode={Uri.EscapeDataString(node.XhttpMode)}#{Uri.EscapeDataString(remark)}";
    }

    private static string RealitySni(NodeSpec node)
    {
        return node.MaskMode == MaskMode.OwnDomain
            ? node.Domain ?? string.Empty
            : node.RealitySni;
    }
}
