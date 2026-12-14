using System.Net.Sockets;

namespace DiscordRoute.Core;

/// <summary>
/// Sockets that must take the raw ISP path even while routing is on: the ISP probes of the network
/// check and the ping to Discord's edge. Windows needs nothing (ProxiFyre captures only Discord's
/// processes). On macOS Discord is captured by destination, so the daemon sets <see cref="Configure"/>
/// to bind these sockets to the physical interface; otherwise they would enter the TUN, the ping
/// would measure the local TUN stack and the network check would see the bypass, not the ISP.
/// </summary>
public static class DirectSockets
{
    public static Action<Socket>? Configure { get; set; }

    public static Socket Apply(Socket s)
    {
        Configure?.Invoke(s);
        return s;
    }
}
