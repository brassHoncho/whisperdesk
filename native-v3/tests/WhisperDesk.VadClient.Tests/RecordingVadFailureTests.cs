using WhisperDesk.Core;
using WhisperDesk.Vad.Protocol;

namespace WhisperDesk.VadClient.Tests;

public sealed class RecordingVadFailureTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Invalid_gap_nonfinite_and_size_latch_incomplete_coverage_without_throwing()
    {
        var worker = new RecordingVadSession(null, Guid.NewGuid(), RecordingOrigin.Manual, new RecorderVadOptions());
        worker.Start();
        await worker.Readiness.WaitAsync(Limit);

        Assert.False(worker.TryAppend(-1, new float[1]));
        Assert.False(worker.TryAppend(1, new float[1]));
        Assert.False(worker.TryAppend(0, new float[] { float.NaN }));
        Assert.False(worker.TryAppend(0, ReadOnlySpan<float>.Empty));
        Assert.False(worker.TryAppend(0, new float[1281]));
        worker.CompleteInput();
        var evidence = await worker.Completion.WaitAsync(Limit);

        Assert.True(evidence.Degradation.HasFlag(RecordingVadDegradation.OffsetDiscontinuity));
        Assert.True(evidence.Degradation.HasFlag(RecordingVadDegradation.InvalidInput));
        Assert.False(evidence.EnergyCoverageComplete);
        Assert.Null(evidence.Rms);
    }

    [Fact]
    public async Task Malformed_model_reply_degrades_without_restarting_or_claiming_missing_windows_as_silence()
    {
        var fixture = new ClientFixture();
        fixture.Pipe.Stream.Reply = request => Task.FromResult<VadMessage?>(request is VadInferMessage infer
            ? new VadResultMessage(infer.RequestId, infer.SessionId, infer.FrameSequence, infer.SampleOffset + 1, infer.RealSamples, 0.1f)
            : PeerStream.NormalReply(request));
        var worker = new RecordingVadSession(fixture.Client(), Guid.NewGuid(), RecordingOrigin.Toggle, new RecorderVadOptions(autoStop: true));
        worker.Start();
        await worker.Readiness.WaitAsync(Limit);
        Assert.True(worker.TryAppend(0, new float[1024]));
        worker.CompleteInput();

        var evidence = await worker.Completion.WaitAsync(Limit);
        Assert.True(evidence.Degradation.HasFlag(RecordingVadDegradation.ModelFailure));
        Assert.True(evidence.Degradation.HasFlag(RecordingVadDegradation.ProtocolError));
        Assert.Equal(0, evidence.AnalyzedSamples);
        Assert.Equal(0, evidence.CompleteWindowsAnalyzed);
        Assert.Null(evidence.LatestProbability);
        Assert.False(evidence.ModelCoverageComplete);
        Assert.Equal(1, fixture.Creates);
        fixture.Retire();
    }

    [Fact]
    public async Task Model_failure_still_reports_an_unanalyzed_final_partial_tail()
    {
        var fixture = new ClientFixture();
        fixture.Pipe.Stream.Reply = request => Task.FromResult<VadMessage?>(request is VadInferMessage infer
            ? new VadResultMessage(infer.RequestId, infer.SessionId, infer.FrameSequence, infer.SampleOffset + 1, infer.RealSamples, 0.1f)
            : PeerStream.NormalReply(request));
        var worker = new RecordingVadSession(fixture.Client(), Guid.NewGuid(), RecordingOrigin.Button, new RecorderVadOptions());
        worker.Start();
        await worker.Readiness.WaitAsync(Limit);
        Assert.True(worker.TryAppend(0, new float[513]));
        worker.CompleteInput();

        var evidence = await worker.Completion.WaitAsync(Limit);
        Assert.True(evidence.HasPartialTail);
        Assert.True(evidence.Degradation.HasFlag(RecordingVadDegradation.ProtocolError));
        Assert.Equal(513, evidence.AdmittedSamples);
        Assert.Equal(0, evidence.AnalyzedSamples);
        fixture.Retire();
    }

    [Fact]
    public async Task Abort_before_start_resolves_readiness_and_completion_without_opening_client()
    {
        var fixture = new ClientFixture();
        var worker = new RecordingVadSession(fixture.Client(), Guid.NewGuid(), RecordingOrigin.Button, new RecorderVadOptions());

        worker.RequestAbort();

        Assert.Equal(RecordingVadReadiness.Cancelled, await worker.Readiness.WaitAsync(Limit));
        var evidence = await worker.Completion.WaitAsync(Limit);
        Assert.Equal(RecordingVadTerminalOutcome.Cancelled, evidence.TerminalOutcome);
        Assert.Equal(0, fixture.Creates);
    }

    [Fact]
    public async Task Endpoint_consumer_failure_is_observed_and_does_not_fault_completion()
    {
        var fixture = new ClientFixture();
        var sequence = 0;
        fixture.Pipe.Stream.Reply = request =>
        {
            if (request is not VadInferMessage infer) return Task.FromResult<VadMessage?>(PeerStream.NormalReply(request));
            var probability = sequence++ < 5 ? 0.5f : 0.1f;
            return Task.FromResult<VadMessage?>(new VadResultMessage(infer.RequestId, infer.SessionId, infer.FrameSequence, infer.SampleOffset, infer.RealSamples, probability));
        };
        var callbacks = 0;
        var worker = new RecordingVadSession(fixture.Client(), Guid.NewGuid(), RecordingOrigin.Toggle,
            new RecorderVadOptions(autoStop: true, trailingSilenceMs: 200), _ => { callbacks++; throw new InvalidOperationException(); });
        worker.Start();
        await worker.Readiness.WaitAsync(Limit);
        for (var i = 0; i < 12; i++)
        {
            Assert.True(worker.TryAppend(i * 512L, new float[512]));
            await WaitUntilAsync(() => worker.Snapshot().CompleteWindowsAnalyzed == i + 1);
        }
        worker.CompleteInput();

        var evidence = await worker.Completion.WaitAsync(Limit);
        Assert.Equal(1, callbacks);
        Assert.Equal(6144, evidence.EndpointCandidateSamplePosition);
        Assert.Equal(12, evidence.EndpointCandidateAdmissionVersion);
        Assert.Equal(RecordingVadTerminalOutcome.Completed, evidence.TerminalOutcome);
        fixture.Retire();
    }

    [Fact]
    public async Task Timeout_completes_logically_and_late_probability_never_changes_evidence()
    {
        var fixture = new ClientFixture();
        var clock = new ManualClock();
        var release = Signals.New();
        fixture.Pipe.Stream.IgnoreCancellation = true;
        fixture.Pipe.Stream.IgnoreDispose = true;
        fixture.Pipe.Stream.Reply = async request =>
        {
            if (request is VadInferMessage) await release.Task;
            return PeerStream.NormalReply(request);
        };
        var client = fixture.Client(clock);
        var worker = new RecordingVadSession(client, Guid.NewGuid(), RecordingOrigin.Button, new RecorderVadOptions());
        worker.Start();
        await worker.Readiness.WaitAsync(Limit);
        await clock.TimerCreated(TimeSpan.FromSeconds(5));
        Assert.True(worker.TryAppend(0, new float[512]));
        worker.CompleteInput();
        await clock.TimerCreated(TimeSpan.FromMilliseconds(500));

        clock.Advance(TimeSpan.FromMilliseconds(500));
        var evidence = await worker.Completion.WaitAsync(Limit);
        Assert.True(evidence.Degradation.HasFlag(RecordingVadDegradation.ModelFailure));
        Assert.True(evidence.Degradation.HasFlag(RecordingVadDegradation.TimedOut));
        Assert.Equal(0, evidence.AnalyzedSamples);
        Assert.Null(evidence.LatestProbability);

        release.SetResult();
        fixture.Retire();
        await client.ObserveCurrentRetirementAsync().WaitAsync(Limit);
        Assert.Equal(evidence, worker.Snapshot());
    }

    [Fact]
    public async Task Cancellation_during_inference_is_logical_and_late_reply_cannot_publish()
    {
        var fixture = new ClientFixture();
        var release = Signals.New();
        fixture.Pipe.Stream.IgnoreCancellation = true;
        fixture.Pipe.Stream.IgnoreDispose = true;
        fixture.Pipe.Stream.Reply = async request =>
        {
            if (request is VadInferMessage) await release.Task;
            return PeerStream.NormalReply(request);
        };
        var client = fixture.Client();
        var callbacks = 0;
        var worker = new RecordingVadSession(client, Guid.NewGuid(), RecordingOrigin.Toggle,
            new RecorderVadOptions(autoStop: true, trailingSilenceMs: 200), _ => callbacks++);
        worker.Start();
        await worker.Readiness.WaitAsync(Limit);
        Assert.True(worker.TryAppend(0, new float[512]));
        await fixture.Pipe.Stream.InferSeen.Task.WaitAsync(Limit);

        worker.RequestAbort();
        var evidence = await worker.Completion.WaitAsync(Limit);
        Assert.Equal(RecordingVadTerminalOutcome.Cancelled, evidence.TerminalOutcome);
        Assert.Equal(0, evidence.AnalyzedSamples);
        Assert.Equal(0, callbacks);

        release.SetResult();
        fixture.Retire();
        await client.ObserveCurrentRetirementAsync().WaitAsync(Limit);
        Assert.Equal(evidence, worker.Snapshot());
    }

    [Fact]
    public async Task Cancellation_during_end_resolves_worker_before_late_end_reply_and_retirement()
    {
        var fixture = new ClientFixture();
        var endSeen = Signals.New();
        var releaseEnd = Signals.New();
        fixture.Pipe.Stream.IgnoreCancellation = true;
        fixture.Pipe.Stream.IgnoreDispose = true;
        fixture.Pipe.Stream.Reply = async request =>
        {
            if (request is VadEndMessage)
            {
                endSeen.TrySetResult();
                await releaseEnd.Task;
            }
            return PeerStream.NormalReply(request);
        };
        var client = fixture.Client();
        var worker = new RecordingVadSession(client, Guid.NewGuid(), RecordingOrigin.Button, new RecorderVadOptions());
        worker.Start();
        await worker.Readiness.WaitAsync(Limit);
        Assert.True(worker.TryAppend(0, new float[512]));
        worker.CompleteInput();
        await endSeen.Task.WaitAsync(Limit);

        worker.RequestAbort();
        var evidence = await worker.Completion.WaitAsync(Limit);
        Assert.Equal(RecordingVadTerminalOutcome.Cancelled, evidence.TerminalOutcome);
        Assert.Equal(512, evidence.AnalyzedSamples);
        Assert.False(client.ObserveCurrentRetirementAsync().IsCompleted);

        releaseEnd.SetResult();
        fixture.Retire();
        await client.ObserveCurrentRetirementAsync().WaitAsync(Limit);
    }

    [Fact]
    public async Task Complete_input_during_inference_closes_admission_and_drains_only_accepted_audio()
    {
        var fixture = new ClientFixture();
        var release = Signals.New();
        fixture.Pipe.Stream.Reply = async request =>
        {
            if (request is VadInferMessage) await release.Task;
            return PeerStream.NormalReply(request);
        };
        var worker = new RecordingVadSession(fixture.Client(), Guid.NewGuid(), RecordingOrigin.Button, new RecorderVadOptions());
        worker.Start();
        await worker.Readiness.WaitAsync(Limit);
        Assert.True(worker.TryAppend(0, new float[512]));
        await fixture.Pipe.Stream.InferSeen.Task.WaitAsync(Limit);

        Parallel.Invoke(worker.CompleteInput, worker.CompleteInput, worker.CompleteInput);
        Assert.False(worker.TryAppend(512, new float[1]));
        release.SetResult();

        var evidence = await worker.Completion.WaitAsync(Limit);
        Assert.Equal(512, evidence.AdmittedSamples);
        Assert.Equal(512, evidence.AnalyzedSamples);
        fixture.Retire();
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(Limit);
        while (!condition()) await Task.Delay(1, timeout.Token);
    }
}
