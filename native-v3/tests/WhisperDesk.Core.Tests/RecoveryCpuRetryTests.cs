using Microsoft.Data.Sqlite;
using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

[Collection("RecoverySerial")]
public sealed class RecoveryCpuRetryTests
{
    [Fact]
    public async Task CpuRetryUsesSameRecordingAndVocabularyWithoutStartingMicrophone()
    {
        await using var fixture = await CoordinatorRecoveryFixture.CreateAsync(nativeGpu: true);
        var created = new DateTimeOffset(2025, 3, 4, 5, 6, 7, TimeSpan.Zero);
        var selection = await fixture.SeedPendingAsync(created);
        Assert.True(Assert.Single((await fixture.Service.ListAsync()).Items).CanRetryOnCpu);
        var originalConfiguration = fixture.Configuration;
        RecoveryProviderIdentity? originalIdentity = null;
        var provider = new RecoveryProvider { Text = "code x recovered" };
        await using var recorder = fixture.CreateCoordinator();
        await recorder.RecoverAsync(selection, (expected, _) =>
        {
            originalIdentity = expected;
            Assert.True(RecoveryRetryPolicy.TryPinConfiguration(expected, fixture.Configuration, RecoveryRetryChoice.Cpu, out var pinned));
            Assert.Equal(-1, pinned!.RequestedDevice);
            Assert.Equal(originalConfiguration with { RequestedDevice = -1 }, pinned);
            return Task.FromResult(new ResolvedRecoveryProvider(pinned, provider));
        }, RecoveryRetryChoice.Cpu);
        Assert.Equal(0, originalIdentity!.RequestedDevice);
        Assert.Same(originalConfiguration, fixture.Configuration);
        Assert.Equal(0, fixture.Configuration.RequestedDevice);
        Assert.Equal(0, fixture.SourceStarts);
        Assert.Equal(1, provider.Calls);
        var transcript = Assert.Single(await fixture.Store.ListTranscriptsAsync());
        Assert.Equal(selection.RecordingId.ToString("D"), transcript.Id);
        Assert.Equal(created, transcript.CreatedUtc);
        Assert.Equal("Codex recovered", transcript.Text);
        Assert.True(recorder.Snapshot.HistorySaved);
        Assert.False(File.Exists(fixture.LastCapturePath));
        Assert.Empty((await fixture.Service.ListAsync()).Items);
    }

    [Theory]
    [InlineData(RecoveryRetryChoice.Original, -1)]
    [InlineData(RecoveryRetryChoice.Cpu, 0)]
    [InlineData(RecoveryRetryChoice.Cpu, 1)]
    public async Task DeviceExceptionRequiresExplicitCpuChoiceAndActuallyResolvedCpu(RecoveryRetryChoice choice, int resolvedDevice)
    {
        await using var fixture = await CoordinatorRecoveryFixture.CreateAsync(nativeGpu: true);
        var selection = await fixture.SeedPendingAsync();
        var provider = new RecoveryProvider();
        await using var recorder = fixture.CreateCoordinator();
        await recorder.RecoverAsync(selection, (_, _) => Task.FromResult(new ResolvedRecoveryProvider(
            fixture.Configuration with { RequestedDevice = resolvedDevice }, provider)), choice);
        Assert.Equal(0, provider.Calls);
        Assert.Equal(0, fixture.SourceStarts);
        Assert.Equal(RecoveryResultCode.ConfigurationMismatch, recorder.Snapshot.Recovery!.ResultCode);
        Assert.True(File.Exists(fixture.LastCapturePath));
        Assert.Empty(await fixture.Store.ListTranscriptsAsync());
    }

    [Fact]
    public async Task FailedCpuAttemptKeepsOriginalDescriptorAndRestartOriginalRetryStillRequiresGpu()
    {
        await using var fixture = await CoordinatorRecoveryFixture.CreateAsync(nativeGpu: true);
        var selection = await fixture.SeedPendingAsync();
        var failed = new RecoveryProvider { Fail = true };
        await using (var recorder = fixture.CreateCoordinator())
        {
            await recorder.RecoverAsync(selection, (_, _) => Task.FromResult(new ResolvedRecoveryProvider(
                fixture.Configuration with { RequestedDevice = -1 }, failed)), RecoveryRetryChoice.Cpu);
            Assert.True(recorder.Snapshot.CanRetry);
            Assert.True(File.Exists(fixture.LastCapturePath));
            Assert.Empty(await fixture.Store.ListTranscriptsAsync());
        }
        var pending = Assert.Single((await fixture.Service.ListAsync()).Items);
        Assert.True(pending.CanRetryOnCpu);
        var opened = await fixture.Service.OpenSelectedAsync(pending.Selection!);
        await using (var session = opened.Session!)
        {
            Assert.Equal(0, session.Descriptor!.Provider.RequestedDevice);
            Assert.Equal(selection.RecordingId, session.Descriptor.RecordingId);
        }
        var provider = new RecoveryProvider();
        await using var restarted = fixture.CreateCoordinator();
        await restarted.RecoverAsync(pending.Selection!, (_, _) => Task.FromResult(new ResolvedRecoveryProvider(
            fixture.Configuration with { RequestedDevice = -1 }, provider)));
        Assert.Equal(0, provider.Calls);
        await restarted.RecoverAsync(pending.Selection!, (_, _) => Task.FromResult(new ResolvedRecoveryProvider(fixture.Configuration, provider)));
        Assert.Equal(1, provider.Calls);
        Assert.Single(await fixture.Store.ListTranscriptsAsync());
        Assert.Equal(0, fixture.SourceStarts);
    }

