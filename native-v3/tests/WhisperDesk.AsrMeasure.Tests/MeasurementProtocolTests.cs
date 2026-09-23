using System.Runtime.CompilerServices;
using WhisperDesk.Core;

namespace WhisperDesk.AsrMeasure.Tests;

public sealed class MeasurementProtocolTests
{
    [Theory]
    [InlineData("valid", "captured", "success")][InlineData("reuse", "load_evidence_unavailable", "failure")]
    [InlineData("absent_load", "load_evidence_unavailable", "success")][InlineData("foreign_load", "load_evidence_unavailable", "success")]
    [InlineData("foreign_resource", "observation_session_mismatch", "success")][InlineData("partial_load", "captured", "success")]
    [InlineData("foreign_startup", "load_evidence_unavailable", "success")][InlineData("cli", "captured", "success")]
    public void ResourceSettlementHonorsLoadDowngradeAndCliEarlyReturn(string shape, string availability, string status)
    {
        var session = Guid.NewGuid(); var raw = OwnedProcessResourceEvidenceTests.Native(session);
        if (shape is "partial_load" or "foreign_startup") raw = raw with { AfterLoad = null, BeforeStart = null, Settled = null };
        if (shape == "foreign_resource") raw = raw with { SessionId = Guid.NewGuid() };
        if (shape == "cli") raw = raw with { ProcessKind = "cli_child", BeforeLoad = null, AfterLoad = null, BeforeStart = null, Settled = null, ExitObserved = OwnedProcessResourceEvidenceTests.Sample(5000, 10_000_000) };
        var provider = new SnapshotProvider(shape == "foreign_startup" ? "foreign_load" : shape, session) { ResourceObservation = raw };
        var item = PrivateRunWriter.NotAttempted("one") with { Status = "success", ReasonCode = null, Text = "synthetic", LifecycleDetail = shape == "cli" ? "fresh-process" : "fresh-provider", ProviderId = shape == "cli" ? "whisper.cpp" : "nemo-streaming" };
        item = MeasurementRunner.CaptureAfterSettlement(item, session, provider, shape != "cli", false);
        Assert.Equal(status, item.Status); Assert.Equal(availability, item.OwnedProcessResources!.Availability);
        if (availability != "captured") { Assert.Null(item.OwnedProcessResources.Observation); Assert.Null(item.OwnedProcessResources.Derived); }
        OwnedProcessResourceEvidence.Validate(item.OwnedProcessResources, item);
        if (shape == "reuse") Assert.Equal("native_load_reuse_mismatch", item.ReasonCode);
        if (shape == "partial_load") Assert.Equal("load_not_completed", item.NativeLoad!.Eligibility);
    }

    [Fact]
    public void ForgedLoadUnavailableAlongsideMatchingCompleteLoadIsRejected()
    {
        var row = OwnedProcessResourceEvidenceTests.Row(OwnedProcessResourceEvidenceTests.Native()) with { OwnedProcessResources = OwnedProcessResourceEvidence.Unavailable("load_evidence_unavailable") };
        Assert.Throws<PlanValidationException>(() => PrivateRunWriter.SerializeItem(row, 3));
    }
    private static readonly StreamingModel Model = new(@"C:\synthetic\model.bin", new string('0', 64), 3, -1);
    [Theory]
    [InlineData("valid", "success", null, "eligible")]
    [InlineData("foreign_load", "success", null, "observation_session_mismatch")]
    [InlineData("foreign_metadata", "failure", "native_metadata_session_mismatch", "eligible")]
    [InlineData("absent_metadata", "failure", "native_metadata_session_mismatch", "eligible")]
    [InlineData("absent_load", "success", null, "observation_missing")]
    [InlineData("reuse", "failure", "native_load_reuse_mismatch", "observation_reuse_mismatch")]
    [InlineData("failed_reuse", "failure", "provider_failed", "observation_reuse_mismatch")]
    [InlineData("failed_no_metadata", "failure", "provider_failed", "eligible")]
    [InlineData("wrong_expected_reuse", "failure", "recognizer_reuse_mismatch", "eligible")]
    [InlineData("cli", "success", null, "unsupported_provider_signal")]
    public async Task SettledCaptureUsesIndependentSessionAndClockEvidence(string shape, string status, string? reason, string eligibility)
    {
        var session = Guid.NewGuid(); var clock = new ManualClock(); var provider = new SnapshotProvider(shape, session);
        var item = await MeasurementProtocol.StreamAsync("one", session, provider, Frames(new byte[2560]), 1280, 800, "reviewed", clock, 1m, default, Model);
        if (shape.StartsWith("failed")) item = item with { Status = "failure", ReasonCode = "provider_failed", Text = null, SpeechEndToFinalMs = null };
        item = MeasurementRunner.CaptureAfterSettlement(item, session, provider, shape != "cli", shape == "wrong_expected_reuse");
        Assert.Equal(status, item.Status); Assert.Equal(reason, item.ReasonCode); Assert.Equal(eligibility, item.NativeLoad!.Eligibility);
        if (eligibility == "eligible") { Assert.Equal("17", item.NativeLoad.RequestToValidatedLoadedMs); Assert.Equal(-9000000, item.NativeLoad.Observation!.RequestTicks); }
        else Assert.Null(item.NativeLoad.Observation);
        NativeLoadEvidence.Validate(item.NativeLoad, item.SessionId, item.ReusedRecognizer, item.Status);
        await provider.DisposeAsync(); if (eligibility == "eligible") Assert.NotNull(item.NativeLoad.Observation);
    }

