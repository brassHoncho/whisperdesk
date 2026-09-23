using WhisperDesk.Core;
using System.Runtime.Versioning;
using Microsoft.Data.Sqlite;

namespace WhisperDesk.VadClient.Tests;

[SupportedOSPlatform("windows")]
public sealed class NativeRecorderCompositionTests
{
    [Fact]
    public async Task Current_application_factory_and_state_reads_are_inert_until_enabled_capture()
    {
        using var fixture = new RecorderVadIntegrationFixture();
        var sourceCreations = 0;
        var composition = NativeRecorderComposition.CreateCurrentApplication(
            fixture.Directory,
            () => { sourceCreations++; return fixture.Source; },
            (_, _) => Task.CompletedTask);

        Assert.Same(composition.Coordinator, composition.Coordinator);
        Assert.Equal(NativeVadAvailabilityState.NotPrepared, composition.VadAvailability.State);
        Assert.Equal(0, sourceCreations);
        Assert.False(composition.ShutdownCompletion.IsCompleted);

        await composition.DisposeAsync();

        Assert.Equal(NativeVadAvailabilityState.Closed, composition.VadAvailability.State);
        Assert.Equal(NativeRecorderShutdownState.Closed, (await composition.ShutdownCompletion).State);
        Assert.Equal(0, sourceCreations);
    }

    [Fact]
    public async Task Disabled_capture_never_acquires_vad_and_remains_operational()
    {
        using var fixture = new RecorderVadIntegrationFixture();
        var preparations = 0;
        await using var composition = NativeRecorderComposition.CreateForTests(
            fixture.Directory,
            () => fixture.Source,
            (_, _) => Task.CompletedTask,
            _ =>
            {
                preparations++;
                return Task.FromResult(NativeRecorderPreparation.Unavailable);
            });

        await composition.Coordinator.StartAsync(fixture.Request(RecorderVadOptions.Disabled));
        fixture.Source.Emit(new float[512]);
        await composition.Coordinator.StopAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);

