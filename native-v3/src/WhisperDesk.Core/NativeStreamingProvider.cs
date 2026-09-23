using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace WhisperDesk.Core;

/// <summary>Private persistent local host. One session, one acknowledged input frame, one queued revision.</summary>
public sealed class NativeStreamingProvider : IStreamingTranscriptionProvider, ITranscriptionProvider, IAsyncDisposable
{
    private readonly NativeHostSettings _settings;
    private readonly StreamingModel _defaultModel;
    private readonly LocalOnlyProviderPolicy _policy;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _disposed = new();
    private readonly object _disposeLock = new();
    private Task? _disposeTask;
    private INativeSpeechHostConnection? _host;
    private readonly Func<INativeSpeechHostConnection> _connectionFactory;
    private readonly TimeProvider _time;
    private SpeechWire? _wire;
    private long _requestId;
    private string? _active;
    private NativeHostMetadata? _metadata;
    public NativeHostMetadata? Metadata => Volatile.Read(ref _metadata);
    private NativeLoadObservation? _loadObservation;
    public NativeLoadObservation? LoadObservation => Volatile.Read(ref _loadObservation);
    private OwnedProcessResourceObservation? _resourceObservation;
    public OwnedProcessResourceObservation? ResourceObservation => Volatile.Read(ref _resourceObservation);
    public ProviderCapabilities Capabilities { get; } = new("nemo-streaming", "Local NeMo streaming", ProviderDestination.Local, true, false, new HashSet<string> { "en" });

    public NativeStreamingProvider(NativeHostSettings settings, StreamingModel model, LocalOnlyProviderPolicy? policy = null)
        : this(settings, model, () => new NativeSpeechHostConnection(settings), TimeProvider.System, policy) { }

    internal NativeStreamingProvider(NativeHostSettings settings, StreamingModel model,
        Func<INativeSpeechHostConnection> connectionFactory, TimeProvider time, LocalOnlyProviderPolicy? policy = null)
    { _settings = settings; _defaultModel = model; _policy = policy ?? new(); _connectionFactory = connectionFactory; _time = time; }

