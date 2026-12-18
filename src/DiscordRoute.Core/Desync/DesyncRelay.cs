using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace DiscordRoute.Core.Desync;

/// <summary>
/// Local SOCKS5 server (CONNECT only, username and password) that dials the destination directly and
/// sends the first TLS record through the <see cref="DesyncStrategy"/> named by the SOCKS username.
/// sing-box sends the hosts that need one of these strategies here through a socks outbound; after the
/// hello every byte is relayed unchanged. It runs inside the service, whose own connections ProxiFyre
/// never captures, so they leave on the ISP path like sing-box's.
/// </summary>
public sealed class DesyncRelay : IAsyncDisposable
{
    readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    readonly CancellationTokenSource _cts = new();
    readonly Action<string> _log;
    readonly byte[] _password;
    Task? _accept;
    int _connections, _failures;

    public DesyncRelay(Action<string> log, string? password = null)
    {
        _log = log;
        Password = password ?? Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        _password = Encoding.ASCII.GetBytes(Password);
    }

    public int Port { get; private set; }
    public string Password { get; }
    public int Connections => _connections;
    public int Failures => _failures;

    public void Start()
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _accept = AcceptLoopAsync(_cts.Token);
    }

    async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Socket client;
            try { client = await _listener.AcceptSocketAsync(ct); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { continue; }
            _ = Task.Run(() => HandleAsync(client, ct), CancellationToken.None);
        }
    }

    async Task HandleAsync(Socket client, CancellationToken ct)
    {
        Socket? remote = null;
        try
        {
            client.NoDelay = true;
            using var local = new NetworkStream(client, ownsSocket: false);
            DesyncStrategy strategy;
            IPEndPoint target;
            using (var setup = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                setup.CancelAfter(TimeSpan.FromSeconds(15));
                var s = await HandshakeAsync(local, setup.Token);
                if (s is null) return;
                (strategy, target) = s.Value;

                remote = DirectSockets.Apply(new Socket(target.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true });
                try { await remote.ConnectAsync(target, setup.Token); }
                catch (Exception e) when (e is SocketException or OperationCanceledException)
                {
                    await local.WriteAsync(new byte[] { 5, 5, 0, 1, 0, 0, 0, 0, 0, 0 }, ct); // connection refused
                    return;
                }
                await local.WriteAsync(new byte[] { 5, 0, 0, 1, 0, 0, 0, 0, 0, 0 }, setup.Token);
            }
            Interlocked.Increment(ref _connections);

            // The client's first record (the ClientHello) goes through the strategy, the rest is relayed.
            var head = new byte[5];
            await local.ReadExactlyAsync(head, ct);
            if (ClientHello.IsHandshakeRecord(head))
            {
                var record = new byte[ClientHello.RecordLength(head)];
                head.CopyTo(record, 0);
                await local.ReadExactlyAsync(record.AsMemory(5), ct);
                await DesyncStrategy.SendAsync(remote, strategy.Plan(record), ct);
            }
            else await remote.SendAsync(head, SocketFlags.None, ct);

            using var far = new NetworkStream(remote, ownsSocket: false);
            var up = PumpAsync(local, far, remote, ct);
            var down = PumpAsync(far, local, client, ct);
            await Task.WhenAll(up, down);
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or EndOfStreamException or ObjectDisposedException)
        {
            if (Interlocked.Increment(ref _failures) <= 3 && !ct.IsCancellationRequested)
                _log($"Desync relay: connection ended early ({e.GetBaseException().Message})");
        }
        finally
        {
            remote?.Dispose();
            client.Dispose();
        }
    }

    /// <summary>SOCKS5 greeting, RFC 1929 login (the username names the strategy) and the CONNECT request.</summary>
    async Task<(DesyncStrategy, IPEndPoint)?> HandshakeAsync(NetworkStream s, CancellationToken ct)
    {
        var hello = await Read(s, 2, ct);
        if (hello[0] != 5) return null;
        var methods = await Read(s, hello[1], ct);
        if (!methods.Contains((byte)2)) { await s.WriteAsync(new byte[] { 5, 0xFF }, ct); return null; }
        await s.WriteAsync(new byte[] { 5, 2 }, ct);

        var v = await Read(s, 2, ct);
        var user = Encoding.ASCII.GetString(await Read(s, v[1], ct));
        var pass = await Read(s, (await Read(s, 1, ct))[0], ct);
        var strategy = DesyncStrategy.Find(user);
        bool ok = strategy is not null && CryptographicOperations.FixedTimeEquals(pass, _password);
        await s.WriteAsync(new byte[] { 1, (byte)(ok ? 0 : 1) }, ct);
        if (!ok) return null;

        var req = await Read(s, 4, ct);
        if (req[0] != 5 || req[1] != 1) { await s.WriteAsync(new byte[] { 5, 7, 0, 1, 0, 0, 0, 0, 0, 0 }, ct); return null; }
        IPAddress? ip = req[3] switch
        {
            1 => new IPAddress(await Read(s, 4, ct)),
            4 => new IPAddress(await Read(s, 16, ct)),
            _ => null,
        };
        string? host = req[3] == 3 ? Encoding.ASCII.GetString(await Read(s, (await Read(s, 1, ct))[0], ct)) : null;
        var portBytes = await Read(s, 2, ct);
        int port = portBytes[0] << 8 | portBytes[1];
        if (ip is null && host is not null)
        {
            // sing-box passes the address Discord asked for; a name only comes from other clients. Resolve it
            // over DNS-over-HTTPS: the system resolver may be the poisoned one.
            try { ip = IPAddress.Parse((await Diagnostics.BlockingProbe.ResolveDohAsync(host, ct)).First()); }
            catch (Exception e) when (e is HttpRequestException or InvalidOperationException or FormatException) { }
        }
        if (ip is null) { await s.WriteAsync(new byte[] { 5, 4, 0, 1, 0, 0, 0, 0, 0, 0 }, ct); return null; }
        return (strategy!, new IPEndPoint(ip, port));
    }

    static async Task<byte[]> Read(NetworkStream s, int n, CancellationToken ct)
    {
        var b = new byte[n];
        await s.ReadExactlyAsync(b, ct);
        return b;
    }

    /// <summary>Copies one direction; at its end the other side is told no more data comes, so both halves can finish.</summary>
    static async Task PumpAsync(Stream from, Stream to, Socket toSocket, CancellationToken ct)
    {
        try { await from.CopyToAsync(to, 16 * 1024, ct); }
        finally { try { toSocket.Shutdown(SocketShutdown.Send); } catch (Exception e) when (e is SocketException or ObjectDisposedException) { } }
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        _listener.Stop();
        if (_accept is not null) { try { await _accept; } catch (Exception) { } }
        _cts.Dispose();
    }
}
