using System.Net.Sockets;

namespace DiscordRoute.Core.Desync;

/// <summary>One TCP segment to send, and how.</summary>
/// <param name="LowTtl">Sent with TTL 1: the first router drops it and TCP sends it again later with the normal TTL,
/// so the DPI sees the segments after it first ("disorder", like ByeDPI's and zapret's).</param>
/// <param name="Oob">Sent as urgent data with one extra byte at its end: the server's TCP takes that byte out of
/// the stream, a DPI that reassembles the stream keeps it and misreads the hello (like ByeDPI's --oob).</param>
public sealed record Segment(byte[] Data, bool LowTtl = false, bool Oob = false);

/// <summary>
/// How the first TLS record (the ClientHello) is cut before it leaves: extra TLS record boundaries,
/// TCP segment boundaries, which segment goes out of order, and whether a junk byte is slipped in.
/// Everything happens through an ordinary socket (no driver, no raw packets), so it runs anywhere the
/// service runs. Positions use <see cref="ClientHello.Resolve"/> specs.
/// </summary>
public sealed record DesyncStrategy(
    string Name,
    string[]? Records = null,
    string[]? Splits = null,
    int DisorderSegment = -1,
    int OobSegment = -1)
{
    /// <summary>
    /// Lightest first. Each mirrors a preset Turkish users run with other tools: zapret2's per-ISP
    /// "multidisorder:pos=2:seqovl=1" (Türk Telekom, Superonline, Türksat Kablonet, Turkcell and Vodafone
    /// mobile), zapret's "pos=1,midsld" Discord profiles and ByeDPI's "--split 1 --disorder 3+s --tlsrec 1+s".
    /// The urgent junk byte stands in for zapret's sequence overlap (garbage the server drops), which
    /// needs raw packets. Fake hellos with a low TTL are left to sing-box's forged hello and to the tunnel.
    /// Kablonet, 2026-12-19: rec-sni1, rec-sni1-split-disorder and the junk-byte ones pass; disorder alone
    /// is reset (that DPI reassembles reordered segments).
    /// </summary>
    public static readonly DesyncStrategy[] Catalog =
    [
        new("rec-sni1", Records: ["sni+1"]),
        new("split2-oob", Splits: ["2"], OobSegment: 0),
        new("sld-oob", Splits: ["midsld"], OobSegment: 0),
        new("rec-sni1-oob", Records: ["sni+1"], Splits: ["2"], OobSegment: 0),
        new("rec-sni1-split-disorder", Records: ["sni+1"], Splits: ["1", "sni+3"], DisorderSegment: 1),
        new("split2-disorder", Splits: ["2"], DisorderSegment: 0),
        new("split1-sld-disorder", Splits: ["1", "midsld"], DisorderSegment: 0),
    ];

    public static DesyncStrategy? Find(string name) => Catalog.FirstOrDefault(s => s.Name == name);

    /// <summary>
    /// Cuts one ClientHello record into segments. A record without a server name, or positions that do
    /// not resolve, are skipped: the worst case is the record sent as it came.
    /// </summary>
    public IReadOnlyList<Segment> Plan(byte[] record)
    {
        var sni = ClientHello.FindSni(record);
        var recCuts = Positions(Records, record, sni).Where(p => p > 5).ToList();
        var tcpCuts = Positions(Splits, record, sni).ToList();

        // 1. Extra TLS record boundaries: header + body[a..b] for each piece of the original body.
        var stream = new List<byte>(record.Length + 5 * recCuts.Count);
        int prev = 5;
        foreach (var cut in recCuts.Append(record.Length))
        {
            int len = cut - prev;
            stream.AddRange([record[0], record[1], record[2], (byte)(len >> 8), (byte)len]);
            stream.AddRange(record.AsSpan(prev, len).ToArray());
            prev = cut;
        }
        var bytes = stream.ToArray();

        // 2. TCP cuts are given on the original record; each inserted header before a cut moves it by 5.
        var mapped = tcpCuts.Select(p => p + 5 * recCuts.Count(r => r < p)).Where(p => p > 0 && p < bytes.Length).Distinct().Order().ToList();
        var segments = new List<Segment>();
        prev = 0;
        foreach (var cut in mapped.Append(bytes.Length))
        {
            int i = segments.Count;
            segments.Add(new Segment(bytes[prev..cut], LowTtl: i == DisorderSegment, Oob: i == OobSegment));
            prev = cut;
        }
        // Disorder of the last segment would delay the whole hello for nothing: only reorder when something follows.
        if (DisorderSegment >= segments.Count - 1 && segments.Count > 0)
            segments[^1] = segments[^1] with { LowTtl = false };
        return segments;
    }

    static IEnumerable<int> Positions(string[]? specs, byte[] record, SniLocation? sni) =>
        (specs ?? []).Select(s => ClientHello.Resolve(s, record, sni)).OfType<int>().Distinct().Order();

    /// <summary>Byte slipped in by an OOB segment; the server never sees it.</summary>
    public const byte JunkByte = (byte)'a';

    /// <summary>
    /// Sends the segments one by one with Nagle off, so each leaves as its own TCP segment. A LowTtl
    /// segment goes out with TTL 1 and the TTL is restored before the next send, so TCP's retransmission
    /// of it (about 300 ms later on Windows) carries the normal TTL.
    /// </summary>
    public static async Task SendAsync(Socket s, IReadOnlyList<Segment> segments, CancellationToken ct)
    {
        s.NoDelay = true;
        short ttl = s.Ttl;
        for (int i = 0; i < segments.Count; i++)
        {
            var seg = segments[i];
            if (seg.LowTtl) s.Ttl = 1;
            try
            {
                if (seg.Oob) await s.SendAsync(seg.Data.Append(JunkByte).ToArray(), SocketFlags.OutOfBand, ct);
                else await s.SendAsync(seg.Data, SocketFlags.None, ct);
                if (i < segments.Count - 1) await Task.Delay(seg.LowTtl ? 15 : 5, ct);
            }
            finally { if (seg.LowTtl) s.Ttl = ttl; }
        }
    }
}
