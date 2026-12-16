namespace NetMonitor.Core;

/// <summary>
/// Proxy and VPN programs that relay other apps' traffic (xray, sing-box, ...).
///
/// When such a program carries an app's traffic (through a TUN adapter, or as a local proxy on
/// 127.0.0.1), Windows reports the same bytes twice: once for the app, and once for the relay
/// when it sends them on to the server. NetMonitor charges those bytes to the app only, and
/// leaves the relay with what is left over: protocol overhead and traffic of its own.
/// Android does the same for VPN apps (NetworkStats.migrateTun).
/// </summary>
public static class ProxyRelays
{
    /// <summary>Exe file names (without ".exe") of known relays, lower case.</summary>
    private static readonly HashSet<string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        "xray", "v2ray", "sing-box", "clash", "clash-meta", "clash-verge", "verge-mihomo", "mihomo",
        "hysteria", "hysteria2", "tuic-client", "naive", "trojan-go", "trojan", "brook", "juicity",
        "tun2socks", "hev-socks5-tunnel", "tailscaled", "wireproxy", "outline-go-tun2socks",
    };

    /// <summary>True if the exe at <paramref name="path"/> is a known relay.</summary>
    public static bool IsRelay(string path)
    {
        if (string.IsNullOrEmpty(path))
            return false;
        int slash = path.LastIndexOfAny(['\\', '/']);
        string file = slash >= 0 ? path[(slash + 1)..] : path;
        if (file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            file = file[..^4];
        return Names.Contains(file);
    }
}
