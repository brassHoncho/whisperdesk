using WhisperDesk.Core;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text;

namespace WhisperDesk.AsrMeasure.Tests;

[SupportedOSPlatform("windows")]
public sealed class ProgramTests : IDisposable
{
    [Fact]
    public async Task ReusedNativeBlockedBeforeLoadIsBoundedAndRetainsTheActualInvocation()
    {
        var fixture = PlanFixture.Create(_root, adapter: "native-streaming", mode: "streamed-realtime-v1", lifetime: "reused-recognizer-v1");
        await File.WriteAllTextAsync(fixture.PlanPath, (await File.ReadAllTextAsync(fixture.PlanPath)).Replace("120000", "1000").Replace("5000", "100"));
        var factory = new BlockedNativeFactory(); var run = Program.ExecuteAsync(["run", "--plan", fixture.PlanPath, "--execute-local"], new StringWriter(), factory, new FixedClock(), default);
        Task? retained = null; bool returnedWithinDeadline;
        try
        {
            await factory.Connection.QueryEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, factory.Connection.ConnectCalls); Assert.Equal(1, factory.Connection.LoadCalls); Assert.Equal(1, factory.ResourceReads);
            Assert.Null(factory.Provider!.ResourceObservation); Assert.False(factory.Connection.Owner!.RetirementConfirmed.IsCompleted);
            returnedWithinDeadline = await Task.WhenAny(run, Task.Delay(2500)) == run;
            if (returnedWithinDeadline)
            {
                Assert.Equal(1, await run); Assert.Equal(1, factory.ResourceReads); Assert.Equal(0, factory.DisposeCalls);
                var pending = RetainedValues(); var position = Array.FindLastIndex(pending, x => ReferenceEquals(x, factory));
                Assert.True(position > 0); retained = Assert.IsAssignableFrom<Task>(pending[position - 1]); Assert.False(retained.IsCompleted);
                await using var stream = new FileStream(Path.Combine(fixture.Output, "journal.jsonl"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(stream); using var row = JsonDocument.Parse((await reader.ReadLineAsync())!);
                Assert.Equal("deadline_unsettled", row.RootElement.GetProperty("reason_code").GetString());
                Assert.Equal(JsonValueKind.Null, row.RootElement.GetProperty("owned_process_resources").GetProperty("observation").ValueKind);
                Assert.False(File.Exists(Path.Combine(fixture.Output, "run-final-header.json")));
                Assert.Equal(0, factory.Connection.ProcessNative.ProcessCloseCalls);
            }
        }
        finally
        {
            factory.Connection.ReleaseQuery.Set();
            await run.WaitAsync(TimeSpan.FromSeconds(5));
            if (retained is not null) await retained.WaitAsync(TimeSpan.FromSeconds(5));
            if (factory.Provider is not null) await factory.Provider.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.True(returnedWithinDeadline, "The runner did not bound a synchronous reused-host BeforeLoad resource query.");
        Assert.NotNull(retained); Assert.True(retained.IsCompleted); Assert.True(factory.Connection.Owner!.RetirementConfirmed.IsCompletedSuccessfully);
        Assert.Equal(1, factory.Connection.ProcessNative.ProcessCloseCalls); Assert.Equal(1, factory.ResourceReads);
        Assert.Equal(1, factory.Connection.ConnectCalls);
    }

    [Fact]
    public async Task SynchronousDisposalPrefixIsBoundedAndRetainsSameDisposalTask()
    {
        var fixture = PlanFixture.Create(_root, adapter: "whisper-cpp-cli", mode: "file-batch-v1");
        await File.WriteAllTextAsync(fixture.PlanPath, (await File.ReadAllTextAsync(fixture.PlanPath)).Replace("5000", "100"));
        var factory = new BlockedDisposalProvider(); var run = Program.ExecuteAsync(["run", "--plan", fixture.PlanPath, "--execute-local"], new StringWriter(), factory, new FixedClock(), default);
        Task? retained = null; bool returnedWithinDeadline;
        try
        {
            await factory.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            returnedWithinDeadline = await Task.WhenAny(run, Task.Delay(1000)) == run;
            if (returnedWithinDeadline)
            {
                Assert.Equal(1, await run); var values = RetainedValues(); var position = Array.FindLastIndex(values, x => ReferenceEquals(x, factory));
                Assert.True(position > 0); retained = Assert.IsAssignableFrom<Task>(values[position - 1]); Assert.False(retained.IsCompleted);
                Assert.False(File.Exists(Path.Combine(fixture.Output, "run-final-header.json"))); Assert.Equal(1, factory.DisposeCalls);
            }
        }
        finally { factory.Release.Set(); await run.WaitAsync(TimeSpan.FromSeconds(5)); if (retained is not null) await retained.WaitAsync(TimeSpan.FromSeconds(5)); }
        Assert.True(returnedWithinDeadline, "The runner did not bound a synchronous DisposeAsync prefix.");
        Assert.NotNull(retained); Assert.True(retained.IsCompletedSuccessfully); Assert.Equal(1, factory.DisposeCalls);
    }

    private static object?[] RetainedValues()
    {
        var values = (List<object?>)typeof(PendingOwnership).GetField("Retained", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
        lock (values) return values.ToArray();
    }

    private sealed class BlockedDisposalProvider : IMeasureProviderFactory, IMeasureProvider
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ManualResetEventSlim Release { get; } = new(false); internal int DisposeCalls;
        public IMeasureProvider Create(ParsedPlan plan, string scratch) => this;
        public ProviderCapabilities Capabilities { get; } = new("whisper.cpp", "synthetic", ProviderDestination.Local, false, false, new HashSet<string> { "en" });
        public NativeHostMetadata? Metadata => null;
        public IAsyncEnumerable<StreamingRevision> StreamAsync(StreamingRequest request, IAsyncEnumerable<ReadOnlyMemory<byte>> frames, CancellationToken token) => throw new NotSupportedException();
        public Task<TranscriptionResult> TranscribeAsync(TranscriptionRequest request, CancellationToken token) => Task.FromResult(new TranscriptionResult(request.SessionId, "synthetic", Capabilities.Id, 0));
        public ValueTask DisposeAsync() { Interlocked.Increment(ref DisposeCalls); Entered.TrySetResult(); if (!Release.Wait(TimeSpan.FromSeconds(8))) throw new TimeoutException(); return ValueTask.CompletedTask; }
    }

    private sealed class BlockedNativeFactory : IMeasureProviderFactory, IMeasureProvider
    {
        internal BlockedNativeConnection Connection { get; } = new();
        internal NativeStreamingProvider? Provider; internal int ResourceReads, DisposeCalls;
        public IMeasureProvider Create(ParsedPlan plan, string scratch)
        {
            Provider = new(new(plan.Runtime.Executable, plan.Runtime.RuntimeDirectory!, "synthetic") { CollectOwnedProcessResources = true },
                new(plan.Model.Path, plan.Model.Sha256, plan.Model.Bytes, plan.Provider.Device), () => Connection, TimeProvider.System);
            return this;
        }
        public ProviderCapabilities Capabilities => Provider!.Capabilities;
        public NativeHostMetadata? Metadata => Provider!.Metadata;
        public NativeLoadObservation? LoadObservation => Provider!.LoadObservation;
        public OwnedProcessResourceObservation? ResourceObservation { get { Interlocked.Increment(ref ResourceReads); return Provider!.ResourceObservation; } }
        public IAsyncEnumerable<StreamingRevision> StreamAsync(StreamingRequest request, IAsyncEnumerable<ReadOnlyMemory<byte>> frames, CancellationToken token) => Provider!.StreamAsync(request, frames, token);
        public Task<TranscriptionResult> TranscribeAsync(TranscriptionRequest request, CancellationToken token) => Provider!.TranscribeAsync(request, token);
        public ValueTask DisposeAsync() { Interlocked.Increment(ref DisposeCalls); return Provider!.DisposeAsync(); }
    }

    private sealed class BlockedNativeConnection : Stream, INativeSpeechHostConnection, IOwnedProcessResourceQuery
    {
        private readonly System.Threading.Channels.Channel<byte[]> _incoming = System.Threading.Channels.Channel.CreateUnbounded<byte[]>();
        private readonly MemoryStream _outgoing = new(); private byte[]? _current; private int _offset; private ResourceSessionCapture? _capture; private bool _block;
        internal ScriptedResourceProcess ProcessNative { get; } = new(); internal WindowsOwnedProcess? Owner;
        internal TaskCompletionSource QueryEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ManualResetEventSlim ReleaseQuery { get; } = new(false); internal int ConnectCalls, LoadCalls;
        public bool IsRunning { get; private set; }
        public void BeginResourceSession(ResourceSessionCapture capture) { _capture = capture; Owner?.BeginResourceSession(capture); }
        public void SampleResources(ResourceSessionCapture capture, ResourceBoundary boundary)
        { _block = boundary == ResourceBoundary.BeforeLoad && LoadCalls > 0; capture.Capture(boundary, Owner); _block = false; }
        public void EndResourceSession(ResourceSessionCapture capture) { Owner?.EndResourceSession(capture); if (ReferenceEquals(capture, _capture)) _capture = null; }
        public async Task<SpeechWire> ConnectAsync(CancellationToken token)
        {
            ConnectCalls++; Owner = WindowsOwnedProcess.Create(new(@"C:\synthetic\host.exe", []) { ResourceCapture = _capture }, null, OwnedProcessOutputMode.CaptureDiagnostics, ProcessNative, TimeProvider.System, this);
            Assert.Equal(OwnedProcessStartStatus.Started, (await Owner.StartAsync(token)).Status); IsRunning = true; return new(this);
        }
        public Task WaitForExitAsync(CancellationToken token) { Owner!.RequestStop(); return Owner.Completion.WaitAsync(token); }
        public override async ValueTask DisposeAsync() { IsRunning = false; if (Owner is not null) await Owner.DisposeAsync(); }
        public bool TryGetCpu(nint handle, out ulong kernel, out ulong user)
        {
            Assert.Equal(ScriptedResourceProcess.ProcessHandle, handle); kernel = 10; user = 20;
            if (_block) { QueryEntered.TrySetResult(); if (!ReleaseQuery.Wait(TimeSpan.FromSeconds(8))) throw new TimeoutException(); }
            return true;
        }
        public bool TryGetMemory(nint handle, out ulong working, out ulong peak, out ulong commit) { Assert.Equal(ScriptedResourceProcess.ProcessHandle, handle); working = 100; peak = 200; commit = 300; return true; }
        public override Task FlushAsync(CancellationToken token)
        {
            var bytes = _outgoing.ToArray(); _outgoing.SetLength(0); var message = SpeechWire.Parse(bytes[..^1]);
            switch (message.Type)
            {
                case "hello": Reply(message, "helloAck", new { runtimeArchive = "synthetic", actualBackend = (string?)null }); break;
                case "load": Reply(message, "loaded", new { reused = LoadCalls++ > 0, device = message.Payload.GetProperty("device").GetInt32(), actualBackend = (string?)null }); break;
                case "start": Reply(message, "started", new { }); break;
                case "audio": Reply(message, "ack", new { sequence = message.Payload.GetProperty("sequence").GetInt64(), sampleOffset = message.Payload.GetProperty("sampleOffset").GetInt64() + Convert.FromBase64String(message.Payload.GetProperty("pcm").GetString()!).Length / 2 }); break;
                case "end": Reply(message, "final", new { text = "synthetic" }); Reply(message, "finished", new { totalSamples = message.Payload.GetProperty("totalSamples").GetInt64() }); break;
                case "shutdown": Reply(message, "bye", new { }); IsRunning = false; break;
                case "cancel": Reply(message, "cancelled", new { }); break;
                default: throw new InvalidOperationException();
            }
            return Task.CompletedTask;
        }
        private void Reply(SpeechMessage request, string type, object payload) => _incoming.Writer.TryWrite([..JsonSerializer.SerializeToUtf8Bytes(new { version = 1, requestId = request.RequestId, sessionId = request.SessionId, type, payload }), 10]);
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        { if (_current is null || _offset == _current.Length) { _current = await _incoming.Reader.ReadAsync(token); _offset = 0; } var count = Math.Min(buffer.Length, _current.Length - _offset); _current.AsMemory(_offset, count).CopyTo(buffer); _offset += count; return count; }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default) { _outgoing.Write(buffer.Span); return ValueTask.CompletedTask; }
        public override bool CanRead => true; public override bool CanWrite => true; public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException(); public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException(); public override int Read(byte[] b, int o, int c) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int c) => throw new NotSupportedException(); public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException(); public override void SetLength(long v) => throw new NotSupportedException();
    }

