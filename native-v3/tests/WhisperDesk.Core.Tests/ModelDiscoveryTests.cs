using System.Security.Cryptography;
using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class ModelDiscoveryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "WhisperDeskModelDiscoveryTests", Guid.NewGuid().ToString("N"));

    public ModelDiscoveryTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void CandidatePaths_are_selected_first_deduplicated_and_exclude_managed_path()
    {
        var managed = Path.Combine(_root, "managed");
        var selected = Path.Combine(_root, "selected", "tiny.gguf");
        var candidates = ModelDiscovery.CandidatePaths(
            managed,
            Path.Combine(_root, "default"),
            Path.Combine(_root, "app", "bin"),
            "tiny.gguf",
            selected);

        Assert.Equal(Path.GetFullPath(selected), candidates[0]);
        Assert.Equal(Path.GetFullPath(Path.Combine(_root, "default", "tiny.gguf")), candidates[1]);
        Assert.Equal(Path.GetFullPath(Path.Combine(_root, "app", "preview-data", "Models", "tiny.gguf")), candidates[2]);
        Assert.DoesNotContain(candidates, path => string.Equals(
            path, Path.Combine(managed, "tiny.gguf"),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));

        var deduplicated = ModelDiscovery.CandidatePaths(
            managed,
            Path.Combine(_root, "preview-data", "Models"),
            Path.Combine(_root, "foo"),
            "tiny.gguf",
            Path.Combine(_root, "preview-data", "Models", "tiny.gguf"));
        Assert.Single(deduplicated);
    }

    [Fact]
    public void CandidatePaths_returns_only_fixed_known_locations_without_directory_scanning()
    {
        var app = Path.Combine(_root, "app");
        Directory.CreateDirectory(Path.Combine(app, "preview-data", "Models", "nested"));
        File.WriteAllText(Path.Combine(app, "preview-data", "Models", "nested", "tiny.gguf"), "unrelated");

        var candidates = ModelDiscovery.CandidatePaths(
            Path.Combine(_root, "managed"),
            Path.Combine(_root, "default"),
            app,
            "tiny.gguf");

        Assert.Equal(2, candidates.Count);
        Assert.DoesNotContain(candidates, path => path.Contains("nested", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FindVerified_skips_invalid_and_missing_candidates_then_returns_valid_candidate()
    {
        var payload = System.Text.Encoding.UTF8.GetBytes("synthetic model bytes");
        var descriptor = Descriptor(payload);
        var invalid = Path.Combine(_root, "invalid.gguf");
        var valid = Path.Combine(_root, "valid.gguf");
        await File.WriteAllBytesAsync(invalid, [0x01, 0x02]);
        await File.WriteAllBytesAsync(valid, payload);

        var found = await ModelDiscovery.FindVerifiedAsync(descriptor,
            [invalid, Path.Combine(_root, "missing.gguf"), valid]);

        Assert.Equal(valid, found);
    }

    [Fact]
    public async Task FindVerified_honors_cancellation()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ModelDiscovery.FindVerifiedAsync(Descriptor([0x01]),
                [Path.Combine(_root, "missing.gguf")], cancellation.Token));
    }

    [Fact]
    public async Task FindVerified_rejects_more_than_sixteen_explicit_candidates()
    {
        var candidates = Enumerable.Range(0, 17)
            .Select(index => Path.Combine(_root, $"candidate-{index}.gguf"))
            .ToArray();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            ModelDiscovery.FindVerifiedAsync(Descriptor([0x01]), candidates));
    }

    private static ModelDescriptor Descriptor(byte[] payload) => new(
        "synthetic-model", "Synthetic model", new Uri("https://models.example.test/model.gguf"),
        "synthetic-model.gguf", payload.LongLength,
        Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant(),
        new Uri("https://models.example.test/card"), new Uri("https://models.example.test/license"));
}
