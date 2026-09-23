using WhisperDesk.Core;
using WhisperDesk.Vad.Protocol;

namespace WhisperDesk.VadClient.Tests;

public sealed class RecordingVadBoundednessTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task All_thirty_two_owned_buffers_include_inflight_and_exhaustion_never_recovers()
    {
        var fixture = new ClientFixture();
        var releaseFirst = Signals.New();
        var secondInfer = Signals.New();
        var active = 0;
        var maximumActive = 0;
        var inferCount = 0;
        fixture.Pipe.Stream.Reply = async request =>
        {
            if (request is VadInferMessage)
            {
                var now = Interlocked.Increment(ref active);
                maximumActive = Math.Max(maximumActive, now);
                var count = Interlocked.Increment(ref inferCount);
                if (count == 1) await releaseFirst.Task;
                if (count == 2) secondInfer.TrySetResult();
                Interlocked.Decrement(ref active);
            }
            return PeerStream.NormalReply(request);
        };
        var worker = new RecordingVadSession(fixture.Client(), Guid.NewGuid(), RecordingOrigin.Button, new RecorderVadOptions());
        worker.Start();
        await worker.Readiness.WaitAsync(Limit);

        Assert.True(worker.TryAppend(0, new float[512]));
        await fixture.Pipe.Stream.InferSeen.Task.WaitAsync(Limit);
        for (var i = 0; i < 31; i++) Assert.True(worker.TryAppend(512 + i * 20L, new float[20]));
        Assert.False(worker.TryAppend(1132, Enumerable.Repeat(1f, 20).ToArray()));
        Assert.True(worker.Snapshot().Degradation.HasFlag(RecordingVadDegradation.QueueExhausted));

        releaseFirst.SetResult();
        await secondInfer.Task.WaitAsync(Limit);
        await WaitUntilAsync(() => worker.Snapshot().AnalyzedSamples >= 1024);
        // Energy admission continues, but the permanently latched model admission never resumes.
        Assert.True(worker.TryAppend(1152, Enumerable.Repeat(1f, 20).ToArray()));
        Assert.Equal(1, maximumActive);

        worker.CompleteInput();
        var evidence = await worker.Completion.WaitAsync(Limit);
        Assert.Equal(1172, evidence.AdmittedSamples);
        Assert.Equal(1132, evidence.AnalyzedSamples);
        Assert.True(evidence.EnergyCoverageComplete);
        Assert.Equal(Math.Sqrt(40d / 1172), evidence.Rms!.Value, 10);
        Assert.False(evidence.ModelCoverageComplete);
        fixture.Retire();
    }

    [Theory]
    [InlineData(8000, false)]
    [InlineData(8001, true)]
    public async Task Lag_is_rechecked_after_inflight_prediction_against_current_admission(int queuedAfterFirst, bool degraded)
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
        AppendChunks(worker, 512, queuedAfterFirst);

        release.SetResult();
        await WaitUntilAsync(() => worker.Snapshot().AnalyzedSamples >= 512);
        Assert.Equal(degraded, worker.Snapshot().Degradation.HasFlag(RecordingVadDegradation.LagExceeded));

        worker.RequestAbort();
        await worker.Completion.WaitAsync(Limit);
        fixture.Retire();
    }

    [Fact]
    public async Task Production_wake_signal_coalesces_repeated_edges_and_rearms_after_consumption()
    {
        var signal = new RecordingVadSession.BoundedWakeSignal();
        for (var i = 0; i < 10000; i++) signal.Signal();

        await signal.WaitAsync(CancellationToken.None).WaitAsync(Limit);
        var secondWait = signal.WaitAsync(CancellationToken.None);
        Assert.False(secondWait.IsCompleted);
        for (var i = 0; i < 10000; i++) signal.Signal();
        await secondWait.WaitAsync(Limit);

        var coalescedTrailingEdge = signal.WaitAsync(CancellationToken.None);
        Assert.True(coalescedTrailingEdge.IsCompletedSuccessfully);
        await coalescedTrailingEdge;

        var thirdWait = signal.WaitAsync(CancellationToken.None);
        Assert.False(thirdWait.IsCompleted);
        signal.Signal();
        await thirdWait.WaitAsync(Limit);
    }

    [Fact]
    public async Task Sustained_small_chunks_drain_a_backlog_then_resume_across_the_idle_boundary()
    {
        var fixture = new ClientFixture();
        var releaseFirst = Signals.New();
        var secondInfer = Signals.New();
        var thirdInfer = Signals.New();
        var inferCount = 0;
        fixture.Pipe.Stream.Reply = async request =>
        {
            if (request is VadInferMessage)
            {
                var count = Interlocked.Increment(ref inferCount);
                if (count == 1) await releaseFirst.Task;
                if (count == 2) secondInfer.TrySetResult();
                if (count == 3) thirdInfer.TrySetResult();
            }
            return PeerStream.NormalReply(request);
        };
        var worker = new RecordingVadSession(fixture.Client(), Guid.NewGuid(), RecordingOrigin.Button, new RecorderVadOptions());
        worker.Start();
        await worker.Readiness.WaitAsync(Limit);

        AppendThirtyTwoSampleChunks(worker, 0, 16);
        await fixture.Pipe.Stream.InferSeen.Task.WaitAsync(Limit);
        AppendThirtyTwoSampleChunks(worker, 512, 16);
        releaseFirst.SetResult();
        await secondInfer.Task.WaitAsync(Limit);
        await WaitUntilAsync(() => worker.Snapshot().AnalyzedSamples == 1024);

        AppendThirtyTwoSampleChunks(worker, 1024, 16);
        await thirdInfer.Task.WaitAsync(Limit);
        worker.CompleteInput();
        var evidence = await worker.Completion.WaitAsync(Limit);

        Assert.Equal(3, inferCount);
        Assert.Equal(1536, evidence.AdmittedSamples);
        Assert.Equal(1536, evidence.AnalyzedSamples);
        Assert.True(evidence.ModelCoverageComplete);
        fixture.Retire();
    }

    private static void AppendChunks(RecordingVadSession worker, long offset, int count)
    {
        while (count > 0)
        {
            var take = Math.Min(1280, count);
            Assert.True(worker.TryAppend(offset, new float[take]));
            offset += take;
            count -= take;
        }
    }

    private static void AppendThirtyTwoSampleChunks(RecordingVadSession worker, long offset, int count)
    {
        for (var i = 0; i < count; i++) Assert.True(worker.TryAppend(offset + i * 32L, new float[32]));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(Limit);
        while (!condition()) await Task.Delay(1, timeout.Token);
    }
}