    [Fact]
    public async Task CancelledCpuAttemptPreservesAudioAndDoesNotCommitLateResult()
    {
        await using var fixture = await CoordinatorRecoveryFixture.CreateAsync(nativeGpu: true);
        var selection = await fixture.SeedPendingAsync();
        var provider = new RecoveryProvider { Block = true, IgnoreCancellation = true };
        using var cancellation = new CancellationTokenSource();
        await using var recorder = fixture.CreateCoordinator();
        var action = recorder.RecoverAsync(selection, (_, _) => Task.FromResult(new ResolvedRecoveryProvider(
            fixture.Configuration with { RequestedDevice = -1 }, provider)), RecoveryRetryChoice.Cpu, cancellation.Token);
        await provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        provider.Release.TrySetResult();
        await action.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(await fixture.Store.ListTranscriptsAsync());
        Assert.True(File.Exists(fixture.LastCapturePath));
        Assert.True(Assert.Single((await fixture.Service.ListAsync()).Items).CanRetryOnCpu);
        Assert.Equal(0, fixture.SourceStarts);
    }

    [Fact]
    public async Task IneligibleOriginalDescriptorRefusesCpuBeforeResolver()
    {
        await using var fixture = await CoordinatorRecoveryFixture.CreateAsync();
        var selection = await fixture.SeedPendingAsync();
        Assert.False(Assert.Single((await fixture.Service.ListAsync()).Items).CanRetryOnCpu);
        await using var recorder = fixture.CreateCoordinator();
        var calls = 0;
        await recorder.RecoverAsync(selection, (_, _) => { calls++; throw new InvalidOperationException(); }, RecoveryRetryChoice.Cpu);
        Assert.Equal(0, calls);
        Assert.True(File.Exists(fixture.LastCapturePath));
    }

    [Fact]
    public async Task SavedOrMalformedRowsNeverAdvertiseCpuRetry()
    {
        await using var fixture = await CoordinatorRecoveryFixture.CreateAsync(nativeGpu: true);
        var saved = await fixture.SeedSavedCleanupPendingAsync();
        var pending = await fixture.SeedPendingAsync();
        Assert.False((await fixture.Service.ListAsync()).Items.Single(x => x.Selection?.RecordingId == saved.RecordingId).CanRetryOnCpu);
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = fixture.Paths.Database, Pooling = false }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA ignore_check_constraints=ON; UPDATE pending_recordings SET model_sha256='invalid' WHERE recording_id=$id";
        command.Parameters.AddWithValue("$id", pending.RecordingId.ToString("D"));
        await command.ExecuteNonQueryAsync();
        var rows = (await fixture.Service.ListAsync()).Items;
        Assert.All(rows, row => Assert.False(row.CanRetryOnCpu));
        Assert.Contains(rows, row => !row.IsAvailable);
    }

    [Fact]
    public async Task PinningRejectsOtherIdentityChangesAndCloudProvider()
    {
        await using var fixture = await CoordinatorRecoveryFixture.CreateAsync(nativeGpu: true);
        var config = fixture.Configuration;
        var expected = RecoveryProviderIdentity.Create("NemoNative", "recovery-provider", config.Hash, 1, 0);
        foreach (var wrong in new[] { config with { Hash = new string('b', 64) }, config with { ExpectedBytes = 2 },
            config with { Kind = "Nemo", Runtime = config.NativeHost }, config with { RuntimeSelection = "unknown" },
            config with { RequestedDevice = -2 } })
            Assert.False(RecoveryRetryPolicy.TryPinConfiguration(expected, wrong, RecoveryRetryChoice.Cpu, out _));
        Assert.True(RecoveryRetryPolicy.TryPinConfiguration(expected, config, RecoveryRetryChoice.Cpu, out var pinned));
        Assert.False(RecoveryRetryPolicy.MatchesResolved(expected, new(pinned!, new RecoveryProvider("different")), RecoveryRetryChoice.Cpu));
        Assert.False(RecoveryRetryPolicy.MatchesResolved(expected, new(pinned!, new RecoveryProvider(destination: ProviderDestination.Cloud)), RecoveryRetryChoice.Cpu));
        Assert.False(RecoveryRetryPolicy.TryPinConfiguration(expected, config, (RecoveryRetryChoice)999, out _));
    }
}
