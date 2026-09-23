using WhisperDesk.Core;
using WhisperDesk.Vad.Protocol;

namespace WhisperDesk.VadClient.Tests;

public sealed class RecorderVadIntegrationDegradationTests
{
    [Fact]
    public async Task Model_lag_degrades_analysis_while_canonical_capture_continues()
    {
        using var fixture = new RecorderVadIntegrationFixture();
        var clientFixture = new ClientFixture();
        var release = Signals.New();
        var first = 0;
        clientFixture.Pipe.Stream.Reply = async request =>
        {
            if (request is not VadInferMessage infer) return PeerStream.NormalReply(request);
            if (Interlocked.Increment(ref first) == 1) await release.Task;
            return new VadResultMessage(infer.RequestId, infer.SessionId, infer.FrameSequence, infer.SampleOffset, infer.RealSamples, 0.05f);
        };
        var client = clientFixture.Client();
        await using var recorder = fixture.Create(client);
        try
        {
            await recorder.StartAsync(fixture.Request(new RecorderVadOptions(autoStop: true), RecordingOrigin.Toggle));
            fixture.Source.Emit(new float[512]);
            await clientFixture.Pipe.Stream.InferSeen.Task.WaitAsync(RecorderVadIntegrationFixture.Limit);
            for (var index = 1; index < 19; index++) { fixture.Source.Emit(new float[512]); await Task.Yield(); }
            release.TrySetResult();
            await RecorderVadIntegrationFixture.WaitUntilAsync(() => recorder.Snapshot.VadStatus == RecorderVadStatus.Degraded);

            Assert.Equal(9728, recorder.Snapshot.AcceptedSamples);
            Assert.Equal(SessionState.Recording, recorder.Snapshot.State);
            await recorder.StopAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
            Assert.Equal("ordinary transcript", recorder.Snapshot.FinalText);
            Assert.Equal(1, fixture.Provider.FileCalls);
        }
        finally
        {
            release.TrySetResult();
            clientFixture.Retire();
            await client.ObserveCurrentRetirementAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
        }
    }

    [Fact]
    public async Task Analysis_queue_exhaustion_degrades_before_inference_returns_but_spool_keeps_accepting()
    {
        using var fixture = new RecorderVadIntegrationFixture();
        var clientFixture = new ClientFixture();
        var release = Signals.New();
        clientFixture.Pipe.Stream.Reply = async request =>
        {
            if (request is VadInferMessage) await release.Task;
            return PeerStream.NormalReply(request);
        };
        var client = clientFixture.Client();
        await using var recorder = fixture.Create(client);
        try
        {
            await recorder.StartAsync(fixture.Request(new RecorderVadOptions()));
            fixture.Source.Emit(new float[1280]);
            await clientFixture.Pipe.Stream.InferSeen.Task.WaitAsync(RecorderVadIntegrationFixture.Limit);
            for (var index = 1; index < 34; index++) { fixture.Source.Emit(new float[1280]); await Task.Delay(1); }

            Assert.Equal(RecorderVadStatus.Degraded, recorder.Snapshot.VadStatus);
            Assert.Equal(43520, recorder.Snapshot.AcceptedSamples);
            Assert.Equal(SessionState.Recording, recorder.Snapshot.State);

            release.TrySetResult();
            await recorder.StopAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
            Assert.Equal(SessionState.Completed, recorder.Snapshot.State);
            Assert.Equal(1, fixture.Provider.FileCalls);
        }
        finally
        {
            release.TrySetResult();
            clientFixture.Retire();
            await client.ObserveCurrentRetirementAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
        }
    }
}
