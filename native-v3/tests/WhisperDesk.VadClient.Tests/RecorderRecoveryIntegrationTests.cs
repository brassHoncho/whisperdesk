using WhisperDesk.Core;
using WhisperDesk.Vad.Protocol;

namespace WhisperDesk.VadClient.Tests;

public sealed class RecorderRecoveryIntegrationTests
{
    [Fact]
    public async Task DeterministicVadNoSpeechClosesAndRecoversThroughNewStoreAndCoordinator()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskVadRecovery", Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(root);
        var store = new NativeStore(paths);
        await store.InitializeAsync();
        var model = Path.Combine(root, "model.bin");
        var host = Path.Combine(root, "host.exe");
        var runtime = Path.Combine(root, "runtime");
        await File.WriteAllBytesAsync(model, [1, 2, 3]);
        await File.WriteAllBytesAsync(host, [4]);
        Directory.CreateDirectory(runtime);
        var configuration = new RecorderConfiguration(
            "NemoNative", "", model, new string('A', 64), host, runtime, 3, -1);
        var fixture = new RecorderVadIntegrationFixture(paths.Sessions);
        var clientFixture = ProbabilityClient(0.05f);
        var client = clientFixture.Client();
        var service = new RecoveryService(store, paths);
        var vocabulary = new[] { new VocabularyEntry(73, "work", "ordinary", "durable") };
        var request = new RecorderRequest(
            configuration, "selected-mic", "work", vocabulary, fixture.Provider, fixture.Provider,
            new RecorderVadOptions(), RecordingOrigin.Manual);
        var first = new LiveRecorderCoordinator(
            paths.Sessions,
            () => fixture.Source,
            (_, _) => throw new InvalidOperationException("Recovery must replace ordinary save."),
            (id, token) => CaptureSpool.CreateAsync(id, paths.Sessions, cancellationToken: token),
            client,
            service);
        try
        {
            await first.StartAsync(request);
            var samples = Enumerable.Range(0, 8192).Select(i => i % 2 == 0 ? 0.0005f : -0.0005f).ToArray();
            EmitChunks(fixture.Source, samples);
            var recordingId = first.Snapshot.RecordingId;
            var firstAttempt = first.Snapshot.AttemptId;
            await first.StopAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);

            Assert.Equal(RecorderCompletionReason.NoSpeech, first.Snapshot.CompletionReason);
            Assert.Equal(SessionState.Idle, first.Snapshot.State);
            Assert.Null(first.Snapshot.Capture);
            Assert.Null(first.Snapshot.Recovery);
            Assert.False(first.Snapshot.CanRetry);
            Assert.Equal(1, fixture.Source.Starts);
            Assert.Equal(1, fixture.Provider.StreamCalls);
            Assert.Equal(0, fixture.Provider.FileCalls);
            await first.DisposeAsync();

            var reopenedStore = new NativeStore(paths);
            var reopenedService = new RecoveryService(reopenedStore, paths);
            var selected = Assert.IsType<RecoverySelection>(Assert.Single((await reopenedService.ListAsync()).Items).Selection);
            var recoveredProvider = new RecorderProvider { Text = "ordinary recovered" };
            var recoverySourceStarts = 0;
            await using var second = new LiveRecorderCoordinator(
                paths.Sessions,
                () => { recoverySourceStarts++; return new RecorderSource(); },
                (_, _) => throw new InvalidOperationException("Recovery must replace ordinary save."),
                reopenedService);

            await second.RecoverAsync(selected, (_, _) => Task.FromResult(
                new ResolvedRecoveryProvider(configuration, recoveredProvider)));

