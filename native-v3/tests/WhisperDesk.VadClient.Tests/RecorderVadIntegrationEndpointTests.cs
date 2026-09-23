using WhisperDesk.Core;
using WhisperDesk.Vad.Protocol;

namespace WhisperDesk.VadClient.Tests;

public sealed class RecorderVadIntegrationEndpointTests
{
    [Fact]
    public async Task Manual_stop_wins_after_actual_candidate_publication_while_callback_is_pending()
    {
        using var fixture = new RecorderVadIntegrationFixture();
        var candidateReplyEntered = Signals.New();
        var releaseCandidateReply = Signals.New();
        var clientFixture = CandidateClient(candidateReplyEntered, releaseCandidateReply);
        var client = clientFixture.Client();
        await using var recorder = fixture.Create(client);
        try
        {
            await recorder.StartAsync(fixture.Request(
                new RecorderVadOptions(autoStop: true, trailingSilenceMs: 200), RecordingOrigin.Button));
            EmitEndpointSequence(fixture.Source);
            await candidateReplyEntered.Task.WaitAsync(RecorderVadIntegrationFixture.Limit);
            var worker = RecorderVadIntegrationFixture.ObserveCurrentOperation(recorder)!.Vad!;

            var stop = RecorderVadIntegrationFixture.WithCoordinatorGate(recorder, () =>
            {
                releaseCandidateReply.TrySetResult();
                AssertCandidatePublished(worker);
                return recorder.StopAsync();
            });
            await stop.WaitAsync(RecorderVadIntegrationFixture.Limit);

            Assert.Equal(1, fixture.Source.Stops);
            Assert.Equal(1, fixture.Source.Disposes);
            Assert.Equal(1, fixture.Provider.FileCalls);
            Assert.Equal(1, fixture.Saves);
            Assert.Equal(SessionState.Completed, recorder.Snapshot.State);
        }
        finally
        {
            releaseCandidateReply.TrySetResult();
            clientFixture.Retire();
            await client.ObserveCurrentRetirementAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
        }
    }

    [Fact]
    public async Task Cancel_wins_after_actual_candidate_publication_and_lifecycle_fences_successor()
    {
        using var fixture = new RecorderVadIntegrationFixture();
        var candidateReplyEntered = Signals.New();
        var releaseCandidateReply = Signals.New();
        var clientFixture = CandidateClient(candidateReplyEntered, releaseCandidateReply);
        var client = clientFixture.Client();
        await using var recorder = fixture.Create(client);
        try
        {
            await recorder.StartAsync(fixture.Request(
                new RecorderVadOptions(autoStop: true, trailingSilenceMs: 200), RecordingOrigin.Toggle));
            var predecessorId = recorder.Snapshot.RecordingId;
            EmitEndpointSequence(fixture.Source);
            await candidateReplyEntered.Task.WaitAsync(RecorderVadIntegrationFixture.Limit);
            var predecessorWorker = RecorderVadIntegrationFixture.ObserveCurrentOperation(recorder)!.Vad!;

            var cancel = RecorderVadIntegrationFixture.WithCoordinatorGate(recorder, () =>
            {
                releaseCandidateReply.TrySetResult();
                AssertCandidatePublished(predecessorWorker);
                return recorder.CancelAsync();
            });
            await cancel.WaitAsync(RecorderVadIntegrationFixture.Limit);

            Assert.True(predecessorWorker.Completion.IsCompleted,
                "Predecessor completion must join its synchronous endpoint callback before a successor can start.");
            Assert.Equal(SessionState.Idle, recorder.Snapshot.State);
            Assert.Equal(RecorderCompletionReason.None, recorder.Snapshot.CompletionReason);
            Assert.Null(recorder.Snapshot.FinalText);
            Assert.Equal(0, fixture.Provider.FileCalls);
            Assert.Equal(0, fixture.Saves);
            Assert.Equal(1, fixture.Source.Stops);
            Assert.Equal(1, fixture.Source.Disposes);

            await recorder.StartAsync(fixture.Request(new RecorderVadOptions(autoStop: false), RecordingOrigin.Button));
            var successorId = recorder.Snapshot.RecordingId;
            Assert.NotEqual(predecessorId, successorId);
            fixture.Source.Emit(new float[512]);
            Assert.Equal(SessionState.Recording, recorder.Snapshot.State);
            Assert.False(recorder.Completion.IsCompleted);
            Assert.Equal(1, fixture.Source.Stops);

            await recorder.StopAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
            Assert.Equal(SessionState.Completed, recorder.Snapshot.State);
            Assert.Equal(2, fixture.Source.Stops);
            Assert.Equal(2, fixture.Source.Disposes);
            Assert.Equal(1, fixture.Provider.FileCalls);
            Assert.Equal(1, fixture.Saves);
        }
        finally
        {
            releaseCandidateReply.TrySetResult();
            clientFixture.Retire();
            await client.ObserveCurrentRetirementAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
        }
    }

