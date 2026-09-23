using WhisperDesk.Core;
using WhisperDesk.Vad.Protocol;

namespace WhisperDesk.VadClient.Tests;

public sealed class RecorderVadIntegrationNoSpeechTests
{
    [Fact]
    public async Task Reliable_nonzero_model_silence_drains_stream_retains_exact_wav_and_retry_transcribes_same_recording()
    {
        using var fixture = new RecorderVadIntegrationFixture();
        var clientFixture = ProbabilityClient(0.05f);
        var client = clientFixture.Client();
        await using var recorder = fixture.Create(client);
        var samples = Enumerable.Range(0, 8192).Select(i => i % 2 == 0 ? 0.0005f : -0.0005f).ToArray();
        var expectedPcm = CapturePcm16.Convert(samples);
        try
        {
            await recorder.StartAsync(fixture.Request(new RecorderVadOptions(), RecordingOrigin.Manual, streaming: true));
            EmitChunks(fixture.Source, samples);
            var recordingId = recorder.Snapshot.RecordingId;
            var firstAttempt = recorder.Snapshot.AttemptId;
            await recorder.StopAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);

            var noSpeech = recorder.Snapshot;
            Assert.Equal(SessionState.Completed, noSpeech.State);
            Assert.Equal(RecorderCompletionReason.NoSpeech, noSpeech.CompletionReason);
            Assert.Null(noSpeech.FinalText);
            Assert.Equal(string.Empty, noSpeech.Partial);
            Assert.False(noSpeech.HistorySaved);
            Assert.True(noSpeech.CanRetry);
            Assert.NotNull(noSpeech.Capture);
            Assert.Equal(CaptureOutcome.Complete, noSpeech.Capture!.Outcome);
            Assert.Equal(8192, noSpeech.Capture.CommittedSamples);
            Assert.Equal("No speech detected. Retry transcribes this audio; Discard removes it.", noSpeech.Message);
            Assert.Equal(expectedPcm.Length, fixture.Provider.StreamBytes);
            Assert.Equal(expectedPcm, fixture.Provider.StreamPcmBytes);
            Assert.Equal(0, fixture.Provider.FileCalls);
            Assert.Equal(0, fixture.Saves);
            Assert.Equal(expectedPcm, (await File.ReadAllBytesAsync(noSpeech.Capture.Artifact.Path))[44..]);

            var retry = recorder.RetryAsync();
            Assert.Equal(RecorderCompletionReason.None, recorder.Snapshot.CompletionReason);
            await retry.WaitAsync(RecorderVadIntegrationFixture.Limit);

            Assert.Equal(recordingId, recorder.Snapshot.RecordingId);
            Assert.NotEqual(firstAttempt, recorder.Snapshot.AttemptId);
            Assert.Equal("ordinary transcript", recorder.Snapshot.FinalText);
            Assert.Equal(1, fixture.Provider.FileCalls);
            Assert.Equal(1, fixture.Saves);
            Assert.Equal(1, fixture.Source.Starts);
            Assert.Equal(1, clientFixture.Creates);
        }
        finally
        {
            clientFixture.Retire();
            await client.ObserveCurrentRetirementAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
        }
    }

    [Theory]
    [InlineData(0.1f, 0.0005f, 8192)]
    [InlineData(0.05f, 0.001f, 8192)]
    [InlineData(0.5f, 0.0005f, 8192)]
    [InlineData(0.05f, 0.01f, 8192)]
    [InlineData(0.05f, 0.0005f, 7680)]
    [InlineData(0.05f, 0.0005f, 8193)]
    public async Task Boundary_or_incomplete_evidence_runs_ordinary_asr(float probability, float amplitude, int sampleCount)
    {
        using var fixture = new RecorderVadIntegrationFixture();
        var clientFixture = ProbabilityClient(probability);
        var client = clientFixture.Client();
        await using var recorder = fixture.Create(client);
        try
        {
            await recorder.StartAsync(fixture.Request(new RecorderVadOptions()));
            EmitChunks(fixture.Source, Enumerable.Repeat(amplitude, sampleCount).ToArray());
            await recorder.StopAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);

            Assert.Equal(RecorderCompletionReason.None, recorder.Snapshot.CompletionReason);
            Assert.Equal("ordinary transcript", recorder.Snapshot.FinalText);
            Assert.Equal(1, fixture.Provider.FileCalls);
            Assert.Equal(1, fixture.Saves);
        }
        finally
        {
            clientFixture.Retire();
            await client.ObserveCurrentRetirementAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
        }
    }

    [Fact]
    public async Task Missing_model_at_full_silence_threshold_is_uncertain_and_runs_ordinary_asr()
    {
        using var fixture = new RecorderVadIntegrationFixture();
        await using var recorder = new LiveRecorderCoordinator(
            fixture.Directory, () => fixture.Source, (_, _) => { fixture.Saves++; return Task.CompletedTask; });

        await recorder.StartAsync(fixture.Request(new RecorderVadOptions()));
        EmitChunks(fixture.Source, Enumerable.Repeat(0.0005f, 8192).ToArray());
        await recorder.StopAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);

        Assert.Equal(RecorderVadStatus.Unavailable, recorder.Snapshot.VadStatus);
        Assert.Equal(RecorderCompletionReason.None, recorder.Snapshot.CompletionReason);
        Assert.Equal("ordinary transcript", recorder.Snapshot.FinalText);
        Assert.Equal(1, fixture.Provider.FileCalls);
    }

    [Fact]
    public async Task Protocol_failure_at_full_silence_threshold_is_uncertain_and_runs_ordinary_asr()
    {
        using var fixture = new RecorderVadIntegrationFixture();
        var clientFixture = new ClientFixture();
        clientFixture.Pipe.Stream.Reply = request => Task.FromResult<VadMessage?>(request is VadInferMessage infer
            ? new VadResultMessage(infer.RequestId, infer.SessionId, infer.FrameSequence, infer.SampleOffset + 1, infer.RealSamples, 0.01f)
            : PeerStream.NormalReply(request));
        var client = clientFixture.Client();
        await using var recorder = fixture.Create(client);
        try
        {
            await recorder.StartAsync(fixture.Request(new RecorderVadOptions()));
            EmitChunks(fixture.Source, Enumerable.Repeat(0.0005f, 8192).ToArray());
            await recorder.StopAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);

            Assert.Equal(RecorderVadStatus.Degraded, recorder.Snapshot.VadStatus);
            Assert.Equal(RecorderCompletionReason.None, recorder.Snapshot.CompletionReason);
            Assert.Equal("ordinary transcript", recorder.Snapshot.FinalText);
            Assert.Equal(1, fixture.Provider.FileCalls);
        }
        finally
        {
            clientFixture.Retire();
            await client.ObserveCurrentRetirementAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
        }
    }

    private static ClientFixture ProbabilityClient(float probability)
    {
        var fixture = new ClientFixture();
        fixture.Pipe.Stream.Reply = request => Task.FromResult<VadMessage?>(request is VadInferMessage infer
            ? new VadResultMessage(infer.RequestId, infer.SessionId, infer.FrameSequence, infer.SampleOffset, infer.RealSamples, probability)
            : PeerStream.NormalReply(request));
        return fixture;
    }

    private static void EmitChunks(RecorderSource source, float[] samples)
    {
        for (var offset = 0; offset < samples.Length; offset += 997)
            source.Emit(samples[offset..Math.Min(samples.Length, offset + 997)]);
    }
}