    public async IAsyncEnumerable<StreamingRevision> StreamAsync(StreamingRequest request, IAsyncEnumerable<ReadOnlyMemory<byte>> frames,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposed.Token);
        linked.Token.ThrowIfCancellationRequested();
        var output = Channel.CreateBounded<StreamingRevision>(new BoundedChannelOptions(1) { SingleWriter = true, SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
        var work = ProduceAsync(request, frames, output.Writer, linked.Token);
        try
        {
            await foreach (var revision in output.Reader.ReadAllAsync(linked.Token).ConfigureAwait(false))
            { linked.Token.ThrowIfCancellationRequested(); yield return revision; }
            await work.ConfigureAwait(false);
        }
        finally
        {
            await linked.CancelAsync().ConfigureAwait(false);
            await work.ConfigureAwait(false);
        }
    }

    private async Task ProduceAsync(StreamingRequest request, IAsyncEnumerable<ReadOnlyMemory<byte>> frames, ChannelWriter<StreamingRevision> output, CancellationToken token)
    {
        var entered = false;
        ResourceSessionCapture? resources = null;
        INativeSpeechHostConnection? resourceHost = null;
        try
        {
            entered = await _gate.WaitAsync(0, token).ConfigureAwait(false);
            if (!entered) throw SpeechWire.Invalid();
            Volatile.Write(ref _metadata, null);
            Volatile.Write(ref _loadObservation, null);
            if (_settings.CollectOwnedProcessResources)
            {
                resources = new(request.SessionId, "native_host", _time);
                if (!OperatingSystem.IsWindows()) resources.MarkUnavailable("platform_unsupported");
                Volatile.Write(ref _resourceObservation, null);
            }
            token.ThrowIfCancellationRequested();
            _policy.DemandAllowed(request.SessionId, Capabilities);
            if (request.SessionId == Guid.Empty || !IsLocalAbsolutePath(request.Model.Path)) throw SpeechWire.Invalid();
            await EnsureHostAsync(token, resources).ConfigureAwait(false);
            resourceHost = _host;
            if (resources is not null) _host!.SampleResources(resources, ResourceBoundary.BeforeLoad);
            var frequency = _time.TimestampFrequency;
            var observation = new NativeLoadObservation(request.SessionId, _time.GetTimestamp(), null, frequency, null);
            Volatile.Write(ref _loadObservation, observation);
            var loaded = await CommandAsync(null, "load", new { modelPath = request.Model.Path, sha256 = request.Model.ExpectedSha256, bytes = request.Model.ExpectedBytes, device = request.Model.Device }, "loaded", token).ConfigureAwait(false);
            if (loaded.Payload.GetProperty("device").GetInt32() != request.Model.Device) throw SpeechWire.Invalid();
            var reused = loaded.Payload.GetProperty("reused").GetBoolean();
            Volatile.Write(ref _loadObservation, observation with { ValidatedLoadedTicks = _time.GetTimestamp(), ReusedRecognizer = reused });
            Volatile.Write(ref _metadata, new(_settings.RuntimeArchive, request.Model.Device, null, reused) { SessionId = request.SessionId });
            if (resources is not null) _host!.SampleResources(resources, ResourceBoundary.AfterLoad);
            var session = request.SessionId.ToString("N");
            if (resources is not null) _host!.SampleResources(resources, ResourceBoundary.BeforeStart);
            await CommandAsync(session, "start", new { }, "started", token).ConfigureAwait(false);
            _active = session;
            long sequence = 0, samples = 0;
            await foreach (var frame in frames.WithCancellation(token).ConfigureAwait(false))
            {
                if (frame.Length is < 2 or > 2560 || frame.Length % 2 != 0 || samples + frame.Length / 2 > 28_800_000) throw SpeechWire.Invalid();
                var id = await SendAsync(session, "audio", new { sequence, sampleOffset = samples, pcm = Convert.ToBase64String(frame.Span) }, token).ConfigureAwait(false);
                samples += frame.Length / 2;
                while (true)
                {
                    var reply = await ReceiveAsync(id, session, token).ConfigureAwait(false);
                    if (reply.Type == "ack")
                    {
                        if (reply.Payload.GetProperty("sequence").GetInt64() != sequence || reply.Payload.GetProperty("sampleOffset").GetInt64() != samples) throw SpeechWire.Invalid();
                        break;
                    }
                    if (reply.Type != "partial") throw SpeechWire.Invalid();
                    token.ThrowIfCancellationRequested();
                    await output.WriteAsync(new(request.SessionId, reply.Payload.GetProperty("text").GetString()!, false), token).ConfigureAwait(false);
                }
                sequence++;
            }
            if (samples == 0) throw SpeechWire.Invalid();
            var finishId = await SendAsync(session, "end", new { totalSamples = samples }, token).ConfigureAwait(false);
            string? finalText = null;
            while (true)
            {
                var reply = await ReceiveAsync(finishId, session, token).ConfigureAwait(false);
                if (reply.Type == "finished")
                {
                    if (finalText is null || reply.Payload.GetProperty("totalSamples").GetInt64() != samples) throw SpeechWire.Invalid();
                    token.ThrowIfCancellationRequested();
                    await output.WriteAsync(new(request.SessionId, finalText, true), token).ConfigureAwait(false);
                    _active = null; break;
                }
                if (finalText is not null) throw SpeechWire.Invalid();
                if (reply.Type is not ("partial" or "final")) throw SpeechWire.Invalid();
                token.ThrowIfCancellationRequested();
                if (reply.Type == "final") finalText = reply.Payload.GetProperty("text").GetString()!;
                else await output.WriteAsync(new(request.SessionId, reply.Payload.GetProperty("text").GetString()!, false), token).ConfigureAwait(false);
            }
            output.TryComplete();
        }
        catch (Exception error)
        {
            if (entered)
            {
                if (token.IsCancellationRequested) await CooperativeCloseAsync().ConfigureAwait(false);
                else await DropHostAsync().ConfigureAwait(false);
            }
            output.TryComplete(token.IsCancellationRequested ? new OperationCanceledException(token) : error is TranscriptionException ? error : SpeechWire.Invalid());
        }
        finally
        {
            if (entered)
            {
                if (resources is not null)
                {
                    if (_host is not null) _host.SampleResources(resources, ResourceBoundary.Settled);
                    else resources.Capture(ResourceBoundary.Settled, null);
                    (resourceHost ?? _host)?.EndResourceSession(resources);
                    Volatile.Write(ref _resourceObservation, resources.Freeze());
                }
                _gate.Release();
            }
        }
    }

    private async Task EnsureHostAsync(CancellationToken token, ResourceSessionCapture? resources)
    {
        if (_host is { IsRunning: true }) { if (resources is not null) _host.BeginResourceSession(resources); return; }
        await DropHostAsync().ConfigureAwait(false);
        if (!IsLocalAbsolutePath(_settings.ExecutablePath) || !IsLocalAbsolutePath(_settings.RuntimeDirectory)) throw SpeechWire.Invalid();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        _host = _connectionFactory();
        if (resources is not null) _host.BeginResourceSession(resources);
        _wire = await _host.ConnectAsync(deadline.Token).ConfigureAwait(false); _requestId = 0;
        var reply = await CommandAsync(null, "hello", new { }, "helloAck", deadline.Token).ConfigureAwait(false);
        if (reply.Payload.GetProperty("runtimeArchive").GetString() != _settings.RuntimeArchive) throw SpeechWire.Invalid();
    }

    private async Task<long> SendAsync(string? session, string type, object payload, CancellationToken token)
    {
        var id = checked(++_requestId);
        await _wire!.WriteAsync(id, session, type, payload, token).ConfigureAwait(false);
        return id;
    }
    private static bool IsLocalAbsolutePath(string path) => Path.IsPathFullyQualified(path) && !Path.GetFullPath(path).StartsWith(@"\\", StringComparison.Ordinal);
    private async Task<SpeechMessage> ReceiveAsync(long id, string? session, CancellationToken token)
    {
        var reply = await _wire!.ReadAsync(token).ConfigureAwait(false);
        if (reply.RequestId != id || reply.SessionId != session) throw SpeechWire.Invalid();
        if (reply.Type == "error")
        {
            var code = reply.Payload.GetProperty("code").GetString() switch
            {
                "model_missing" => TranscriptionErrorCode.ModelMissing,
                "model_hash_mismatch" => TranscriptionErrorCode.ModelHashMismatch,
                "runtime_missing" => TranscriptionErrorCode.RuntimeMissing,
                _ => TranscriptionErrorCode.ProviderFailed
            };
            throw new TranscriptionException(code, "The local speech host could not complete the request.");
        }
        return reply;
    }
    private async Task<SpeechMessage> CommandAsync(string? session, string type, object payload, string expected, CancellationToken token)
    {
        var id = await SendAsync(session, type, payload, token).ConfigureAwait(false);
        var reply = await ReceiveAsync(id, session, token).ConfigureAwait(false);
        if (reply.Type != expected) throw SpeechWire.Invalid();
        return reply;
    }

    private async Task CooperativeCloseAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            if (_wire is not null && _host is { IsRunning: true })
            {
                if (_active is not null)
                {
                    var cancelId = await SendAsync(_active, "cancel", new { }, deadline.Token).ConfigureAwait(false);
                    for (var i = 0; i < 65537; i++)
                    {
                        var reply = await _wire.ReadAsync(deadline.Token).ConfigureAwait(false);
                        if (reply.RequestId == cancelId && reply.SessionId == _active && reply.Type == "cancelled") { _active = null; break; }
                        if (reply.RequestId >= cancelId) throw SpeechWire.Invalid();
                    }
                }
                var shutdownId = await SendAsync(null, "shutdown", new { }, deadline.Token).ConfigureAwait(false);
                while (true)
                {
                    var reply = await _wire.ReadAsync(deadline.Token).ConfigureAwait(false);
                    if (reply.RequestId == shutdownId && reply.Type == "bye" && reply.SessionId is null) break;
                    if (reply.RequestId >= shutdownId) throw SpeechWire.Invalid();
                }
                await _host.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            }
        }
        catch { /* The owned job supplies the hard cancellation bound. */ }
        finally { await DropHostAsync().ConfigureAwait(false); }
    }
    private async Task DropHostAsync()
    {
        var owned = _host; _host = null; _active = null; _wire = null; Volatile.Write(ref _metadata, null);
        try { if (owned is not null) await owned.DisposeAsync().ConfigureAwait(false); }
        catch { /* Preserve the originating sanitized error or cancellation. */ }
    }

    public async Task<TranscriptionResult> TranscribeAsync(TranscriptionRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _policy.DemandAllowed(request.SessionId, Capabilities);
        if (request.Language != "en" || request.Vocabulary is { Count: > 0 }) throw SpeechWire.Invalid();
        await using var wav = CanonicalWav.Open(request.AudioPath);
        var watch = Stopwatch.StartNew(); string? final = null;
        await foreach (var revision in StreamAsync(new(request.SessionId, _defaultModel), wav.Frames(cancellationToken), cancellationToken).ConfigureAwait(false))
            if (revision.IsFinal) final = revision.Text;
        if (final is null) throw SpeechWire.Invalid();
        return new(request.SessionId, final, Capabilities.Id, watch.ElapsedMilliseconds);
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeLock) { return new(_disposeTask ??= DisposeCoreAsync()); }
    }
    private async Task DisposeCoreAsync()
    {
        await _disposed.CancelAsync().ConfigureAwait(false);
        await _gate.WaitAsync().ConfigureAwait(false);
        try { await CooperativeCloseAsync().ConfigureAwait(false); Volatile.Write(ref _loadObservation, null); Volatile.Write(ref _resourceObservation, null); }
        finally { _gate.Release(); }
    }
}
