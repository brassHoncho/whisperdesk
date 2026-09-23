using WhisperDesk.Core;
using WhisperDesk.Vad.Protocol;

namespace WhisperDesk.VadClient.Tests;

public sealed class RecorderVadIntegrationRetentionTests
{
    [Fact]
    public async Task Streaming_failure_after_no_speech_candidate_is_error_and_retains_audio()
    {
        using var fixture = new RecorderVadIntegrationFixture();
        fixture.Provider.FailStream = true;
        var clientFixture = ProbabilityClient();
        var client = clientFixture.Client();
        await using var recorder = fixture.Create(client);
        try
        {
            await CreateNoSpeechCandidateAsync(recorder, fixture, streaming: true);

            Assert.Equal(SessionState.Error, recorder.Snapshot.State);
            Assert.Equal(RecorderCompletionReason.None, recorder.Snapshot.CompletionReason);
            Assert.NotNull(recorder.Snapshot.Capture);
            Assert.True(recorder.Snapshot.CanRetry);
            Assert.Equal(0, fixture.Saves);
        }
        finally
        {
            clientFixture.Retire();
            await client.ObserveCurrentRetirementAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
        }
    }

    [Fact]
    public async Task Clean_close_after_no_speech_preserves_complete_wav_as_nonfailure()
    {
        using var fixture = new RecorderVadIntegrationFixture();
        var clientFixture = ProbabilityClient();
        var client = clientFixture.Client();
        var recorder = fixture.Create(client);
        try
        {
            await CreateNoSpeechCandidateAsync(recorder, fixture);
            var path = recorder.Snapshot.Capture!.Artifact.Path;

            await recorder.DisposeAsync();

            Assert.True(File.Exists(path));
            Assert.Equal(SessionState.Completed, recorder.Snapshot.State);
            Assert.Equal(RecorderCompletionReason.NoSpeech, recorder.Snapshot.CompletionReason);
            Assert.False(recorder.Snapshot.CanRetry);
            Assert.Contains("No-speech audio retained locally", recorder.Snapshot.ShutdownPreservation);
        }
        finally
        {
            await recorder.DisposeAsync();
            clientFixture.Retire();
            await client.ObserveCurrentRetirementAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
        }
    }

