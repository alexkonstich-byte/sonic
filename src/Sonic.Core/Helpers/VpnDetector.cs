using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace Sonic.Core.Helpers;

/// <summary>
/// Spots a running VPN (a TUN/TAP/WireGuard/PPP adapter that is up). With a VPN on, the provider can't block
/// YouTube, so zapret isn't needed — and running both breaks the connection.
/// </summary>
public static partial class VpnDetector
{
    /// <summary>Name of the first active VPN adapter, or null when there is none.</summary>
    public static string? FindActiveAdapter()
    {
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (!LooksLikeVpn(nic.NetworkInterfaceType, nic.Name, nic.Description)) continue;
                var hasAddress = nic.GetIPProperties().UnicastAddresses.Any(a =>
                    a.Address.AddressFamily == AddressFamily.InterNetwork
                    || (a.Address.AddressFamily == AddressFamily.InterNetworkV6 && !a.Address.IsIPv6LinkLocal));
                if (hasAddress) return string.IsNullOrWhiteSpace(nic.Description) ? nic.Name : nic.Description;
            }
        }
        catch (NetworkInformationException)
        {
        }

        return null;
    }

    public static bool IsActive() => FindActiveAdapter() is not null;

    /// <summary>Pure check on what Windows reports for an adapter that is up.</summary>
    public static bool LooksLikeVpn(NetworkInterfaceType type, string name, string description)
    {
        if (type is NetworkInterfaceType.Loopback) return false;
        var text = name + " " + description;
        if (VirtualMachineAdapter().IsMatch(text)) return false;
        // 53 is "propVirtual", which Wintun (WireGuard, Xray/sing-box TUN) adapters report.
        if (type is NetworkInterfaceType.Ppp or NetworkInterfaceType.Tunnel || (int)type == 53) return true;
        return VpnKeyword().IsMatch(text);
    }

    [GeneratedRegex(@"\b(?:tap|tun|wintun|wireguard|vpn|openvpn|xray|sing-?box|v2ray|amnezia|outline|hiddify|clash|nekoray|happ|tunnel)\b|tap-windows", RegexOptions.IgnoreCase)]
    private static partial Regex VpnKeyword();

    [GeneratedRegex(@"hyper-v|vethernet|virtualbox|vmware|bluetooth|loopback|wi-fi direct|teredo|isatap|6to4|ip-https|kernel debug", RegexOptions.IgnoreCase)]
    private static partial Regex VirtualMachineAdapter();
}
