using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class RecorderOwnershipTests
{
    [Fact]
    public void RecorderSettingsRoundTripLogicalSelectionWithoutEffectivePaths()
    {
        var logical = new RecorderConfiguration("NemoNative", "", "model", new string('a', 64), "", "", 42, -1,
            RuntimeSetupPolicy.BuiltinSelection);
        var settings = logical.Settings();
        var roundTrip = RecorderConfiguration.FromSettings(settings.ToDictionary(static pair => pair.Key, static pair => (string?)pair.Value));
        Assert.Equal(logical, roundTrip);
        Assert.Equal(RuntimeSetupPolicy.BuiltinSelection, settings[RuntimeSetupPolicy.SelectionKey]);
        Assert.Equal("", settings["native_host"]);
        Assert.DoesNotContain("manifest_sha256", settings);
    }

    [Fact]
    public async Task CacheRejectsUnresolvedBuiltinBeforeFactoryOrReuseAndDisposesChangedResolvedIdentity()
    {
        var calls = 0;
        await using var cache = new RecorderProviderCache(_ => { calls++; return new CachedProvider(); });
        var unresolved = new RecorderConfiguration("NemoNative", "", "model", new string('a', 64), "", "", 42, -1,
            RuntimeSetupPolicy.BuiltinSelection);
        await Assert.ThrowsAsync<InvalidOperationException>(() => cache.GetAsync(unresolved, true));
        Assert.Equal(0, calls);
    }

    [Fact]
    public void UnknownOrConflictingBuiltinSelectionRefusesBeforeFileValidation()
    {
        var unknown = new RecorderConfiguration("NemoNative", "", "absent-model", "bad", RuntimeSelection: "future");
        Assert.NotNull(unknown.Validate());
        var conflict = unknown with { RuntimeSelection = RuntimeSetupPolicy.BuiltinSelection, NativeHost = "custom" };
        Assert.NotNull(conflict.Validate());
        Assert.Contains("runtime selection", unknown.Validate()!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CacheReusesAndReplacesOnlyIdleAndDisposesOnce()
    {
        var instances = new List<CachedProvider>();
        var cache = new RecorderProviderCache(_ => { var value = new CachedProvider(); instances.Add(value); return value; });
        var config = new RecorderConfiguration("NemoNative", "cli", "model", "hash");
        var first = await cache.GetAsync(config, true);
        Assert.Same(first, await cache.GetAsync(config, true));
        await Assert.ThrowsAsync<InvalidOperationException>(() => cache.GetAsync(config with { NativeRuntime = "other" }, false));
        Assert.Equal(0, instances[0].Disposals);
        var second = await cache.GetAsync(config with { NativeRuntime = "other" }, true);
        Assert.NotSame(first, second); Assert.Equal(1, instances[0].Disposals);
        await cache.DisposeAsync(); await cache.DisposeAsync(); Assert.Equal(1, instances[1].Disposals);
    }

    [Theory]
    [InlineData("Nemo")]
    [InlineData("WhisperCpp")]
    public void CliSettingsRoundtripUnchanged(string kind)
    {
        var configuration = new RecorderConfiguration(kind, "cli", "model", new string('a', 64));
        var settings = configuration.Settings("mic").ToDictionary(x => x.Key, x => (string?)x.Value);
        Assert.Equal(configuration, RecorderConfiguration.FromSettings(settings));
        Assert.Equal("cli", settings["runtime"]); Assert.Equal(kind, settings["provider"]);
    }

    [Fact]
    public void NativeActivationPreservesExplicitRuntimeAndAddsPinnedSize()
    {
        var config = new RecorderConfiguration("NemoNative", "cli", "old", "old", "host", "native", 5, 2);
        var result = ModelSetupPolicy.BuildActivationSettings("cli", "model", ModelCatalog.NemotronEnglish06BQ8Preview, "mic", config);
        Assert.Equal("NemoNative", result["provider"]); Assert.Equal("native", result["native_runtime"]);
        Assert.Equal("2", result["requested_device"]);
        Assert.Equal(ModelCatalog.NemotronEnglish06BQ8Preview.ExpectedSize.ToString(), result["model_bytes"]);
        Assert.False(ModelSetupPolicy.CanChangeModel(new(SessionState.Starting, false, false, true, false)));
    }

    [Fact]
    public async Task TerminalRejectsLateAdmissionAndDrainsExactlyOnce()
    {
        var lifetime = new TerminalOperations();
        using var admitted = lifetime.Enter();
        var close = lifetime.CloseAsync();
        Assert.True(lifetime.IsClosing); Assert.Null(lifetime.Enter()); Assert.False(close.IsCompleted);
        admitted!.Dispose(); admitted.Dispose(); await close;
        Assert.Same(close, lifetime.CloseAsync());
    }

    [Fact]
    public async Task CleanupRequiresOriginalIdentityAndExclusiveDeleteHandle()
    {
        using var fixture = new LiveRecorderTests.Fixture();
        var spool = await CaptureSpool.CreateAsync(Guid.NewGuid(), fixture.Directory);
        try
        {
            spool.Append(spool.SessionId, new float[] { 0.1f });
            var result = await spool.StopAsync();
            Assert.Equal(ArtifactCleanupResult.Preserved, CaptureArtifactCleanup.Delete(result.Artifact));
            await spool.DisposeAsync();
            Assert.Equal(ArtifactCleanupResult.Preserved, CaptureArtifactCleanup.Delete(result.Artifact with { FileIndex = result.Artifact.FileIndex + 1 }));
            using (var reader = File.Open(result.Artifact.Path, FileMode.Open, FileAccess.Read, FileShare.Read))
                Assert.Equal(ArtifactCleanupResult.Preserved, CaptureArtifactCleanup.Delete(result.Artifact));
            Assert.Equal(ArtifactCleanupResult.Deleted, CaptureArtifactCleanup.Delete(result.Artifact));
            Assert.False(File.Exists(result.Artifact.Path));
        }
        finally { await spool.DisposeAsync(); }
    }

    [Fact]
    public async Task CleanupPreservesReplacementAtOldPath()
    {
        using var fixture = new LiveRecorderTests.Fixture();
        CaptureArtifact artifact;
        await using (var spool = await CaptureSpool.CreateAsync(Guid.NewGuid(), fixture.Directory))
        { spool.Append(spool.SessionId, new float[] { 0.1f }); artifact = (await spool.StopAsync()).Artifact; }
        File.Move(artifact.Path, artifact.Path + ".original");
        await File.WriteAllTextAsync(artifact.Path, "synthetic replacement");
        Assert.Equal(ArtifactCleanupResult.Preserved, CaptureArtifactCleanup.Delete(artifact));
        Assert.Equal("synthetic replacement", await File.ReadAllTextAsync(artifact.Path));
    }

    [Fact]
    public async Task CleanupPreservesHardLinkedArtifact()
    {
        using var fixture = new LiveRecorderTests.Fixture();
        CaptureArtifact artifact;
        await using (var spool = await CaptureSpool.CreateAsync(Guid.NewGuid(), fixture.Directory))
        { spool.Append(spool.SessionId, new float[] { 0.1f }); artifact = (await spool.StopAsync()).Artifact; }
        Assert.True(CreateHardLink(Path.Combine(fixture.Directory, "alias.wav"), artifact.Path, IntPtr.Zero));
        Assert.Equal(ArtifactCleanupResult.Preserved, CaptureArtifactCleanup.Delete(artifact));
        Assert.True(File.Exists(artifact.Path));
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string name, string existing, IntPtr security);

    private sealed class CachedProvider : ITranscriptionProvider, IAsyncDisposable
    {
        internal int Disposals;
        public ProviderCapabilities Capabilities => new("cache", "cache", ProviderDestination.Local, true, false, new HashSet<string> { "en" });
        public Task<TranscriptionResult> TranscribeAsync(TranscriptionRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask DisposeAsync() { Disposals++; return ValueTask.CompletedTask; }
    }
}
