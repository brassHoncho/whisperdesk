using WhisperDesk.Core;
using WhisperDesk.Vad.Protocol;

namespace WhisperDesk.VadClient.Tests;

public sealed class RecorderVadIntegrationFailureTests
{
    [Fact]
    public async Task Healthy_source_teardown_control_publishes_no_speech()
    {
        using var fixture = new RecorderVadIntegrationFixture();
        var clientFixture = NoSpeechClient();
        var client = clientFixture.Client();
        var retainedSpool = new RetainedSpool(fixture.Directory);
        await using var recorder = fixture.Create(client, retainedSpool.CreateAsync);
        try
        {
            await recorder.StartAsync(fixture.Request(new RecorderVadOptions()));
            fixture.Source.Emit(Enumerable.Repeat(0.0005f, 8192).ToArray());
            await RecorderVadIntegrationFixture.WaitUntilAsync(() => retainedSpool.Instance?.CommittedSamples == 8192);
            await recorder.StopAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);

            Assert.Equal(SessionState.Completed, recorder.Snapshot.State);
            Assert.Equal(RecorderCompletionReason.NoSpeech, recorder.Snapshot.CompletionReason);
            var capture = Assert.IsType<CaptureResult>(recorder.Snapshot.Capture);
            await AssertFullFixtureWavAsync(capture, expectCompleteOutcome: true);
            Assert.True(recorder.Snapshot.CanRetry);
            Assert.Null(recorder.Snapshot.FinalText);
            Assert.Equal(0, fixture.Provider.FileCalls);
            Assert.Equal(0, fixture.Saves);
        }
        finally
        {
            clientFixture.Retire();
            await client.ObserveCurrentRetirementAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
        }
    }

    [Fact]
    public async Task Source_start_failure_resolves_start_and_observes_published_worker()
    {
        using var fixture = new RecorderVadIntegrationFixture();
        fixture.Source.FailStart = true;
        var clientFixture = new ClientFixture();
        var client = clientFixture.Client();
        await using var recorder = fixture.Create(client);
        try
        {
            await recorder.StartAsync(fixture.Request(new RecorderVadOptions()))
                .WaitAsync(RecorderVadIntegrationFixture.Limit);
            await recorder.Completion.WaitAsync(RecorderVadIntegrationFixture.Limit);

            Assert.Equal(SessionState.Idle, recorder.Snapshot.State);
            Assert.Equal(1, fixture.Source.Starts);
            Assert.True(fixture.Source.Stops >= 1);
            Assert.True(fixture.Source.Disposes >= 1);
            Assert.Null(recorder.Snapshot.Capture);
            Assert.False(recorder.Snapshot.CanRetry);
            Assert.Equal(0, fixture.Provider.FileCalls);
        }
        finally
        {
            clientFixture.Retire();
            await client.ObserveCurrentRetirementAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
        }
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("dispose")]
    [InlineData("fault-on-dispose")]
    public async Task Source_teardown_failure_cannot_publish_no_speech_or_final(string mode)
    {
        using var fixture = new RecorderVadIntegrationFixture();
        fixture.Source.FailStop = mode == "stop";
        fixture.Source.FailDispose = mode == "dispose";
        fixture.Source.FaultOnDispose = mode == "fault-on-dispose";
        var clientFixture = NoSpeechClient();
        var client = clientFixture.Client();
        var retainedSpool = new RetainedSpool(fixture.Directory);
        await using var recorder = fixture.Create(client, retainedSpool.CreateAsync);
        try
        {
            await recorder.StartAsync(fixture.Request(new RecorderVadOptions()));
            fixture.Source.Emit(Enumerable.Repeat(0.0005f, 8192).ToArray());
            await RecorderVadIntegrationFixture.WaitUntilAsync(() => retainedSpool.Instance?.CommittedSamples == 8192);
            await recorder.StopAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);

            Assert.Equal(SessionState.Error, recorder.Snapshot.State);
            Assert.Equal(RecorderCompletionReason.None, recorder.Snapshot.CompletionReason);
            var capture = Assert.IsType<CaptureResult>(recorder.Snapshot.Capture);
            await AssertFullFixtureWavAsync(capture, expectCompleteOutcome: false);
            Assert.True(recorder.Snapshot.CanRetry);
            Assert.Null(recorder.Snapshot.FinalText);
            Assert.Equal(0, fixture.Provider.FileCalls);
            Assert.Equal(0, fixture.Saves);
        }
        finally
        {
            clientFixture.Retire();
            await client.ObserveCurrentRetirementAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
        }
    }

    [Fact]
    public async Task Spool_write_failure_stops_source_and_observes_worker_without_silence_classification()
    {
        using var fixture = new RecorderVadIntegrationFixture();
        var hooks = new CaptureSpoolTestHooks(BeforeDataWriteAsync: (_, _) => throw new IOException("private spool failure"));
        var clientFixture = new ClientFixture();
        var client = clientFixture.Client();
        await using var recorder = fixture.Create(client,
            (id, token) => CaptureSpool.CreateForTestingAsync(id, fixture.Directory, hooks: hooks, cancellationToken: token));
        try
        {
            await recorder.StartAsync(fixture.Request(new RecorderVadOptions()));
            fixture.Source.Emit([0.0005f]);
            await recorder.Completion.WaitAsync(RecorderVadIntegrationFixture.Limit);

            Assert.Equal(SessionState.Error, recorder.Snapshot.State);
            Assert.Equal(RecorderCompletionReason.None, recorder.Snapshot.CompletionReason);
            Assert.True(fixture.Source.Stops >= 1);
            Assert.True(fixture.Source.Disposes >= 1);
        }
        finally
        {
            clientFixture.Retire();
            await client.ObserveCurrentRetirementAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
        }
    }

    private static ClientFixture NoSpeechClient()
    {
        var fixture = new ClientFixture();
        fixture.Pipe.Stream.Reply = request => Task.FromResult<VadMessage?>(request is VadInferMessage infer
            ? new VadResultMessage(
                infer.RequestId,
                infer.SessionId,
                infer.FrameSequence,
                infer.SampleOffset,
                infer.RealSamples,
                0.05f)
            : PeerStream.NormalReply(request));
        return fixture;
    }

    private static async Task AssertFullFixtureWavAsync(CaptureResult capture, bool expectCompleteOutcome)
    {
        Assert.Equal(8192, capture.AcceptedSamples);
        Assert.Equal(8192, capture.CommittedSamples);
        Assert.True(capture.IsReadableWav);
        Assert.True(File.Exists(capture.Artifact.Path));
        if (expectCompleteOutcome) Assert.Equal(CaptureOutcome.Complete, capture.Outcome);
        else Assert.NotEqual(CaptureOutcome.Complete, capture.Outcome);

        var bytes = await File.ReadAllBytesAsync(capture.Artifact.Path);
        Assert.Equal(16428, bytes.Length);
        byte[] expectedHeader =
        [
            0x52, 0x49, 0x46, 0x46, 0x24, 0x40, 0x00, 0x00,
            0x57, 0x41, 0x56, 0x45, 0x66, 0x6d, 0x74, 0x20,
            0x10, 0x00, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00,
            0x80, 0x3e, 0x00, 0x00, 0x00, 0x7d, 0x00, 0x00,
            0x02, 0x00, 0x10, 0x00, 0x64, 0x61, 0x74, 0x61,
            0x00, 0x40, 0x00, 0x00
        ];
        Assert.Equal(expectedHeader, bytes[..44]);

        var expectedPcm = new byte[16384];
        for (var offset = 0; offset < expectedPcm.Length; offset += 2) expectedPcm[offset] = 0x10;
        Assert.Equal(expectedPcm, bytes[44..]);
    }

    private sealed class RetainedSpool(string directory)
    {
        internal CaptureSpool? Instance { get; private set; }

        internal async Task<CaptureSpool> CreateAsync(Guid id, CancellationToken token)
        {
            var spool = await CaptureSpool.CreateAsync(id, directory, cancellationToken: token);
            Instance = spool;
            return spool;
        }
    }
}
