using WhisperDesk.Core;
using System.Text.Json;
using System.Threading.Channels;
namespace WhisperDesk.Core.Tests;
public sealed class NativeStreamingProviderTests
{
    private static readonly StreamingModel Model = new(@"C:\synthetic\model.bin", new string('0', 64), 3, -1);
    private static NativeStreamingProvider Provider(ScriptConnection connection, ManualTime time, bool resources = false) =>
        new(new(@"C:\synthetic\host.exe", @"C:\synthetic\runtime", "synthetic") { CollectOwnedProcessResources = resources }, Model, () => connection, time);

    [Fact]
    public async Task NativeStartupFailureAndNewHostPreserveGenerationsAndDefaultOffDoesNotQuery()
    {
        var time = new ManualTime();
        var first = new ScriptConnection(time) { ConnectFails = true, ResourceNative = new() { ActiveProcesses = 0, SignalParentOnTerminateProcess = true } };
        var second = new ScriptConnection(time) { ResourceNative = new() { ActiveProcesses = 0, SignalParentOnTerminateProcess = true } };
        second.ResourceQuery.Fail = true;
        var connections = new Queue<ScriptConnection>([first, second]);
        await using var provider = new NativeStreamingProvider(new(@"C:\synthetic\host.exe", @"C:\synthetic\runtime", "synthetic") { CollectOwnedProcessResources = true }, Model, () => connections.Dequeue(), time);
        var session = Guid.NewGuid(); await Assert.ThrowsAsync<TranscriptionException>(() => Collect(provider, session));
        var failed = provider.ResourceObservation!; Assert.NotNull(failed.CreatedSuspended); Assert.NotNull(failed.ExitObserved); Assert.Null(failed.BeforeLoad); Assert.Equal("handle_unavailable", failed.Settled!.Cpu.Status);
        await Collect(provider, session); Assert.NotEqual(failed.ProcessGeneration, provider.ResourceObservation!.ProcessGeneration); Assert.Equal("query_failed", provider.ResourceObservation.BeforeLoad!.Cpu.Status);
        var ordinary = new ScriptConnection(time) { ResourceNative = new() { ActiveProcesses = 0, SignalParentOnTerminateProcess = true } };
        await using var defaultProvider = Provider(ordinary, time); await Collect(defaultProvider, Guid.NewGuid());
        Assert.Null(defaultProvider.ResourceObservation); Assert.Empty(ordinary.ResourceQuery.Calls); Assert.Empty(ordinary.ResourceBoundaries);
    }

    [Fact]
    public async Task OwnedResourceCompositionBracketsLoadAndFreezesIndependentReusedSessions()
    {
        var time = new ManualTime(); var connection = new ScriptConnection(time) { ResourceNative = new() { ActiveProcesses = 0, SignalParentOnTerminateProcess = true } };
        await using var provider = new NativeStreamingProvider(new(@"C:\synthetic\host.exe", @"C:\synthetic\runtime", "synthetic") { CollectOwnedProcessResources = true }, Model, () => connection, time);
        var firstId = Guid.NewGuid(); await Collect(provider, firstId); var first = provider.ResourceObservation!;
        Assert.Equal(firstId, first.SessionId); Assert.NotNull(first.CreatedSuspended); Assert.NotNull(first.BeforeLoad); Assert.NotNull(first.AfterLoad); Assert.NotNull(first.BeforeStart); Assert.NotNull(first.Settled); Assert.Null(first.ExitObserved);
        Assert.Equal(17, provider.LoadObservation!.ValidatedLoadedTicks - provider.LoadObservation.RequestTicks);
        Assert.True(first.BeforeLoad!.Cpu.EndTicks <= provider.LoadObservation.RequestTicks);
        Assert.True(first.AfterLoad!.Cpu.BeginTicks >= provider.LoadObservation.ValidatedLoadedTicks);
        Assert.Equal(new[] { ResourceBoundary.BeforeLoad, ResourceBoundary.AfterLoad, ResourceBoundary.BeforeStart, ResourceBoundary.Settled }, connection.ResourceBoundaries);
        connection.ResourceBoundaries.Clear(); await Collect(provider, firstId); var second = provider.ResourceObservation!;
        Assert.NotSame(first, second); Assert.Equal(first.ProcessGeneration, second.ProcessGeneration); Assert.Null(second.CreatedSuspended); Assert.True(provider.Metadata!.ReusedRecognizer);
        Assert.Null(first.ExitObserved); await provider.DisposeAsync(); Assert.Null(provider.ResourceObservation); Assert.Null(second.ExitObserved);
        Assert.True(connection.ResourceNative.AllAcquiredHandlesReleasedExactlyOnce());
    }