            Assert.Equal(recordingId, second.Snapshot.RecordingId);
            Assert.NotEqual(firstAttempt, second.Snapshot.AttemptId);
            Assert.Equal("durable recovered", second.Snapshot.FinalText);
            Assert.True(second.Snapshot.HistorySaved);
            Assert.Equal(0, recoverySourceStarts);
            Assert.Equal(0, recoveredProvider.StreamCalls);
            Assert.Equal(1, recoveredProvider.FileCalls);
            Assert.Equal(1, clientFixture.Creates);
            var transcript = Assert.Single(await reopenedStore.ListTranscriptsAsync());
            Assert.Equal(recordingId!.Value.ToString("D"), transcript.Id);
            Assert.Empty((await reopenedService.ListAsync()).Items);
        }
        finally
        {
            await first.DisposeAsync();
            clientFixture.Retire();
            await client.ObserveCurrentRetirementAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
            fixture.Dispose();
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public async Task UncertainCommittedRegistrationIsReconciledBeforeExplicitDiscard()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskVadRecoveryUncertain", Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(root);
        var store = new NativeStore(paths);
        await store.InitializeAsync();
        store.RecoveryHooks = new RecoveryStoreTestHooks
        {
            AfterPendingCommit = () => throw new IOException("private publication failure")
        };
        var fixture = new RecorderVadIntegrationFixture(paths.Sessions);
        var clientFixture = ProbabilityClient(0.05f);
        var client = clientFixture.Client();
        var service = new RecoveryService(store, paths);
        var recorder = new LiveRecorderCoordinator(
            paths.Sessions, () => fixture.Source, (_, _) => throw new InvalidOperationException("ordinary save bypass"),
            (id, token) => CaptureSpool.CreateAsync(id, paths.Sessions, cancellationToken: token), client, service);
        try
        {
            await recorder.StartAsync(VadRequest(fixture.Provider));
            EmitChunks(fixture.Source, Enumerable.Repeat(0.0005f, 8192).ToArray());
            await recorder.StopAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
            var path = Directory.GetFiles(paths.Sessions, "*.wav").Single();
            Assert.Equal(RecoveryResultCode.PersistenceUncertain, recorder.Snapshot.Recovery!.ResultCode);
            Assert.Equal(RecoveryRegistrationKnowledge.OutcomeUnknown, recorder.Snapshot.Recovery.RegistrationKnowledge);
            Assert.True(File.Exists(path));

            store.RecoveryHooks = new();
            await recorder.CancelAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
            Assert.True(recorder.Snapshot.Recovery!.CleanupCompleted);
            Assert.False(File.Exists(path));
            Assert.Empty((await service.ListAsync()).Items);
        }
        finally
        {
            await recorder.DisposeAsync();
            clientFixture.Retire();
            await client.ObserveCurrentRetirementAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
            fixture.Dispose();
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public async Task FailedRegistrationNeverFallsBackToOrdinaryDeleteOnDiscardOrClose()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskVadRecoveryFailed", Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(root);
        var store = new NativeStore(paths);
        await store.InitializeAsync();
        store.RecoveryHooks = new RecoveryStoreTestHooks
        {
            BeforePendingInsertAsync = _ => throw new IOException("private registration failure")
        };
        var fixture = new RecorderVadIntegrationFixture(paths.Sessions);
        var clientFixture = ProbabilityClient(0.05f);
        var client = clientFixture.Client();
        var service = new RecoveryService(store, paths);
        var ordinarySaves = 0;
        var recorder = new LiveRecorderCoordinator(
            paths.Sessions, () => fixture.Source, (_, _) => { ordinarySaves++; return Task.CompletedTask; },
            (id, token) => CaptureSpool.CreateAsync(id, paths.Sessions, cancellationToken: token), client, service);
        string path = "";
        try
        {
            await recorder.StartAsync(VadRequest(fixture.Provider));
            EmitChunks(fixture.Source, Enumerable.Repeat(0.0005f, 8192).ToArray());
            await recorder.StopAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
            path = recorder.Snapshot.Capture!.Artifact.Path;
            Assert.Equal(RecoveryResultCode.PersistenceUncertain, recorder.Snapshot.Recovery!.ResultCode);
            Assert.True(File.Exists(path));
            Assert.Equal(0, ordinarySaves);

            await recorder.CancelAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
            Assert.True(File.Exists(path));
            Assert.Equal(RecoveryResultCode.PersistenceUncertain, recorder.Snapshot.Recovery!.ResultCode);
            await recorder.DisposeAsync();
            Assert.True(File.Exists(path));
            Assert.Equal(0, ordinarySaves);
            Assert.Empty((await service.ListAsync()).Items);
        }
        finally
        {
            await recorder.DisposeAsync();
            clientFixture.Retire();
            await client.ObserveCurrentRetirementAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
            fixture.Dispose();
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public async Task CloseDuringRegistrationWaitsForActualSettlementBeforeReleasingOwnership()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskVadRecoveryClose", Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(root);
        var store = new NativeStore(paths);
        await store.InitializeAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.RecoveryHooks = new RecoveryStoreTestHooks
        {
            BeforePendingInsertAsync = async _ => { entered.TrySetResult(); await release.Task; }
        };
        var fixture = new RecorderVadIntegrationFixture(paths.Sessions);
        var clientFixture = ProbabilityClient(0.05f);
        var client = clientFixture.Client();
        var recorder = new LiveRecorderCoordinator(
            paths.Sessions, () => fixture.Source, (_, _) => Task.CompletedTask,
            (id, token) => CaptureSpool.CreateAsync(id, paths.Sessions, cancellationToken: token), client,
            new RecoveryService(store, paths));
        try
        {
            await recorder.StartAsync(VadRequest(fixture.Provider));
            EmitChunks(fixture.Source, Enumerable.Repeat(0.0005f, 8192).ToArray());
            var stop = recorder.StopAsync();
            await entered.Task.WaitAsync(RecorderVadIntegrationFixture.Limit);
            var path = Directory.GetFiles(paths.Sessions, "*.wav").Single();
            var close = recorder.DisposeAsync().AsTask();
            Assert.False(stop.IsCompleted);
            Assert.False(close.IsCompleted);
            Assert.True(recorder.Snapshot.Busy);
            release.TrySetResult();
            await Task.WhenAll(stop, close).WaitAsync(RecorderVadIntegrationFixture.Limit);
            Assert.True(File.Exists(path));
            Assert.False(recorder.Snapshot.Recovery!.CleanupCompleted);
        }
        finally
        {
            release.TrySetResult();
            await recorder.DisposeAsync();
            clientFixture.Retire();
            await client.ObserveCurrentRetirementAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
            fixture.Dispose();
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public async Task DurableLiveNoSpeechRegistrationParksInInboxAndAllowsRetryWithoutNewVadOrSource()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskVadRecoveryInSession", Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(root);
        var store = new NativeStore(paths);
        var model = Path.Combine(root, "model.bin");
        var host = Path.Combine(root, "host.exe");
        var runtime = Path.Combine(root, "runtime");
        await File.WriteAllBytesAsync(model, [1, 2, 3]);
        await File.WriteAllBytesAsync(host, [4]);
        Directory.CreateDirectory(runtime);
        var configuration = new RecorderConfiguration(
            "NemoNative", "", model, new string('a', 64), host, runtime, 3, -1);
        await store.InitializeAsync();
        var fixture = new RecorderVadIntegrationFixture(paths.Sessions);
        var clientFixture = ProbabilityClient(0.05f);
        var client = clientFixture.Client();
        var recorder = new LiveRecorderCoordinator(
            paths.Sessions, () => fixture.Source, (_, _) => throw new InvalidOperationException("ordinary save bypass"),
            (id, token) => CaptureSpool.CreateAsync(id, paths.Sessions, cancellationToken: token), client,
            new RecoveryService(store, paths));
        try
        {
            await recorder.StartAsync(new RecorderRequest(
                configuration, "selected-mic", "work", [new VocabularyEntry(73, "work", "ordinary", "durable")],
                fixture.Provider, null, new RecorderVadOptions(), RecordingOrigin.Manual));
            EmitChunks(fixture.Source, Enumerable.Repeat(0.0005f, 8192).ToArray());
            var recordingId = recorder.Snapshot.RecordingId;
            var firstAttempt = recorder.Snapshot.AttemptId;
            await recorder.StopAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);

            Assert.False(recorder.Snapshot.Busy);
            Assert.Equal(SessionState.Idle, recorder.Snapshot.State);
            Assert.Null(recorder.Snapshot.Capture);
            Assert.Null(recorder.Snapshot.Recovery);
            Assert.False(recorder.Snapshot.CanRetry);
            var service = new RecoveryService(new NativeStore(paths), paths);
            var selected = Assert.IsType<RecoverySelection>(Assert.Single((await service.ListAsync()).Items).Selection);
            await recorder.RecoverAsync(selected, (_, _) => Task.FromResult(
                new ResolvedRecoveryProvider(configuration, fixture.Provider)));
            Assert.Equal(recordingId, recorder.Snapshot.RecordingId);
            Assert.NotEqual(firstAttempt, recorder.Snapshot.AttemptId);
            Assert.Equal(1, fixture.Source.Starts);
            Assert.Equal(1, clientFixture.Creates);
            Assert.Equal(1, fixture.Provider.FileCalls);
            Assert.True(recorder.Snapshot.HistorySaved);
            Assert.Empty((await new RecoveryService(new NativeStore(paths), paths).ListAsync()).Items);
        }
        finally
        {
            await recorder.DisposeAsync();
            clientFixture.Retire();
            await client.ObserveCurrentRetirementAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
            fixture.Dispose();
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public async Task CompetingRealRecoveryLeaseDeniesLiveRegistrationAndClosePreservesCompleteAudio()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskVadRecoveryLease", Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(root);
        var store = new NativeStore(paths);
        await store.InitializeAsync();
        var service = new RecoveryService(store, paths);
        var competingId = Guid.NewGuid();
        var competingSpool = await CaptureSpool.CreateAsync(competingId, paths.Sessions);
        CaptureResult competingCapture;
        try
        {
            competingSpool.Append(competingId, new byte[] { 1, 0, 2, 0, 3, 0, 4, 0 });
            competingCapture = await competingSpool.StopAsync();
        }
        finally { await competingSpool.DisposeAsync(); }
        var competingProvider = new RecorderProvider();
        await using (var seed = service.CreateLiveOwner(
            competingId,
            new DateTimeOffset(2025, 1, 2, 3, 4, 5, TimeSpan.Zero),
            VadRequest(competingProvider),
            competingCapture))
        {
            Assert.Equal(RecoveryResultCode.Success, (await seed.RegisterCompleteAsync()).Code);
        }
        var selection = Assert.IsType<RecoverySelection>(Assert.Single((await service.ListAsync()).Items).Selection);
        var held = await service.OpenSelectedAsync(selection);
        Assert.Equal(RecoveryResultCode.Success, held.Code);
        var leaseOwner = held.Session!;

        var fixture = new RecorderVadIntegrationFixture(paths.Sessions);
        var clientFixture = ProbabilityClient(0.05f);
        var client = clientFixture.Client();
        var recorder = new LiveRecorderCoordinator(
            paths.Sessions, () => fixture.Source, (_, _) => throw new InvalidOperationException("ordinary save bypass"),
            (id, token) => CaptureSpool.CreateAsync(id, paths.Sessions, cancellationToken: token), client, service);
        string livePath = "";
        try
        {
            await recorder.StartAsync(VadRequest(fixture.Provider));
            EmitChunks(fixture.Source, Enumerable.Repeat(0.0005f, 8192).ToArray());
            await recorder.StopAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
            livePath = recorder.Snapshot.Capture!.Artifact.Path;

            Assert.Equal(RecoveryResultCode.Busy, recorder.Snapshot.Recovery!.ResultCode);
            Assert.Equal(RecoveryRegistrationKnowledge.NotAttempted, recorder.Snapshot.Recovery.RegistrationKnowledge);
            Assert.False(recorder.Snapshot.Recovery.RestartAvailable);
            Assert.True(File.Exists(livePath));

            await recorder.DisposeAsync().AsTask().WaitAsync(RecorderVadIntegrationFixture.Limit);
            Assert.True(File.Exists(livePath));
            Assert.False(recorder.Snapshot.Recovery!.CleanupCompleted);
        }
        finally
        {
            await recorder.DisposeAsync();
            await leaseOwner.DiscardAsync();
            await leaseOwner.DisposeAsync();
            clientFixture.Retire();
            await client.ObserveCurrentRetirementAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
            fixture.Dispose();
            try { Directory.Delete(root, true); } catch { }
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

    private static RecorderRequest VadRequest(RecorderProvider provider) => new(
        new RecorderConfiguration("NemoNative", "", "model", new string('a', 64), "host", "runtime", 3, -1),
        "selected-mic", "work", [new VocabularyEntry(73, "work", "ordinary", "durable")], provider, null,
        new RecorderVadOptions(), RecordingOrigin.Manual);

    private static void EmitChunks(RecorderSource source, float[] samples)
    {
        for (var offset = 0; offset < samples.Length; offset += 997)
            source.Emit(samples[offset..Math.Min(samples.Length, offset + 997)]);
    }
}
