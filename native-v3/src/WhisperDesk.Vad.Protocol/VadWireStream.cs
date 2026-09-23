using System.Buffers.Binary;

namespace WhisperDesk.Vad.Protocol;

/// <summary>
/// One reader and one writer own each caller-supplied stream; no shared locks or stream disposal.
/// Length prefixes exclude their own four bytes. After cancellation or IO/protocol failure,
/// peers must retire the transport rather than assume the next byte begins another frame.
/// </summary>
internal static class VadWireStream
{
    internal static async ValueTask<VadMessage?> ReadAsync(Stream stream, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var prefix = new byte[4];
        var first = await stream.ReadAsync(prefix, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (first == 0) return null;
        await ReadRemainderAsync(stream, prefix.AsMemory(first), token).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadUInt32LittleEndian(prefix);
        if (length is < VadWire.MinimumBodyBytes or > VadWire.MaximumBodyBytes) throw new VadProtocolException();
        var body = new byte[(int)length];
        await ReadRemainderAsync(stream, body, token).ConfigureAwait(false);
        return VadWire.Decode(body);
    }

    internal static async ValueTask WriteAsync(Stream stream, VadMessage message, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var body = VadWire.Encode(message);
        var prefix = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(prefix, (uint)body.Length);
        // Stream.WriteAsync completes the supplied buffer or throws; it has no partial-count return.
        await stream.WriteAsync(prefix, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        await stream.WriteAsync(body, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
    }

    private static async ValueTask ReadRemainderAsync(Stream stream, Memory<byte> remaining, CancellationToken token)
    {
        while (!remaining.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            var read = await stream.ReadAsync(remaining, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (read == 0) throw new VadProtocolException();
            remaining = remaining[read..];
        }
    }
}