    private sealed class SnapshotProvider(string shape, Guid session) : IMeasureProvider
    {
        private bool _disposed;
        public OwnedProcessResourceObservation? ResourceObservation { get; init; }
        public ProviderCapabilities Capabilities { get; } = new("native", "synthetic", ProviderDestination.Local, true, false, new HashSet<string> { "en" });
        public NativeHostMetadata? Metadata => _disposed || shape is "absent_metadata" or "failed_no_metadata" ? null : new("synthetic", -1, null, false) { SessionId = shape == "foreign_metadata" ? Guid.NewGuid() : session };
        public NativeLoadObservation? LoadObservation => _disposed || shape == "absent_load" ? null : new(shape == "foreign_load" ? Guid.NewGuid() : session, -9000000, shape == "partial_load" ? null : -8999983, 1000, shape == "partial_load" ? null : shape is "reuse" or "failed_reuse");
        public async IAsyncEnumerable<StreamingRevision> StreamAsync(StreamingRequest request, IAsyncEnumerable<ReadOnlyMemory<byte>> frames, [EnumeratorCancellation] CancellationToken token)
        { await foreach (var _ in frames.WithCancellation(token)) { } yield return new(request.SessionId, "synthetic", true); }
        public Task<TranscriptionResult> TranscribeAsync(TranscriptionRequest request, CancellationToken token) => throw new NotSupportedException();
        public ValueTask DisposeAsync() { _disposed = true; return ValueTask.CompletedTask; }
    }
    [Fact]
    public async Task FinalAfterInputAndSuccessfulSettlementProducesExactAcousticTiming()
    {
        var clock = new ManualClock(); var id = Guid.NewGuid();
        var provider = new FakeProvider(async (session, frames, token) =>
        {
            await foreach (var _ in frames.WithCancellation(token)) { }
            return [new(session, "complete", true)];
        });
        var item = await MeasurementProtocol.StreamAsync("one", id, provider, Frames(new byte[2560], new byte[640]), 1600, 800, "reviewed", clock, 1m, default, Model);
        Assert.Equal("success", item.Status); Assert.Equal("50", item.SpeechEndToFinalMs); Assert.Equal("complete", item.Text);
        Assert.Equal(100, item.InputExhaustedTicks); Assert.Equal(100, item.FinalTicks);
        Assert.NotNull(item.PacingSummary); Assert.Equal(2, item.PacingSummary!.FrameCount); Assert.True(item.PacingSummary.ClockOrderValid);
    }

    [Theory]
    [InlineData(null, "reviewed", "annotation_missing")]
    [InlineData(800L, "unreviewed", "annotation_unreviewed")]
    public async Task MissingOrUnreviewedEndpointNeverFabricatesTiming(long? endpoint, string review, string eligibility)
    {
        var clock = new ManualClock(); var id = Guid.NewGuid(); var provider = FakeProvider.Success(id, clock);
        var item = await MeasurementProtocol.StreamAsync("one", id, provider, Frames(new byte[2560]), 1280, endpoint, review, clock, 1m, default, Model);
        Assert.Equal("success", item.Status); Assert.Null(item.SpeechEndToFinalMs); Assert.Equal(eligibility, item.TimingEligibility);
    }

    [Theory]
    [InlineData(FailureShape.NoFinal, "final_missing")]
    [InlineData(FailureShape.DuplicateFinal, "duplicate_final")]
    [InlineData(FailureShape.WrongSession, "session_mismatch")]
    [InlineData(FailureShape.PostFinal, "revision_after_final")]
    [InlineData(FailureShape.PrematureFinal, "final_before_input_exhaustion")]
    [InlineData(FailureShape.FinalThenFault, "provider_settlement_failed")]
    public async Task ProtocolFailuresCannotExportSuccess(FailureShape shape, string reason)
    {
        var clock = new ManualClock(); var id = Guid.NewGuid(); var provider = FakeProvider.Shape(id, clock, shape);
        var item = await MeasurementProtocol.StreamAsync("one", id, provider, Frames(new byte[2560]), 1280, 800, "reviewed", clock, 1m, default, Model);
        Assert.Equal("failure", item.Status); Assert.Equal(reason, item.ReasonCode); Assert.Null(item.Text); Assert.Null(item.SpeechEndToFinalMs);
    }

