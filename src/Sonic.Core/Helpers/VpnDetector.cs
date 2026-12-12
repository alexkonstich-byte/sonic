using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Sonic.Core.Helpers;

/// <summary>
/// Spots a running VPN: an adapter that looks like a VPN (TUN/TAP/WireGuard/…) and that carries the internet traffic.
/// With a VPN on, the provider can't block YouTube, so zapret isn't needed — and running both breaks the connection.
/// A plain PPP adapter (PPPoE home internet) is not a VPN by itself.
/// </summary>
public static partial class VpnDetector
{
    // Public addresses used to ask Windows which adapter internet traffic goes through. Split routes
    // (0.0.0.0/1 + 128.0.0.0/1) are handled naturally by the route lookup; two probes also catch VPNs that only
    // route some ranges (e.g. Google's).
    private static readonly IPAddress[] Probes = [IPAddress.Parse("1.1.1.1"), IPAddress.Parse("142.250.0.1")];

    /// <summary>Name of the first active VPN adapter, or null when there is none.</summary>
    public static string? FindActiveAdapter()
    {
        try
        {
            var routed = RoutedInterfaceIndexes();
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (!LooksLikeVpn(nic.NetworkInterfaceType, nic.Name, nic.Description)) continue;
                var props = nic.GetIPProperties();
                var hasAddress = props.UnicastAddresses.Any(a =>
                    (a.Address.AddressFamily == AddressFamily.InterNetwork && !IsLinkLocalV4(a.Address))
                    || (a.Address.AddressFamily == AddressFamily.InterNetworkV6 && !a.Address.IsIPv6LinkLocal));
                if (!hasAddress) continue;
                // Only a VPN that actually carries internet traffic counts. If the route lookup failed entirely,
                // fall back to "an up VPN-looking adapter with an address".
                if (routed is not null && !CarriesInternet(props, routed)) continue;
                return string.IsNullOrWhiteSpace(nic.Description) ? nic.Name : nic.Description;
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
        // Mesh/LAN overlays don't carry internet traffic and don't get around provider blocking.
        if (OverlayAdapter().IsMatch(text)) return false;
        // 53 is "propVirtual", which Wintun (WireGuard, Xray/sing-box TUN) adapters report. PPP alone isn't enough:
        // PPPoE home internet is PPP too, so a PPP adapter needs a VPN keyword.
        if (type is NetworkInterfaceType.Tunnel || (int)type == 53) return true;
        return VpnKeyword().IsMatch(text);
    }

    private static bool CarriesInternet(IPInterfaceProperties props, HashSet<int> routed)
    {
        try
        {
            var v4 = props.GetIPv4Properties();
            return v4 is not null && routed.Contains(v4.Index);
        }
        catch (NetworkInformationException)
        {
            return false;
        }
    }

    /// <summary>Interface indexes Windows would use to reach the probe addresses, or null when none could be read.</summary>
    private static HashSet<int>? RoutedInterfaceIndexes()
    {
        var result = new HashSet<int>();
        foreach (var address in Probes)
        {
            try
            {
                var sockaddr = new IPEndPoint(address, 0).Serialize();
                var bytes = new byte[sockaddr.Size];
                for (var i = 0; i < sockaddr.Size; i++) bytes[i] = sockaddr[i];
                if (GetBestInterfaceEx(bytes, out var index) == 0) result.Add((int)index);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
            }
        }

        return result.Count > 0 ? result : null;
    }

    private static bool IsLinkLocalV4(IPAddress address)
    {
        var b = address.GetAddressBytes();
        return b.Length == 4 && b[0] == 169 && b[1] == 254;
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern int GetBestInterfaceEx(byte[] destAddr, out uint bestIfIndex);

    [GeneratedRegex(@"\b(?:tap|tun|wintun|wireguard|openvpn|xray|sing-?box|v2ray|amnezia\w*|outline|hiddify|clash|nekoray|happ|tunnel)\b|vpn\b|tap-windows", RegexOptions.IgnoreCase)]
    private static partial Regex VpnKeyword();

    [GeneratedRegex(@"hyper-v|vethernet|virtualbox|vmware|bluetooth|loopback|wi-fi direct|teredo|isatap|6to4|ip-https|kernel debug", RegexOptions.IgnoreCase)]
    private static partial Regex VirtualMachineAdapter();

    [GeneratedRegex(@"tailscale|zerotier|radmin|hamachi", RegexOptions.IgnoreCase)]
    private static partial Regex OverlayAdapter();
}
