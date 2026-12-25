using System.Net.NetworkInformation;
using Microsoft.Win32;

namespace FNUpdater;

internal static class NetworkGuard
{
    private static readonly string[] ProxyEnvVars =
    [
        "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY",
        "http_proxy", "https_proxy", "all_proxy",
    ];

    private static readonly string[] ExcludedAdapterKeywords =
    [
        "hyper-v", "wsl", "docker", "vmware", "virtualbox",
        "bluetooth", "loopback", "teredo", "isatap",
        "radmin", "hamachi",
    ];

    private static readonly string[] VpnAdapterKeywords =
    [
        "wireguard", "wintun", "openvpn", "tap-windows", "tap-protonvpn",
        "protonvpn", "nordlynx", "nordvpn", "mullvad", "expressvpn",
        "surfshark", "cyberghost", "windscribe", "private internet access",
        "anyconnect", "fortinet", "fortissl", "globalprotect",
        "pulse secure", "cloudflare warp", "tailscale", "zerotier",
        "softether", "outline", "shadowsocks", "v2ray", "clash",
        "tun2socks", "sstp", "l2tp", "ikev2",
    ];

    public static string? GetBlockReason()
    {
        string? proxyReason = DetectProxy();
        if (proxyReason != null) return proxyReason;

        string? vpnReason = DetectVpnAdapter();
        if (vpnReason != null) return vpnReason;

        return null;
    }

    private static string? DetectProxy()
    {
        foreach (string name in ProxyEnvVars)
        {
            string? val = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(val))
                return $"Proxy environment variable detected ({name}). Disable it to run FNUpdater.";
        }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Internet Settings",
                writable: false);
            if (key != null)
            {
                if (key.GetValue("ProxyEnable") is int enabled && enabled == 1)
                    return "Windows system proxy is enabled. Disable it in Windows Settings to run FNUpdater.";

                if (key.GetValue("AutoConfigURL") is string pac && !string.IsNullOrWhiteSpace(pac))
                    return "Windows proxy auto-config (PAC) is enabled. Disable it in Windows Settings to run FNUpdater.";
            }
        }
        catch { }

        return null;
    }

    private static string? DetectVpnAdapter()
    {
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                    continue;

                string label = $"{nic.Name} {nic.Description}".ToLowerInvariant();
                if (ExcludedAdapterKeywords.Any(k => label.Contains(k, StringComparison.Ordinal)))
                    continue;

                if (nic.NetworkInterfaceType is NetworkInterfaceType.Ppp or NetworkInterfaceType.Tunnel)
                    return $"Active VPN/tunnel connection detected ({nic.Name}). Disconnect it to run FNUpdater.";

                if (VpnAdapterKeywords.Any(k => label.Contains(k, StringComparison.Ordinal)))
                    return $"Active VPN adapter detected ({nic.Name}). Disconnect it to run FNUpdater.";
            }
        }
        catch { }

        return null;
    }
}
