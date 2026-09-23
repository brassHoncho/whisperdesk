using Microsoft.Data.Sqlite;
using WhisperDesk.Core;
using Xunit;

namespace WhisperDesk.Windows.Tests;

public sealed class NativeStorePaletteTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "WhisperDeskNativeStorePaletteTests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task DefaultAndMaximumLimitsAreBoundedWithoutStarvingSnippets()
    {
        var store = await CreateStoreAsync();
        for (var index = 0; index < 220; index++)
            await store.AddTranscriptAsync(new($"transcript-{index:D3}", $"Transcript {index:D3}",
                DateTimeOffset.UtcNow.AddSeconds(index), "local"));
        var alpha = await store.AddSnippetAsync("Alpha", "Saved alpha");
        var beta = await store.AddSnippetAsync("Beta", "Saved beta");

        var defaults = await store.ListPaletteEntriesAsync();
        var maximum = await store.ListPaletteEntriesAsync(limit: 200);

        Assert.Equal(100, defaults.Count);
        Assert.Equal(200, maximum.Count);
        Assert.Contains(defaults, row => row.Kind == "snippet" && row.Id == alpha.ToString());
        Assert.Contains(defaults, row => row.Kind == "snippet" && row.Id == beta.ToString());
        Assert.Equal(2, defaults.Count(row => row.Kind == "snippet"));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.ListPaletteEntriesAsync(limit: 201));
    }

    [Fact]
    public async Task SearchMatchesTranscriptAndSnippetAndExactReadUsesKindAndId()
    {
        var store = await CreateStoreAsync();
        await store.AddTranscriptAsync(new("transcript-exact", "Project Narwhal transcript",
            DateTimeOffset.UtcNow, "local"));
        var snippetId = await store.AddSnippetAsync("Narwhal reply", "Project Narwhal response");
        await store.AddSnippetAsync("Unrelated", "Other content");

        var matches = await store.ListPaletteEntriesAsync("nArWhAl");

        Assert.Equal(2, matches.Count);
        var transcript = Assert.Single(matches, row => row.Kind == "transcript");
        var snippet = Assert.Single(matches, row => row.Kind == "snippet");
        Assert.Equal(transcript, await store.GetPaletteEntryAsync("transcript", "transcript-exact"));
        Assert.Equal(snippet, await store.GetPaletteEntryAsync("snippet", snippetId.ToString()));
        Assert.Null(await store.GetPaletteEntryAsync("snippet", "transcript-exact"));
        Assert.Null(await store.GetPaletteEntryAsync("unknown", snippetId.ToString()));
    }

    [Fact]
    public async Task ExactReadReflectsUpdateAndDeletionInsteadOfListSnapshot()
    {
        var store = await CreateStoreAsync();
        var snippetId = await store.AddSnippetAsync("Original", "Original text");
        var listed = Assert.Single(await store.ListPaletteEntriesAsync());

        await store.UpdateSnippetAsync(new(snippetId, "Changed", "Changed text"));
        var changed = await store.GetPaletteEntryAsync("snippet", listed.Id);
        Assert.NotNull(changed);
        Assert.Equal("Changed", changed.Title);
        Assert.Equal("Changed text", changed.Text);

        await store.DeleteSnippetAsync(snippetId);
        Assert.Null(await store.GetPaletteEntryAsync("snippet", listed.Id));
    }

    private async Task<NativeStore> CreateStoreAsync()
    {
        var store = new NativeStore(new AppPaths(_root));
        await store.InitializeAsync();
        return store;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch { }
    }
}