    private sealed class ScriptedResourceProcess : IWindowsOwnedProcessNative
    {
        internal static readonly nint ProcessHandle = 100; private int _handle; private volatile bool _exited; internal int ProcessCloseCalls;
        public bool IsSupported => true;
        public bool TryCreatePipe(out OwnedPipeHandles value) { value = new(++_handle, ++_handle); return true; }
        public bool TrySetHandleNonInheritable(nint handle) => true;
        public bool TryOpenNullInput(out nint handle) { handle = ++_handle; return true; }
        public bool TryCreateJob(out nint handle) { handle = ++_handle; return true; }
        public bool TryConfigureKillOnCloseJob(nint job) => true;
        public bool TryAllocateStartupStorage(nint stdin, nint stdout, nint stderr, out OwnedStartupStorage storage) { storage = new(200, 201, true); return true; }
        public bool TryCreateSuspended(string application, string command, string? directory, nint stdin, nint stdout, nint stderr, OwnedStartupStorage storage, out OwnedCreatedProcess process) { process = new(ProcessHandle, 101, 4242); return true; }
        public bool TryAssignProcessToJob(nint job, nint process) => true;
        public bool TryResumeThread(nint thread) => true;
        public bool TryTerminateProcess(nint process, uint code) { _exited = true; return true; }
        public bool TryTerminateJob(nint job, uint code) { _exited = true; return true; }
        public OwnedNativeWaitResult WaitForSingleObject(nint handle, uint milliseconds) => _exited ? OwnedNativeWaitResult.Signaled : OwnedNativeWaitResult.Timeout;
        public bool TryQueryJobActiveProcesses(nint job, out uint active) { active = 0; return true; }
        public bool TryGetExitCode(nint process, out int code) { code = 0; return true; }
        public Stream CreateBorrowedReadStream(nint handle, OwnedProcessOutputMode mode, bool stderr) => new MemoryStream();
        public bool TryCloseHandle(nint handle) { if (handle == ProcessHandle) Interlocked.Increment(ref ProcessCloseCalls); return true; }
        public bool TryReleaseStartupStorage(OwnedStartupStorage storage) => true;
    }
    [Theory]
    [InlineData("native-streaming", "streamed-realtime-v1")][InlineData("native-streaming", "file-batch-v1")]
    [InlineData("whisper-cpp-cli", "file-batch-v1")][InlineData("nemo-cli", "file-batch-v1")]
    public async Task ActualFactoryBuildsConfiguredOwnersWithResourcesWithoutLaunching(string adapter, string mode)
    {
        var fixture = PlanFixture.Create(_root, adapter: adapter, mode: mode); var plan = RunPlanLoader.ValidateMetadata(fixture.PlanPath).Plan;
        var scratch = Path.Combine(_root, Guid.NewGuid().ToString("N")); Directory.CreateDirectory(scratch);
        await using var owner = new MeasureProviderFactory().Create(plan, scratch);
        Assert.Equal(adapter == "native-streaming" ? "nemo-streaming" : adapter == "whisper-cpp-cli" ? "whisper.cpp" : "nemo-cli", owner.Capabilities.Id);
        // Inspect the real composed provider and immutable settings; execute only a rejection before launch.
        var field = owner.GetType().GetFields(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).Single(f => typeof(ITranscriptionProvider).IsAssignableFrom(f.FieldType));
        var provider = field.GetValue(owner)!;
        var settings = provider.GetType().GetField("_settings", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(provider)!;
        if (settings is NativeHostSettings native)
        {
            Assert.Equal(plan.Runtime.Executable, native.ExecutablePath); Assert.Equal(plan.Runtime.RuntimeDirectory, native.RuntimeDirectory); Assert.Equal(plan.Runtime.ArchiveLabel, native.RuntimeArchive); Assert.True(native.CollectOwnedProcessResources);
            var model = (StreamingModel)provider.GetType().GetField("_defaultModel", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(provider)!;
            Assert.Equal(new(plan.Model.Path, plan.Model.Sha256, plan.Model.Bytes, plan.Provider.Device), model);
            await Assert.ThrowsAsync<TranscriptionException>(async () => { await foreach (var _ in owner.StreamAsync(new(Guid.Empty, model), FrameSource([0, 0]), default)) { } });
        }
        else
        {
            var cli = Assert.IsType<ProviderSettings>(settings); Assert.Equal(plan.Runtime.Executable, cli.ExecutablePath); Assert.Equal(plan.Model.Path, cli.ModelPath); Assert.Equal(plan.Model.Sha256, cli.ExpectedModelSha256); Assert.Equal(plan.Provider.ThreadCount, cli.ThreadCount); Assert.True(cli.CollectOwnedProcessResources);
            Assert.Equal(scratch, provider.GetType().GetField("_scratchDirectory", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(provider));
            await File.WriteAllBytesAsync(fixture.AudioPath, [0]);
            await Assert.ThrowsAsync<TranscriptionException>(() => owner.TranscribeAsync(new(Guid.NewGuid(), fixture.AudioPath), default));
        }
        Assert.NotNull(owner.ResourceObservation); Assert.Null(owner.ResourceObservation.ProcessGeneration); Assert.Null(owner.ResourceObservation.CreatedSuspended);
    }

    [Theory]
    [InlineData(false)][InlineData(true)]
    public async Task V3LiveAndInterruptedRecoveryRederiveIdenticalResourceFields(bool cli)
    {
        var raw = OwnedProcessResourceEvidenceTests.Native();
        if (cli) raw = raw with { ProcessKind = "cli_child", BeforeLoad = null, AfterLoad = null, BeforeStart = null, Settled = null, ExitObserved = OwnedProcessResourceEvidenceTests.Sample(1000, 20_000_000) };
        var row = OwnedProcessResourceEvidenceTests.Row(raw); string? prior = null;
        foreach (var recovered in new[] { false, true })
        {
            var fixture = PlanFixture.Create(_root, adapter: cli ? "whisper-cpp-cli" : "native-streaming", mode: "file-batch-v1"); var validated = RunPlanLoader.ValidateMetadata(fixture.PlanPath);
            await using var writer = PrivateRunWriter.Create(validated.Plan); var header = MeasurementRunner.BuildHeader(validated, new FixedClock()) with { ExpectedIds = ["one", "two"] };
            await writer.InitializeAsync(header, default); await writer.AppendAsync(row, default);
            if (recovered) { await writer.DisposeAsync(); await PrivateRunWriter.FinalizeRecoveredAsync(fixture.Output, default); }
            else { await writer.AppendAsync(PrivateRunWriter.NotAttempted("two"), default); await writer.FinalizeAsync(header, [row, PrivateRunWriter.NotAttempted("two")], "live", new string('0',64), new string('0',64), null, default); }
            using var evidence = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(fixture.Output, "evidence.json")));
            var item = evidence.RootElement.GetProperty("items")[0]; var resource = item.GetProperty("owned_process_resources").GetRawText();
            if (prior is not null) Assert.Equal(prior, resource); prior = resource;
            Assert.Equal("failure", item.GetProperty("status").GetString()); Assert.Equal("provider_failed", item.GetProperty("reason_code").GetString());
            Assert.Equal("not_attempted", evidence.RootElement.GetProperty("items")[1].GetProperty("owned_process_resources").GetProperty("availability").GetString());
            Assert.Equal("owned-direct-child-boundaries-v1", evidence.RootElement.GetProperty("owned_process_resource_definition").GetProperty("definition").GetString());
        }
    }

    [Theory]
    [InlineData("derived")][InlineData("unreduced")][InlineData("clock_pair")][InlineData("query_pair")][InlineData("session")][InlineData("generation")]
    [InlineData("load")][InlineData("forged_unavailable")][InlineData("duplicate")][InlineData("unknown")][InlineData("fraction")][InlineData("exponent")]
    [InlineData("overflow")][InlineData("kind")][InlineData("mixed")][InlineData("null_resources")]
    public async Task V3RecoveryRejectsResourceTamperingBeforePublication(string change)
    {
        var fixture = PlanFixture.Create(_root, adapter: "native-streaming", mode: "file-batch-v1"); var validated = RunPlanLoader.ValidateMetadata(fixture.PlanPath);
        await using var writer = PrivateRunWriter.Create(validated.Plan); var header = MeasurementRunner.BuildHeader(validated, new FixedClock());
        await writer.InitializeAsync(header, default); await writer.AppendAsync(OwnedProcessResourceEvidenceTests.Row(OwnedProcessResourceEvidenceTests.Native()), default); await writer.DisposeAsync();
        var journal = Path.Combine(fixture.Output, "journal.jsonl"); var json = JsonNode.Parse(await File.ReadAllTextAsync(journal))!;
        var resource = json["owned_process_resources"]!; var raw = resource["observation"]!; var cpu = raw["before_load"]!["cpu"]!;
        switch (change)
        {
            case "derived": resource["derived"]!["boundary_max_private_commit_bytes"] = 999; break;
            case "unreduced": resource["derived"]!["load"]!["wall_seconds"]!["numerator"] = "2"; resource["derived"]!["load"]!["wall_seconds"]!["denominator"] = "2"; break;
            case "clock_pair": cpu["end_ticks"] = null; break;
            case "query_pair": cpu["user_100ns"] = null; break;
            case "session": raw["session_id"] = Guid.NewGuid(); break;
            case "generation": raw["process_generation"] = null; break;
            case "load": json["native_load"] = JsonSerializer.SerializeToNode(NativeLoadEvidence.Unavailable("observation_missing"), new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower }); break;
            case "forged_unavailable": resource["observation"] = null; resource["derived"] = null; resource["availability"] = "load_evidence_unavailable"; break;
            case "unknown": cpu["extra"] = 1; break;
            case "fraction": cpu["kernel_100ns"] = 0.5m; break;
            case "exponent": cpu["kernel_100ns"] = JsonNode.Parse("0e0"); break;
            case "overflow": cpu["kernel_100ns"] = JsonNode.Parse("18446744073709551616"); break;
            case "kind": raw["process_kind"] = "cli_child"; break;
            case "mixed": json.AsObject().Remove("owned_process_resources"); break;
            case "null_resources": json["owned_process_resources"] = null; break;
        }
        var encoded = json.ToJsonString(); if (change == "duplicate") encoded = encoded.Replace("\"kernel_100ns\":0", "\"kernel_100ns\":0,\"kernel_100ns\":0");
        await File.WriteAllTextAsync(journal, encoded + "\n", new UTF8Encoding(false));
        await Assert.ThrowsAsync<PlanValidationException>(() => PrivateRunWriter.FinalizeRecoveredAsync(fixture.Output, default));
        foreach (var file in new[] { "paired-run.json", "evidence.json", "run-final-header.json" }) { Assert.False(File.Exists(Path.Combine(fixture.Output, file))); Assert.False(File.Exists(Path.Combine(fixture.Output, file + ".pending"))); }
    }