    [Fact]
    public async Task Analysis_degradation_wins_after_actual_candidate_publication()
    {
        using var fixture = new RecorderVadIntegrationFixture();
        var candidateReplyEntered = Signals.New();
        var releaseCandidateReply = Signals.New();
        var clientFixture = CandidateClient(candidateReplyEntered, releaseCandidateReply);
        var client = clientFixture.Client();
        await using var recorder = fixture.Create(client,
            (id, token) => CaptureSpool.CreateAsync(id, fixture.Directory, new CaptureSpoolOptions(128), token));
        try
        {
            await recorder.StartAsync(fixture.Request(
                new RecorderVadOptions(autoStop: true, trailingSilenceMs: 200), RecordingOrigin.Button));
            EmitEndpointSequence(fixture.Source);
            await candidateReplyEntered.Task.WaitAsync(RecorderVadIntegrationFixture.Limit);
            var worker = RecorderVadIntegrationFixture.ObserveCurrentOperation(recorder)!.Vad!;

            RecorderVadIntegrationFixture.WithCoordinatorGate(recorder, () =>
            {
                releaseCandidateReply.TrySetResult();
                var candidate = AssertCandidatePublished(worker);
                for (var index = 0; index < 33; index++) fixture.Source.Emit(new float[1280]);
                var degraded = worker.Snapshot();
                Assert.Equal(candidate.SamplePosition, degraded.EndpointCandidateSamplePosition);
                Assert.True(degraded.Degradation.HasFlag(RecordingVadDegradation.QueueExhausted));
                return true;
            });

            await RecorderVadIntegrationFixture.WaitUntilAsync(() =>
            {
                var evidence = worker.Snapshot();
                return evidence.EndpointCandidateSamplePosition is { } position && evidence.AnalyzedSamples > position;
            });
            Assert.Equal(SessionState.Recording, recorder.Snapshot.State);
            Assert.Equal(RecorderVadStatus.Degraded, recorder.Snapshot.VadStatus);
            Assert.False(recorder.Completion.IsCompleted);
            Assert.Equal(0, fixture.Source.Stops);

            await recorder.StopAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
            Assert.Equal(1, fixture.Source.Stops);
            Assert.Equal(1, fixture.Source.Disposes);
            Assert.Equal("ordinary transcript", recorder.Snapshot.FinalText);
            Assert.Equal(1, fixture.Provider.FileCalls);
            Assert.Equal(1, fixture.Saves);
        }
        finally
        {
            releaseCandidateReply.TrySetResult();
            clientFixture.Retire();
            await client.ObserveCurrentRetirementAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
        }
    }

