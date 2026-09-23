using Xunit;
using Microsoft.Data.Sqlite;
using WhisperDesk.Core;
using WhisperDesk_App;

namespace WhisperDesk.Windows.Tests;

public sealed class NativeAppSessionTests
{
    [Fact]
    public async Task ConstructionIsInertAndInitializationIsOneStableOperation()
    {
        using var root = new TemporaryRoot();
        var sourceCreations = 0;
        var session = new NativeAppSession(root.Path, false, null, () =>
        {
            sourceCreations++;
            return new InertSource();
        });
        var paths = session.Paths;
        var store = session.Store;
        var recorder = session.Recorder;

        Assert.Equal(0, sourceCreations);
        var first = session.InitializeAsync();
        var second = session.InitializeAsync();
        Assert.Same(first, second);
        await first;
        await session.Store.SetSettingAsync("session-test", "preserved");
        var third = session.InitializeAsync();
        Assert.Same(first, third);
        await third;

        Assert.Same(paths, session.Paths);
        Assert.Same(store, session.Store);
        Assert.Same(recorder, session.Recorder);
        Assert.Equal("preserved", (await session.Store.GetSettingsAsync(["session-test"]))["session-test"]);
        Assert.Equal(0, sourceCreations);
        await session.RetireResourcesAsync();
    }

    [Fact]
    public async Task InitializationLoadsSavedRuntimeIntoResidentStateWithoutSettingsSurface()
    {
        using var root = new TemporaryRoot();
        var paths = new AppPaths(root.Path);
        var seed = new NativeStore(paths);
        await seed.InitializeAsync();
        var saved = new RecorderConfiguration(
            "WhisperCpp",
            "synthetic-cli.exe",
            "synthetic-model.gguf",
            new string('b', 64)).Settings("saved-microphone");
        foreach (var setting in saved)
        {
            await seed.SetSettingAsync(setting.Key, setting.Value);
        }

        var sourceCreations = 0;
        var session = new NativeAppSession(root.Path, false, null, () =>
        {
            sourceCreations++;
            return new InertSource();
        });

        await session.InitializeAsync();

        Assert.Equal("WhisperCpp", session.RecordingState.RuntimeDraft!.Raw["provider"]);
        Assert.Equal("saved-microphone", session.RecordingState.RuntimeDraft.Raw["microphone"]);
        Assert.Equal(0, sourceCreations);
        await session.RetireResourcesAsync();
    }

    [Fact]
    public async Task FailedInitializationIsMemoizedAndNeverReplaced()
    {
        using var root = new TemporaryRoot();
        Directory.CreateDirectory(System.IO.Path.Combine(root.Path, "Data"));
        await File.WriteAllBytesAsync(System.IO.Path.Combine(root.Path, "Data", "native-v3.db"), [1, 2, 3, 4]);
        var sourceCreations = 0;
        var session = new NativeAppSession(root.Path, false, null, () =>
        {
            sourceCreations++;
            return new InertSource();
        });

        var first = session.InitializeAsync();
        await Assert.ThrowsAnyAsync<Exception>(() => first);
        var second = session.InitializeAsync();

        Assert.Same(first, second);
        await Assert.ThrowsAnyAsync<Exception>(() => second);
        Assert.Equal(0, sourceCreations);
        await session.RetireResourcesAsync();
    }

    [Fact]
    public async Task SettingsSurfaceHasExactlyOneClaim()
    {
        using var root = new TemporaryRoot();
        var session = new NativeAppSession(root.Path, false, null, () => new InertSource());
        session.ClaimSettingsSurface();

        Assert.Throws<InvalidOperationException>(session.ClaimSettingsSurface);

        await session.RetireResourcesAsync();
    }

    [Fact]
    public async Task RecorderStopsBeforeOutstandingLifetimeLeaseAllowsRetirement()
    {
        using var root = new TemporaryRoot();
        var sourceCreations = 0;
        var session = new NativeAppSession(root.Path, false, null, () =>
        {
            sourceCreations++;
            return new InertSource();
        });
        await session.InitializeAsync();
        var lease = session.Lifetime.Enter();
        Assert.NotNull(lease);

        var stop = session.StopRecorderAsync();
        Assert.True(session.Lifetime.IsClosing);
        Assert.Null(session.Lifetime.Enter());
        await stop.WaitAsync(TimeSpan.FromSeconds(5));
        var retirement = session.RetireResourcesAsync();
        var duplicate = session.RetireResourcesAsync();
        Assert.Same(retirement, duplicate);
        Assert.False(retirement.IsCompleted);

        lease!.Dispose();
        await retirement.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, sourceCreations);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.InitializeAsync());
        Assert.Throws<InvalidOperationException>(session.ClaimSettingsSurface);
    }

    [Fact]
    public async Task BeginShutdownClosesAdmissionSynchronouslyAndRetirementIsIdempotent()
    {
        using var root = new TemporaryRoot();
        var session = new NativeAppSession(root.Path, false, null, () => new InertSource());
        await session.InitializeAsync();

        var shutdown = session.BeginShutdown();
        Assert.True(session.Lifetime.IsClosing);
        Assert.Null(session.Lifetime.Enter());
        Assert.True(shutdown.IsCompletedSuccessfully);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.InitializeAsync());
        Assert.Throws<InvalidOperationException>(session.ClaimSettingsSurface);
        var first = session.RetireResourcesAsync();
        var second = session.RetireResourcesAsync();
        Assert.Same(first, second);
        await first.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void OrdinaryBuildRejectsEngineeringArgumentsBeforeCreatingDataRoot()
    {
        using var parent = new TemporaryRoot();
        var engineeringRoot = System.IO.Path.Combine(parent.Path, "engineering-data");
        var runtime = System.IO.Path.Combine(parent.Path, "runtime");
        Assert.Throws<InvalidOperationException>(() => new NativeAppSession(engineeringRoot, true, runtime, () => new InertSource()));
        Assert.False(Directory.Exists(engineeringRoot));

        var ordinaryRoot = System.IO.Path.Combine(parent.Path, "ordinary-data");
        Assert.Throws<ArgumentException>(() => new NativeAppSession(ordinaryRoot, false, runtime, () => new InertSource()));
        Assert.False(Directory.Exists(ordinaryRoot));
    }

    private sealed class InertSource : IRecorderSource
    {
        public Task StartAsync(string selectedDevice, CaptureSamples samples, Action fault, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Capture must not start in a session lifecycle test.");
        public Task StopAsync() => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class TemporaryRoot : IDisposable
    {
        internal string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "WhisperDeskNativeAppSessionTests", Guid.NewGuid().ToString("N"));
        internal TemporaryRoot() => Directory.CreateDirectory(Path);
        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true);
        }
    }
}