    [Fact]
    public async Task LoadReuseDowngradeWithResourceSnapshotJournalsAndRecoversFailure()
    {
        var fixture = PlanFixture.Create(_root, adapter: "native-streaming", mode: "file-batch-v1"); var validated = RunPlanLoader.ValidateMetadata(fixture.PlanPath);
        await using var writer = PrivateRunWriter.Create(validated.Plan); var header = MeasurementRunner.BuildHeader(validated, new FixedClock());
        var row = OwnedProcessResourceEvidenceTests.Row(OwnedProcessResourceEvidenceTests.Native());
        var load = NativeLoadEvidence.Unavailable("observation_reuse_mismatch");
        row = row with { NativeLoad = load, OwnedProcessResources = OwnedProcessResourceEvidence.Capture(row.OwnedProcessResources!.Observation, row.SessionId!.Value, true, load) };
        Assert.Equal("load_evidence_unavailable", row.OwnedProcessResources!.Availability);
        await writer.InitializeAsync(header, default); await writer.AppendAsync(row, default); await writer.DisposeAsync();
        await PrivateRunWriter.FinalizeRecoveredAsync(fixture.Output, default);
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(fixture.Output, "evidence.json")));
        var item = json.RootElement.GetProperty("items")[0]; Assert.Equal("failure", item.GetProperty("status").GetString()); Assert.Equal("load_evidence_unavailable", item.GetProperty("owned_process_resources").GetProperty("availability").GetString());
    }
    [Theory]
    [InlineData("streamed-realtime-v1", "success", "success", null)]
    [InlineData("file-batch-v1", "success", "success", null)]
    [InlineData("file-batch-v1", "file_fault", "failure", "provider_failed")]
    [InlineData("streamed-realtime-v1", "enumeration_fault", "failure", "provider_settlement_failed")]
    [InlineData("streamed-realtime-v1", "iterator_disposal_fault", "failure", "provider_settlement_failed")]
    [InlineData("file-batch-v1", "dispose_fault", "failure", "teardown_failed")]
    [InlineData("file-batch-v1", "settled_timeout", "failure", "item_deadline_exceeded")]
    public async Task NativeAcquisitionSnapshotsBeforeDisposeAndRetainsFailedDiagnostics(string mode, string shape, string status, string? reason)
    {
        var fixture = PlanFixture.Create(_root, adapter:"native-streaming", mode:mode);
        if (shape == "settled_timeout") await File.WriteAllTextAsync(fixture.PlanPath, (await File.ReadAllTextAsync(fixture.PlanPath)).Replace("120000", "1000"));
        var plan = RunPlanLoader.ValidateMetadata(fixture.PlanPath).Plan;
        var factory = new LoadFactory(shape); var output = new StringWriter();
        var exit = await Program.ExecuteAsync(["run", "--plan", fixture.PlanPath, "--execute-local"], output, factory, new FixedClock(), default);
        Assert.Equal(status == "success" ? 0 : 1, exit); Assert.Equal(1, factory.Provider.DisposeCalls); Assert.Equal(1, factory.Provider.LoadReads);
        if (mode == "streamed-realtime-v1")
        {
            Assert.Equal(new StreamingModel(plan.Model.Path, plan.Model.Sha256, plan.Model.Bytes, plan.Provider.Device), factory.Provider.RequestModel);
        }
        using var evidence = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(fixture.Output, "evidence.json")));
        Assert.Equal(3, evidence.RootElement.GetProperty("schema_version").GetInt32()); var item = evidence.RootElement.GetProperty("items")[0];
        Assert.Equal("captured", item.GetProperty("owned_process_resources").GetProperty("availability").GetString());
        Assert.Equal(status, item.GetProperty("status").GetString()); Assert.Equal(reason, item.GetProperty("reason_code").GetString());
        Assert.Equal("17", item.GetProperty("native_load").GetProperty("request_to_validated_loaded_ms").GetString());
        Assert.Equal(item.GetProperty("session_id").GetGuid(), item.GetProperty("native_load").GetProperty("observation").GetProperty("session_id").GetGuid());
        if (status == "failure") Assert.Equal(JsonValueKind.Null, item.GetProperty("text").ValueKind);
        if (mode == "file-batch-v1") { Assert.Equal(JsonValueKind.Null, item.GetProperty("speech_end_to_final_ms").ValueKind); Assert.Equal(JsonValueKind.Null, item.GetProperty("first_partial_ticks").ValueKind); }
        Assert.DoesNotContain("native_load", output.ToString()); Assert.DoesNotContain("synthetic", output.ToString()); Assert.DoesNotContain(factory.Provider.Session.ToString(), output.ToString()); Assert.DoesNotContain("9000000", output.ToString());
        Assert.Equal("native-load-request-to-validated-loaded-v1", evidence.RootElement.GetProperty("native_load_definition").GetProperty("definition").GetString());
        Assert.False(evidence.RootElement.GetProperty("unavailable").TryGetProperty("load_request_ms", out _));
    }

    [Fact]
    public async Task UnsettledTimeoutCannotReadLoadOrConstructAnotherProvider()
    {
        var fixture = PlanFixture.Create(_root, adapter:"native-streaming", mode:"file-batch-v1");
        AddSecondItem(fixture);
        await File.WriteAllTextAsync(fixture.PlanPath, (await File.ReadAllTextAsync(fixture.PlanPath)).Replace("120000", "1000").Replace("5000", "100"));
        var factory = new LoadFactory("unsettled_timeout");
        Assert.Equal(1, await Program.ExecuteAsync(["run", "--plan", fixture.PlanPath, "--execute-local"], new StringWriter(), factory, new FixedClock(), default));
        Assert.Equal(1, factory.Calls); Assert.Equal(0, factory.Provider.LoadReads); Assert.Equal(0, factory.Provider.ResourceReads); Assert.Equal(0, factory.Provider.DisposeCalls);
        await using var journal = new FileStream(Path.Combine(fixture.Output, "journal.jsonl"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(journal); using var row = JsonDocument.Parse((await reader.ReadLineAsync())!);
        Assert.Equal("deadline_unsettled", row.RootElement.GetProperty("reason_code").GetString()); Assert.Equal(JsonValueKind.Null, row.RootElement.GetProperty("native_load").GetProperty("observation").ValueKind);
        using var second = JsonDocument.Parse((await reader.ReadLineAsync())!); Assert.Equal("not_attempted", second.RootElement.GetProperty("reason_code").GetString());
        Assert.False(File.Exists(Path.Combine(fixture.Output, "paired-run.json")));
        factory.Provider.Release.TrySetResult(); await factory.Provider.Settled.Task.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Theory]
    [InlineData("valid")][InlineData("incomplete")][InlineData("reverse")][InlineData("frequency")][InlineData("mismatch")][InlineData("non_decimal")][InlineData("decimal_range")][InlineData("success")]
    public async Task LiveAndRecoveredV2PreserveTheSameRawAndDerivedFailedEvidence(string shape)
    {
        var session = Guid.NewGuid(); var raw = new NativeLoadObservation(session, 100, 117, 1000, false);
        raw = shape switch { "incomplete" => raw with { ValidatedLoadedTicks = null, ReusedRecognizer = null }, "reverse" => raw with { ValidatedLoadedTicks = 99 }, "frequency" => raw with { TimestampFrequency = 0 }, "non_decimal" => raw with { TimestampFrequency = 3 }, "decimal_range" => raw with { TimestampFrequency = 4294967296 }, _ => raw };
        var load = shape == "mismatch" ? NativeLoadEvidence.Unavailable("observation_reuse_mismatch") : NativeLoadEvidence.Capture(raw, session);
        var row = PrivateRunWriter.NotAttempted("one") with { SessionId = session, ReasonCode = "provider_failed", NativeLoad = load };
        if (shape == "success") row = row with { Status = "success", ReasonCode = null, Text = "synthetic" };
        string? previous = null;
        foreach (var origin in new[] { "live", "recovered" })
        {
            var fixture = PlanFixture.Create(_root, adapter:"native-streaming", mode:"file-batch-v1"); var validated = RunPlanLoader.ValidateMetadata(fixture.PlanPath);
            await using var writer = PrivateRunWriter.Create(validated.Plan); var header = MeasurementRunner.BuildHeader(validated, new FixedClock()) with { ExpectedIds = ["one", "two"] };
            await writer.InitializeAsync(header, default); await writer.AppendAsync(row, default);
            if (origin == "live") { await writer.AppendAsync(PrivateRunWriter.NotAttempted("two"), default); await writer.FinalizeAsync(header, [row, PrivateRunWriter.NotAttempted("two")], origin, new string('0',64), new string('0',64), null, default); }
            else { await writer.DisposeAsync(); await PrivateRunWriter.FinalizeRecoveredAsync(fixture.Output, default); }
            using var evidence = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(fixture.Output, "evidence.json"))); var items = evidence.RootElement.GetProperty("items");
            var current = items[0].GetProperty("native_load").GetRawText(); if (previous is not null) Assert.Equal(previous, current); previous = current;
            Assert.Equal(row.Status, items[0].GetProperty("status").GetString()); Assert.Equal(row.ReasonCode, items[0].GetProperty("reason_code").GetString());
            Assert.Equal("not_attempted", items[1].GetProperty("native_load").GetProperty("eligibility").GetString()); Assert.Equal(origin, evidence.RootElement.GetProperty("finalization_origin").GetString());
        }
    }

    [Theory]
    [InlineData("duration")][InlineData("ineligible")][InlineData("eligible")][InlineData("pair_end")][InlineData("pair_reuse")]
    [InlineData("session")][InlineData("empty_session")][InlineData("reuse")][InlineData("fraction")][InlineData("boolean")][InlineData("overflow")]
    [InlineData("unknown")][InlineData("duplicate")][InlineData("reason")][InlineData("reason_size")][InlineData("duration_size")]
    [InlineData("mixed")][InlineData("null_load")][InlineData("hash")][InlineData("successful_mismatch")]
    public async Task V2RecoveryRejectsTamperedLoadBeforeAnyFinalPublication(string change)
    {
        var fixture = PlanFixture.Create(_root, adapter:"native-streaming", mode:"file-batch-v1"); var validated = RunPlanLoader.ValidateMetadata(fixture.PlanPath);
        await using var writer = PrivateRunWriter.Create(validated.Plan); var header = MeasurementRunner.BuildHeader(validated, new FixedClock()); await writer.InitializeAsync(header, default);
        var session = Guid.NewGuid(); var raw = new NativeLoadObservation(session, 10, 27, 1000, false);
        var row = PrivateRunWriter.NotAttempted("one") with { SessionId = session, ReusedRecognizer = false, ReasonCode = "provider_failed", NativeLoad = NativeLoadEvidence.Capture(raw, session) };
        await writer.AppendAsync(row, default); await writer.DisposeAsync(); var journal = Path.Combine(fixture.Output, "journal.jsonl");
        var json = JsonNode.Parse(await File.ReadAllTextAsync(journal))!; var load = json["native_load"]!; var observation = load["observation"]!;
        switch (change)
        {
            case "duration": load["request_to_validated_loaded_ms"] = "18"; break;
            case "ineligible": load["eligibility"] = "clock_order_invalid"; load["request_to_validated_loaded_ms"] = null; break;
            case "eligible": observation["validated_loaded_ticks"] = 9; break;
            case "pair_end": observation["validated_loaded_ticks"] = null; break;
            case "pair_reuse": observation["reused_recognizer"] = null; break;
            case "session": observation["session_id"] = Guid.NewGuid(); break;
            case "empty_session": observation["session_id"] = Guid.Empty; break;
            case "reuse": observation["reused_recognizer"] = true; break;
            case "fraction": observation["request_ticks"] = 10.5m; break;
            case "boolean": observation["request_ticks"] = true; break;
            case "overflow": observation["request_ticks"] = JsonNode.Parse("9223372036854775808"); break;
            case "unknown": observation["extra"] = 1; break;
            case "reason": load["eligibility"] = "invented"; break;
            case "reason_size": load["eligibility"] = new string('x', 65); break;
            case "duration_size": load["request_to_validated_loaded_ms"] = new string('1', 65); break;
            case "mixed": json.AsObject().Remove("native_load"); break;
            case "null_load": json["native_load"] = null; break;
            case "hash": json["header_sha256"] = new string('f', 64); break;
            case "successful_mismatch": load["observation"] = null; load["request_to_validated_loaded_ms"] = null; load["eligibility"] = "observation_reuse_mismatch"; json["status"] = "success"; json["reason_code"] = null; json["text"] = "synthetic"; break;
        }
        var encoded = json.ToJsonString(); if (change == "duplicate") encoded = encoded.Replace("\"request_ticks\":10", "\"request_ticks\":10,\"request_ticks\":10");
        await File.WriteAllTextAsync(journal, encoded + "\n", new UTF8Encoding(false));
        await Assert.ThrowsAsync<PlanValidationException>(() => PrivateRunWriter.FinalizeRecoveredAsync(fixture.Output, default));
        foreach (var file in new[] { "paired-run.json", "evidence.json", "run-final-header.json" }) { Assert.False(File.Exists(Path.Combine(fixture.Output, file))); Assert.False(File.Exists(Path.Combine(fixture.Output, file + ".pending"))); }
    }

    [Theory]
    [InlineData(2, "whisperdesk-asr-measure-v1", "per_item_native_load_observation")]
    [InlineData(1, "whisperdesk-asr-measure-v2", "no_public_load_boundary")]
    [InlineData(1, "whisperdesk-asr-measure-v1", "per_item_native_load_observation")]
    [InlineData(2, "whisperdesk-asr-measure-v2", "no_public_load_boundary")]
    [InlineData(4, "whisperdesk-asr-measure-v4", "per_item_native_load_observation")]
    [InlineData(3, "whisperdesk-asr-measure-v2", "per_item_native_load_observation")]
    public async Task VersionPairAndReasonAreExactInLiveAndRecovery(int schema, string protocol, string reason)
    {
        var fixture = PlanFixture.Create(_root, adapter:"whisper-cpp-cli", mode:"file-batch-v1"); var validated = RunPlanLoader.ValidateMetadata(fixture.PlanPath);
        await using var writer = PrivateRunWriter.Create(validated.Plan); var header = MeasurementRunner.BuildHeader(validated, new FixedClock());
        await Assert.ThrowsAsync<PlanValidationException>(() => writer.InitializeAsync(header with { SchemaVersion = schema, ProtocolVersion = protocol, LoadReason = reason }, default));
        await writer.InitializeAsync(header, default); await writer.DisposeAsync(); var path = Path.Combine(fixture.Output, "run-header.json");
        var json = JsonNode.Parse(await File.ReadAllTextAsync(path))!; json["schema_version"] = schema; json["protocol_version"] = protocol; json["load_reason"] = reason; await File.WriteAllTextAsync(path, json.ToJsonString());
        await Assert.ThrowsAsync<PlanValidationException>(() => PrivateRunWriter.FinalizeRecoveredAsync(fixture.Output, default)); Assert.False(File.Exists(Path.Combine(fixture.Output, "paired-run.json")));
    }

    [Theory]
    [InlineData(1, false)][InlineData(1, true)][InlineData(2, false)][InlineData(2, true)]
    public async Task FrozenPreChangeV1AndV2FixturesRecoverWithoutRelabelingOrMixedRows(int version, bool mixed)
    {
        var fixture = PlanFixture.Create(_root, adapter:"whisper-cpp-cli", mode:"file-batch-v1"); var validated = RunPlanLoader.ValidateMetadata(fixture.PlanPath);
        await using var writer = PrivateRunWriter.Create(validated.Plan); await writer.InitializeAsync(MeasurementRunner.BuildHeader(validated, new FixedClock()), default); await writer.DisposeAsync();
        // Literal pre-v2 field sets: independent of current DTO serialization/projection.
        const string frozenHeader = """
        {"schema_version":1,"protocol_version":"whisperdesk-asr-measure-v1","plan_sha256":"0000000000000000000000000000000000000000000000000000000000000000","annotation_sha256":"0000000000000000000000000000000000000000000000000000000000000000","runtime_sha256":"0000000000000000000000000000000000000000000000000000000000000000","corpus_sha256":"0000000000000000000000000000000000000000000000000000000000000000","corpus_version":"synthetic","evaluation_split":"held-out","postprocessing_sha256":"0000000000000000000000000000000000000000000000000000000000000000","machine_id":"synthetic","hardware_tier":"synthetic","pacing":"file-batch-v1/fresh-request-v1","model_sha256":"0000000000000000000000000000000000000000000000000000000000000000","quantization":"q4","requested_backend":"cpu","clock":"Stopwatch.GetTimestamp","clock_resolution_ms":null,"expected_ids":["one"],"completeness":"incomplete","finalization_origin":"pending","actual_backend":null,"load_request_ms":null,"load_reason":"no_public_load_boundary","stable_partial_ms":null,"stable_partial_reason":"unsupported_provider_signal","runner_assembly_sha256":"0000000000000000000000000000000000000000000000000000000000000000","core_assembly_sha256":"0000000000000000000000000000000000000000000000000000000000000000","item_deadline_ms":120000,"teardown_deadline_ms":5000,"max_feed_lateness_ms":"1.25","max_output_bytes":16777216,"clock_frequency":1000}
        """;
        const string frozenRow = """
        {"id":"one","status":"failure","reason_code":"not_attempted","text":null,"speech_end_to_final_ms":null,"session_id":null,"provider_id":null,"provider_elapsed_ms":null,"total_samples":null,"speech_end_sample":null,"annotation_status":"unavailable","timing_eligibility":"unavailable","call_ticks":null,"ready_ticks":null,"acoustic_numerator_ticks":null,"acoustic_denominator":null,"file_numerator_ticks":null,"file_denominator":null,"input_exhausted_ticks":null,"first_partial_ticks":null,"final_ticks":null,"settled_ticks":null,"teardown_ticks":null,"cleanup_status":"not_started","frames":null,"reused_recognizer":null,"lifecycle_detail":null,"header_sha256":"HEADER_HASH","pacing_summary":null}
        """;
        var headerText = version == 1 ? frozenHeader : frozenHeader.Replace("\"schema_version\":1", "\"schema_version\":2").Replace("whisperdesk-asr-measure-v1", "whisperdesk-asr-measure-v2").Replace("no_public_load_boundary", "per_item_native_load_observation");
        await File.WriteAllTextAsync(Path.Combine(fixture.Output, "run-header.json"), headerText, new UTF8Encoding(false));
        var row = frozenRow.Replace("HEADER_HASH", RunPlanLoader.Hash(Encoding.UTF8.GetBytes(headerText)));
        if (version == 2) row = row[..^1] + ",\"native_load\":{\"observation\":null,\"request_to_validated_loaded_ms\":null,\"eligibility\":\"not_attempted\"}}";
        if (mixed) row = row[..^1] + (version == 1 ? ",\"native_load\":null}" : ",\"owned_process_resources\":null}");
        await File.WriteAllTextAsync(Path.Combine(fixture.Output, "journal.jsonl"), row + "\n", new UTF8Encoding(false));
        if (mixed) { await Assert.ThrowsAsync<PlanValidationException>(() => PrivateRunWriter.FinalizeRecoveredAsync(fixture.Output, default)); return; }
        await PrivateRunWriter.FinalizeRecoveredAsync(fixture.Output, default);
        using var evidence = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(fixture.Output, "evidence.json"))); using var final = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(fixture.Output, "run-final-header.json")));
        Assert.Equal(version, evidence.RootElement.GetProperty("schema_version").GetInt32()); Assert.Equal(version, final.RootElement.GetProperty("schema_version").GetInt32());
        if (version == 1) { Assert.Equal("no_public_load_boundary", evidence.RootElement.GetProperty("unavailable").GetProperty("load_request_ms").GetString()); Assert.DoesNotContain("native_load", evidence.RootElement.GetRawText()); }
        else Assert.Equal("not_attempted", evidence.RootElement.GetProperty("items")[0].GetProperty("native_load").GetProperty("eligibility").GetString());
        Assert.False(evidence.RootElement.GetProperty("items")[0].TryGetProperty("owned_process_resources", out _));
        using var paired = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(fixture.Output, "paired-run.json"))); Assert.Equal(1, paired.RootElement.GetProperty("schema_version").GetInt32());
        Assert.Equal(new[] { "id", "status", "text", "speech_end_to_final_ms" }, paired.RootElement.GetProperty("predictions")[0].EnumerateObject().Select(x => x.Name));
    }

    [Fact]
    public async Task LiveAppendAndFinalizeRejectForgedDerivedLoadAndV1CannotDiscardNewEvidence()
    {
        foreach (var version in new[] { 1, 2 })
        {
            var fixture = PlanFixture.Create(_root, adapter:"whisper-cpp-cli", mode:"file-batch-v1"); var validated = RunPlanLoader.ValidateMetadata(fixture.PlanPath); await using var writer = PrivateRunWriter.Create(validated.Plan);
            var header = MeasurementRunner.BuildHeader(validated, new FixedClock()) with { SchemaVersion = version, ProtocolVersion = $"whisperdesk-asr-measure-v{version}" }; if (version == 1) header = header with { SchemaVersion = 1, ProtocolVersion = "whisperdesk-asr-measure-v1", LoadReason = "no_public_load_boundary" };
            await writer.InitializeAsync(header, default); var session = Guid.NewGuid(); var raw = NativeLoadEvidence.Capture(new(session, 0, 17, 1000, false), session);
            var item = PrivateRunWriter.NotAttempted("one") with { SessionId = session, NativeLoad = version == 1 ? raw : raw with { RequestToValidatedLoadedMs = "18" } };
            await Assert.ThrowsAsync<PlanValidationException>(() => writer.AppendAsync(item, default));
            await Assert.ThrowsAsync<PlanValidationException>(() => writer.FinalizeAsync(header, [item], "live", new string('0',64), new string('0',64), null, default)); Assert.False(File.Exists(Path.Combine(fixture.Output, "paired-run.json")));
        }
    }

    [Fact]
    public async Task ActualV1V2V3ByteAdmissionAppendAndBoundedRecoveryRespectBoundaryAndJustOver()
    {
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
        foreach (var version in new[] { 1, 2, 3 })
        {
            foreach (var adjustment in new[] { 0, -1 })
            {
                var fixture = PlanFixture.Create(_root, adapter:"whisper-cpp-cli", mode:"file-batch-v1"); var validated = RunPlanLoader.ValidateMetadata(fixture.PlanPath);
                var header = MeasurementRunner.BuildHeader(validated, new FixedClock()) with { SchemaVersion = version, ProtocolVersion = $"whisperdesk-asr-measure-v{version}" }; if (version == 1) header = header with { SchemaVersion=1, ProtocolVersion="whisperdesk-asr-measure-v1", LoadReason="no_public_load_boundary" };
                var headerBytes = JsonSerializer.SerializeToUtf8Bytes(header, options); var row = PrivateRunWriter.NotAttempted("one") with { HeaderSha256 = RunPlanLoader.Hash(headerBytes) };
                var rowBytes = PrivateRunWriter.SerializeItem(row, version); var cap = headerBytes.Length + rowBytes.Length + 1;
                // Exercise writer byte bounds directly with a smaller synthetic cap; no production plan admission is bypassed by a command.
                await using var writer = PrivateRunWriter.Create(validated.Plan with { Limits = validated.Plan.Limits with { MaxOutputBytes = cap + adjustment } });
                if (adjustment < 0) { var error = await Assert.ThrowsAsync<PlanValidationException>(() => writer.InitializeAsync(header, default)); Assert.Equal("output_cap_admission_failed", error.ReasonCode); Assert.False(File.Exists(Path.Combine(fixture.Output,"run-header.json"))); }
                else { await writer.InitializeAsync(header, default); await writer.AppendAsync(row, default); var error = await Assert.ThrowsAsync<PlanValidationException>(() => writer.AppendAsync(row, default)); Assert.Equal("output_cap_exceeded", error.ReasonCode); }
            }
        }
        foreach (var adjustment in new[] { 0, -1 })
        {
            var fixture=PlanFixture.Create(_root,adapter:"native-streaming",mode:"file-batch-v1"); var validated=RunPlanLoader.ValidateMetadata(fixture.PlanPath); await using var writer=PrivateRunWriter.Create(validated.Plan);
            await writer.InitializeAsync(MeasurementRunner.BuildHeader(validated,new FixedClock()), default); var session=Guid.NewGuid();
            await writer.AppendAsync(PrivateRunWriter.NotAttempted("one") with { SessionId=session, NativeLoad=NativeLoadEvidence.Capture(new(session,0,17,1000,false),session) },default); await writer.DisposeAsync();
            var length=(int)new FileInfo(Path.Combine(fixture.Output,"journal.jsonl")).Length-1;
            if(adjustment==0) await PrivateRunWriter.FinalizeRecoveredAsync(fixture.Output,default,length);
            else { var error=await Assert.ThrowsAsync<PlanValidationException>(()=>PrivateRunWriter.FinalizeRecoveredAsync(fixture.Output,default,length-1)); Assert.Equal("journal_record_too_large",error.ReasonCode); Assert.False(File.Exists(Path.Combine(fixture.Output,"paired-run.json"))); }
        }
    }
    private readonly string _root = Path.Combine(Path.GetTempPath(), "AsrMeasureProgram", Guid.NewGuid().ToString("N"));
    public ProgramTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    [Fact]
    public async Task HelpReadsNothingAndCreatesNoProvider()
    {
        var factory = new FakeFactory(); var output = new StringWriter();
        var exit = await Program.ExecuteAsync(["help"], output, factory, new FixedClock(), default);
        Assert.Equal(0, exit); Assert.Equal(0, factory.Calls); Assert.Contains("validate-plan", output.ToString());
    }

    [Theory]
    [InlineData("run", "--plan", "x")]
    [InlineData("run", "--plan", "x", "--execute-local", "--execute-local")]
    [InlineData("unknown")]
    public async Task UnknownMissingOrRepeatedArgumentsRejectWithoutFactory(params string[] args)
    {
        var factory = new FakeFactory(); var output = new StringWriter(); var exit = await Program.ExecuteAsync(args, output, factory, new FixedClock(), default);
        Assert.Equal(2, exit); Assert.Equal(0, factory.Calls); Assert.Equal("status=error code=arguments_invalid" + Environment.NewLine, output.ToString());
    }

    [Fact]
    public async Task ValidatePlanReadsMetadataButDoesNotCreateOutputOrProvider()
    {
        var fixture = PlanFixture.Create(_root, adapter:"whisper-cpp-cli", mode:"file-batch-v1"); var factory = new FakeFactory(); var output = new StringWriter();
        var exit = await Program.ExecuteAsync(["validate-plan","--plan",fixture.PlanPath], output, factory, new FixedClock(), default);
        Assert.Equal(0, exit); Assert.Equal(0, factory.Calls); Assert.False(Directory.Exists(fixture.Output)); Assert.Contains("payload_verification_pending", output.ToString());
    }

    [Fact]
    public async Task ExecuteFileModeUsesInjectedConstructionAndWritesExactPairedArtifact()
    {
        var fixture = PlanFixture.Create(_root, adapter:"whisper-cpp-cli", mode:"file-batch-v1"); var factory = new FakeFactory(); var output = new StringWriter();
        var exit = await Program.ExecuteAsync(["run","--plan",fixture.PlanPath,"--execute-local"], output, factory, new FixedClock(), default);
        Assert.Equal(0, exit); Assert.Equal(1, factory.Calls); Assert.Equal("whisper-cpp-cli", factory.Plan!.Adapter); Assert.True(factory.ScratchWasPrivate);
        using var paired = System.Text.Json.JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(fixture.Output,"paired-run.json")));
        Assert.Equal(new[]{"schema_version","metadata","predictions"}, paired.RootElement.EnumerateObject().Select(x=>x.Name));
        Assert.Equal("file-batch-v1/fresh-request-v1", paired.RootElement.GetProperty("metadata").GetProperty("pacing").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, paired.RootElement.GetProperty("metadata").GetProperty("actual_backend").ValueKind);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, paired.RootElement.GetProperty("metadata").GetProperty("timing").ValueKind);
        var prediction = paired.RootElement.GetProperty("predictions")[0]; Assert.Equal("success", prediction.GetProperty("status").GetString()); Assert.Equal("synthetic final", prediction.GetProperty("text").GetString());
        PrivateRunWriter.VerifyPrivateDirectory(fixture.Output); PrivateRunWriter.VerifyPrivateDirectory(Path.Combine(fixture.Output,"scratch"));
    }

    [Fact]
    public async Task PayloadMismatchCreatesPrivateOutputButNeverConstructsProvider()
    {
        var fixture = PlanFixture.Create(_root, adapter:"whisper-cpp-cli", mode:"file-batch-v1");
        var plan = RunPlanLoader.ValidateMetadata(fixture.PlanPath); await File.AppendAllTextAsync(plan.Plan.Model.Path, "changed"); var factory = new FakeFactory(); var output = new StringWriter();
        var exit = await Program.ExecuteAsync(["run","--plan",fixture.PlanPath,"--execute-local"], output, factory, new FixedClock(), default);
        Assert.Equal(2, exit); Assert.Equal(0, factory.Calls); Assert.True(Directory.Exists(fixture.Output)); PrivateRunWriter.VerifyPrivateDirectory(fixture.Output);
        Assert.Equal("status=error code=model_size_mismatch" + Environment.NewLine, output.ToString());
    }

    [Fact]
    public async Task SyntheticExportIsAcceptedByCompareAndUnknownBackendKeepsLatencyUnavailable()
    {
        var fixture = PlanFixture.Create(_root, adapter:"whisper-cpp-cli", mode:"file-batch-v1"); var output = new StringWriter();
        Assert.Equal(0, await Program.ExecuteAsync(["run","--plan",fixture.PlanPath,"--execute-local"], output, new FakeFactory(), new FixedClock(), default));
        var evidenceRoot = Environment.GetEnvironmentVariable("ASR_RESOURCE_EVIDENCE") ?? Environment.GetEnvironmentVariable("ASR_LOAD_TIMING_EVIDENCE") ?? _root;
        var comparison = Path.Combine(evidenceRoot,"comparison-"+Guid.NewGuid().ToString("N")); Directory.CreateDirectory(comparison);
        var baseline = Path.Combine(comparison,"baseline.json"); var candidate = Path.Combine(comparison,"candidate.json"); var corpus = Path.Combine(comparison,"corpus.jsonl"); var report = Path.Combine(comparison,"compare.json");
        File.Copy(Path.Combine(fixture.Output,"paired-run.json"),baseline); File.Copy(baseline,candidate); File.Copy(fixture.CorpusPath,corpus);
        File.Copy(fixture.AudioPath,Path.Combine(comparison,"audio.wav"));
        File.Copy(Path.Combine(fixture.Output,"run-header.json"),Path.Combine(comparison,"private-v3-header.json"));
        var start = new ProcessStartInfo("C:\\Python314\\python.exe") { UseShellExecute=false, CreateNoWindow=true, RedirectStandardOutput=true, RedirectStandardError=true, WorkingDirectory=comparison };
        foreach(var arg in new[]{"-B",FindBenchmark(),"compare",corpus,baseline,candidate,"--output",report}) start.ArgumentList.Add(arg);
        using var process=Process.Start(start)!; var childPid=process.Id; var stdoutTask=process.StandardOutput.ReadToEndAsync(); var stderrTask=process.StandardError.ReadToEndAsync();
        var exitTask=process.WaitForExitAsync(); var timeout=await Task.WhenAny(exitTask,Task.Delay(60000))!=exitTask;
        if(timeout){process.Kill(true);await exitTask.WaitAsync(TimeSpan.FromSeconds(5));}else await exitTask;
        await Task.WhenAll(stdoutTask,stderrTask).WaitAsync(TimeSpan.FromSeconds(5)); var stderr=await stderrTask;
        await File.WriteAllTextAsync(Path.Combine(comparison,"stdout.log"),await stdoutTask); await File.WriteAllTextAsync(Path.Combine(comparison,"stderr.log"),stderr);
        var childEnvironment = new[] { "TEMP", "TMP", "DOTNET_CLI_HOME", "NUGET_PACKAGES", "ASR_RESOURCE_EVIDENCE", "DOTNET_CLI_TELEMETRY_OPTOUT" }.ToDictionary(key => key, Environment.GetEnvironmentVariable);
        await File.WriteAllTextAsync(Path.Combine(comparison,"receipt.json"),JsonSerializer.Serialize(new { executable=start.FileName, arguments=start.ArgumentList.ToArray(), working_directory=start.WorkingDirectory, environment=childEnvironment, child_pid=childPid, deadline_ms=60000, exit_code=process.ExitCode, timed_out=timeout, streams_settled=true, cleanup=timeout?"owned_tree_killed":"normal_exit" }));
        Assert.False(timeout); Assert.True(process.ExitCode==0,stderr);
        using var json=System.Text.Json.JsonDocument.Parse(await File.ReadAllBytesAsync(report)); var latency=json.RootElement.GetProperty("criteria").GetProperty("latency_improvement");
        Assert.Equal("unavailable",latency.GetProperty("status").GetString()); Assert.Contains(latency.GetProperty("reasons").EnumerateArray().Select(x=>x.GetString()),x=>x=="actual_backend_unknown");
    }

    [Fact]
    public async Task RecoveryIgnoresOnlyIncompleteLastLineAndFillsUnreachedIds()
    {
        var fixture=PlanFixture.Create(_root,adapter:"whisper-cpp-cli",mode:"file-batch-v1"); var validated=RunPlanLoader.ValidateMetadata(fixture.PlanPath); var writer=PrivateRunWriter.Create(validated.Plan);
        var original=MeasurementRunner.BuildHeader(validated,new FixedClock()); var header=original with { ExpectedIds=new[]{"one","two"} }; await writer.InitializeAsync(header,default);
        await writer.AppendAsync(PrivateRunWriter.NotAttempted("one"),default); await writer.DisposeAsync(); await File.AppendAllTextAsync(Path.Combine(fixture.Output,"journal.jsonl"),"{\"id\":");
        await PrivateRunWriter.FinalizeRecoveredAsync(fixture.Output,default); using var paired=System.Text.Json.JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(fixture.Output,"paired-run.json")));
        Assert.Equal(2,paired.RootElement.GetProperty("predictions").GetArrayLength()); Assert.All(paired.RootElement.GetProperty("predictions").EnumerateArray(),x=>Assert.Equal("failure",x.GetProperty("status").GetString()));
    }

    [Fact]
    public async Task WarmNativeUsesOneProviderExcludesPrimerAndRequiresReuseEvidence()
    {
        var fixture=PlanFixture.Create(_root,adapter:"native-streaming",mode:"streamed-realtime-v1",lifetime:"reused-recognizer-v1"); var factory=new WarmFactory(); var output=new StringWriter();
        var exit=await Program.ExecuteAsync(["run","--plan",fixture.PlanPath,"--execute-local"],output,factory,new FixedClock(),default);
        Assert.Equal(0,exit); Assert.Equal(1,factory.Calls); Assert.Equal(2,factory.Provider.StreamCalls);
        using var paired=System.Text.Json.JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(fixture.Output,"paired-run.json"))); Assert.Single(paired.RootElement.GetProperty("predictions").EnumerateArray());
        Assert.Contains("lifetime=reused-recognizer-v1",paired.RootElement.GetProperty("metadata").GetProperty("pacing").GetString());
        using var evidence = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(fixture.Output,"evidence.json")));
        var warm = evidence.RootElement.GetProperty("items")[0].GetProperty("native_load");
        Assert.Equal(200, warm.GetProperty("observation").GetProperty("request_ticks").GetInt64()); Assert.True(warm.GetProperty("observation").GetProperty("reused_recognizer").GetBoolean());
        Assert.Equal("17", warm.GetProperty("request_to_validated_loaded_ms").GetString());
    }

    [Fact]
    public async Task WarmEvaluationFailureAbortsRemainingItemsAndStillUsesBoundedTeardown()
    {
        var fixture = PlanFixture.Create(_root, adapter:"native-streaming", mode:"streamed-realtime-v1", lifetime:"reused-recognizer-v1");
        var validated = RunPlanLoader.ValidateMetadata(fixture.PlanPath); var corpus = File.ReadAllText(fixture.CorpusPath);
        File.WriteAllText(fixture.CorpusPath, corpus + corpus.Replace("\"one\"", "\"two\""), new System.Text.UTF8Encoding(false));
        var corpusHash = PlanFixture.Hash(fixture.CorpusPath); var plan = File.ReadAllText(fixture.PlanPath).Replace(validated.Plan.Corpus.Sha256, corpusHash);
        var annotation = File.ReadAllText(validated.Plan.Annotations.Path).Replace(validated.Plan.Corpus.Sha256, corpusHash).Replace("]}", ",{\"id\":\"two\",\"speech_end_sample\":1200,\"method\":\"manual\",\"review_status\":\"reviewed\"}]}");
        File.WriteAllText(validated.Plan.Annotations.Path, annotation, new System.Text.UTF8Encoding(false));
        plan = plan.Replace(validated.Plan.Annotations.Sha256, PlanFixture.Hash(validated.Plan.Annotations.Path)); File.WriteAllText(fixture.PlanPath, plan, new System.Text.UTF8Encoding(false));
        var factory = new FailingWarmFactory(); var exit = await Program.ExecuteAsync(["run","--plan",fixture.PlanPath,"--execute-local"],new StringWriter(),factory,new FixedClock(),default);
        Assert.Equal(1, exit); Assert.Equal(2, factory.Provider.StreamCalls); Assert.Equal(1, factory.Provider.DisposeCalls);
        var journal = (await File.ReadAllLinesAsync(Path.Combine(fixture.Output,"journal.jsonl"))).Select(line => System.Text.Json.JsonDocument.Parse(line)).ToArray();
        try { Assert.Equal("final_missing", journal[0].RootElement.GetProperty("reason_code").GetString()); Assert.Equal("not_attempted", journal[1].RootElement.GetProperty("reason_code").GetString()); }
        finally { foreach (var row in journal) row.Dispose(); }
    }

    [Fact]
    public async Task UnexpectedScratchResidualIsRetainedAndAbortsSuccess()
    {
        var fixture=PlanFixture.Create(_root,adapter:"whisper-cpp-cli",mode:"file-batch-v1"); var factory=new ResidualFactory(); var output=new StringWriter();
        var exit=await Program.ExecuteAsync(["run","--plan",fixture.PlanPath,"--execute-local"],output,factory,new FixedClock(),default);
        Assert.Equal(1,exit); Assert.Contains("status=incomplete",output.ToString()); Assert.True(File.Exists(factory.Residual));
        var journal=await File.ReadAllTextAsync(Path.Combine(fixture.Output,"journal.jsonl")); Assert.Contains("scratch_residual",journal); Assert.DoesNotContain("synthetic final",output.ToString());
    }

    [Fact]
    public async Task CompletedOutputRefusesExplicitFinalization()
    {
        var fixture=PlanFixture.Create(_root,adapter:"whisper-cpp-cli",mode:"file-batch-v1");Assert.Equal(0,await Program.ExecuteAsync(["run","--plan",fixture.PlanPath,"--execute-local"],new StringWriter(),new FakeFactory(),new FixedClock(),default));
        var output=new StringWriter();Assert.Equal(2,await Program.ExecuteAsync(["finalize","--run-directory",fixture.Output],output,new FakeFactory(),new FixedClock(),default));Assert.Contains("already_finalized",output.ToString());
    }

    [Fact]
    public async Task RecoveryRejectsTamperedFalseClockOrderFlagOnValidRawFrames()
    {
        var fixture=PlanFixture.Create(_root,adapter:"whisper-cpp-cli",mode:"file-batch-v1");var validated=RunPlanLoader.ValidateMetadata(fixture.PlanPath);var writer=PrivateRunWriter.Create(validated.Plan);var header=MeasurementRunner.BuildHeader(validated,new FixedClock());await writer.InitializeAsync(header,default);
        var frames=new[]{new FrameObservation(80,80,80,81,1280)};
        var tampered=PrivateRunWriter.NotAttempted("one") with { ReadyTicks=0, InputExhaustedTicks=81, Frames=frames, PacingSummary=new(1,null,null,null,null,false) };
        await writer.AppendAsync(tampered,default);await writer.DisposeAsync();
        var error=await Assert.ThrowsAsync<PlanValidationException>(()=>PrivateRunWriter.FinalizeRecoveredAsync(fixture.Output,default));Assert.Equal("journal_schema_invalid",error.ReasonCode);Assert.False(File.Exists(Path.Combine(fixture.Output,"paired-run.json")));
    }

    [Fact]
    public async Task RecoveryRejectsTamperedTrueClockOrderFlagOnInvalidRawFrames()
    {
        var fixture=PlanFixture.Create(_root,adapter:"whisper-cpp-cli",mode:"file-batch-v1");var validated=RunPlanLoader.ValidateMetadata(fixture.PlanPath);var writer=PrivateRunWriter.Create(validated.Plan);var header=MeasurementRunner.BuildHeader(validated,new FixedClock());await writer.InitializeAsync(header,default);
        var frames=new[]{new FrameObservation(0,80,79,79,1280)};
        var tampered=PrivateRunWriter.NotAttempted("one") with { ReadyTicks=0, InputExhaustedTicks=79, Frames=frames, PacingSummary=new(1,"0","0","0","0",true) };
        await writer.AppendAsync(tampered,default);await writer.DisposeAsync();
        var error=await Assert.ThrowsAsync<PlanValidationException>(()=>PrivateRunWriter.FinalizeRecoveredAsync(fixture.Output,default));Assert.Equal("journal_schema_invalid",error.ReasonCode);Assert.False(File.Exists(Path.Combine(fixture.Output,"paired-run.json")));
    }

    [Fact]
    public async Task RecoveryRoundTripsHonestValidAndInvalidLivePacing()
    {
        async Task RecoverAsync(PacedFrames paced)
        {
            await foreach(var _ in paced.Frames()) { }
            var fixture=PlanFixture.Create(_root,adapter:"whisper-cpp-cli",mode:"file-batch-v1");var validated=RunPlanLoader.ValidateMetadata(fixture.PlanPath);var writer=PrivateRunWriter.Create(validated.Plan);var header=MeasurementRunner.BuildHeader(validated,new FixedClock());await writer.InitializeAsync(header,default);
            await writer.AppendAsync(PrivateRunWriter.NotAttempted("one") with { ReadyTicks=paced.ReadyTicks,InputExhaustedTicks=paced.InputExhaustedTicks,Frames=paced.Observations,PacingSummary=paced.Summary },default);await writer.DisposeAsync();await PrivateRunWriter.FinalizeRecoveredAsync(fixture.Output,default);
            Assert.True(File.Exists(Path.Combine(fixture.Output,"run-final-header.json")));
        }
        await RecoverAsync(new PacedFrames(FrameSource(new byte[2560]),new FixedClock(),1000m));
        await RecoverAsync(new PacedFrames(FrameSource(new byte[2560]),new ReverseReleaseClock(),1000m));
    }

    [Fact]
    public async Task RecoveryRejectsDuplicateJournalIds()
    {
        var fixture=PlanFixture.Create(_root,adapter:"whisper-cpp-cli",mode:"file-batch-v1");var validated=RunPlanLoader.ValidateMetadata(fixture.PlanPath);var writer=PrivateRunWriter.Create(validated.Plan);var header=MeasurementRunner.BuildHeader(validated,new FixedClock());await writer.InitializeAsync(header,default);
        await writer.AppendAsync(PrivateRunWriter.NotAttempted("one"),default);await writer.AppendAsync(PrivateRunWriter.NotAttempted("one"),default);await writer.DisposeAsync();
        var error=await Assert.ThrowsAsync<PlanValidationException>(()=>PrivateRunWriter.FinalizeRecoveredAsync(fixture.Output,default));Assert.Equal("journal_population_invalid",error.ReasonCode);Assert.False(File.Exists(Path.Combine(fixture.Output,"paired-run.json")));
    }

    [Fact]
    public async Task LiveFinalHeaderIsPublishedLastAndLinksUnchangedInitialAndFinalBytes()
    {
        var fixture=PlanFixture.Create(_root,adapter:"whisper-cpp-cli",mode:"file-batch-v1");
        Assert.Equal(0,await Program.ExecuteAsync(["run","--plan",fixture.PlanPath,"--execute-local"],new StringWriter(),new FakeFactory(),new FixedClock(),default));
        var initialPath=Path.Combine(fixture.Output,"run-header.json");var initial=await File.ReadAllBytesAsync(initialPath);var finalPath=Path.Combine(fixture.Output,"run-final-header.json");
        Assert.True(File.Exists(finalPath));using var final=System.Text.Json.JsonDocument.Parse(await File.ReadAllBytesAsync(finalPath));var root=final.RootElement;
        Assert.Equal("complete",root.GetProperty("completeness").GetString());Assert.Equal("live",root.GetProperty("finalization_origin").GetString());Assert.Equal("complete",root.GetProperty("acquisition_completeness").GetString());
        Assert.Equal(RunPlanLoader.Hash(initial),root.GetProperty("initial_header_sha256").GetString());Assert.Equal(PlanFixture.Hash(Path.Combine(fixture.Output,"paired-run.json")),root.GetProperty("paired_run_sha256").GetString());Assert.Equal(PlanFixture.Hash(Path.Combine(fixture.Output,"evidence.json")),root.GetProperty("evidence_sha256").GetString());
        Assert.Equal(initial,await File.ReadAllBytesAsync(initialPath));
    }

    [Fact]
    public async Task RecoveredFinalHeaderMarksAcquisitionIncomplete()
    {
        var fixture=PlanFixture.Create(_root,adapter:"whisper-cpp-cli",mode:"file-batch-v1");var validated=RunPlanLoader.ValidateMetadata(fixture.PlanPath);var writer=PrivateRunWriter.Create(validated.Plan);var header=MeasurementRunner.BuildHeader(validated,new FixedClock());await writer.InitializeAsync(header,default);await writer.DisposeAsync();
        await PrivateRunWriter.FinalizeRecoveredAsync(fixture.Output,default);using var final=System.Text.Json.JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(fixture.Output,"run-final-header.json")));using var evidence=System.Text.Json.JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(fixture.Output,"evidence.json")));
        Assert.Equal("recovered",final.RootElement.GetProperty("finalization_origin").GetString());Assert.Equal("incomplete",final.RootElement.GetProperty("acquisition_completeness").GetString());Assert.Equal("incomplete",evidence.RootElement.GetProperty("acquisition_completeness").GetString());
    }

    [Fact]
    public async Task RecoveryRejectsOversizedHeaderAndFrozenBudgetBeforeFinalWrites()
    {
        var fixture=PlanFixture.Create(_root,adapter:"whisper-cpp-cli",mode:"file-batch-v1");var validated=RunPlanLoader.ValidateMetadata(fixture.PlanPath);var writer=PrivateRunWriter.Create(validated.Plan);var header=MeasurementRunner.BuildHeader(validated,new FixedClock());await writer.InitializeAsync(header,default);await writer.DisposeAsync();
        await using(var stream=new FileStream(Path.Combine(fixture.Output,"journal.jsonl"),FileMode.Open,FileAccess.Write,FileShare.None)){stream.SetLength(header.MaxOutputBytes+1);}
        var cap=await Assert.ThrowsAsync<PlanValidationException>(()=>PrivateRunWriter.FinalizeRecoveredAsync(fixture.Output,default));Assert.Equal("output_cap_exceeded",cap.ReasonCode);Assert.False(File.Exists(Path.Combine(fixture.Output,"paired-run.json")));
        var fixture2=PlanFixture.Create(_root,adapter:"whisper-cpp-cli",mode:"file-batch-v1");var validated2=RunPlanLoader.ValidateMetadata(fixture2.PlanPath);var writer2=PrivateRunWriter.Create(validated2.Plan);await writer2.InitializeAsync(MeasurementRunner.BuildHeader(validated2,new FixedClock()),default);await writer2.DisposeAsync();
        await using(var stream=new FileStream(Path.Combine(fixture2.Output,"run-header.json"),FileMode.Open,FileAccess.Write,FileShare.None)){stream.SetLength(16L*1024*1024+1);}
        var size=await Assert.ThrowsAsync<PlanValidationException>(()=>PrivateRunWriter.FinalizeRecoveredAsync(fixture2.Output,default));Assert.Equal("header_size_invalid",size.ReasonCode);Assert.False(File.Exists(Path.Combine(fixture2.Output,"paired-run.json")));
    }

    [Fact]
    public async Task RecoveryRejectsResidualAndPendingOutputsBeforePublishingAnything()
    {
        async Task<(PlanFixture Fixture,PrivateRunWriter Writer)> StartAsync(){var f=PlanFixture.Create(_root,adapter:"whisper-cpp-cli",mode:"file-batch-v1");var v=RunPlanLoader.ValidateMetadata(f.PlanPath);var w=PrivateRunWriter.Create(v.Plan);await w.InitializeAsync(MeasurementRunner.BuildHeader(v,new FixedClock()),default);await w.DisposeAsync();return(f,w);}
        var first=await StartAsync();await File.WriteAllTextAsync(Path.Combine(first.Fixture.Output,"orphan.bin"),"x");var residual=await Assert.ThrowsAsync<PlanValidationException>(()=>PrivateRunWriter.FinalizeRecoveredAsync(first.Fixture.Output,default));Assert.Equal("unexpected_output",residual.ReasonCode);Assert.False(File.Exists(Path.Combine(first.Fixture.Output,"paired-run.json")));
        var second=await StartAsync();await File.WriteAllTextAsync(Path.Combine(second.Fixture.Output,"evidence.json.pending"),"x");var collision=await Assert.ThrowsAsync<PlanValidationException>(()=>PrivateRunWriter.FinalizeRecoveredAsync(second.Fixture.Output,default));Assert.Equal("final_output_collision",collision.ReasonCode);Assert.False(File.Exists(Path.Combine(second.Fixture.Output,"paired-run.json")));
    }

    [Fact]
    public async Task PublicationFailureBeforeFinalHeaderLeavesArtifactIncomplete()
    {
        var fixture=PlanFixture.Create(_root,adapter:"whisper-cpp-cli",mode:"file-batch-v1");var validated=RunPlanLoader.ValidateMetadata(fixture.PlanPath);var writer=PrivateRunWriter.Create(validated.Plan);var header=MeasurementRunner.BuildHeader(validated,new FixedClock());await writer.InitializeAsync(header,default);await writer.AppendAsync(PrivateRunWriter.NotAttempted("one"),default);
        writer.FinalizationCheckpointForTests=name=>{if(name=="run-final-header.json")throw new IOException("synthetic publication stop");};
        await Assert.ThrowsAsync<IOException>(()=>writer.FinalizeAsync(header,[PrivateRunWriter.NotAttempted("one")],"live",new string('0',64),new string('0',64),null,default));await writer.DisposeAsync();
        Assert.True(File.Exists(Path.Combine(fixture.Output,"paired-run.json")));Assert.True(File.Exists(Path.Combine(fixture.Output,"evidence.json")));Assert.False(File.Exists(Path.Combine(fixture.Output,"run-final-header.json")));
        var retry=await Assert.ThrowsAsync<PlanValidationException>(()=>PrivateRunWriter.FinalizeRecoveredAsync(fixture.Output,default));Assert.Equal("final_output_collision",retry.ReasonCode);
    }

    private sealed class FixedClock : IMeasureClock { private long _now; public long Frequency=>1000; public long GetTimestamp()=>_now++; public ValueTask DelayUntilAsync(long targetTicks,CancellationToken token){_now=Math.Max(_now,targetTicks);return ValueTask.CompletedTask;} }
    private static void AddSecondItem(PlanFixture fixture)
    {
        var validated = RunPlanLoader.ValidateMetadata(fixture.PlanPath); var corpus = File.ReadAllText(fixture.CorpusPath);
        File.WriteAllText(fixture.CorpusPath, corpus + corpus.Replace("\"one\"", "\"two\""), new UTF8Encoding(false));
        var corpusHash = PlanFixture.Hash(fixture.CorpusPath); var plan = File.ReadAllText(fixture.PlanPath).Replace(validated.Plan.Corpus.Sha256, corpusHash);
        var annotation = File.ReadAllText(validated.Plan.Annotations.Path).Replace(validated.Plan.Corpus.Sha256, corpusHash).Replace("]}", ",{\"id\":\"two\",\"speech_end_sample\":1200,\"method\":\"manual\",\"review_status\":\"reviewed\"}]}");
        File.WriteAllText(validated.Plan.Annotations.Path, annotation, new UTF8Encoding(false));
        plan = plan.Replace(validated.Plan.Annotations.Sha256, PlanFixture.Hash(validated.Plan.Annotations.Path)); File.WriteAllText(fixture.PlanPath, plan, new UTF8Encoding(false));
    }
    private sealed class LoadFactory(string shape) : IMeasureProviderFactory
    {
        internal LoadProvider Provider { get; } = new(shape); internal int Calls;
        public IMeasureProvider Create(ParsedPlan plan, string scratch) { Calls++; return Provider; }
    }
    private sealed class LoadProvider(string shape) : IMeasureProvider
    {
        internal Guid Session; internal int DisposeCalls, LoadReads, ResourceReads; internal StreamingModel? RequestModel; private bool _disposed;
        public OwnedProcessResourceObservation? ResourceObservation { get { ResourceReads++; Assert.False(_disposed); return OwnedProcessResourceEvidenceTests.Native(Session); } }
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Settled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ProviderCapabilities Capabilities { get; } = new("nemo-streaming", "synthetic", ProviderDestination.Local, true, false, new HashSet<string> { "en" });
        public NativeHostMetadata? Metadata => _disposed ? null : new("synthetic", -1, null, false) { SessionId = Session };
        public NativeLoadObservation? LoadObservation { get { LoadReads++; Assert.False(_disposed); return new(Session, -9000000, -8999983, 1000, false); } }
        public async Task<TranscriptionResult> TranscribeAsync(TranscriptionRequest request, CancellationToken token)
        {
            Session = request.SessionId;
            if (shape == "file_fault") throw new IOException("synthetic failure");
            if (shape == "settled_timeout") { try { await Task.Delay(Timeout.Infinite, token); } catch (OperationCanceledException) { } }
            if (shape == "unsettled_timeout") { await Release.Task; Settled.TrySetResult(); }
            return new(Session, "synthetic final", Capabilities.Id, 7);
        }
        public async IAsyncEnumerable<StreamingRevision> StreamAsync(StreamingRequest request, IAsyncEnumerable<ReadOnlyMemory<byte>> frames, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            Session = request.SessionId; RequestModel = request.Model;
            try
            {
                await foreach (var _ in frames.WithCancellation(token)) { }
                yield return new(Session, "synthetic final", true);
                if (shape == "enumeration_fault") throw new IOException("synthetic failure");
            }
            finally { if (shape == "iterator_disposal_fault") throw new IOException("synthetic disposal failure"); }
        }
        public ValueTask DisposeAsync() { DisposeCalls++; _disposed = true; if (shape == "dispose_fault") throw new IOException("synthetic failure"); return ValueTask.CompletedTask; }
    }
    private sealed class ReverseReleaseClock : IMeasureClock { private readonly Queue<long> _ticks=new([0,0,79,79,79]); public long Frequency=>1000; public long GetTimestamp()=>_ticks.Dequeue(); public ValueTask DelayUntilAsync(long targetTicks,CancellationToken token)=>ValueTask.CompletedTask; }
    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> FrameSource(params byte[][] frames) { foreach(var frame in frames) { yield return frame; await Task.Yield(); } }
    private static string FindBenchmark()
    {
        for (var directory=new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory=directory.Parent)
        { var candidate=Path.Combine(directory.FullName,"native-v3","tools","benchmark.py"); if(File.Exists(candidate)) return candidate; }
        throw new FileNotFoundException("benchmark.py not found");
    }
    private sealed class FakeFactory : IMeasureProviderFactory
    {
        public int Calls { get; private set; } public ParsedPlan? Plan { get; private set; } public bool ScratchWasPrivate { get; private set; }
        public IMeasureProvider Create(ParsedPlan plan, string scratchDirectory) { Calls++; Plan=plan; ScratchWasPrivate=Directory.Exists(scratchDirectory); return new FakeProvider(); }
    }
    private sealed class FakeProvider : IMeasureProvider
    {
        public ProviderCapabilities Capabilities { get; } = new("whisper.cpp","fake",ProviderDestination.Local,false,false,new HashSet<string>{"en"}); public NativeHostMetadata? Metadata=>null;
        public IAsyncEnumerable<StreamingRevision> StreamAsync(StreamingRequest request,IAsyncEnumerable<ReadOnlyMemory<byte>> frames,CancellationToken token)=>throw new NotSupportedException();
        public Task<TranscriptionResult> TranscribeAsync(TranscriptionRequest request,CancellationToken token)=>Task.FromResult(new TranscriptionResult(request.SessionId,"synthetic final","whisper.cpp",7));
        public ValueTask DisposeAsync()=>ValueTask.CompletedTask;
    }
    private sealed class WarmFactory : IMeasureProviderFactory { public int Calls{get;private set;} public WarmProvider Provider{get;}=new(); public IMeasureProvider Create(ParsedPlan plan,string scratch){Calls++;Provider.ExpectedModel=new(plan.Model.Path,plan.Model.Sha256,plan.Model.Bytes,plan.Provider.Device);return Provider;} }
    private sealed class WarmProvider : IMeasureProvider
    {
        private Guid _session;
        internal StreamingModel? ExpectedModel;
        public int StreamCalls{get;private set;} public ProviderCapabilities Capabilities{get;}=new("nemo-streaming","fake",ProviderDestination.Local,true,false,new HashSet<string>{"en"}); public NativeHostMetadata? Metadata=>new("artifact",-1,null,StreamCalls>1) { SessionId = _session };
        public NativeLoadObservation? LoadObservation => new(_session, StreamCalls * 100, StreamCalls * 100 + 17, 1000, StreamCalls > 1);
        public async IAsyncEnumerable<StreamingRevision> StreamAsync(StreamingRequest request,IAsyncEnumerable<ReadOnlyMemory<byte>> frames,[System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token){Assert.Equal(ExpectedModel,request.Model);_session=request.SessionId;await foreach(var _ in frames.WithCancellation(token)){} StreamCalls++; yield return new(request.SessionId,"warm synthetic",true);}
        public Task<TranscriptionResult> TranscribeAsync(TranscriptionRequest request,CancellationToken token)=>throw new NotSupportedException(); public ValueTask DisposeAsync()=>ValueTask.CompletedTask;
    }
    private sealed class FailingWarmFactory : IMeasureProviderFactory { public FailingWarmProvider Provider{get;}=new(); public IMeasureProvider Create(ParsedPlan plan,string scratch)=>Provider; }
    private sealed class FailingWarmProvider : IMeasureProvider
    {
        private Guid _session;
        public int StreamCalls{get;private set;} public int DisposeCalls{get;private set;} public ProviderCapabilities Capabilities{get;}=new("nemo-streaming","fake",ProviderDestination.Local,true,false,new HashSet<string>{"en"}); public NativeHostMetadata? Metadata=>new("artifact",-1,null,StreamCalls>1) { SessionId = _session };
        public async IAsyncEnumerable<StreamingRevision> StreamAsync(StreamingRequest request,IAsyncEnumerable<ReadOnlyMemory<byte>> frames,[System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token){_session=request.SessionId;await foreach(var _ in frames.WithCancellation(token)){} StreamCalls++; if(StreamCalls==1)yield return new(request.SessionId,"primer",true);}
        public Task<TranscriptionResult> TranscribeAsync(TranscriptionRequest request,CancellationToken token)=>throw new NotSupportedException(); public ValueTask DisposeAsync(){DisposeCalls++;return ValueTask.CompletedTask;}
    }
    private sealed class ResidualFactory : IMeasureProviderFactory
    {
        public string Residual{get;private set;}=""; public IMeasureProvider Create(ParsedPlan plan,string scratchDirectory){Residual=Path.Combine(scratchDirectory,"unexpected.bin");File.WriteAllBytes(Residual,[1]);return new FakeProvider();}
    }
}
