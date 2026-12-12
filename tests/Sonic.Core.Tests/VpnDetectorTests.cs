using System.Net.NetworkInformation;
using Sonic.Core.Helpers;

namespace Sonic.Core.Tests;

public class VpnDetectorTests
{
    [Theory]
    [InlineData((NetworkInterfaceType)53, "happ-xray", "Happ Tunnel")]
    [InlineData((NetworkInterfaceType)53, "wg0", "WireGuard Tunnel")]
    [InlineData(NetworkInterfaceType.Ethernet, "OpenVPN TAP", "TAP-Windows Adapter V9")]
    [InlineData(NetworkInterfaceType.Ppp, "Work VPN", "WAN Miniport (IKEv2)")]
    [InlineData(NetworkInterfaceType.Unknown, "sing-box", "sing-box TUN")]
    [InlineData(NetworkInterfaceType.Ethernet, "ProtonVPN", "ProtonVPN Tunnel")]
    [InlineData(NetworkInterfaceType.Unknown, "AdGuardVPN", "AdGuard VPN adapter")]
    [InlineData(NetworkInterfaceType.Unknown, "AmneziaWG", "AmneziaWG Adapter")]
    public void Recognizes_vpn_adapters(NetworkInterfaceType type, string name, string description) =>
        Assert.True(VpnDetector.LooksLikeVpn(type, name, description));

    [Theory]
    [InlineData(NetworkInterfaceType.Ethernet, "Ethernet 3", "Realtek PCIe GbE Family Controller #2")]
    [InlineData(NetworkInterfaceType.Wireless80211, "Wi-Fi", "Intel(R) Wi-Fi 6 AX201 160MHz")]
    [InlineData(NetworkInterfaceType.Ethernet, "vEthernet (WSL)", "Hyper-V Virtual Ethernet Adapter")]
    [InlineData(NetworkInterfaceType.Loopback, "Loopback Pseudo-Interface 1", "Software Loopback Interface 1")]
    [InlineData(NetworkInterfaceType.Ethernet, "Ethernet 2", "VirtualBox Host-Only Ethernet Adapter")]
    [InlineData(NetworkInterfaceType.Ppp, "Rostelecom", "WAN Miniport (PPPOE)")]
    [InlineData((NetworkInterfaceType)53, "Tailscale", "Tailscale Tunnel")]
    [InlineData(NetworkInterfaceType.Ethernet, "ZeroTier One [8056c2e21c000001]", "ZeroTier Virtual Port")]
    [InlineData(NetworkInterfaceType.Ethernet, "Radmin VPN", "Famatech Radmin VPN Ethernet Adapter")]
    public void Ignores_ordinary_adapters(NetworkInterfaceType type, string name, string description) =>
        Assert.False(VpnDetector.LooksLikeVpn(type, name, description));
}
