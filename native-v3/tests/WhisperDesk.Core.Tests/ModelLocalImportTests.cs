using System.Net;
using System.Security.Cryptography;
using System.Text;
using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class ExistingSpeechModelFactAttribute : FactAttribute
{
    public ExistingSpeechModelFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WD_EXISTING_SPEECH_MODEL")))
            Skip = "Requires an explicitly supplied existing catalog speech model; performs no download or recording.";
    }
}

public sealed class ModelLocalImportTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "WhisperDeskModelImportTests", Guid.NewGuid().ToString("N"));

    public ModelLocalImportTests() => Directory.CreateDirectory(_root);

    [ExistingSpeechModelFact]
    public async Task Actual_catalog_model_can_be_discovered_imported_and_reverified_without_network()
    {
        var source = Environment.GetEnvironmentVariable("WD_EXISTING_SPEECH_MODEL")!;
        var descriptor = ModelCatalog.NemotronEnglish06BQ8Preview;
        Assert.True(await ModelDownloadService.VerifyExistingFileAsync(descriptor, source));
        var handler = new DenyNetworkHandler();
        using var service = new ModelDownloadService(new AppPaths(Path.Combine(_root, "actual-model")), handler);
        var progress = new ProgressRecorder();
        var destination = await service.ImportAsync(descriptor, source, progress);
        var managed = await service.GetLocalStatusAsync(descriptor);

        Assert.Equal(ModelLocalState.Ready, managed.State);
        Assert.Equal(destination, managed.Path);
        Assert.True(await ModelDownloadService.VerifyExistingFileAsync(descriptor, source));
        Assert.Equal(0, handler.Calls);
        Assert.True(progress.Items.Count(item => item.Stage == ModelImportStage.Copying) > 1);
        Assert.Equal(descriptor.ExpectedSize, progress.Items[^1].Bytes);
    }

    [Fact]
    public async Task Candidate_changed_after_discovery_is_rejected_when_used()
    {
        var payload = Encoding.UTF8.GetBytes("verified candidate");
        var descriptor = Descriptor(payload);
        var source = await SourceAsync("candidate.gguf", payload);
        Assert.True(await ModelDownloadService.VerifyExistingFileAsync(descriptor, source));
        payload[0] ^= 1;
        await File.WriteAllBytesAsync(source, payload);
        var paths = new AppPaths(Path.Combine(_root, "changed-candidate"));
        using var service = new ModelDownloadService(paths, new DenyNetworkHandler());

        var error = await Assert.ThrowsAsync<ModelDownloadException>(() => service.ImportAsync(descriptor, source));

        Assert.Equal(ModelDownloadError.ChecksumMismatch, error.Code);
        Assert.False(File.Exists(Path.Combine(paths.Models, descriptor.FileName)));
        Assert.Equal(payload, await File.ReadAllBytesAsync(source));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public async Task Verified_import_copies_without_network_and_preserves_source()
    {
        var payload = Encoding.UTF8.GetBytes("tiny local model");
        var source = await SourceAsync("outside-name.bin", payload);
        var before = await File.ReadAllBytesAsync(source);
        var handler = new DenyNetworkHandler();
        using var service = new ModelDownloadService(new AppPaths(Path.Combine(_root, "app")), handler);
        var progress = new ProgressRecorder();

        var destination = await service.ImportAsync(Descriptor(payload), source, progress);

        Assert.Equal(payload, await File.ReadAllBytesAsync(destination));
        Assert.Equal(before, await File.ReadAllBytesAsync(source));
        Assert.Equal(0, handler.Calls);
        Assert.Equal(ModelImportStage.CheckingSource, progress.Items[0].Stage);
        Assert.Contains(progress.Items, item => item.Stage == ModelImportStage.Copying);
        Assert.Contains(progress.Items, item => item.Stage == ModelImportStage.CheckingCopy);
        Assert.Equal(ModelImportStage.Ready, progress.Items[^1].Stage);
    }

    [Fact]
    public async Task Discovery_verifies_content_instead_of_trusting_filename()
    {
        var payload = Encoding.UTF8.GetBytes("discoverable model");
        var descriptor = Descriptor(payload);
        var correctDifferentName = await SourceAsync("renamed.data", payload);
        var wrongExpectedName = await SourceAsync(descriptor.FileName, Encoding.UTF8.GetBytes("wrong content same"));

        Assert.True(await ModelDownloadService.VerifyExistingFileAsync(descriptor, correctDifferentName));
        Assert.False(await ModelDownloadService.VerifyExistingFileAsync(descriptor, wrongExpectedName));
        Assert.False(await ModelDownloadService.VerifyExistingFileAsync(descriptor, Path.Combine(_root, "missing.gguf")));
    }

    [Fact]
    public async Task Wrong_source_size_hash_and_missing_source_never_publish()
    {
        var payload = Encoding.UTF8.GetBytes("expected model bytes");
        var descriptor = Descriptor(payload);
        var paths = new AppPaths(Path.Combine(_root, "app"));
        using var service = new ModelDownloadService(paths, new DenyNetworkHandler());
        var wrongSize = await SourceAsync("wrong-size", payload[..^1]);
        var wrongHashBytes = payload.ToArray();
        wrongHashBytes[0] ^= 0x20;
        var wrongHash = await SourceAsync("wrong-hash", wrongHashBytes);

        var sizeError = await Assert.ThrowsAsync<ModelDownloadException>(() => service.ImportAsync(descriptor, wrongSize));
        var hashError = await Assert.ThrowsAsync<ModelDownloadException>(() => service.ImportAsync(descriptor, wrongHash));
        var missingError = await Assert.ThrowsAsync<ModelDownloadException>(() =>
            service.ImportAsync(descriptor, Path.Combine(_root, "missing")));

        Assert.Equal(ModelDownloadError.LengthMismatch, sizeError.Code);
        Assert.Equal(ModelDownloadError.ChecksumMismatch, hashError.Code);
        Assert.Equal(ModelDownloadError.Storage, missingError.Code);
        Assert.False(File.Exists(Path.Combine(paths.Models, descriptor.FileName)));
        Assert.Empty(Directory.GetFiles(paths.Models, "*.import-*.tmp"));
    }

    [Fact]
    public async Task Ready_destination_is_idempotent_but_conflict_is_preserved()
    {
        var payload = Encoding.UTF8.GetBytes("idempotent model");
        var descriptor = Descriptor(payload);
        var readyPaths = new AppPaths(Path.Combine(_root, "ready"));
        Directory.CreateDirectory(readyPaths.Models);
        var ready = Path.Combine(readyPaths.Models, descriptor.FileName);
        await File.WriteAllBytesAsync(ready, payload);
        using (var service = new ModelDownloadService(readyPaths, new DenyNetworkHandler()))
            Assert.Equal(ready, await service.ImportAsync(descriptor, Path.Combine(_root, "source-does-not-need-to-exist")));

        var conflictPaths = new AppPaths(Path.Combine(_root, "conflict"));
        Directory.CreateDirectory(conflictPaths.Models);
        var conflict = Path.Combine(conflictPaths.Models, descriptor.FileName);
        await File.WriteAllTextAsync(conflict, "keep this different file");
        using var conflicting = new ModelDownloadService(conflictPaths, new DenyNetworkHandler());

        var error = await Assert.ThrowsAsync<ModelDownloadException>(() =>
            conflicting.ImportAsync(descriptor, Path.Combine(_root, "also-unused")));

        Assert.Equal(ModelDownloadError.ExistingArtifactConflict, error.Code);
        Assert.Equal("keep this different file", await File.ReadAllTextAsync(conflict));
    }

    [Theory]
    [InlineData(ModelImportStage.Copying)]
    [InlineData(ModelImportStage.CheckingCopy)]
    public async Task Cancellation_removes_only_owned_import_temporary(ModelImportStage cancelAt)
    {
        var payload = Enumerable.Range(0, 200_000).Select(index => (byte)index).ToArray();
        var descriptor = Descriptor(payload);
        var source = await SourceAsync("cancel-source", payload);
        var paths = new AppPaths(Path.Combine(_root, cancelAt.ToString()));
        using var cancellation = new CancellationTokenSource();
        var progress = new CallbackProgress(item =>
        {
            if (item.Stage == cancelAt && (cancelAt == ModelImportStage.CheckingCopy || item.Bytes == 0))
                cancellation.Cancel();
        });
        using var service = new ModelDownloadService(paths, new DenyNetworkHandler());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.ImportAsync(descriptor, source, progress, cancellation.Token));

        Assert.False(File.Exists(Path.Combine(paths.Models, descriptor.FileName)));
        Assert.Empty(Directory.GetFiles(paths.Models, "*.import-*.tmp"));
        Assert.Equal(payload, await File.ReadAllBytesAsync(source));
    }

    [Fact]
    public async Task Import_leaves_resumable_download_partial_and_state_untouched()
    {
        var payload = Encoding.UTF8.GetBytes("local import with download state");
        var descriptor = Descriptor(payload);
        var source = await SourceAsync("source", payload);
        var paths = new AppPaths(Path.Combine(_root, "app"));
        Directory.CreateDirectory(paths.Models);
        var identity = $"{descriptor.Sha256}.{descriptor.ExpectedSize}";
        var partial = Path.Combine(paths.Models, $"{descriptor.FileName}.{identity}.part");
        var state = partial + ".state.json";
        var partialBytes = Encoding.UTF8.GetBytes("owned partial bytes");
        const string stateText = "{\"owned\":true}";
        await File.WriteAllBytesAsync(partial, partialBytes);
        await File.WriteAllTextAsync(state, stateText);
        using var service = new ModelDownloadService(paths, new DenyNetworkHandler());

        await service.ImportAsync(descriptor, source);

        Assert.Equal(partialBytes, await File.ReadAllBytesAsync(partial));
        Assert.Equal(stateText, await File.ReadAllTextAsync(state));
    }

    [Fact]
    public async Task Shared_download_lock_rejects_import_without_touching_source()
    {
        var payload = Encoding.UTF8.GetBytes("lock contention model");
        var descriptor = Descriptor(payload);
        var source = await SourceAsync("source", payload);
        var paths = new AppPaths(Path.Combine(_root, "app"));
        Directory.CreateDirectory(paths.Models);
        var lockPath = Path.Combine(paths.Models, descriptor.FileName + ".download.lock");
        await using var held = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        using var service = new ModelDownloadService(paths, new DenyNetworkHandler());

        var error = await Assert.ThrowsAsync<ModelDownloadException>(() => service.ImportAsync(descriptor, source));

        Assert.Equal(ModelDownloadError.DownloadInProgress, error.Code);
        Assert.Equal(payload, await File.ReadAllBytesAsync(source));
        Assert.Empty(Directory.GetFiles(paths.Models, "*.import-*.tmp"));
    }

    [Fact]
    public async Task Destination_appearing_during_copy_check_is_preserved_and_never_overwritten()
    {
        var payload = Encoding.UTF8.GetBytes("publish collision model");
        var descriptor = Descriptor(payload);
        var source = await SourceAsync("source", payload);
        var paths = new AppPaths(Path.Combine(_root, "app"));
        var destination = Path.Combine(paths.Models, descriptor.FileName);
        var progress = new CallbackProgress(item =>
        {
            if (item.Stage == ModelImportStage.CheckingCopy && !File.Exists(destination))
                File.WriteAllText(destination, "unexpected owner");
        });
        using var service = new ModelDownloadService(paths, new DenyNetworkHandler());

        var error = await Assert.ThrowsAsync<ModelDownloadException>(() => service.ImportAsync(descriptor, source, progress));

        Assert.Equal(ModelDownloadError.PublishConflict, error.Code);
        Assert.Equal("unexpected owner", await File.ReadAllTextAsync(destination));
        Assert.Empty(Directory.GetFiles(paths.Models, "*.import-*.tmp"));
    }

    [Fact]
    public async Task Source_is_held_against_write_and_delete_during_import_on_windows()
    {
        if (!OperatingSystem.IsWindows()) return;
        var payload = Encoding.UTF8.GetBytes("held source model");
        var descriptor = Descriptor(payload);
        var source = await SourceAsync("source", payload);
        var paths = new AppPaths(Path.Combine(_root, "app"));
        Exception? writeError = null;
        Exception? deleteError = null;
        var progress = new CallbackProgress(item =>
        {
            if (item.Stage != ModelImportStage.CheckingSource) return;
            try { using var _ = new FileStream(source, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete); }
            catch (Exception error) { writeError = error; }
            try { File.Delete(source); }
            catch (Exception error) { deleteError = error; }
        });
        using var service = new ModelDownloadService(paths, new DenyNetworkHandler());

        await service.ImportAsync(descriptor, source, progress);

        Assert.IsType<IOException>(writeError);
        Assert.IsType<IOException>(deleteError);
        Assert.Equal(payload, await File.ReadAllBytesAsync(source));
    }

    private async Task<string> SourceAsync(string name, byte[] bytes)
    {
        var directory = Path.Combine(_root, "sources");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        await File.WriteAllBytesAsync(path, bytes);
        return path;
    }

    private static ModelDescriptor Descriptor(byte[] payload) => new(
        "local-import-test", "Local import test", new Uri("https://models.example.test/model.gguf"),
        "imported-model.gguf", payload.LongLength,
        Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant(),
        new Uri("https://models.example.test/card"), new Uri("https://models.example.test/license"));

    private sealed class DenyNetworkHandler : HttpMessageHandler
    {
        private int _calls;
        internal int Calls => Volatile.Read(ref _calls);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromException<HttpResponseMessage>(new InvalidOperationException("Local import attempted network access."));
        }
    }

    private sealed class CallbackProgress(Action<ModelImportProgress> callback) : IProgress<ModelImportProgress>
    {
        public void Report(ModelImportProgress value) => callback(value);
    }

    private sealed class ProgressRecorder : IProgress<ModelImportProgress>
    {
        public List<ModelImportProgress> Items { get; } = [];
        public void Report(ModelImportProgress value) => Items.Add(value);
    }
}