    [Theory]
    [InlineData("load")][InlineData("start")][InlineData("audio")]
    public async Task ResourceFailureAndAdmissionPreserveOwnerEvidenceUntilSettlement(string hold)
    {
        var time = new ManualTime(); var connection = new ScriptConnection(time) { Hold = hold, ResourceNative = new() { ActiveProcesses = 0, SignalParentOnTerminateProcess = true } };
        await using var provider = new NativeStreamingProvider(new(@"C:\synthetic\host.exe", @"C:\synthetic\runtime", "synthetic") { CollectOwnedProcessResources = true }, Model, () => connection, time);
        using var cancel = new CancellationTokenSource(); var id = Guid.NewGuid(); var active = Collect(provider, id, cancel.Token);
        await connection.Held.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await Assert.ThrowsAsync<TranscriptionException>(() => Collect(provider, Guid.NewGuid()));
        using var rejected = new CancellationTokenSource(); rejected.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Collect(provider, Guid.NewGuid(), rejected.Token));
        Assert.Null(provider.ResourceObservation); cancel.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => active);
        var raw = provider.ResourceObservation!; Assert.Equal(id, raw.SessionId); Assert.NotNull(raw.CreatedSuspended); Assert.NotNull(raw.ExitObserved);
        Assert.Equal("handle_unavailable", raw.Settled!.Cpu.Status); Assert.Equal(hold != "load", raw.AfterLoad is not null);
    }

    [Fact]
    public async Task LoadBoundaryExcludesHelloStartAudioAndCorrelatesReusedSession()
    {
        var time = new ManualTime(); var connection = new ScriptConnection(time);
        await using var provider = Provider(connection, time);
        Assert.Null(provider.LoadObservation); Assert.Null(provider.Metadata);
        var first = Guid.NewGuid(); await Collect(provider, first);
        Assert.Equal(new NativeLoadObservation(first, 50000, 50017, 1000, false), provider.LoadObservation);
        Assert.Equal(first, provider.Metadata!.SessionId);
        Assert.Equal(new[] { "hello", "load", "start", "audio", "end" }, connection.Requests.Select(x => x.Type));
        var load = connection.Requests[1]; Assert.Null(load.SessionId); Assert.Equal(Model.Path, load.Payload.GetProperty("modelPath").GetString());
        Assert.Equal(Model.ExpectedSha256, load.Payload.GetProperty("sha256").GetString()); Assert.Equal(3, load.Payload.GetProperty("bytes").GetInt64());
        Assert.Equal("AAA=", connection.Requests[3].Payload.GetProperty("pcm").GetString());
        Assert.Equal(first.ToString("N"), connection.Requests[2].SessionId); Assert.Equal(0, connection.Requests[3].Payload.GetProperty("sequence").GetInt64()); Assert.Equal(0, connection.Requests[3].Payload.GetProperty("sampleOffset").GetInt64());
        var before = time.Now; var second = Guid.NewGuid(); await Collect(provider, second);
        Assert.Equal(new NativeLoadObservation(second, before, before + 17, 1000, true), provider.LoadObservation);
        Assert.Equal(second, provider.Metadata!.SessionId); Assert.Equal(1, connection.ConnectCalls);
        await provider.DisposeAsync(); Assert.Null(provider.LoadObservation); Assert.Null(provider.Metadata);
        Assert.Equal(1, connection.DisposeCalls); Assert.Equal(1, connection.WaitCalls); Assert.Equal("shutdown", connection.Requests.Last().Type);
    }

    [Fact]
    public void LegacyMetadataKeepsFourPositionConstructorAndDeconstruction()
    {
        var metadata = new NativeHostMetadata("archive", -1, null, false);
        var (archive, device, backend, reused) = metadata;
        Assert.Equal("archive", archive); Assert.Equal(-1, device); Assert.Null(backend); Assert.False(reused); Assert.Null(metadata.SessionId);
    }

    [Theory]
    [InlineData("request")][InlineData("session")][InlineData("type")][InlineData("schema")][InlineData("device")][InlineData("error")]
    public async Task InvalidLoadedReplyNeverCompletesObservation(string fault)
    {
        var time = new ManualTime(); var connection = new ScriptConnection(time) { Fault = fault };
        await using var provider = Provider(connection, time); var id = Guid.NewGuid();
        var error = await Assert.ThrowsAsync<TranscriptionException>(() => Collect(provider, id));
        Assert.Equal(new NativeLoadObservation(id, 50000, null, 1000, null), provider.LoadObservation);
        Assert.Null(provider.Metadata); Assert.Equal(1, connection.DisposeCalls); Assert.DoesNotContain("synthetic", error.Message);
        Assert.DoesNotContain(connection.Requests, x => x.Type == "start");
    }

    [Theory]
    [InlineData("start")][InlineData("audio")][InlineData("end")]
    public async Task PostLoadFailureRetainsCompletedObservationAndRetryResetsIt(string fault)
    {
        var time = new ManualTime(); var connection = new ScriptConnection(time) { Fault = fault };
        await using var provider = Provider(connection, time); var id = Guid.NewGuid();
        await Assert.ThrowsAsync<TranscriptionException>(() => Collect(provider, id));
        Assert.Equal(new NativeLoadObservation(id, 50000, 50017, 1000, false), provider.LoadObservation); Assert.Null(provider.Metadata);
        connection.Fault = "request";
        await Assert.ThrowsAsync<TranscriptionException>(() => Collect(provider, id));
        Assert.Equal(id, provider.LoadObservation!.SessionId); Assert.Null(provider.LoadObservation.ValidatedLoadedTicks); Assert.Equal(2, connection.DisposeCalls);
    }

    [Theory]
    [InlineData("hello")][InlineData("load")][InlineData("start")][InlineData("audio")][InlineData("end")]
    public async Task CompetitorsCannotEraseOwnedEvidenceAndCancellationCleansConnection(string hold)
    {
        var time = new ManualTime(); var connection = new ScriptConnection(time) { Hold = hold };
        await using var provider = Provider(connection, time); using var cancel = new CancellationTokenSource(); var id = Guid.NewGuid();
        var active = Collect(provider, id, cancel.Token); await connection.Held.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var snapshot = provider.LoadObservation; var metadata = provider.Metadata;
        Assert.Equal(hold == "hello", snapshot is null);
        if (hold == "load") { Assert.Null(snapshot!.ValidatedLoadedTicks); Assert.Null(snapshot.ReusedRecognizer); }
        if (hold is "start" or "audio" or "end") { Assert.NotNull(snapshot!.ValidatedLoadedTicks); Assert.NotNull(snapshot.ReusedRecognizer); }
        await Assert.ThrowsAsync<TranscriptionException>(() => Collect(provider, Guid.NewGuid()));
        using var competitor = new CancellationTokenSource(); competitor.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Collect(provider, Guid.NewGuid(), competitor.Token));
        Assert.Same(snapshot, provider.LoadObservation); Assert.Same(metadata, provider.Metadata);
        cancel.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => active);
        Assert.Equal(snapshot, provider.LoadObservation); Assert.Null(provider.Metadata); Assert.Equal(1, connection.DisposeCalls);
        Assert.Contains(connection.Requests, x => x.Type == "shutdown");
        if (hold is "audio" or "end") Assert.Contains(connection.Requests, x => x.Type == "cancel");
    }

    [Fact]
    public async Task HeldLoadPublishesAnAtomicPairAndDisposeWaitsForOwner()
    {
        var time = new ManualTime(); var connection = new ScriptConnection(time) { Hold = "load" };
        var provider = Provider(connection, time); var id = Guid.NewGuid(); var active = Collect(provider, id);
        await connection.Held.Task.WaitAsync(TimeSpan.FromSeconds(3)); var incomplete = provider.LoadObservation;
        Assert.Equal(new NativeLoadObservation(id, 50000, null, 1000, null), incomplete);
        connection.Release.TrySetResult();
        while (!active.IsCompleted)
        {
            var value = provider.LoadObservation!; Assert.Equal(id, value.SessionId); Assert.Equal(value.ValidatedLoadedTicks.HasValue, value.ReusedRecognizer.HasValue); await Task.Yield();
        }
        await active; Assert.NotNull(provider.LoadObservation!.ValidatedLoadedTicks); Assert.Null(incomplete!.ValidatedLoadedTicks);
        await provider.DisposeAsync(); Assert.Null(provider.LoadObservation); Assert.Equal(1, connection.DisposeCalls);
    }

    [Fact]
    public async Task AdmittedInvalidRequestClearsPreviousEvidenceButFilePrevalidationIsUncorrelated()
    {
        var time = new ManualTime(); var connection = new ScriptConnection(time); await using var provider = Provider(connection, time);
        var first = Guid.NewGuid(); await Collect(provider, first); var snapshot = provider.LoadObservation;
        await Assert.ThrowsAsync<TranscriptionException>(() => provider.TranscribeAsync(new(Guid.NewGuid(), @"C:\synthetic\unopened.wav", "fr", null), default));
        Assert.Same(snapshot, provider.LoadObservation);
        await Assert.ThrowsAsync<TranscriptionException>(() => Collect(provider, Guid.Empty));
        Assert.Null(provider.LoadObservation); Assert.Null(provider.Metadata); Assert.Equal(1, connection.DisposeCalls);
    }

    [Fact]
    public async Task DisposalCannotClearAnActiveAttemptBeforeCooperativeCleanupSettles()
    {
        var time = new ManualTime(); var connection = new ScriptConnection(time) { Hold = "audio", HoldCleanup = true };
        var provider = Provider(connection, time); var active = Collect(provider, Guid.NewGuid()); await connection.Held.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var snapshot = provider.LoadObservation; var disposal = provider.DisposeAsync().AsTask();
        await connection.CleanupHeld.Task.WaitAsync(TimeSpan.FromSeconds(3)); Assert.False(disposal.IsCompleted); Assert.Same(snapshot, provider.LoadObservation); Assert.Equal(0, connection.DisposeCalls);
        connection.CleanupRelease.TrySetResult(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => active); await disposal;
        Assert.Null(provider.LoadObservation); Assert.Equal(1, connection.DisposeCalls);
    }

    [Fact]
    public async Task ConnectionFailureBeforeLoadHasNoObservationAndIsDisposed()
    {
        var time = new ManualTime(); var connection = new ScriptConnection(time) { ConnectFails = true }; await using var provider = Provider(connection, time);
        await Assert.ThrowsAsync<TranscriptionException>(() => Collect(provider, Guid.NewGuid()));
        Assert.Null(provider.LoadObservation); Assert.Equal(1, connection.DisposeCalls);
    }

    [Theory]
    [InlineData(false)][InlineData(true)]
    public async Task PublicFileAdapterUsesSameLoadBoundaryAndInvalidWavCannotInheritSession(bool resources)
    {
        var path = Path.Combine(Path.GetTempPath(), "native-load-synthetic-" + Guid.NewGuid().ToString("N") + ".wav");
        using var memory = new MemoryStream();
        using (var writer = new BinaryWriter(memory, System.Text.Encoding.ASCII, true))
        {
            writer.Write("RIFF"u8); writer.Write(38); writer.Write("WAVEfmt "u8); writer.Write(16); writer.Write((short)1); writer.Write((short)1);
            writer.Write(16000); writer.Write(32000); writer.Write((short)2); writer.Write((short)16); writer.Write("data"u8); writer.Write(2); writer.Write((short)0);
        }
        await File.WriteAllBytesAsync(path, memory.ToArray());
        try
        {
            var time = new ManualTime(); var connection = new ScriptConnection(time);
            if (resources) connection.ResourceNative = new() { ActiveProcesses = 0, SignalParentOnTerminateProcess = true };
            await using var provider = Provider(connection, time, resources); var first = Guid.NewGuid();
            var result = await provider.TranscribeAsync(new(first, path, "en", null), default); Assert.Equal(first, result.SessionId);
            Assert.Equal(new NativeLoadObservation(first, resources ? 50011 : 50000, resources ? 50028 : 50017, 1000, false), provider.LoadObservation);
            if (resources) { Assert.Equal(first, provider.ResourceObservation!.SessionId); Assert.NotNull(provider.ResourceObservation.Settled); }
            await File.WriteAllBytesAsync(path, [0]); var second = Guid.NewGuid();
            await Assert.ThrowsAsync<TranscriptionException>(() => provider.TranscribeAsync(new(second, path, "en", null), default));
            Assert.Equal(first, provider.LoadObservation!.SessionId); Assert.NotEqual(second, provider.LoadObservation.SessionId); Assert.Equal(1, connection.ConnectCalls);
            if (resources) Assert.Equal(first, provider.ResourceObservation!.SessionId);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(0, 1000)][InlineData(-1, 1000)][InlineData(17, 0)][InlineData(17, -3)]
    public async Task InvalidDiagnosticClockDoesNotFailTranscription(long elapsed, long frequency)
    {
        var time = new ManualTime { Frequency = frequency }; var connection = new ScriptConnection(time) { LoadElapsed = elapsed }; await using var provider = Provider(connection, time);
        var id = Guid.NewGuid(); await Collect(provider, id);
        Assert.Equal(new NativeLoadObservation(id, 50000, 50000 + elapsed, frequency, false), provider.LoadObservation);
    }

    private static async Task Collect(NativeStreamingProvider provider, Guid id, CancellationToken token = default)
    { var count = 0; await foreach (var value in provider.StreamAsync(new(id, Model), Frames(), token)) { Assert.True(value.IsFinal); count++; } Assert.Equal(1, count); }

    private sealed class ManualTime : TimeProvider
    { internal long Now; internal long Frequency = 1000; public override long GetTimestamp() => Now; public override long TimestampFrequency => Frequency; }

    private sealed class ScriptConnection : Stream, INativeSpeechHostConnection
    {
        private readonly ManualTime _time; private readonly Channel<byte[]> _incoming = Channel.CreateUnbounded<byte[]>(); private readonly MemoryStream _outgoing = new();
        private byte[]? _current; private int _offset; private int _loads;
        internal ScriptConnection(ManualTime time) { _time = time; }
        internal List<SpeechMessage> Requests { get; } = []; internal string? Fault; internal string? Hold; internal bool ConnectFails, HoldCleanup;
        internal long LoadElapsed = 17; internal int ConnectCalls, DisposeCalls, WaitCalls;
        internal WindowsOwnedProcessLifecycleTests.ScriptedNative? ResourceNative;
        internal OwnedProcessResourceTests.Query ResourceQuery { get; } = new();
        private WindowsOwnedProcess? _resourceOwner;
        private ResourceSessionCapture? _capture;
        internal List<ResourceBoundary> ResourceBoundaries { get; } = [];
        public void BeginResourceSession(ResourceSessionCapture capture) { _capture = capture; _resourceOwner?.BeginResourceSession(capture); }
        public void SampleResources(ResourceSessionCapture capture, ResourceBoundary boundary)
        {
            ResourceBoundaries.Add(boundary); _time.Now += 11; capture.Capture(boundary, _resourceOwner);
        }
        public void EndResourceSession(ResourceSessionCapture capture) { _resourceOwner?.EndResourceSession(capture); if (ReferenceEquals(_capture, capture)) _capture = null; }
        internal TaskCompletionSource Held { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource CleanupHeld { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource CleanupRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsRunning { get; private set; }
        public async Task<SpeechWire> ConnectAsync(CancellationToken token)
        {
            ConnectCalls++; IsRunning = true;
            if (ResourceNative is not null)
            {
                _resourceOwner = OwnedProcessResourceTests.Owner(ResourceNative, ResourceQuery, _capture);
                Assert.Equal(OwnedProcessStartStatus.Started, (await _resourceOwner.StartAsync(token)).Status);
            }
            if (ConnectFails) throw new IOException(); return new SpeechWire(this);
        }
        public Task WaitForExitAsync(CancellationToken token) { WaitCalls++; Assert.False(IsRunning); return Task.CompletedTask; }
        public override async ValueTask DisposeAsync() { DisposeCalls++; IsRunning = false; if (_resourceOwner is not null) await _resourceOwner.DisposeAsync(); }
        public override async Task FlushAsync(CancellationToken token)
        {
            var bytes = _outgoing.ToArray(); _outgoing.SetLength(0); var message = SpeechWire.Parse(bytes[..^1]); Requests.Add(message);
            if (Hold == message.Type) { Held.TrySetResult(); await Release.Task.WaitAsync(token); }
            if (HoldCleanup && message.Type == "shutdown") { CleanupHeld.TrySetResult(); await CleanupRelease.Task.WaitAsync(token); }
            if (Fault == message.Type) { Reply(message, "error", new { code = "provider_failed" }); return; }
            switch (message.Type)
            {
                case "hello": _time.Now += 50000; Reply(message, "helloAck", new { runtimeArchive = "synthetic", actualBackend = (string?)null }); break;
                case "load":
                    _time.Now += LoadElapsed;
                    if (Fault == "error") Reply(message, "error", new { code = "model_missing" });
                    else if (Fault == "type") Reply(message, "bye", new { });
                    else if (Fault == "schema") Reply(message, "loaded", new { reused = "false", device = -1, actualBackend = (string?)null });
                    else Reply(message, "loaded", new { reused = _loads++ > 0, device = Fault == "device" ? 1 : -1, actualBackend = (string?)null }, Fault == "request" ? message.RequestId + 1 : null, Fault == "session" ? Guid.NewGuid().ToString("N") : null);
                    break;
                case "start": _time.Now += 9000; Reply(message, "started", new { }); break;
                case "audio": _time.Now += 3000; Reply(message, "ack", new { sequence = message.Payload.GetProperty("sequence").GetInt64(), sampleOffset = message.Payload.GetProperty("sampleOffset").GetInt64() + Convert.FromBase64String(message.Payload.GetProperty("pcm").GetString()!).Length / 2 }); break;
                case "end": Reply(message, "final", new { text = "synthetic" }); Reply(message, "finished", new { totalSamples = message.Payload.GetProperty("totalSamples").GetInt64() }); break;
                case "cancel": Reply(message, "cancelled", new { }); break;
                case "shutdown": Reply(message, "bye", new { }); IsRunning = false; break;
                default: throw new InvalidOperationException();
            }
        }
        private void Reply(SpeechMessage request, string type, object payload, long? id = null, string? session = null)
        { var data = JsonSerializer.SerializeToUtf8Bytes(new { version = 1, requestId = id ?? request.RequestId, sessionId = session ?? request.SessionId, type, payload }); _incoming.Writer.TryWrite([..data, 10]); }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        { if (_current is null || _offset == _current.Length) { _current = await _incoming.Reader.ReadAsync(token); _offset = 0; } var count = Math.Min(buffer.Length, _current.Length - _offset); _current.AsMemory(_offset, count).CopyTo(buffer); _offset += count; return count; }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default) { _outgoing.Write(buffer.Span); return ValueTask.CompletedTask; }
        public override bool CanRead => true; public override bool CanWrite => true; public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException(); public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException(); public override int Read(byte[] b, int o, int c) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int c) => throw new NotSupportedException(); public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException(); public override void SetLength(long v) => throw new NotSupportedException();
    }
    [Fact]
    public async Task PreCancellationStartsNoHostAndEmitsNoResult()
    {
        await using var provider = new NativeStreamingProvider(new("missing.exe", "missing-runtime", "synthetic"), new("missing-model", new string('0',64), 3, -1));
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var result in provider.StreamAsync(new(Guid.NewGuid(), new("missing-model", new string('0',64), 3, -1)), Frames(), cancellation.Token)) Assert.Fail("Unexpected result");
        });
        Assert.Null(provider.LoadObservation); Assert.Null(provider.Metadata);
    }
    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> Frames() { await Task.CompletedTask; yield return new byte[] {0,0}; }
}
