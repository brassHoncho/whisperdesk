using System.Text;
using System.Text.Json;

namespace WhisperDesk.Core;

internal sealed record SpeechMessage(long RequestId, string? SessionId, string Type, JsonElement Payload);

/// <summary>Strict bounded JSONL. One caller owns each direction; no background queue.</summary>
internal sealed class SpeechWire(Stream stream)
{
    internal const int MaximumFrameBytes = 1_048_576;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly byte[] _buffer = new byte[4096];
    private int _position, _length;

    internal static TranscriptionException Invalid() => new(TranscriptionErrorCode.ProviderFailed, "The local speech protocol failed validation.");

    internal async Task<SpeechMessage> ReadAsync(CancellationToken cancellationToken)
    {
        using var frame = new MemoryStream();
        while (true)
        {
            if (_position == _length)
            {
                _length = await stream.ReadAsync(_buffer, cancellationToken).ConfigureAwait(false);
                _position = 0;
                if (_length == 0) throw Invalid();
            }
            var start = _position;
            while (_position < _length && _buffer[_position] != '\n') _position++;
            var count = _position - start;
            if (frame.Length + count > MaximumFrameBytes) throw Invalid();
            frame.Write(_buffer, start, count);
            if (_position < _length) { _position++; return Parse(frame.ToArray()); }
        }
    }

    internal async Task WriteAsync(long requestId, string? sessionId, string type, object payload, CancellationToken cancellationToken)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { version = 1, requestId, sessionId, type, payload });
        _ = Parse(bytes);
        await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(new byte[] { 10 }, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static SpeechMessage Parse(byte[] bytes)
    {
        try
        {
            if (bytes.Length == 0 || bytes.Length > MaximumFrameBytes || bytes[0] == 0xef) throw Invalid();
            var text = StrictUtf8.GetString(bytes);
            using var document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false });
            var root = document.RootElement;
            Fields(root, "version", "requestId", "sessionId", "type", "payload");
            if (Integer(root, "version", 1, 1) != 1) throw Invalid();
            var id = Integer(root, "requestId", 1, long.MaxValue);
            var type = String(root, "type", 32);
            var session = root.GetProperty("sessionId");
            string? sessionId = session.ValueKind == JsonValueKind.Null ? null : String(root, "sessionId", 32);
            if (sessionId is not null && (sessionId.Length != 32 || sessionId.All(c => c == '0') || sessionId.Any(c => !char.IsAsciiHexDigitLower(c)))) throw Invalid();
            var payload = root.GetProperty("payload");
            var sessionType = type is "start" or "audio" or "end" or "cancel" or "started" or "partial" or "ack" or "final" or "finished" or "cancelled";
            if (type != "error" && sessionType != (sessionId is not null)) throw Invalid();
            switch (type)
            {
                case "hello": case "start": case "cancel": case "shutdown": case "started": case "cancelled": case "bye": Fields(payload); break;
                case "helloAck":
                    Fields(payload, "runtimeArchive", "actualBackend"); String(payload, "runtimeArchive", 128); NullBackend(payload); break;
                case "load":
                    Fields(payload, "modelPath", "sha256", "bytes", "device");
                    String(payload, "modelPath", 32767);
                    var hash = String(payload, "sha256", 64);
                    if (hash.Length != 64 || hash.Any(c => !char.IsAsciiHexDigitLower(c))) throw Invalid();
                    Integer(payload, "bytes", 1, long.MaxValue); Integer(payload, "device", -1, 32); break;
                case "loaded":
                    Fields(payload, "reused", "device", "actualBackend");
                    if (payload.GetProperty("reused").ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw Invalid();
                    Integer(payload, "device", -1, 32); NullBackend(payload); break;
                case "audio":
                    Fields(payload, "sequence", "sampleOffset", "pcm");
                    Integer(payload, "sequence", 0, 28_799_999); Integer(payload, "sampleOffset", 0, 28_799_999);
                    var encoded = String(payload, "pcm", 3416);
                    var pcm = Convert.FromBase64String(encoded);
                    if (pcm.Length is < 2 or > 2560 || pcm.Length % 2 != 0 || Convert.ToBase64String(pcm) != encoded) throw Invalid();
                    break;
                case "ack":
                    Fields(payload, "sequence", "sampleOffset"); Integer(payload, "sequence", 0, 28_799_999); Integer(payload, "sampleOffset", 1, 28_800_000); break;
                case "end": case "finished": Fields(payload, "totalSamples"); Integer(payload, "totalSamples", 1, 28_800_000); break;
                case "partial": case "final": Fields(payload, "text"); String(payload, "text", 131072, allowEmpty: true); break;
                case "error":
                    Fields(payload, "code");
                    if (String(payload, "code", 32) is not ("model_missing" or "model_hash_mismatch" or "runtime_missing" or "provider_failed" or "protocol_error")) throw Invalid();
                    break;
                default: throw Invalid();
            }
            return new(id, sessionId, type, payload.Clone());
        }
        catch (TranscriptionException) { throw; }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException or FormatException or OverflowException) { throw Invalid(); }
    }

    private static void NullBackend(JsonElement value) { if (value.GetProperty("actualBackend").ValueKind != JsonValueKind.Null) throw Invalid(); }
    private static void Fields(JsonElement value, params string[] names)
    {
        if (value.ValueKind != JsonValueKind.Object || value.EnumerateObject().Count() != names.Length || names.Any(name => !value.TryGetProperty(name, out _))) throw Invalid();
    }
    private static long Integer(JsonElement value, string key, long min, long max)
    {
        var field = value.GetProperty(key);
        if (field.ValueKind != JsonValueKind.Number || !field.TryGetInt64(out var number) || number < min || number > max) throw Invalid();
        return number;
    }
    private static string String(JsonElement value, string key, int maximumBytes, bool allowEmpty = false)
    {
        var field = value.GetProperty(key);
        if (field.ValueKind != JsonValueKind.String) throw Invalid();
        var result = field.GetString()!;
        if ((!allowEmpty && result.Length == 0) || result.Contains('\0') || StrictUtf8.GetByteCount(result) > maximumBytes) throw Invalid();
        return result;
    }
}
