using System.Runtime.CompilerServices;
using System.Text;
namespace WhisperDesk.Core;

/// <summary>The same read-locked handle is validated and streamed. Ambiguous chunks are rejected.</summary>
internal sealed class CanonicalWav : IAsyncDisposable
{
    private readonly FileStream _stream;
    private readonly long _offset;
    internal long TotalSamples { get; }
    private CanonicalWav(FileStream stream, long offset, long bytes) { _stream = stream; _offset = offset; TotalSamples = bytes / 2; }
    internal static CanonicalWav Open(string path)
    {
        FileStream? stream = null;
        try
        {
            if (!Path.IsPathFullyQualified(path)) throw new IOException();
            stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);
            using var reader = new BinaryReader(stream, Encoding.ASCII, leaveOpen: true);
            string Tag() => Encoding.ASCII.GetString(reader.ReadBytes(4));
            if (Tag() != "RIFF") throw new IOException();
            var end = 8L + reader.ReadUInt32();
            if (end != stream.Length || Tag() != "WAVE") throw new IOException();
            bool format = false, audio = false; long offset = 0, audioBytes = 0;
            while (stream.Position + 8 <= end)
            {
                var tag = Tag(); var bytes = reader.ReadUInt32(); var next = stream.Position + bytes + bytes % 2;
                if (next > end) throw new IOException();
                if (tag == "fmt ")
                {
                    if (format || bytes != 16 || reader.ReadUInt16() != 1 || reader.ReadUInt16() != 1 || reader.ReadUInt32() != 16000 || reader.ReadUInt32() != 32000 || reader.ReadUInt16() != 2 || reader.ReadUInt16() != 16) throw new IOException();
                    format = true;
                }
                else if (tag == "data")
                {
                    if (audio || !format || bytes is 0 or > 57_600_000 || bytes % 2 != 0) throw new IOException();
                    audio = true; offset = stream.Position; audioBytes = bytes;
                }
                stream.Position = next;
            }
            if (!format || !audio || stream.Position != end) throw new IOException();
            return new(stream, offset, audioBytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            stream?.Dispose(); throw new TranscriptionException(TranscriptionErrorCode.AudioInvalid, "Audio must be an unambiguous readable PCM16 mono 16-kHz WAV file.");
        }
    }
    internal async IAsyncEnumerable<ReadOnlyMemory<byte>> Frames([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        _stream.Position = _offset; long remaining = TotalSamples * 2;
        while (remaining > 0)
        {
            var bytes = new byte[(int)Math.Min(2560, remaining)];
            await _stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
            remaining -= bytes.Length; yield return bytes;
        }
    }
    public ValueTask DisposeAsync() => _stream.DisposeAsync();
}
