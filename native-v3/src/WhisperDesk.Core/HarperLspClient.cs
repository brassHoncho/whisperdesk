using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace WhisperDesk.Core;

public sealed class HarperProtocolException : Exception
{
    public HarperProtocolException(GrammarReason reason) : base("Local grammar protocol failure.") => Reason = reason;
    public GrammarReason Reason { get; }
    public override string ToString() => $"HarperProtocolException(reason={Reason}, details-redacted)";
}

internal sealed class HarperPrivateConfiguration
{
    internal HarperPrivateConfiguration(string userDictionary, string workspaceDictionary,
        string fileDictionaryDirectory, string ignoredLintsDirectory)
    {
        UserDictionary = userDictionary; WorkspaceDictionary = workspaceDictionary;
        FileDictionaryDirectory = fileDictionaryDirectory; IgnoredLintsDirectory = ignoredLintsDirectory;
    }
    internal string UserDictionary { get; }
    internal string WorkspaceDictionary { get; }
    internal string FileDictionaryDirectory { get; }
    internal string IgnoredLintsDirectory { get; }
}

internal sealed class HarperPolishResponse
{
    internal HarperPolishResponse(GrammarEditResult edits) => Edits = edits;
    internal GrammarEditResult Edits { get; }
}

internal sealed class HarperLspClientTestHooks
{
    internal Action? BeforeFailurePublication { get; init; }
    internal Func<CancellationToken, Task>? BeforeWriteAsync { get; init; }
    internal Func<Task>? BeforeReaderSettlementAsync { get; init; }
}

internal sealed class HarperTransportBudget
{
    private int _exchangeFrames;
    private long _exchangeBytes;
    private int _idleFrames;
    private long _idleBytes;
    private bool _exchangeActive;

    internal void BeginExchange()
    {
        if (_exchangeActive) throw new HarperProtocolException(GrammarReason.RuntimeBusy);
        _exchangeFrames = 0; _exchangeBytes = 0; _exchangeActive = true;
    }

    internal void EndExchange() => _exchangeActive = false;
    internal void CountOutgoing(int bytes) => CountExchange(bytes);

    internal void CountIncoming(int bytes)
    {
        if (_exchangeActive) { CountExchange(bytes); return; }
        _idleFrames++;
        _idleBytes = checked(_idleBytes + bytes);
        if (_idleFrames > HarperLspClient.MaximumIdleStdoutFrames || _idleBytes > HarperLspClient.MaximumIdleStdoutBytes)
            throw new HarperProtocolException(GrammarReason.ResourceLimit);
    }

    private void CountExchange(int bytes)
    {
        if (!_exchangeActive || bytes < 0) throw new HarperProtocolException(GrammarReason.ProtocolInvalid);
        _exchangeFrames++;
        _exchangeBytes = checked(_exchangeBytes + bytes);
        if (_exchangeFrames > HarperLspClient.MaximumFramesPerExchange || _exchangeBytes > HarperLspClient.MaximumExchangeBytes)
            throw new HarperProtocolException(GrammarReason.ResourceLimit);
    }
}

internal static class HarperFrameReader
{
    internal static async Task<(JsonDocument Message, int FrameBytes)> ReadAsync(Stream output,
        CancellationToken cancellationToken, Action? waitingAtBoundary = null, Action? frameStarted = null)
    {
        var header = new List<byte>(128);
        var one = new byte[1];
        var firstByte = true;
        while (true)
        {
            var pending = output.ReadAsync(one, cancellationToken);
            if (firstByte && !pending.IsCompletedSuccessfully) waitingAtBoundary?.Invoke();
            var read = await pending.ConfigureAwait(false);
            if (read == 0) throw new HarperProtocolException(GrammarReason.ProcessExited);
            if (firstByte)
            {
                frameStarted?.Invoke();
                firstByte = false;
            }
            header.Add(one[0]);
            if (header.Count > HarperLspClient.MaximumHeaderBytes)
                throw new HarperProtocolException(GrammarReason.ResourceLimit);
            var count = header.Count;
            if (count >= 4 && header[count - 4] == '\r' && header[count - 3] == '\n' &&
                header[count - 2] == '\r' && header[count - 1] == '\n') break;
        }
        var length = HarperLspClient.ParseHeader(header.ToArray());
        var body = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            await output.ReadExactlyAsync(body.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
            HarperLspClient.ValidateJson(body.AsSpan(0, length));
            return (JsonDocument.Parse(body.AsSpan(0, length).ToArray(),
                new JsonDocumentOptions { MaxDepth = HarperLspClient.MaximumJsonDepth }), header.Count + length);
        }
        catch (EndOfStreamException) { throw new HarperProtocolException(GrammarReason.ProcessExited); }
        catch (JsonException) { throw new HarperProtocolException(GrammarReason.ProtocolInvalid); }
        finally { ArrayPool<byte>.Shared.Return(body); }
    }
}

