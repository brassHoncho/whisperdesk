using System.Text.Json;

namespace WhisperDesk.Core;

internal readonly record struct BoundedJsonToken(
    JsonTokenType Type,
    string? StringValue = null,
    long? IntegerValue = null,
    bool? BooleanValue = null);

/// <summary>Reads strict JSON tokens incrementally without buffering the whole document.</summary>
internal sealed class BoundedJsonTokenStream
{
    internal const int MaxBufferedBytes = 48 * 1024 * 1024;
    private const int InitialBufferSize = 4096;
    private readonly Stream _stream;
    private readonly JsonReaderOptions _options = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = 5,
    };
    private byte[] _buffer = new byte[InitialBufferSize];
    private int _buffered;
    private JsonReaderState _state;
    private bool _endOfStream;

    internal BoundedJsonTokenStream(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead)
            throw new ArgumentException("The stream must be readable.", nameof(stream));
        if (!stream.CanSeek)
            throw new ArgumentException("The stream must be seekable.", nameof(stream));
        _stream = stream;
        _state = new JsonReaderState(_options);
    }

    internal async ValueTask<BoundedJsonToken?> ReadAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            var reader = new Utf8JsonReader(_buffer.AsSpan(0, _buffered), _endOfStream, _state);
            if (reader.Read())
            {
                BoundedJsonToken token = CreateToken(ref reader);
                Consume((int)reader.BytesConsumed);
                _state = reader.CurrentState;
                return token;
            }

            int consumed = checked((int)reader.BytesConsumed);
            _state = reader.CurrentState;
            Consume(consumed);
            if (_endOfStream)
            {
                if (_buffered != 0)
                    throw new JsonException("The JSON document ends with an incomplete token.");
                return null;
            }

            await FillAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    internal void Reset()
    {
        _stream.Seek(0, SeekOrigin.Begin);
        _buffered = 0;
        _endOfStream = false;
        _state = new JsonReaderState(_options);
    }

    private static BoundedJsonToken CreateToken(ref Utf8JsonReader reader)
    {
        JsonTokenType type = reader.TokenType;
        return type switch
        {
            JsonTokenType.String or JsonTokenType.PropertyName =>
                new BoundedJsonToken(type, StringValue: reader.GetString()),
            JsonTokenType.Number when reader.TryGetInt64(out long integer) =>
                new BoundedJsonToken(type, IntegerValue: integer),
            JsonTokenType.Number => throw new JsonException("Only signed 64-bit integer JSON numbers are supported."),
            JsonTokenType.True => new BoundedJsonToken(type, BooleanValue: true),
            JsonTokenType.False => new BoundedJsonToken(type, BooleanValue: false),
            _ => new BoundedJsonToken(type),
        };
    }

    private async ValueTask FillAsync(CancellationToken cancellationToken)
    {
        if (_buffered == MaxBufferedBytes)
            throw new JsonException($"A JSON token exceeds the {MaxBufferedBytes}-byte limit.");

        if (_buffered == _buffer.Length)
        {
            int newSize = (int)Math.Min(MaxBufferedBytes, Math.Max((long)_buffer.Length * 2, InitialBufferSize));
            Array.Resize(ref _buffer, newSize);
        }

        int read = await _stream.ReadAsync(
            _buffer.AsMemory(_buffered, Math.Min(_buffer.Length - _buffered, MaxBufferedBytes - _buffered)),
            cancellationToken).ConfigureAwait(false);
        if (read == 0)
            _endOfStream = true;
        else
            _buffered += read;
    }

    private void Consume(int count)
    {
        if (count == 0)
            return;
        _buffered -= count;
        if (_buffered > 0)
            Buffer.BlockCopy(_buffer, count, _buffer, 0, _buffered);
    }
}
