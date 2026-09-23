using WhisperDesk.Core;
using WhisperDesk.Vad.Protocol;

namespace WhisperDesk.VadClient.Tests;

public sealed class RecordingVadSessionTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Disabled_analysis_never_opens_client_and_still_finishes_energy_accounting()
    {
        var fixture = new ClientFixture();
        var worker = new RecordingVadSession(fixture.Client(), Guid.NewGuid(), RecordingOrigin.Button, RecorderVadOptions.Disabled);

        worker.Start();
        Assert.Equal(RecordingVadReadiness.Disabled, await worker.Readiness.WaitAsync(Limit));
        Assert.True(worker.TryAppend(0, new float[] { 0.5f, -0.5f }));
        worker.CompleteInput();
        var evidence = await worker.Completion.WaitAsync(Limit);

        Assert.Equal(0, fixture.Creates);
        Assert.Equal(RecordingVadTerminalOutcome.Disabled, evidence.TerminalOutcome);
        Assert.Equal(2, evidence.AdmittedSamples);
        Assert.Equal(0.5, evidence.Rms!.Value, 6);
        Assert.True(evidence.EnergyCoverageComplete);
        Assert.False(evidence.ModelCoverageComplete);
    }

    [Fact]
    public async Task Missing_backend_is_explicit_energy_only_readiness()
    {
        var worker = new RecordingVadSession(null, Guid.NewGuid(), RecordingOrigin.Toggle, new RecorderVadOptions(autoStop: true));

        worker.Start();
        Assert.Equal(RecordingVadReadiness.Unavailable, await worker.Readiness.WaitAsync(Limit));
        Assert.True(worker.TryAppend(0, new float[] { 0.25f, 0.75f }));
        worker.CompleteInput();
        var evidence = await worker.Completion.WaitAsync(Limit);

        Assert.Equal(RecordingVadDegradation.BackendUnavailable, evidence.Degradation);
        Assert.Equal(RecordingVadTerminalOutcome.Degraded, evidence.TerminalOutcome);
        Assert.Equal(Math.Sqrt(0.3125), evidence.Rms!.Value, 6);
    }

    [Fact]
    public async Task Start_returns_before_open_and_readiness_is_separate_from_completion()
    {
        var fixture = new ClientFixture();
        var releaseOpen = Signals.New();
        fixture.Lease.Verify = _ => releaseOpen.Task;
        var worker = new RecordingVadSession(fixture.Client(), Guid.NewGuid(), RecordingOrigin.Button, new RecorderVadOptions());

        worker.Start();

        Assert.False(worker.Readiness.IsCompleted);
        Assert.False(worker.Completion.IsCompleted);
        releaseOpen.SetResult();
        Assert.Equal(RecordingVadReadiness.Healthy, await worker.Readiness.WaitAsync(Limit));
        worker.CompleteInput();
        var evidence = await worker.Completion.WaitAsync(Limit);
        Assert.Equal(RecordingVadTerminalOutcome.Completed, evidence.TerminalOutcome);
        fixture.Retire();
    }

    [Fact]
    public async Task Real_client_transport_preserves_irregular_samples_and_true_partial_count_after_caller_reuse()
    {
        var fixture = new ClientFixture();
        var worker = new RecordingVadSession(fixture.Client(), Guid.NewGuid(), RecordingOrigin.Button, new RecorderVadOptions());
        worker.Start();
        Assert.Equal(RecordingVadReadiness.Healthy, await worker.Readiness.WaitAsync(Limit));
        var source = Enumerable.Range(0, 777).Select(i => (float)(i + 1) / 1000).ToArray();

        Assert.True(worker.TryAppend(0, source.AsSpan(0, 31)));
        Assert.True(worker.TryAppend(31, source.AsSpan(31, 600)));
        Assert.True(worker.TryAppend(631, source.AsSpan(631, 146)));
        Array.Fill(source, -99f);
        worker.CompleteInput();
        var evidence = await worker.Completion.WaitAsync(Limit);

        var frames = fixture.Pipe.Stream.Requests.OfType<VadInferMessage>().ToArray();
        Assert.Equal(2, frames.Length);
        Assert.Equal((ushort)512, frames[0].RealSamples);
        Assert.Equal((ushort)265, frames[1].RealSamples);
        Assert.Equal(Enumerable.Range(0, 512).Select(i => (float)(i + 1) / 1000), frames[0].Samples);
        Assert.Equal(Enumerable.Range(512, 265).Select(i => (float)(i + 1) / 1000), frames[1].Samples.Take(265));
        Assert.All(frames[1].Samples.Skip(265), value => Assert.Equal(0f, value));
        Assert.Equal(777, evidence.AdmittedSamples);
        Assert.Equal(777, evidence.AnalyzedSamples);
        Assert.True(evidence.HasPartialTail);
        Assert.True(evidence.ModelCoverageComplete);
        Assert.Equal(RecordingVadTerminalOutcome.Completed, evidence.TerminalOutcome);
        fixture.Retire();
    }

    [Fact]
    public async Task Append_returns_while_one_real_client_prediction_is_latched()
    {
        var fixture = new ClientFixture();
        var release = Signals.New();
        fixture.Pipe.Stream.Reply = async request =>
        {
            if (request.Kind == VadMessageKind.Infer) await release.Task;
            return PeerStream.NormalReply(request);
        };
        var worker = new RecordingVadSession(fixture.Client(), Guid.NewGuid(), RecordingOrigin.Button, new RecorderVadOptions());
        worker.Start();
        await worker.Readiness.WaitAsync(Limit);

        Assert.True(worker.TryAppend(0, new float[512]));
        await fixture.Pipe.Stream.InferSeen.Task.WaitAsync(Limit);
        var append = Task.Run(() => worker.TryAppend(512, new float[1280]));
        Assert.True(await append.WaitAsync(Limit));

        release.SetResult();
        worker.CompleteInput();
        await worker.Completion.WaitAsync(Limit);
        fixture.Retire();
    }

    [Fact]
    public async Task Start_is_exactly_once()
    {
        var worker = new RecordingVadSession(null, Guid.NewGuid(), RecordingOrigin.Button, new RecorderVadOptions());
        worker.Start();

        Assert.Throws<InvalidOperationException>(() => worker.Start());
        worker.CompleteInput();
        await worker.Completion.WaitAsync(Limit);
    }

    [Fact]
    public async Task Abort_after_completion_cannot_rewrite_frozen_terminal_evidence()
    {
        var worker = new RecordingVadSession(null, Guid.NewGuid(), RecordingOrigin.Button, RecorderVadOptions.Disabled);
        worker.Start();
        worker.CompleteInput();
        var completed = await worker.Completion.WaitAsync(Limit);

        worker.RequestAbort();

        Assert.Equal(completed, worker.Snapshot());
        Assert.Equal(RecordingVadTerminalOutcome.Disabled, worker.Snapshot().TerminalOutcome);
        Assert.Equal(RecordingVadDegradation.None, worker.Snapshot().Degradation);
    }

    [Theory]
    [InlineData(false, RecordingOrigin.Button)]
    [InlineData(true, RecordingOrigin.Manual)]
    [InlineData(true, RecordingOrigin.Hold)]
    public async Task Endpoint_ineligible_recordings_keep_truthful_worker_speech_evidence(bool autoStop, RecordingOrigin origin)
    {
        var fixture = new ClientFixture();
        fixture.Pipe.Stream.Reply = request =>
        {
            if (request is not VadInferMessage infer) return Task.FromResult<VadMessage?>(PeerStream.NormalReply(request));
            return Task.FromResult<VadMessage?>(new VadResultMessage(
                infer.RequestId, infer.SessionId, infer.FrameSequence, infer.SampleOffset, infer.RealSamples, 0.5f));
        };
        var candidates = new List<RecordingVadEndpointCandidate>();
        var worker = new RecordingVadSession(fixture.Client(), Guid.NewGuid(), origin,
            new RecorderVadOptions(autoStop: autoStop, trailingSilenceMs: 200), candidates.Add);
        worker.Start();
        await worker.Readiness.WaitAsync(Limit);
        for (var i = 0; i < 5; i++) Assert.True(worker.TryAppend(i * 512L, new float[512]));
        worker.CompleteInput();

        var evidence = await worker.Completion.WaitAsync(Limit);
        Assert.True(evidence.SustainedSpeech);
        Assert.True(evidence.ModelCoverageComplete);
        Assert.Equal(5, evidence.CompleteWindowsAnalyzed);
        Assert.Equal(0.5f, evidence.MinimumProbability);
        Assert.Equal(0.5f, evidence.MaximumProbability);
        Assert.Empty(candidates);
        fixture.Retire();
    }
}