    [Fact]
    public async Task Explicit_discard_removes_no_speech_artifact_and_clears_reason()
    {
        using var fixture = new RecorderVadIntegrationFixture();
        var clientFixture = ProbabilityClient();
        var client = clientFixture.Client();
        await using var recorder = fixture.Create(client);
        try
        {
            await CreateNoSpeechCandidateAsync(recorder, fixture);
            var path = recorder.Snapshot.Capture!.Artifact.Path;

            await recorder.CancelAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);

            Assert.False(File.Exists(path));
            Assert.Equal(SessionState.Idle, recorder.Snapshot.State);
            Assert.Equal(RecorderCompletionReason.None, recorder.Snapshot.CompletionReason);
        }
        finally
        {
            clientFixture.Retire();
            await client.ObserveCurrentRetirementAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
        }
    }

    [Fact]
    public async Task Close_during_no_speech_retry_keeps_unsaved_audio_without_failed_recording_status()
    {
        using var fixture = new RecorderVadIntegrationFixture();
        fixture.Provider.FileEntered = Signals.New();
        fixture.Provider.ReleaseFile = Signals.New();
        var clientFixture = ProbabilityClient();
        var client = clientFixture.Client();
        var recorder = fixture.Create(client);
        try
        {
            await CreateNoSpeechCandidateAsync(recorder, fixture);
            var path = recorder.Snapshot.Capture!.Artifact.Path;
            var retry = recorder.RetryAsync();
            await fixture.Provider.FileEntered.Task.WaitAsync(RecorderVadIntegrationFixture.Limit);

            await recorder.DisposeAsync();
            await retry;

            Assert.True(File.Exists(path));
            Assert.Equal(SessionState.Completed, recorder.Snapshot.State);
            Assert.DoesNotContain("Failed recording", recorder.Snapshot.Message ?? string.Empty);
            Assert.NotNull(recorder.Snapshot.ShutdownPreservation);
        }
        finally
        {
            fixture.Provider.ReleaseFile.TrySetResult();
            await recorder.DisposeAsync();
            clientFixture.Retire();
            await client.ObserveCurrentRetirementAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
        }
    }

    [Fact]
    public async Task Close_after_verified_latch_during_stream_final_wait_preserves_exact_nonfailure_audio()
    {
        using var fixture = new RecorderVadIntegrationFixture();
        fixture.Provider.StreamDrained = Signals.New();
        fixture.Provider.FinalWaitEntered = Signals.New();
        fixture.Provider.ReleaseFinal = Signals.New();
        var clientFixture = ProbabilityClient();
        var client = clientFixture.Client();
        var recorder = fixture.Create(client);
        try
        {
            await recorder.StartAsync(fixture.Request(new RecorderVadOptions(), streaming: true));
            var samples = Enumerable.Range(0, 8192).Select(i => i % 2 == 0 ? 0.0005f : -0.0005f).ToArray();
            var expectedPcm = CapturePcm16.Convert(samples);
            var recordingId = recorder.Snapshot.RecordingId;
            fixture.Source.Emit(samples);
            var stop = recorder.StopAsync();
            await fixture.Provider.StreamDrained.Task.WaitAsync(RecorderVadIntegrationFixture.Limit);
            await fixture.Provider.FinalWaitEntered.Task.WaitAsync(RecorderVadIntegrationFixture.Limit);
            await RecorderVadIntegrationFixture.WaitUntilAsync(() =>
            {
                var observed = RecorderVadIntegrationFixture.ObserveCurrentOperation(recorder);
                return observed is { RetainNoSpeechAudio: true, Capture.Outcome: CaptureOutcome.Complete } &&
                    observed.RecordingId == recordingId;
            });
            var latched = RecorderVadIntegrationFixture.ObserveCurrentOperation(recorder)!;
            var path = latched.Capture!.Artifact.Path;

            await recorder.DisposeAsync();
            await stop;

            Assert.Equal(recordingId, latched.RecordingId);
            Assert.True(latched.RetainNoSpeechAudio);
            Assert.True(File.Exists(path));
            Assert.Equal(expectedPcm, await ReadPcmAsync(path));
            Assert.Equal(SessionState.Completed, recorder.Snapshot.State);
            Assert.NotNull(recorder.Snapshot.Capture);
            Assert.NotNull(recorder.Snapshot.ShutdownPreservation);
            Assert.DoesNotContain("Failed recording", recorder.Snapshot.Message ?? string.Empty);
            Assert.Null(recorder.Snapshot.FinalText);
            Assert.Equal(0, fixture.Saves);
            Assert.Equal(1, fixture.Source.Stops);
            Assert.Equal(1, fixture.Source.Disposes);
        }
        finally
        {
            fixture.Provider.ReleaseFinal.TrySetResult();
            await recorder.DisposeAsync();
            clientFixture.Retire();
            await client.ObserveCurrentRetirementAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
        }
    }

    [Fact]
    public async Task Close_before_latch_with_end_and_stream_final_held_discards_only_current_artifact()
    {
        using var fixture = new RecorderVadIntegrationFixture();
        fixture.Provider.StreamDrained = Signals.New();
        fixture.Provider.FinalWaitEntered = Signals.New();
        fixture.Provider.ReleaseFinal = Signals.New();
        var endSeen = Signals.New();
        var releaseEnd = Signals.New();
        var clientFixture = ProbabilityClient();
        var priorReply = clientFixture.Pipe.Stream.Reply!;
        clientFixture.Pipe.Stream.Reply = async request =>
        {
            if (request is VadEndMessage)
            {
                endSeen.TrySetResult();
                await releaseEnd.Task;
            }
            return await priorReply(request);
        };
        var client = clientFixture.Client();
        var recorder = fixture.Create(client);
        var sentinel = Path.Combine(fixture.Directory, "unrelated-sentinel.bin");
        await File.WriteAllBytesAsync(sentinel, [1, 2, 3, 4]);
        try
        {
            await recorder.StartAsync(fixture.Request(new RecorderVadOptions(), streaming: true));
            var samples = Enumerable.Range(0, 8192).Select(i => i % 2 == 0 ? 0.0005f : -0.0005f).ToArray();
            var recordingId = recorder.Snapshot.RecordingId;
            fixture.Source.Emit(samples);
            var stop = recorder.StopAsync();
            await endSeen.Task.WaitAsync(RecorderVadIntegrationFixture.Limit);
            await fixture.Provider.StreamDrained.Task.WaitAsync(RecorderVadIntegrationFixture.Limit);
            await fixture.Provider.FinalWaitEntered.Task.WaitAsync(RecorderVadIntegrationFixture.Limit);

            var beforeLatch = RecorderVadIntegrationFixture.ObserveCurrentOperation(recorder)!;
            Assert.Equal(recordingId, beforeLatch.RecordingId);
            Assert.False(beforeLatch.RetainNoSpeechAudio);
            Assert.Equal(CaptureOutcome.Complete, beforeLatch.Capture!.Outcome);
            Assert.Equal(recordingId, beforeLatch.Capture.SessionId);
            var artifact = beforeLatch.Capture.Artifact;
            Assert.True(File.Exists(artifact.Path));
            Assert.NotEqual(0UL, artifact.FileIndex);

            var close = recorder.DisposeAsync().AsTask();
            releaseEnd.TrySetResult();
            await close.WaitAsync(RecorderVadIntegrationFixture.Limit);
            await stop.WaitAsync(RecorderVadIntegrationFixture.Limit);

            Assert.False(File.Exists(artifact.Path));
            Assert.True(File.Exists(sentinel));
            Assert.Equal([1, 2, 3, 4], await File.ReadAllBytesAsync(sentinel));
            Assert.Equal(SessionState.Idle, recorder.Snapshot.State);
            Assert.Equal(RecorderCompletionReason.None, recorder.Snapshot.CompletionReason);
            Assert.Null(recorder.Snapshot.FinalText);
            Assert.Equal(0, fixture.Saves);
            Assert.Equal(1, fixture.Source.Stops);
            Assert.Equal(1, fixture.Source.Disposes);
        }
        finally
        {
            releaseEnd.TrySetResult();
            fixture.Provider.ReleaseFinal.TrySetResult();
            await recorder.DisposeAsync();
            clientFixture.Retire();
            await client.ObserveCurrentRetirementAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
        }
    }

    private static async Task CreateNoSpeechCandidateAsync(
        LiveRecorderCoordinator recorder,
        RecorderVadIntegrationFixture fixture,
        bool streaming = false)
    {
        await recorder.StartAsync(fixture.Request(new RecorderVadOptions(), streaming: streaming));
        var samples = Enumerable.Range(0, 8192).Select(i => i % 2 == 0 ? 0.0005f : -0.0005f).ToArray();
        for (var offset = 0; offset < samples.Length; offset += 1024)
            fixture.Source.Emit(samples[offset..Math.Min(samples.Length, offset + 1024)]);
        await recorder.StopAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
    }

    private static ClientFixture ProbabilityClient()
    {
        var fixture = new ClientFixture();
        fixture.Pipe.Stream.Reply = request => Task.FromResult<VadMessage?>(request is VadInferMessage infer
            ? new VadResultMessage(infer.RequestId, infer.SessionId, infer.FrameSequence, infer.SampleOffset, infer.RealSamples, 0.05f)
            : PeerStream.NormalReply(request));
        return fixture;
    }

    private static async Task<byte[]> ReadPcmAsync(string path)
    {
        await using var wav = CanonicalWav.Open(path);
        using var pcm = new MemoryStream();
        await foreach (var frame in wav.Frames()) await pcm.WriteAsync(frame);
        return pcm.ToArray();
    }
}