    [Fact]
    public async Task ReplacementPartialsAreNotRetainedAndOnlyFinalTextIsExported()
    {
        var clock=new ManualClock();var id=Guid.NewGuid();var provider=new FakeProvider(async(session,frames,token)=>{await foreach(var _ in frames.WithCancellation(token)){}return[new(session,"secret partial one",false),new(session,"secret replacement",false),new(session,"final only",true)];});
        var item=await MeasurementProtocol.StreamAsync("one",id,provider,Frames(new byte[2560]),1280,800,"reviewed",clock,1m,default, Model);
        Assert.Equal("final only",item.Text);Assert.DoesNotContain("secret",System.Text.Json.JsonSerializer.Serialize(item));Assert.NotNull(item.FirstPartialTicks);
    }

    [Fact]
    public async Task EveryRevisionIsSubjectToTheTextCap()
    {
        var clock=new ManualClock();var id=Guid.NewGuid();var provider=new FakeProvider(async(session,frames,token)=>{await foreach(var _ in frames.WithCancellation(token)){}return[new(session,new string('x',8*1024*1024+1),false),new(session,"small",true)];});
        var item=await MeasurementProtocol.StreamAsync("one",id,provider,Frames(new byte[2560]),1280,800,"reviewed",clock,1m,default, Model);
        Assert.Equal("failure",item.Status);Assert.Equal("output_limit_exceeded",item.ReasonCode);Assert.Null(item.Text);
    }

    [Fact]
    public async Task EndpointBeyondCanonicalWavExtentIsAnItemFailure()
    {
        var clock=new ManualClock();var id=Guid.NewGuid();var item=await MeasurementProtocol.StreamAsync("one",id,FakeProvider.Success(id,clock),Frames(new byte[2560]),1280,1281,"reviewed",clock,1m,default, Model);
        Assert.Equal("failure",item.Status);Assert.Equal("annotation_out_of_range",item.ReasonCode);
    }

    [Fact]
    public async Task CancellationAfterInvocationCannotBecomeSuccess()
    {
        var clock=new ManualClock();var id=Guid.NewGuid();var provider=new FakeProvider(async(session,frames,token)=>{await Task.Delay(Timeout.Infinite,token);return[];});using var cancellation=new CancellationTokenSource();cancellation.Cancel();
        var item=await MeasurementProtocol.StreamAsync("one",id,provider,Frames(new byte[2560]),1280,800,"reviewed",clock,1m,cancellation.Token, Model);
        Assert.Equal("failure",item.Status);Assert.Equal("cancelled",item.ReasonCode);
    }

    public enum FailureShape { NoFinal, DuplicateFinal, WrongSession, PostFinal, PrematureFinal, FinalThenFault }
    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> Frames(params byte[][] frames) { foreach (var frame in frames) { yield return frame; await Task.Yield(); } }
    private sealed class ManualClock : IMeasureClock
    {
        public long Frequency => 1000; public long Now { get; set; } public long GetTimestamp() => Now;
        public ValueTask DelayUntilAsync(long targetTicks, CancellationToken cancellationToken) { if (Now < targetTicks) Now = targetTicks; return ValueTask.CompletedTask; }
    }
    private sealed class FakeProvider(Func<Guid,IAsyncEnumerable<ReadOnlyMemory<byte>>,CancellationToken,Task<IReadOnlyList<StreamingRevision>>> action) : IMeasureProvider
    {
        public ProviderCapabilities Capabilities { get; } = new("fake", "fake", ProviderDestination.Local, true, false, new HashSet<string>{"en"}); public NativeHostMetadata? Metadata => new("x",-1,null,false);
        public async IAsyncEnumerable<StreamingRevision> StreamAsync(StreamingRequest request, IAsyncEnumerable<ReadOnlyMemory<byte>> frames, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            IReadOnlyList<StreamingRevision> values = []; AfterFinalException? fault = null;
            try { values = await action(request.SessionId, frames, cancellationToken); }
            catch (AfterFinalException ex) { fault = ex; }
            if (fault is not null) { yield return fault.Final; throw fault; }
            foreach (var value in values) yield return value;
        }
        public Task<TranscriptionResult> TranscribeAsync(TranscriptionRequest request, CancellationToken cancellationToken) => throw new NotSupportedException(); public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        internal static FakeProvider Success(Guid id, ManualClock clock) => new(async (session, frames, token) => { await foreach(var _ in frames.WithCancellation(token)){} return [new(session,"ok",true)]; });
        internal static FakeProvider Shape(Guid id, ManualClock clock, FailureShape shape) => new(async (session, frames, token) =>
        {
            if (shape == FailureShape.PrematureFinal) return [new(session,"early",true)];
            await foreach(var _ in frames.WithCancellation(token)){}
            if (shape == FailureShape.FinalThenFault) throw new AfterFinalException(new(session,"seen",true));
            return shape switch { FailureShape.NoFinal => [], FailureShape.DuplicateFinal => [new(session,"a",true),new(session,"b",true)], FailureShape.WrongSession => [new(Guid.NewGuid(),"a",true)], FailureShape.PostFinal => [new(session,"a",true),new(session,"later",false)], _ => [new(session,"a",true)] };
        });
    }
    internal sealed class AfterFinalException(StreamingRevision final) : Exception { internal StreamingRevision Final { get; } = final; }
}