    [Theory]
    [InlineData(RecordingOrigin.Button)]
    [InlineData(RecordingOrigin.Toggle)]
    public async Task Eligible_endpoint_stops_once_from_live_candidate_with_safe_nonzero_backlog(RecordingOrigin origin)
    {
        using var fixture = new RecorderVadIntegrationFixture();
        var clientFixture = new ClientFixture();
        var releaseFirstInference = Signals.New();
        var sequence = 0;
        clientFixture.Pipe.Stream.Reply = async request =>
        {
            if (request is not VadInferMessage infer) return PeerStream.NormalReply(request);
            if (sequence == 0) await releaseFirstInference.Task;
            var probability = sequence++ < 5 ? 0.5f : 0.1f;
            return new VadResultMessage(
                infer.RequestId, infer.SessionId, infer.FrameSequence, infer.SampleOffset, infer.RealSamples, probability);
        };
        var client = clientFixture.Client();
        await using var recorder = fixture.Create(client);
        try
        {
            await recorder.StartAsync(fixture.Request(
                new RecorderVadOptions(autoStop: true, trailingSilenceMs: 200), origin));
            fixture.Source.Emit(new float[512]);
            await Task.WhenAny(clientFixture.Pipe.Stream.InferSeen.Task, Task.Delay(100));
            Assert.True(clientFixture.Pipe.Stream.InferSeen.Task.IsCompleted,
                "The coordinator must feed canonical admissions into the real RecordingVadSession.");
            for (var index = 1; index < 13; index++) fixture.Source.Emit(new float[512]);
            releaseFirstInference.TrySetResult();

            await recorder.Completion.WaitAsync(RecorderVadIntegrationFixture.Limit);

            Assert.Equal(1, fixture.Source.Stops);
            Assert.Equal(1, fixture.Source.Disposes);
            Assert.Equal(SessionState.Completed, recorder.Snapshot.State);
            Assert.Equal(6656, recorder.Snapshot.AcceptedSamples);
            Assert.Equal(RecorderVadStatus.Complete, recorder.Snapshot.VadStatus);
        }
        finally
        {
            releaseFirstInference.TrySetResult();
            clientFixture.Retire();
            await client.ObserveCurrentRetirementAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
        }
    }

    [Theory]
    [InlineData(false, RecordingOrigin.Button, false)]
    [InlineData(true, RecordingOrigin.Manual, false)]
    [InlineData(true, RecordingOrigin.Hold, false)]
    [InlineData(true, (RecordingOrigin)999, false)]
    [InlineData(true, RecordingOrigin.Toggle, true)]
    public async Task Ineligible_or_initial_silence_never_endpoints(bool autoStop, RecordingOrigin origin, bool initialSilence)
    {
        using var fixture = new RecorderVadIntegrationFixture();
        var clientFixture = new ClientFixture();
        var inferenceCount = 0;
        clientFixture.Pipe.Stream.Reply = request =>
        {
            if (request is not VadInferMessage infer) return Task.FromResult<VadMessage?>(PeerStream.NormalReply(request));
            var index = Interlocked.Increment(ref inferenceCount);
            var probability = initialSilence || index > 5 ? 0.1f : 0.5f;
            return Task.FromResult<VadMessage?>(new VadResultMessage(
                infer.RequestId, infer.SessionId, infer.FrameSequence, infer.SampleOffset, infer.RealSamples, probability));
        };
        var client = clientFixture.Client();
        await using var recorder = fixture.Create(client);
        try
        {
            await recorder.StartAsync(fixture.Request(
                new RecorderVadOptions(autoStop: autoStop, trailingSilenceMs: 200), origin));
            for (var index = 0; index < 12; index++) fixture.Source.Emit(new float[512]);
            await RecorderVadIntegrationFixture.WaitUntilAsync(() => Volatile.Read(ref inferenceCount) == 12);

            Assert.Equal(0, fixture.Source.Stops);
            Assert.False(recorder.Completion.IsCompleted);

            await recorder.StopAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
            Assert.Equal(1, fixture.Source.Stops);
        }
        finally
        {
            clientFixture.Retire();
            await client.ObserveCurrentRetirementAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
        }
    }

