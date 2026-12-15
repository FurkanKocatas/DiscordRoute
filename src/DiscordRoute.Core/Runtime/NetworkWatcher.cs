using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace DiscordRoute.Core.Runtime;

/// <summary>
/// Tells when the computer moved to another network (home Wi-Fi to a phone hotspot, another ISP),
/// so the bypass that was chosen for the old network can be chosen again. System network events
/// come in bursts and also fire for changes that do not matter (a DHCP renewal, a virtual adapter),
/// so each burst is followed by one check after <c>settle</c>, and <see cref="Changed"/> fires only
/// when the <see cref="NetworkFingerprint"/> differs from the last network seen. Losing the
/// connection is not a change: returning to the same network fires nothing.
/// </summary>
public sealed class NetworkWatcher : IDisposable
{
    readonly Func<string> _fingerprint;
    readonly TimeSpan _settle;
    readonly Action<string>? _log;
    readonly object _gate = new();
    Timer? _timer;
    string _last;
    bool _subscribed, _disposed;

    /// <summary>(previous network, new network), raised on a thread-pool thread.</summary>
    public event Action<string, string>? Changed;

    public NetworkWatcher(Func<string> fingerprint, TimeSpan settle, Action<string>? log = null)
    {
        _fingerprint = fingerprint;
        _settle = settle;
        _log = log;
        _last = Read();
    }

    /// <summary>The last network seen ("" when there was none yet).</summary>
    public string Last { get { lock (_gate) return _last; } }

    /// <summary>Starts listening to the system's network events.</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_subscribed || _disposed) return;
            _subscribed = true;
        }
        NetworkChange.NetworkAddressChanged += OnAddressChanged;
        NetworkChange.NetworkAvailabilityChanged += OnAvailabilityChanged;
    }

    void OnAddressChanged(object? sender, EventArgs e) => Poke();
    void OnAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e) => Poke();

    /// <summary>Something changed: check once the burst has settled (each call restarts the wait).</summary>
    public void Poke()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _timer ??= new Timer(_ => CheckNow());
            _timer.Change(_settle, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>Compares the current network with the last one seen and raises <see cref="Changed"/> if it differs.</summary>
    public void CheckNow()
    {
        var now = Read();
        string previous;
        lock (_gate)
        {
            if (_disposed || now.Length == 0 || now == _last) return;   // offline, or still the same network
            previous = _last;
            _last = now;
        }
        try { Changed?.Invoke(previous, now); }
        catch (Exception e) { _log?.Invoke("Network change handler failed: " + e.Message); }
    }

    string Read()
    {
        try { return _fingerprint(); }
        catch (Exception e) when (e is NetworkInformationException or SocketException or PlatformNotSupportedException or InvalidOperationException)
        {
            _log?.Invoke("Could not read the network state: " + e.Message);
            return "";
        }
    }

    public void Dispose()
    {
        bool unsubscribe;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            unsubscribe = _subscribed;
            _timer?.Dispose();
            _timer = null;
        }
        if (unsubscribe)
        {
            NetworkChange.NetworkAddressChanged -= OnAddressChanged;
            NetworkChange.NetworkAvailabilityChanged -= OnAvailabilityChanged;
        }
    }
}

/// <summary>
/// Identifies the network(s) the computer reaches the internet through: every interface that is up
/// and has a default gateway, with the gateway address, the gateway's MAC address on Windows (two
/// home routers often share 192.168.1.1) and the IPv4 subnet. Empty when offline. Interfaces without
/// a gateway (Hyper-V, WSL, most virtual adapters) are ignored. Stays on this machine (service log).
/// </summary>
public static partial class NetworkFingerprint
{
    public static string Compute()
    {
        var parts = new List<string>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up ||
                nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            IPInterfaceProperties p;
            try { p = nic.GetIPProperties(); }
            catch (NetworkInformationException) { continue; }

            var gateways = p.GatewayAddresses.Select(g => g.Address)
                .Where(a => !a.Equals(IPAddress.Any) && !a.Equals(IPAddress.IPv6Any))
                .Select(Describe).Distinct().Order(StringComparer.Ordinal).ToList();
            if (gateways.Count == 0) continue;

            var nets = new List<string>();
            foreach (var u in p.UnicastAddresses)
            {
                if (u.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                try { nets.Add(Subnet(u.Address, u.PrefixLength)); }
                catch (PlatformNotSupportedException) { nets.Add(u.Address.ToString()); }
            }
            nets.Sort(StringComparer.Ordinal);
            parts.Add($"{nic.Name}: gateway {string.Join(",", gateways)} subnet {string.Join(",", nets)}");
        }
        parts.Sort(StringComparer.Ordinal);
        return string.Join("; ", parts);
    }

    static string Describe(IPAddress gateway) =>
        OperatingSystem.IsWindows() && gateway.AddressFamily == AddressFamily.InterNetwork && GatewayMac(gateway) is { } mac
            ? $"{gateway} ({mac})" : gateway.ToString();

    /// <summary>The network address in CIDR form, e.g. 192.168.1.0/24.</summary>
    public static string Subnet(IPAddress ip, int prefix)
    {
        var b = ip.GetAddressBytes();
        uint v = (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
        uint mask = prefix <= 0 ? 0 : prefix >= 32 ? uint.MaxValue : uint.MaxValue << (32 - prefix);
        v &= mask;
        return $"{v >> 24}.{(v >> 16) & 255}.{(v >> 8) & 255}.{v & 255}/{Math.Clamp(prefix, 0, 32)}";
    }

    /// <summary>MAC address of an IPv4 neighbour (ARP cache, or one ARP request). No admin rights needed.</summary>
    [SupportedOSPlatform("windows")]
    static string? GatewayMac(IPAddress ip)
    {
        var mac = new byte[6];
        int len = mac.Length;
        uint dest = BitConverter.ToUInt32(ip.GetAddressBytes(), 0);   // network byte order, as SendARP expects
        if (SendARP(dest, 0, mac, ref len) != 0 || len < 6) return null;
        return Convert.ToHexString(mac, 0, 6);
    }

    [LibraryImport("iphlpapi.dll")]
    [SupportedOSPlatform("windows")]
    private static partial int SendARP(uint destIp, uint srcIp, [Out] byte[] mac, ref int macLength);
}
