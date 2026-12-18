using System.Net.Sockets;

namespace DiscordRoute.Core.Desync;

/// <summary>
/// A stream over a connected socket that sends the first TLS record it is given (the ClientHello)
/// through a <see cref="DesyncStrategy"/>, and everything else unchanged. Used by the network check
/// and the planner's direct probes, so they test exactly what the relay does to Discord's traffic.
/// </summary>
public sealed class DesyncStream(Socket socket, NetworkStream inner, DesyncStrategy strategy) : Stream
{
    bool _first = true;

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        if (!_first || !ClientHello.IsHandshakeRecord(buffer.Span) || ClientHello.RecordLength(buffer.Span) != buffer.Length)
        {
            _first = false;
            await inner.WriteAsync(buffer, ct);
            return;
        }
        _first = false;
        await DesyncStrategy.SendAsync(socket, strategy.Plan(buffer.ToArray()), ct);
    }

    public override void Write(byte[] buffer, int offset, int count) =>
        WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => inner.ReadAsync(buffer, ct);
    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
    public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);
    public override void Flush() => inner.Flush();
    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
}