public sealed class HarperLspClient : IDisposable
{
    public const int MaximumHeaderBytes = 4096;
    public const int MaximumBodyBytes = 256 * 1024;
    public const int MaximumJsonDepth = 32;
    public const int MaximumFramesPerExchange = 256;
    public const int MaximumExchangeBytes = 2 * 1024 * 1024;
    public const int MaximumDiagnostics = 64;
    public const int MaximumActions = 16;
    public const int MaximumConfigurationItems = 8;
    public const int MaximumExchangeStderrBytes = 256 * 1024;
    public const int MaximumProcessStderrBytes = 1024 * 1024;
    public const int MaximumIdleStdoutFrames = 64;
    public const int MaximumIdleStdoutBytes = 256 * 1024;
    private readonly Stream _input;
    private readonly Stream _output;
    private readonly HarperPrivateConfiguration _configuration;
    private readonly Action<GrammarReason>? _backgroundFailure;
    private readonly Channel<InboundMessage> _messages = Channel.CreateUnbounded<InboundMessage>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private readonly CancellationTokenSource _readerCancellation = new();
    private readonly Task _readerWork;
    private readonly object _counterGate = new();
    private readonly HarperTransportBudget _transportBudget = new();
    private readonly HarperLspClientTestHooks? _testHooks;
    private readonly object _protocolGate = new();
    private readonly object _writeGate = new();
    private readonly HashSet<string> _ownedUris = new(StringComparer.Ordinal);
    private readonly Guid _epoch = Guid.NewGuid();
    private long _nextId = 1;
    private Exception? _readerFailure;
    private string? _activeUri;
    private long? _expectedResponseId;
    private bool _expectedResponseReceived;
    private bool _diagnosticsReceived;
    private bool _closingDocument;
    private bool _closeDiagnosticsReceived;
    private int _pendingMessages;
    private bool _readerAtMessageBoundary;
    private bool _frameInProgress;
    private TaskCompletionSource _quiescenceChanged = NewSignal();
    private int _activeWrites;
    private bool _writesClosed;
    private TaskCompletionSource? _writesSettled;
    private bool _initialized;
    private bool _disposed;

    internal HarperLspClient(Stream input, Stream output, HarperPrivateConfiguration configuration,
        Action<GrammarReason>? backgroundFailure = null, HarperLspClientTestHooks? testHooks = null)
    {
        _input = input; _output = output; _configuration = configuration;
        _backgroundFailure = backgroundFailure; _testHooks = testHooks;
        _readerWork = PumpMessagesAsync();
    }

    internal Task ReaderSettlement => _readerWork;

    internal Task BeginSettlement()
    {
        lock (_writeGate)
        {
            _writesClosed = true;
            return _activeWrites == 0
                ? _readerWork
                : Task.WhenAll(_readerWork, _writesSettled!.Task);
        }
    }