    [Fact]
    public async Task Source_fault_wins_race_with_pending_endpoint_candidate()
    {
        using var fixture = new RecorderVadIntegrationFixture();
        var candidateReplyEntered = Signals.New();
        var releaseCandidateReply = Signals.New();
        var clientFixture = CandidateClient(candidateReplyEntered, releaseCandidateReply);
        var client = clientFixture.Client();
        await using var recorder = fixture.Create(client);
        try
        {
            await recorder.StartAsync(fixture.Request(
                new RecorderVadOptions(autoStop: true, trailingSilenceMs: 200), RecordingOrigin.Button));
            EmitEndpointSequence(fixture.Source);
            await candidateReplyEntered.Task.WaitAsync(RecorderVadIntegrationFixture.Limit);
            var worker = RecorderVadIntegrationFixture.ObserveCurrentOperation(recorder)!.Vad!;
            RecorderVadIntegrationFixture.WithCoordinatorGate(recorder, () =>
            {
                releaseCandidateReply.TrySetResult();
                AssertCandidatePublished(worker);
                fixture.Source.Fault();
                return true;
            });

            await recorder.Completion.WaitAsync(RecorderVadIntegrationFixture.Limit);

            Assert.Equal(SessionState.Error, recorder.Snapshot.State);
            Assert.Equal(RecorderCompletionReason.None, recorder.Snapshot.CompletionReason);
            Assert.Equal(1, fixture.Source.Stops);
            Assert.Equal(1, fixture.Source.Disposes);
            Assert.Null(recorder.Snapshot.FinalText);
            Assert.Equal(0, fixture.Provider.FileCalls);
            Assert.Equal(0, fixture.Saves);
        }
        finally
        {
            releaseCandidateReply.TrySetResult();
            clientFixture.Retire();
            await client.ObserveCurrentRetirementAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
        }
    }

    private static ClientFixture CandidateClient(TaskCompletionSource candidateReplyEntered, TaskCompletionSource releaseCandidateReply)
    {
        var fixture = new ClientFixture();
        var sequence = 0;
        fixture.Pipe.Stream.Reply = async request =>
        {
            if (request is not VadInferMessage infer) return PeerStream.NormalReply(request);
            var index = Interlocked.Increment(ref sequence) - 1;
            if (index == 11)
            {
                candidateReplyEntered.TrySetResult();
                await releaseCandidateReply.Task;
            }
            var probability = index < 5 ? 0.5f : 0.1f;
            return new VadResultMessage(
                infer.RequestId,
                infer.SessionId,
                infer.FrameSequence,
                infer.SampleOffset,
                infer.RealSamples,
                probability);
        };
        return fixture;
    }

    private static void EmitEndpointSequence(RecorderSource source)
    {
        for (var index = 0; index < 12; index++) source.Emit(new float[512]);
    }

    private static RecordingVadEndpointCandidate AssertCandidatePublished(RecordingVadSession worker)
    {
        var published = SpinWait.SpinUntil(
            () => worker.Snapshot().EndpointCandidateSamplePosition is not null,
            TimeSpan.FromMilliseconds(1000));
        Assert.True(published,
            "The actual worker must publish the endpoint candidate before the competing coordinator action runs.");
        var evidence = worker.Snapshot();
        Assert.Equal(RecordingVadTerminalOutcome.Running, evidence.TerminalOutcome);
        Assert.Equal(RecordingVadDegradation.None, evidence.Degradation);
        Assert.NotNull(evidence.EndpointCandidateSamplePosition);
        Assert.NotNull(evidence.EndpointCandidateAdmissionVersion);
        return new RecordingVadEndpointCandidate(
            evidence.RecordingId,
            evidence.EndpointCandidateSamplePosition.Value,
            evidence.EndpointCandidateAdmissionVersion.Value);
    }
}
