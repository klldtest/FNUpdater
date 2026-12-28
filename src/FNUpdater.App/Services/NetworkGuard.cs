using System.Net.NetworkInformation;

namespace FNUpdater;

internal static class NetworkGuard
{
    private static readonly string[] ProxyEnvVars =
    [
        "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY",
        "http_proxy", "https_proxy", "all_proxy",
    ];

    private static readonly string[] IgnoredAdapters =
    [
        "hyper-v", "wsl", "docker", "vmware", "virtualbox",
        "bluetooth", "loopback", "teredo", "isatap",
        "radmin", "hamachi",
    ];

    private static readonly string[] VpnAdapters =
    [
        "wireguard", "wintun", "openvpn", "tap-windows", "tap-protonvpn",
        "protonvpn", "nordlynx", "nordvpn", "mullvad", "expressvpn",
        "surfshark", "cyberghost", "windscribe", "private internet access",
        "anyconnect", "fortinet", "fortissl", "globalprotect",
        "pulse secure", "cloudflare warp", "tailscale", "zerotier",
        "softether", "outline", "shadowsocks", "v2ray", "clash",
        "tun2socks", "sstp", "l2tp", "ikev2",
    ];

    public static string? GetBlockReason() => DetectProxy() ?? DetectVpn();

    private static string? DetectProxy()
    {
        foreach (string name in ProxyEnvVars)
        {
            string? val = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(val))
                return $"Proxy environment variable detected ({name}). Disable it to run FNUpdater.";
        }
        return null;
    }

    private static string? DetectVpn()
    {
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                    continue;
                string label = $"{nic.Name} {nic.Description}".ToLowerInvariant();
                if (IgnoredAdapters.Any(k => label.Contains(k, StringComparison.Ordinal)))
                    continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Ppp or NetworkInterfaceType.Tunnel)
                    return $"Active VPN/tunnel connection detected ({nic.Name}). Disconnect it to run FNUpdater.";
                if (VpnAdapters.Any(k => label.Contains(k, StringComparison.Ordinal)))
                    return $"Active VPN adapter detected ({nic.Name}). Disconnect it to run FNUpdater.";
            }
        }
        catch { }
        return null;
    }
}
