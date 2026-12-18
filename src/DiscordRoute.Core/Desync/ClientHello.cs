using System.Text;

namespace DiscordRoute.Core.Desync;

/// <summary>Where the server name sits in a TLS ClientHello record (offsets from the record's first byte).</summary>
public sealed record SniLocation(int Offset, int Length, string Name);

/// <summary>
/// Just enough TLS parsing to find the server name in the first record a client sends, and to turn
/// position specs into byte offsets. A position is an absolute offset ("2"), relative to the start of
/// the server name ("sni", "sni+1", "sni-1"), its end ("end"), or the middle of the second-level label
/// ("midsld": "disc|ord" in updates.discord.com). The splits that DPI bypass tools use are named this way.
/// </summary>
public static class ClientHello
{
    /// <summary>True when the buffer starts a TLS handshake record (content type 22, version 3.x).</summary>
    public static bool IsHandshakeRecord(ReadOnlySpan<byte> b) => b.Length >= 5 && b[0] == 0x16 && b[1] == 0x03;

    /// <summary>Length of the first record including its 5-byte header, or -1 when the header is incomplete.</summary>
    public static int RecordLength(ReadOnlySpan<byte> b) => b.Length < 5 ? -1 : 5 + (b[3] << 8 | b[4]);

    /// <summary>The server_name of a ClientHello record, or null when there is none or the record is malformed.</summary>
    public static SniLocation? FindSni(ReadOnlySpan<byte> b)
    {
        try
        {
            if (!IsHandshakeRecord(b) || b[5] != 0x01) return null;   // handshake type 1 = ClientHello
            int end = Math.Min(b.Length, RecordLength(b));
            int p = 5 + 4 + 2 + 32;                                      // record header, handshake header, version, random
            p += 1 + b[p];                                               // session id
            p += 2 + (b[p] << 8 | b[p + 1]);                             // cipher suites
            p += 1 + b[p];                                               // compression methods
            int extEnd = Math.Min(end, p + 2 + (b[p] << 8 | b[p + 1]));
            p += 2;
            while (p + 4 <= extEnd)
            {
                int type = b[p] << 8 | b[p + 1], len = b[p + 2] << 8 | b[p + 3];
                p += 4;
                if (type == 0 && len >= 5 && b[p + 2] == 0)              // server_name list, first entry host_name
                {
                    int nameLen = b[p + 3] << 8 | b[p + 4];
                    int at = p + 5;
                    if (at + nameLen > end) return null;
                    return new SniLocation(at, nameLen, Encoding.ASCII.GetString(b.Slice(at, nameLen)));
                }
                p += len;
            }
            return null;
        }
        catch (Exception e) when (e is IndexOutOfRangeException or ArgumentOutOfRangeException) { return null; }
    }

    /// <summary>
    /// Resolves a position spec against a record; null when it needs a server name the record does not
    /// have, or falls outside (0, length).
    /// </summary>
    public static int? Resolve(string spec, ReadOnlySpan<byte> record, SniLocation? sni)
    {
        int? at = null;
        var s = spec.Trim().ToLowerInvariant();
        if (int.TryParse(s, out var abs)) at = abs;
        else if (sni is null) return null;
        else if (s == "midsld") at = sni.Offset + MidSld(sni.Name);
        else if (s == "end") at = sni.Offset + sni.Length;
        else if (s.StartsWith("sni", StringComparison.Ordinal))
        {
            var rest = s[3..];
            at = rest.Length == 0 ? sni.Offset : int.TryParse(rest, out var d) ? sni.Offset + d : null;
        }
        return at is > 0 && at < record.Length ? at : null;
    }

    /// <summary>Offset inside the name of the middle of its second-level label (the one before the last).</summary>
    public static int MidSld(string name)
    {
        var labels = name.Split('.');
        if (labels.Length < 2) return name.Length / 2;
        int start = 0;
        for (int i = 0; i < labels.Length - 2; i++) start += labels[i].Length + 1;
        return start + Math.Max(1, labels[^2].Length / 2);
    }
}