    internal async Task InitializeAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        BeginExchange();
        var id = NextId();
        ExpectResponse(id);
        await WriteAsync(new
        {
            jsonrpc = "2.0", id, method = "initialize",
            @params = new
            {
                processId = Environment.ProcessId,
                rootUri = (string?)null, rootPath = (string?)null,
                workspaceFolders = (object?)null,
                capabilities = new
                {
                    workspace = new { configuration = true },
                    general = new { positionEncodings = new[] { "utf-16" } },
                    textDocument = new
                    {
                        publishDiagnostics = new { versionSupport = true },
                        codeAction = new { codeActionLiteralSupport = new { codeActionKind = new { valueSet = new[] { "quickfix" } } } },
                    },
                },
            },
        }, cancellationToken).ConfigureAwait(false);
        using var response = await ReadUntilResponseAsync(id, null, cancellationToken).ConfigureAwait(false);
        var capabilities = response.RootElement.GetProperty("result").GetProperty("capabilities");
        if (capabilities.TryGetProperty("positionEncoding", out var encoding) &&
            (encoding.ValueKind != JsonValueKind.String || encoding.GetString() != "utf-16"))
            throw Protocol();
        await WriteAsync(new { jsonrpc = "2.0", method = "initialized", @params = new { } }, cancellationToken).ConfigureAwait(false);
        await ReadAndHandleExpectedConfigurationAsync(null, cancellationToken).ConfigureAwait(false);
        await SettleAndFinishExchangeAsync(null, initialize: true, cancellationToken).ConfigureAwait(false);
    }

    internal async Task<HarperPolishResponse> PolishAsync(string text, GrammarLevel level,
        long deadline, TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (!_initialized) throw Protocol();
        BeginExchange();
        EnsureBeforeDeadline(deadline, timeProvider);
        var uri = $"file:///whisperdesk-synthetic/{_epoch:N}/{Guid.NewGuid():N}.md";
        OpenDocument(uri);
        await WriteAsync(new
        {
            jsonrpc = "2.0", method = "textDocument/didOpen",
            @params = new { textDocument = new { uri, languageId = "markdown", version = 1, text } },
        }, cancellationToken).ConfigureAwait(false);
        await ReadAndHandleExpectedConfigurationAsync(uri, cancellationToken).ConfigureAwait(false);
        using var publication = await ReadUntilNotificationAsync("textDocument/publishDiagnostics", uri, cancellationToken).ConfigureAwait(false);
        EnsureBeforeDeadline(deadline, timeProvider);
        var parameters = publication.RootElement.GetProperty("params");
        if (parameters.GetProperty("uri").GetString() != uri) throw Protocol();
        if (parameters.TryGetProperty("version", out var version) && version.ValueKind != JsonValueKind.Null &&
            (version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number) || number != 1)) throw Protocol();
        var diagnostics = parameters.GetProperty("diagnostics");
        if (diagnostics.ValueKind != JsonValueKind.Array || diagnostics.GetArrayLength() > MaximumDiagnostics)
            throw ResourceLimit();
        var edits = new List<GrammarTextEdit>();
        var diagnosticOrder = 0;
        foreach (var diagnostic in diagnostics.EnumerateArray())
        {
            if (diagnostic.ValueKind != JsonValueKind.Object || !diagnostic.TryGetProperty("code", out var codeValue) ||
                codeValue.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(codeValue.GetString())) throw Protocol();
            var code = codeValue.GetString()!;
            if (!GrammarPolicy.ShouldApplyRule(level, code)) { diagnosticOrder++; continue; }
            var range = diagnostic.GetProperty("range");
            var id = NextId();
            ExpectResponse(id);
            await WriteAsync(new
            {
                jsonrpc = "2.0", id, method = "textDocument/codeAction",
                @params = new
                {
                    textDocument = new { uri }, range = JsonSerializer.Deserialize<object>(range.GetRawText()),
                    context = new { diagnostics = new[] { JsonSerializer.Deserialize<object>(diagnostic.GetRawText()) } },
                },
            }, cancellationToken).ConfigureAwait(false);
            using var actionResponse = await ReadUntilResponseAsync(id, uri, cancellationToken).ConfigureAwait(false);
            EnsureBeforeDeadline(deadline, timeProvider);
            var result = actionResponse.RootElement.GetProperty("result");
            if (result.ValueKind != JsonValueKind.Array || result.GetArrayLength() > MaximumActions) throw ResourceLimit();
            var chosen = ParseFirstEligibleAction(result, uri, diagnosticOrder);
            if (chosen is not null) edits.AddRange(chosen);
            diagnosticOrder++;
        }
        var applied = GrammarEditApplier.Apply(text, edits);
        if (!applied.IsValid) throw new HarperProtocolException(GrammarReason.InvalidEdit);
        await SettleReceivedMessagesAsync(uri, cancellationToken).ConfigureAwait(false);
        EnsureBeforeDeadline(deadline, timeProvider);
        // Harper v2.6.0 acknowledges didClose with one empty diagnostics publication.
        // Keep this URI owned until the acknowledgement is consumed, even if the pipe is briefly idle.
        lock (_protocolGate) _closingDocument = true;
        await WriteAsync(new
        {
            jsonrpc = "2.0", method = "textDocument/didClose",
            @params = new { textDocument = new { uri } },
        }, cancellationToken).ConfigureAwait(false);
        using var closePublication = await ReadUntilNotificationAsync("textDocument/publishDiagnostics", uri, cancellationToken).ConfigureAwait(false);
        await SettleAndFinishExchangeAsync(uri, initialize: false, cancellationToken).ConfigureAwait(false);
        EnsureBeforeDeadline(deadline, timeProvider);
        return new HarperPolishResponse(applied);
    }

    private List<GrammarTextEdit>? ParseFirstEligibleAction(JsonElement actions, string uri, int diagnosticOrder)
    {
        foreach (var action in actions.EnumerateArray())
        {
            if (action.ValueKind != JsonValueKind.Object) throw Protocol();
            if (!action.TryGetProperty("title", out var titleValue) || titleValue.ValueKind != JsonValueKind.String) throw Protocol();
            var title = titleValue.GetString()!.ToLowerInvariant();
            if (title.Contains("ignore", StringComparison.Ordinal) || title.Contains("dictionary", StringComparison.Ordinal) ||
                title.StartsWith("add", StringComparison.Ordinal) ||
                (action.TryGetProperty("command", out var command) && !IsInertStatisticsCompanion(command)) ||
                action.TryGetProperty("disabled", out _) || action.TryGetProperty("data", out _)) continue;
            if (!action.TryGetProperty("edit", out var edit) || edit.ValueKind != JsonValueKind.Object) continue;
            return ParseWorkspaceEdit(edit, uri, diagnosticOrder);
        }
        return null;
    }

    private static bool IsInertStatisticsCompanion(JsonElement command)
    {
        // The pinned server attaches statistics bookkeeping to every correction. Accept only
        // that exact metadata shape; apply its self-contained edit without executing the command.
        return command.ValueKind == JsonValueKind.Object && command.EnumerateObject().Count() == 3 &&
            command.TryGetProperty("title", out var title) && title.ValueKind == JsonValueKind.String &&
            title.GetString() == "Record lint statistic" &&
            command.TryGetProperty("command", out var name) && name.ValueKind == JsonValueKind.String &&
            name.GetString() == "HarperRecordLint" &&
            command.TryGetProperty("arguments", out var arguments) && arguments.ValueKind == JsonValueKind.Array &&
            arguments.GetArrayLength() == 1 && arguments[0].ValueKind == JsonValueKind.String;
    }

    private static List<GrammarTextEdit> ParseWorkspaceEdit(JsonElement edit, string uri, int diagnosticOrder)
    {
        var hasChanges = edit.TryGetProperty("changes", out var changes);
        var hasDocumentChanges = edit.TryGetProperty("documentChanges", out var documentChanges);
        if (hasChanges == hasDocumentChanges) throw Protocol();
        JsonElement editArray;
        if (hasChanges)
        {
            if (changes.ValueKind != JsonValueKind.Object) throw Protocol();
            var properties = changes.EnumerateObject().ToArray();
            if (properties.Length != 1 || properties[0].Name != uri) throw Protocol();
            editArray = properties[0].Value;
        }
        else
        {
            if (documentChanges.ValueKind != JsonValueKind.Array || documentChanges.GetArrayLength() != 1) throw Protocol();
            var documentEdit = documentChanges[0];
            if (!documentEdit.TryGetProperty("textDocument", out var identifier) ||
                identifier.GetProperty("uri").GetString() != uri) throw Protocol();
            if (identifier.TryGetProperty("version", out var version) && version.ValueKind != JsonValueKind.Null &&
                (version.ValueKind != JsonValueKind.Number || version.GetInt32() != 1)) throw Protocol();
            editArray = documentEdit.GetProperty("edits");
        }
        if (editArray.ValueKind != JsonValueKind.Array) throw Protocol();
        var output = new List<GrammarTextEdit>();
        var actionOrder = 0;
        foreach (var item in editArray.EnumerateArray())
        {
            if (item.TryGetProperty("annotationId", out _)) throw Protocol();
            var range = item.GetProperty("range");
            var start = ParsePosition(range.GetProperty("start"));
            var end = ParsePosition(range.GetProperty("end"));
            if (!item.TryGetProperty("newText", out var newText) || newText.ValueKind != JsonValueKind.String) throw Protocol();
            output.Add(new GrammarTextEdit(start, end, newText.GetString()!, diagnosticOrder, actionOrder++));
        }
        return output;
    }

    private static GrammarTextPosition ParsePosition(JsonElement position)
    {
        if (position.ValueKind != JsonValueKind.Object || !position.TryGetProperty("line", out var line) ||
            !position.TryGetProperty("character", out var character) || line.ValueKind != JsonValueKind.Number ||
            character.ValueKind != JsonValueKind.Number || !line.TryGetInt32(out var lineValue) ||
            !character.TryGetInt32(out var characterValue)) throw Protocol();
        return new GrammarTextPosition(lineValue, characterValue);
    }

    private async Task<JsonDocument> ReadUntilResponseAsync(long expectedId, string? ownedUri, CancellationToken cancellationToken)
    {
        while (true)
        {
            var message = await ReadDocumentAsync(cancellationToken).ConfigureAwait(false);
            var root = message.RootElement;
            if (IsServerRequest(root))
            { await HandleServerRequestAsync(root, ownedUri, cancellationToken).ConfigureAwait(false); message.Dispose(); continue; }
            if (root.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out var value))
            {
                if (value != expectedId || (!root.TryGetProperty("result", out _) && !root.TryGetProperty("error", out _)))
                { message.Dispose(); throw Protocol(); }
                CompleteResponse(expectedId);
                return message;
            }
            message.Dispose();
            throw Protocol();
        }
    }

    private async Task<JsonDocument> ReadUntilNotificationAsync(string expectedMethod, string uri, CancellationToken cancellationToken)
    {
        while (true)
        {
            var message = await ReadDocumentAsync(cancellationToken).ConfigureAwait(false);
            var root = message.RootElement;
            if (IsServerRequest(root))
            { await HandleServerRequestAsync(root, uri, cancellationToken).ConfigureAwait(false); message.Dispose(); continue; }
            if (root.TryGetProperty("method", out var method) && method.ValueKind == JsonValueKind.String)
            {
                if (method.GetString() == expectedMethod)
                {
                    if (!root.TryGetProperty("params", out var parameters) || parameters.ValueKind != JsonValueKind.Object ||
                        !parameters.TryGetProperty("uri", out var messageUri) || messageUri.ValueKind != JsonValueKind.String)
                    { message.Dispose(); throw Protocol(); }
                    if (messageUri.GetString() != uri) { message.Dispose(); continue; }
                    return message;
                }
                if (method.GetString() is "window/logMessage" or "$/progress") { message.Dispose(); continue; }
            }
            message.Dispose();
            throw Protocol();
        }
    }

    private async Task ReadAndHandleExpectedConfigurationAsync(string? uri, CancellationToken cancellationToken)
    {
        while (true)
        {
            using var message = await ReadDocumentAsync(cancellationToken).ConfigureAwait(false);
            if (!IsServerRequest(message.RootElement)) throw Protocol();
            var method = message.RootElement.GetProperty("method");
            if (method.ValueKind != JsonValueKind.String) throw Protocol();
            if (method.GetString() == "workspace/configuration")
            {
                await HandleConfigurationAsync(message.RootElement, uri, cancellationToken).ConfigureAwait(false);
                return;
            }
            await HandleServerRequestAsync(message.RootElement, uri, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task HandleServerRequestAsync(JsonElement request, string? uri, CancellationToken cancellationToken)
    {
        var method = request.GetProperty("method").GetString();
        if (method == "workspace/configuration")
        { await HandleConfigurationAsync(request, uri, cancellationToken).ConfigureAwait(false); return; }
        var id = ParseServerId(request.GetProperty("id"));
        if (method == "workspace/applyEdit")
            await WriteAsync(new { jsonrpc = "2.0", id, result = new { applied = false } }, cancellationToken).ConfigureAwait(false);
        else
            await WriteAsync(new { jsonrpc = "2.0", id, error = new { code = -32601, message = "Method not supported" } }, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleConfigurationAsync(JsonElement request, string? ownedUri, CancellationToken cancellationToken)
    {
        var id = ParseServerId(request.GetProperty("id"));
        if (!request.TryGetProperty("params", out var parameters) || parameters.ValueKind != JsonValueKind.Object ||
            !parameters.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array ||
            items.GetArrayLength() != 1) throw Protocol();
        var item = items[0];
        if (item.ValueKind != JsonValueKind.Object) throw Protocol();
        if (item.TryGetProperty("scopeUri", out var scope) && scope.ValueKind != JsonValueKind.Null &&
            (scope.ValueKind != JsonValueKind.String || scope.GetString() != ownedUri)) throw Protocol();
        if (item.TryGetProperty("section", out var section) && section.ValueKind != JsonValueKind.Null) throw Protocol();
        var results = new object?[]
        {
            new Dictionary<string, object>
            {
                ["harper-ls"] = new Dictionary<string, object>
                {
                    ["userDictPath"] = _configuration.UserDictionary,
                    ["workspaceDictPath"] = _configuration.WorkspaceDictionary,
                    ["fileDictPath"] = _configuration.FileDictionaryDirectory,
                    ["ignoredLintsPath"] = _configuration.IgnoredLintsDirectory,
                    ["linters"] = new Dictionary<string, object>(), ["dialect"] = "American",
                    ["isolateEnglish"] = false,
                    ["markdown"] = new Dictionary<string, object> { ["ignoreLinkTitle"] = false },
                },
            },
        };
        await WriteAsync(new { jsonrpc = "2.0", id, result = results }, cancellationToken).ConfigureAwait(false);
    }

    internal static object ParseServerId(JsonElement id)
    {
        if (id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out var number) && number >= 0) return number;
        if (id.ValueKind == JsonValueKind.String)
        {
            var value = id.GetString()!;
            if (value.Length is > 0 and <= 128 && value.All(static ch => ch <= 0x7f)) return value;
        }
        throw Protocol();
    }

    private static bool IsServerRequest(JsonElement root) => root.TryGetProperty("method", out _) && root.TryGetProperty("id", out _);

    private async Task WriteAsync(object payload, CancellationToken cancellationToken)
    {
        using var write = BeginWrite();
        if (_testHooks?.BeforeWriteAsync is not null)
            await _testHooks.BeforeWriteAsync(cancellationToken).ConfigureAwait(false);
        var body = JsonSerializer.SerializeToUtf8Bytes(payload, new JsonSerializerOptions { MaxDepth = MaximumJsonDepth });
        if (body.Length > MaximumBodyBytes) throw ResourceLimit();
        var header = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
        CountFrame(header.Length + body.Length);
        await _input.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        await _input.WriteAsync(body, cancellationToken).ConfigureAwait(false);
        await _input.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<JsonDocument> ReadDocumentAsync(CancellationToken cancellationToken)
    {
        ThrowReaderFailure();
        while (await _messages.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            ThrowReaderFailure();
            if (_messages.Reader.TryRead(out var message))
            {
                lock (_protocolGate) _pendingMessages--;
                try { ThrowReaderFailure(); }
                catch { message.Document.Dispose(); throw; }
                return message.Document;
            }
        }
        ThrowReaderFailure();
        throw new HarperProtocolException(GrammarReason.ProcessExited);
    }

    private async Task PumpMessagesAsync()
    {
        try
        {
            while (true)
            {
                var (message, frameBytes) = await ReadDocumentFromStreamAsync(_readerCancellation.Token).ConfigureAwait(false);
                CountIncomingFrame(frameBytes);
                if (!ClassifyIncoming(message))
                {
                    message.Dispose();
                    CompleteFrame();
                    continue;
                }
                lock (_protocolGate) _pendingMessages++;
                if (!_messages.Writer.TryWrite(new InboundMessage(message)))
                {
                    message.Dispose();
                    throw ResourceLimit();
                }
                CompleteFrame();
            }
        }
        catch (OperationCanceledException) when (_readerCancellation.IsCancellationRequested) { }
        catch (HarperProtocolException error) { PublishReaderFailure(error); }
        catch
        {
            PublishReaderFailure(new HarperProtocolException(GrammarReason.ProtocolInvalid));
        }
        finally
        {
            if (_testHooks?.BeforeReaderSettlementAsync is not null)
                await _testHooks.BeforeReaderSettlementAsync().ConfigureAwait(false);
            _messages.Writer.TryComplete();
        }
    }

    private async Task<(JsonDocument Message, int FrameBytes)> ReadDocumentFromStreamAsync(
        CancellationToken cancellationToken) =>
        await HarperFrameReader.ReadAsync(_output, cancellationToken,
            PublishReaderBoundary, BeginFrame).ConfigureAwait(false);

    private bool ClassifyIncoming(JsonDocument message)
    {
        var root = message.RootElement;
        if (root.TryGetProperty("method", out var method))
        {
            if (method.ValueKind != JsonValueKind.String) throw Protocol();
            if (root.TryGetProperty("id", out _)) return true;
            var name = method.GetString();
            if (name is "window/logMessage" or "$/progress") return false;
            if (name != "textDocument/publishDiagnostics" ||
                !root.TryGetProperty("params", out var parameters) || parameters.ValueKind != JsonValueKind.Object ||
                !parameters.TryGetProperty("uri", out var uriValue) || uriValue.ValueKind != JsonValueKind.String)
                throw Protocol();
            var uri = uriValue.GetString()!;
            lock (_protocolGate)
            {
                if (!_ownedUris.Contains(uri)) return false;
                if (_activeUri != uri) throw Protocol();
                if (_closingDocument)
                {
                    if (_closeDiagnosticsReceived ||
                        !parameters.TryGetProperty("diagnostics", out var cleared) ||
                        cleared.ValueKind != JsonValueKind.Array || cleared.GetArrayLength() != 0 ||
                        (parameters.TryGetProperty("version", out var closeVersion) && closeVersion.ValueKind != JsonValueKind.Null))
                        throw Protocol();
                    _closeDiagnosticsReceived = true;
                }
                else
                {
                    if (_diagnosticsReceived) throw Protocol();
                    _diagnosticsReceived = true;
                }
            }
            return true;
        }

        if (!root.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number ||
            !id.TryGetInt64(out var responseId)) throw Protocol();
        lock (_protocolGate)
        {
            if (_expectedResponseId != responseId || _expectedResponseReceived) throw Protocol();
            _expectedResponseReceived = true;
        }
        return true;
    }

    private void ExpectResponse(long id)
    {
        lock (_protocolGate)
        {
            ThrowReaderFailureLocked();
            if (_expectedResponseId is not null) throw Protocol();
            _expectedResponseId = id;
            _expectedResponseReceived = false;
        }
    }

    private void CompleteResponse(long id)
    {
        lock (_protocolGate)
        {
            ThrowReaderFailureLocked();
            if (_expectedResponseId != id || !_expectedResponseReceived) throw Protocol();
            _expectedResponseId = null;
            _expectedResponseReceived = false;
        }
    }

    private void OpenDocument(string uri)
    {
        lock (_protocolGate)
        {
            ThrowReaderFailureLocked();
            if (_activeUri is not null || !_ownedUris.Add(uri)) throw Protocol();
            _activeUri = uri;
            _diagnosticsReceived = false;
            _closingDocument = false;
            _closeDiagnosticsReceived = false;
        }
    }

    private async Task SettleAndFinishExchangeAsync(string? uri, bool initialize,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            await SettleReceivedMessagesAsync(uri, cancellationToken).ConfigureAwait(false);
            lock (_protocolGate)
            {
                ThrowReaderFailureLocked();
                if (!_readerAtMessageBoundary || _frameInProgress || _pendingMessages != 0) continue;
                if (_expectedResponseId is not null || _activeUri != uri) throw Protocol();
                _activeUri = null;
                if (initialize) _initialized = true;
                lock (_counterGate) _transportBudget.EndExchange();
                return;
            }
        }
    }

    private async Task SettleReceivedMessagesAsync(string? uri, CancellationToken cancellationToken)
    {
        while (true)
        {
            await AwaitReaderQuiescenceAsync(cancellationToken).ConfigureAwait(false);
            ThrowReaderFailure();
            if (!_messages.Reader.TryRead(out var inbound))
            {
                lock (_protocolGate)
                {
                    ThrowReaderFailureLocked();
                    if (_pendingMessages == 0 && _readerAtMessageBoundary && !_frameInProgress) return;
                }
                continue;
            }
            lock (_protocolGate) _pendingMessages--;
            using var message = inbound.Document;
            if (!IsServerRequest(message.RootElement)) throw Protocol();
            await HandleServerRequestAsync(message.RootElement, uri, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task AwaitReaderQuiescenceAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            Task wait;
            lock (_protocolGate)
            {
                ThrowReaderFailureLocked();
                if (_readerAtMessageBoundary && !_frameInProgress) return;
                wait = _quiescenceChanged.Task;
            }
            await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private void PublishReaderBoundary()
    {
        TaskCompletionSource signal;
        lock (_protocolGate)
        {
            _readerAtMessageBoundary = true;
            signal = _quiescenceChanged;
            _quiescenceChanged = NewSignal();
        }
        signal.TrySetResult();
    }

    private void BeginFrame()
    {
        TaskCompletionSource signal;
        lock (_protocolGate)
        {
            _readerAtMessageBoundary = false;
            _frameInProgress = true;
            signal = _quiescenceChanged;
            _quiescenceChanged = NewSignal();
        }
        signal.TrySetResult();
    }

    private void CompleteFrame()
    {
        TaskCompletionSource signal;
        lock (_protocolGate)
        {
            _frameInProgress = false;
            signal = _quiescenceChanged;
            _quiescenceChanged = NewSignal();
        }
        signal.TrySetResult();
    }

    private void PublishReaderFailure(HarperProtocolException error)
    {
        TaskCompletionSource signal;
        lock (_protocolGate)
        {
            _readerFailure ??= error;
            _readerAtMessageBoundary = false;
            _frameInProgress = false;
            signal = _quiescenceChanged;
            _quiescenceChanged = NewSignal();
        }
        signal.TrySetResult();
        _messages.Writer.TryComplete();
        _testHooks?.BeforeFailurePublication?.Invoke();
        _backgroundFailure?.Invoke(error.Reason);
    }

    private void ThrowReaderFailure()
    {
        lock (_protocolGate) ThrowReaderFailureLocked();
    }

    private void ThrowReaderFailureLocked()
    {
        if (_readerFailure is HarperProtocolException protocol) throw protocol;
    }

    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private IDisposable BeginWrite()
    {
        lock (_writeGate)
        {
            if (_writesClosed) throw new HarperProtocolException(GrammarReason.ProcessExited);
            if (_activeWrites++ == 0) _writesSettled = NewSignal();
            return new WriteLease(this);
        }
    }

    private void EndWrite()
    {
        TaskCompletionSource? settled = null;
        lock (_writeGate)
        {
            if (--_activeWrites == 0)
            {
                settled = _writesSettled;
                _writesSettled = null;
            }
        }
        settled?.TrySetResult();
    }

    internal static string ParseFrameForTest(byte[] frame)
    {
        var delimiter = FindDelimiter(frame);
        if (delimiter < 0 || delimiter + 4 > MaximumHeaderBytes) throw Protocol();
        var length = ParseHeader(frame.AsSpan(0, delimiter + 4));
        if (frame.Length != delimiter + 4 + length) throw Protocol();
        var body = frame.AsSpan(delimiter + 4, length);
        ValidateJson(body);
        try { return new UTF8Encoding(false, true).GetString(body); }
        catch (DecoderFallbackException) { throw Protocol(); }
    }

    internal static int ParseHeader(ReadOnlySpan<byte> header)
    {
        if (header.Length > MaximumHeaderBytes) throw ResourceLimit();
        string text;
        try { text = Encoding.ASCII.GetString(header); } catch { throw Protocol(); }
        if (!text.EndsWith("\r\n\r\n", StringComparison.Ordinal)) throw Protocol();
        var lengths = new List<string>();
        foreach (var line in text[..^4].Split("\r\n", StringSplitOptions.None))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0) throw Protocol();
            var name = line[..colon];
            var value = line[(colon + 1)..].Trim();
            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) lengths.Add(value);
            else throw Protocol();
        }
        if (lengths.Count != 1 || lengths[0].Length == 0 || lengths[0].Any(static ch => ch is < '0' or > '9') ||
            !int.TryParse(lengths[0], out var length) || length > MaximumBodyBytes) throw ResourceLimit();
        return length;
    }

    internal static void ValidateJson(ReadOnlySpan<byte> body)
    {
        try
        {
            using var document = JsonDocument.Parse(body.ToArray(), new JsonDocumentOptions
            { MaxDepth = MaximumJsonDepth, CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
            if (document.RootElement.ValueKind != JsonValueKind.Object) throw Protocol();
            ValidateNoDuplicates(document.RootElement);
            var root = document.RootElement;
            if (!root.TryGetProperty("jsonrpc", out var version) || version.ValueKind != JsonValueKind.String || version.GetString() != "2.0")
                throw Protocol();
            var shapes = (root.TryGetProperty("method", out _) ? 1 : 0) +
                (root.TryGetProperty("result", out _) ? 1 : 0) + (root.TryGetProperty("error", out _) ? 1 : 0);
            if (shapes != 1) throw Protocol();
        }
        catch (JsonException) { throw Protocol(); }
    }

    private static void ValidateNoDuplicates(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw Protocol();
                ValidateNoDuplicates(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var child in element.EnumerateArray()) ValidateNoDuplicates(child);
    }

    private void CountFrame(int bytes)
    {
        lock (_counterGate) _transportBudget.CountOutgoing(bytes);
    }

    private void CountIncomingFrame(int bytes)
    {
        lock (_counterGate)
        {
            _transportBudget.CountIncoming(bytes);
        }
    }

    private void BeginExchange()
    {
        lock (_counterGate)
        {
            _transportBudget.BeginExchange();
        }
    }

    private long NextId() { if (_nextId == long.MaxValue) throw ResourceLimit(); return _nextId++; }
    private static void EnsureBeforeDeadline(long deadline, TimeProvider provider)
    { if (provider.GetTimestamp() >= deadline) throw new HarperProtocolException(GrammarReason.BudgetExpired); }
    private static HarperProtocolException Protocol() => new(GrammarReason.ProtocolInvalid);
    private static HarperProtocolException ResourceLimit() => new(GrammarReason.ResourceLimit);
    private static int FindDelimiter(byte[] bytes)
    { for (var i = 0; i + 3 < bytes.Length; i++) if (bytes[i] == '\r' && bytes[i + 1] == '\n' && bytes[i + 2] == '\r' && bytes[i + 3] == '\n') return i; return -1; }
    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
    private sealed record InboundMessage(JsonDocument Document);
    private sealed class WriteLease(HarperLspClient owner) : IDisposable
    {
        private HarperLspClient? _owner = owner;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.EndWrite();
    }
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _readerCancellation.Cancel();
        try { _input.Dispose(); } catch { }
        try { _output.Dispose(); } catch { }
        while (_messages.Reader.TryRead(out var message)) message.Document.Dispose();
        _readerCancellation.Dispose();
    }
}
