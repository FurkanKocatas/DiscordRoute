using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace DiscordRoute.Mac;

/// <summary>
/// The physical path. Discord is captured by destination, so sockets that must see the raw ISP
/// (network check probes, ping to Discord's edge) are bound to the default interface with
/// IP_BOUND_IF, exactly like sing-box's own outbound connections (auto_detect_interface).
/// </summary>
static class MacNet
{
    const int IPPROTO_IP = 0, IP_BOUND_IF = 25, IPPROTO_IPV6 = 41, IPV6_BOUND_IF = 125;
    static (string? Name, int Index, DateTime At) _cache;

    /// <summary>Interface of the default route (en0 on Wi-Fi), cached for 10 s; null without a default route.</summary>
    public static (string? Name, int Index) DefaultInterface()
    {
        if (DateTime.UtcNow - _cache.At < TimeSpan.FromSeconds(10)) return (_cache.Name, _cache.Index);
        string? name = null; int index = 0;
        try
        {
            var (code, output) = Native.Run("/sbin/route", "-n", "get", "default");
            if (code == 0)
            {
                name = output.Split('\n').Select(l => l.Trim())
                    .FirstOrDefault(l => l.StartsWith("interface:", StringComparison.Ordinal))?["interface:".Length..].Trim();
                var nic = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => n.Name == name);
                index = nic?.GetIPProperties().GetIPv4Properties()?.Index ?? 0;
            }
        }
        catch (Exception e) when (e is InvalidOperationException or NetworkInformationException or System.ComponentModel.Win32Exception) { }
        _cache = (name, index, DateTime.UtcNow);
        return (name, index);
    }

    /// <summary><see cref="DiscordRoute.Core.DirectSockets.Configure"/> on macOS.</summary>
    public static void BindToDefault(Socket s)
    {
        var (_, index) = DefaultInterface();
        if (index == 0) return;
        var value = BitConverter.GetBytes(index);
        if (s.AddressFamily == AddressFamily.InterNetworkV6) s.SetRawSocketOption(IPPROTO_IPV6, IPV6_BOUND_IF, value);
        else s.SetRawSocketOption(IPPROTO_IP, IP_BOUND_IF, value);
    }
}