        Assert.Equal(0, preparations);
        Assert.Equal(RecorderVadStatus.Disabled, composition.Coordinator.Snapshot.VadStatus);
        Assert.Equal("ordinary transcript", composition.Coordinator.Snapshot.FinalText);
        Assert.Equal(NativeVadAvailabilityState.NotPrepared, composition.VadAvailability.State);
    }

    [Fact]
    public async Task Later_enabled_capture_retries_released_unavailable_preparation_and_keeps_manual_fallback()
    {
        using var fixture = new RecorderVadIntegrationFixture();
        var preparations = 0;
        await using var composition = NativeRecorderComposition.CreateForTests(
            fixture.Directory,
            () => fixture.Source,
            (_, _) => Task.CompletedTask,
            _ =>
            {
                preparations++;
                return Task.FromResult(NativeRecorderPreparation.Unavailable);
            });

        await composition.Coordinator.StartAsync(fixture.Request(new RecorderVadOptions()));
        fixture.Source.Emit(new float[512]);
        await composition.Coordinator.StopAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);

        Assert.Equal(1, preparations);
        Assert.Equal(RecorderVadStatus.Unavailable, composition.Coordinator.Snapshot.VadStatus);
        Assert.Equal("ordinary transcript", composition.Coordinator.Snapshot.FinalText);
        Assert.Equal(NativeVadAvailabilityState.Unavailable, composition.VadAvailability.State);
        Assert.Equal(1, preparations);

        await composition.Coordinator.StartAsync(fixture.Request(new RecorderVadOptions()));
        fixture.Source.Emit(new float[512]);
        await composition.Coordinator.StopAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);

        Assert.Equal(2, preparations);
        Assert.Equal(RecorderVadStatus.Unavailable, composition.Coordinator.Snapshot.VadStatus);
    }

    [Fact]
    public async Task Denied_preparation_is_sanitized_to_unavailable_manual_fallback()
    {
        using var fixture = new RecorderVadIntegrationFixture();
        await using var composition = NativeRecorderComposition.CreateForTests(
            fixture.Directory,
            () => fixture.Source,
            (_, _) => Task.CompletedTask,
            _ => throw new UnauthorizedAccessException("synthetic denied preparation"));

        await composition.Coordinator.StartAsync(fixture.Request(new RecorderVadOptions()));
        fixture.Source.Emit(new float[512]);
        await composition.Coordinator.StopAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);

        Assert.Equal(SessionState.Completed, composition.Coordinator.Snapshot.State);
        Assert.Equal(RecorderVadStatus.Unavailable, composition.Coordinator.Snapshot.VadStatus);
        Assert.Equal("ordinary transcript", composition.Coordinator.Snapshot.FinalText);
        Assert.Equal(NativeVadAvailabilityState.Unavailable, composition.VadAvailability.State);
    }

    [Fact]
    public void Default_build_omits_engineering_preview_factory()
    {
        Assert.DoesNotContain(
            typeof(NativeRecorderComposition).GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static),
            method => method.Name == "CreateEngineeringPreviewCurrentApplication");
    }

    [Fact]
    public async Task Retained_audio_retry_does_not_reacquire_vad()
    {
        using var fixture = new RecorderVadIntegrationFixture();
        var preparations = 0;
        var provider = new FailsOnceProvider();
        await using var composition = NativeRecorderComposition.CreateForTests(
            fixture.Directory,
            () => fixture.Source,
            (_, _) => Task.CompletedTask,
            _ =>
            {
                preparations++;
                return Task.FromResult(NativeRecorderPreparation.Unavailable);
            });
        var request = new RecorderRequest(
            new("NemoNative", "cli", "model", new string('a', 64), "host", "runtime", 123, -1),
            "selected-mic", "general", [], provider, vadOptions: new RecorderVadOptions());

        await composition.Coordinator.StartAsync(request);
        fixture.Source.Emit(new float[512]);
        await composition.Coordinator.StopAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
        Assert.True(composition.Coordinator.Snapshot.CanRetry);

        await composition.Coordinator.RetryAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);

        Assert.Equal(1, preparations);
        Assert.Equal(2, provider.Calls);
        Assert.Equal("retry transcript", composition.Coordinator.Snapshot.FinalText);
    }

    [Fact]
    public async Task Recovery_listing_passthrough_is_inert_for_vad()
    {
        using var fixture = new RecorderVadIntegrationFixture();
        var recoveryRoot = Path.Combine(Path.GetTempPath(), "WhisperDeskCompositionRecovery", Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(recoveryRoot);
            var store = new NativeStore(paths);
            await store.InitializeAsync();
            var recovery = new RecoveryService(store, paths);
            var preparations = 0;
            await using var composition = NativeRecorderComposition.CreateForTests(
                fixture.Directory,
                () => fixture.Source,
                (_, _) => Task.CompletedTask,
                _ =>
                {
                    preparations++;
                    return Task.FromResult(NativeRecorderPreparation.Unavailable);
                },
                recovery);

            var listing = await composition.Coordinator.ListRecoveryAsync();

            Assert.Equal(RecoveryResultCode.Success, listing.Code);
            Assert.NotNull(listing.Page);
            Assert.Equal(0, preparations);
            Assert.Equal(NativeVadAvailabilityState.NotPrepared, composition.VadAvailability.State);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(recoveryRoot)) Directory.Delete(recoveryRoot, recursive: true);
        }
    }

    [Fact]
    public async Task Small_accepted_materialization_is_owned_through_client_retirement_and_composition_cleanup()
    {
        using var recorderFixture = new RecorderVadIntegrationFixture();
        using var materializationFixture = new VadMaterializationFixture();
        var clientFixture = new ClientFixture();
        var composition = NativeRecorderComposition.CreateForTests(
            recorderFixture.Directory,
            () => recorderFixture.Source,
            (_, _) => Task.CompletedTask,
            async token => NativeRecorderPreparation.FromMaterialization(
                await VadPrivateMaterializer.PrepareInjectedTestOnlyAsync(
                    materializationFixture.Context(), materializationFixture.Destination, null, token),
                clientFixture));
        try
        {
            await composition.Coordinator.StartAsync(recorderFixture.Request(new RecorderVadOptions()));
            recorderFixture.Source.Emit(new float[512]);
            await composition.Coordinator.StopAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
            clientFixture.Retire();

            await composition.DisposeAsync();

            Assert.Equal(NativeVadAvailabilityState.Closed, composition.VadAvailability.State);
            var area = Path.Combine(materializationFixture.Destination, "vad-materialization");
            Assert.Empty(Directory.EnumerateFileSystemEntries(area));
        }
        finally
        {
            clientFixture.Retire();
            composition.RequestShutdown();
            await composition.ShutdownCompletion.WaitAsync(RecorderVadIntegrationFixture.Limit);
        }
    }

    private sealed class FailsOnceProvider : ITranscriptionProvider
    {
        internal int Calls;
        public ProviderCapabilities Capabilities { get; } = new(
            "composition-retry", "composition-retry", ProviderDestination.Local, true, false, new HashSet<string> { "en" });

        public Task<TranscriptionResult> TranscribeAsync(TranscriptionRequest request, CancellationToken token)
        {
            if (Interlocked.Increment(ref Calls) == 1) throw new IOException("synthetic first-attempt failure");
            return Task.FromResult(new TranscriptionResult(request.SessionId, "retry transcript", "composition-retry", 0));
        }
    }
}
