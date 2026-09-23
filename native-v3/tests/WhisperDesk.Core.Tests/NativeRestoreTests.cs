using System.Text.Json.Nodes;
using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

[Collection("NativeDataTransferSerial")]
public sealed class NativeRestoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "WhisperDeskNativeRestoreTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    [Fact]
    public async Task ExportCanBeRestoredIntoFreshLocationWithSafeSettingsAndTimestamp()
    {
        var sourcePaths = new AppPaths(Path.Combine(_root, "source"));
        var source = new NativeStore(sourcePaths);
        await source.InitializeAsync();
        var created = new DateTimeOffset(2025, 4, 3, 2, 1, 0, TimeSpan.Zero);
        await source.AddTranscriptAsync(new("known-id", "café 🌍", created, "local"));
        await source.AddVocabularyAsync("general", "codex", "Codex");
        await source.AddSnippetAsync("hello", "Hej 🌍");
        await source.SetSettingAsync("hotkey_enabled", "true");
        await source.SetSettingAsync("history_retention_days", "42");
        await source.SetSettingAsync("active_vocabulary_profile", "general");
        await source.SetSettingAsync("microphone", "device-α");
        await source.SetSettingAsync("api_key", "must not be exported");
        var file = ExportPath("all.json");
        await new NativeDataTransfer(sourcePaths).ExportAsync(file, DataTransferCategories.All);

        var destinationPaths = new AppPaths(Path.Combine(_root, "destination"));
        var transfer = new NativeDataTransfer(destinationPaths);
        await using var plan = await transfer.PrepareNativeRestoreAsync(file);
        Assert.Equal(new NativeRestorePreview(DataTransferCategories.All, 1, 1, 1, 4), plan.Preview);
        var report = await transfer.RestoreNativeAsync(plan, DataTransferCategories.All);
        var restored = new NativeStore(destinationPaths);
        var transcript = Assert.Single(await restored.ListTranscriptsAsync());
        Assert.Equal("known-id", transcript.Id);
        Assert.Equal("café 🌍", transcript.Text);
        Assert.Equal(created, transcript.CreatedUtc);
        Assert.Single(await restored.ListVocabularyAsync());
        Assert.Single(await restored.ListSnippetsAsync());
        Assert.Equal("true", await restored.GetSettingAsync("hotkey_enabled"));
        Assert.Equal("42", await restored.GetSettingAsync("history_retention_days"));
        Assert.Equal("general", await restored.GetSettingAsync("active_vocabulary_profile"));
        Assert.Equal("device-α", await restored.GetSettingAsync("microphone"));
        Assert.Null(await restored.GetSettingAsync("api_key"));
        Assert.Equal(4, report.AppliedSettings);
    }

    [Fact]
    public async Task RestoringSameFileAgainIsIdempotentAndKeepsIntentionalDuplicateRows()
    {
        var sourcePaths = new AppPaths(Path.Combine(_root, "source"));
        var source = new NativeStore(sourcePaths);
        await source.InitializeAsync();
        await source.AddTranscriptAsync(new("same", "same row", DateTimeOffset.UtcNow, "local"));
        await source.AddVocabularyAsync("general", "duplicate", "same");
        await source.AddVocabularyAsync("general", "duplicate", "same");
        await source.AddSnippetAsync("duplicate", "same");
        await source.AddSnippetAsync("duplicate", "same");
        var file = ExportPath("duplicates.json");
        await new NativeDataTransfer(sourcePaths).ExportAsync(file, DataTransferCategories.AllUserContent);
        var destinationPaths = new AppPaths(Path.Combine(_root, "destination"));
        var transfer = new NativeDataTransfer(destinationPaths);
        await using var plan = await transfer.PrepareNativeRestoreAsync(file);

        var first = await transfer.RestoreNativeAsync(plan, DataTransferCategories.AllUserContent);
        var second = await transfer.RestoreNativeAsync(plan, DataTransferCategories.AllUserContent);

        Assert.Equal(1, first.ImportedHistory);
        Assert.Equal(2, first.ImportedVocabulary);
        Assert.Equal(2, first.ImportedSnippets);
        Assert.Equal(1, second.AlreadyPresentHistory);
        Assert.Equal(2, second.AlreadyImportedVocabulary);
        Assert.Equal(2, second.AlreadyImportedSnippets);
        var store = new NativeStore(destinationPaths);
        Assert.Single(await store.ListTranscriptsAsync());
        Assert.Equal(2, (await store.ListVocabularyAsync()).Count);
        Assert.Equal(2, (await store.ListSnippetsAsync()).Count);
    }

    [Fact]
    public async Task TranscriptIdCollisionRollsBackSelectedCategoriesAndPreservesDestination()
    {
        var sourcePaths = new AppPaths(Path.Combine(_root, "source"));
        var source = new NativeStore(sourcePaths);
        await source.InitializeAsync();
        await source.AddTranscriptAsync(new("collision", "from export", DateTimeOffset.UtcNow, "local"));
        await source.AddTranscriptAsync(new("new", "must roll back", DateTimeOffset.UtcNow, "local"));
        await source.AddVocabularyAsync("general", "new word", "replacement");
        var file = ExportPath("collision.json");
        await new NativeDataTransfer(sourcePaths).ExportAsync(file, DataTransferCategories.History | DataTransferCategories.Vocabulary);

        var destinationPaths = new AppPaths(Path.Combine(_root, "destination"));
        var destination = new NativeStore(destinationPaths);
        await destination.InitializeAsync();
        var kept = new TranscriptRecord("collision", "existing content", DateTimeOffset.UtcNow, "local");
        await destination.AddTranscriptAsync(kept);
        var transfer = new NativeDataTransfer(destinationPaths);
        await using var plan = await transfer.PrepareNativeRestoreAsync(file);

        await Assert.ThrowsAsync<InvalidDataException>(() => transfer.RestoreNativeAsync(plan, DataTransferCategories.History | DataTransferCategories.Vocabulary));

        var rows = await destination.ListTranscriptsAsync(limit: 100);
        Assert.Single(rows);
        Assert.Equal(kept.Text, Assert.Single(rows).Text);
        Assert.Empty(await destination.ListVocabularyAsync());
    }

    [Theory]
    [InlineData("malformed")]
    [InlineData("unknown-category")]
    public async Task InvalidJsonIsRejectedDuringPreparationBeforeDestinationChanges(string kind)
    {
        var sourcePaths = new AppPaths(Path.Combine(_root, "source"));
        var source = new NativeStore(sourcePaths);
        await source.InitializeAsync();
        await source.AddTranscriptAsync(new("row", "text", DateTimeOffset.UtcNow, "local"));
        var valid = ExportPath("valid.json");
        await new NativeDataTransfer(sourcePaths).ExportAsync(valid, DataTransferCategories.History);
        var invalid = ExportPath(kind + ".json");
        if (kind == "malformed")
            await File.WriteAllTextAsync(invalid, "{ definitely not JSON");
        else
        {
            var json = JsonNode.Parse(await File.ReadAllTextAsync(valid))!;
            json["categories"] = new JsonArray("history", "alien");
            await File.WriteAllTextAsync(invalid, json.ToJsonString());
        }
        var destinationPaths = new AppPaths(Path.Combine(_root, "destination"));
        var transfer = new NativeDataTransfer(destinationPaths);

        await Assert.ThrowsAnyAsync<Exception>(() => transfer.PrepareNativeRestoreAsync(invalid));

        Assert.False(File.Exists(destinationPaths.Database));
    }

    [Fact]
    public async Task PartialRestorePreservesUnselectedCategoriesAndSettings()
    {
        var sourcePaths = new AppPaths(Path.Combine(_root, "source"));
        var source = new NativeStore(sourcePaths);
        await source.InitializeAsync();
        await source.AddTranscriptAsync(new("import-me", "export history", DateTimeOffset.UtcNow, "local"));
        await source.AddVocabularyAsync("export-profile", "spoken", "replacement");
        await source.SetSettingAsync("hotkey_enabled", "true");
        var file = ExportPath("partial.json");
        await new NativeDataTransfer(sourcePaths).ExportAsync(file, DataTransferCategories.AllUserContent | DataTransferCategories.Settings);

        var destinationPaths = new AppPaths(Path.Combine(_root, "destination"));
        var destination = new NativeStore(destinationPaths);
        await destination.InitializeAsync();
        await destination.AddVocabularyAsync("keep-profile", "keep", "kept");
        await destination.AddSnippetAsync("keep", "snippet");
        await destination.SetSettingAsync("hotkey_enabled", "false");
        await destination.SetSettingAsync("microphone", "existing-device");
        var transfer = new NativeDataTransfer(destinationPaths);
        await using var plan = await transfer.PrepareNativeRestoreAsync(file);

        await transfer.RestoreNativeAsync(plan, DataTransferCategories.History);

        Assert.Equal("import-me", Assert.Single(await destination.ListTranscriptsAsync()).Id);
        Assert.Equal("keep-profile", Assert.Single(await destination.ListVocabularyAsync()).Profile);
        Assert.Equal("keep", Assert.Single(await destination.ListSnippetsAsync()).Name);
        Assert.Equal("false", await destination.GetSettingAsync("hotkey_enabled"));
        Assert.Equal("existing-device", await destination.GetSettingAsync("microphone"));
    }

    [Fact]
    public async Task StreamingRestorePreservesTextAcrossReaderBufferBoundaries()
    {
        var sourcePaths = new AppPaths(Path.Combine(_root, "source"));
        var source = new NativeStore(sourcePaths);
        await source.InitializeAsync();
        var longText = string.Concat(Enumerable.Repeat("voice 🌍 café ", 1_000));
        await source.AddTranscriptAsync(new("long", longText, DateTimeOffset.UtcNow, "local"));
        var file = ExportPath("long.json");
        await new NativeDataTransfer(sourcePaths).ExportAsync(file, DataTransferCategories.History);
        var destinationPaths = new AppPaths(Path.Combine(_root, "destination"));
        var transfer = new NativeDataTransfer(destinationPaths);
        await using var plan = await transfer.PrepareNativeRestoreAsync(file);

        await transfer.RestoreNativeAsync(plan, DataTransferCategories.History);

        Assert.Equal(longText, Assert.Single(await new NativeStore(destinationPaths).ListTranscriptsAsync()).Text);
    }


    [Fact]
    public async Task RepeatRestoreConflictsOnEditedImportedRowAndCanRecoverDeletedRowAfterResolution()
    {
        var sourcePaths = new AppPaths(Path.Combine(_root, "source"));
        var source = new NativeStore(sourcePaths);
        await source.InitializeAsync();
        await source.AddVocabularyAsync("general", "recover", "recovered");
        await source.AddSnippetAsync("original", "content");
        var file = ExportPath("recover.json");
        await new NativeDataTransfer(sourcePaths).ExportAsync(file, DataTransferCategories.Vocabulary | DataTransferCategories.Snippets);

        var destinationPaths = new AppPaths(Path.Combine(_root, "destination"));
        var destination = new NativeStore(destinationPaths);
        var transfer = new NativeDataTransfer(destinationPaths);
        await using var plan = await transfer.PrepareNativeRestoreAsync(file);
        await transfer.RestoreNativeAsync(plan, DataTransferCategories.Vocabulary | DataTransferCategories.Snippets);
        var importedVocabulary = Assert.Single(await destination.ListVocabularyAsync());
        var importedSnippet = Assert.Single(await destination.ListSnippetsAsync());
        await destination.DeleteVocabularyAsync(importedVocabulary.Id);
        await destination.UpdateSnippetAsync(importedSnippet with { Content = "edited content" });

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            transfer.RestoreNativeAsync(plan, DataTransferCategories.Vocabulary | DataTransferCategories.Snippets));

        Assert.Empty(await destination.ListVocabularyAsync());
        Assert.Equal("edited content", Assert.Single(await destination.ListSnippetsAsync()).Content);

        await destination.UpdateSnippetAsync(importedSnippet);
        var recovered = await transfer.RestoreNativeAsync(plan, DataTransferCategories.Vocabulary | DataTransferCategories.Snippets);

        Assert.Equal(1, recovered.ImportedVocabulary);
        Assert.Equal(0, recovered.ImportedSnippets);
        Assert.Equal("recover", Assert.Single(await destination.ListVocabularyAsync()).Spoken);
        Assert.Equal("content", Assert.Single(await destination.ListSnippetsAsync()).Content);
    }
    private string ExportPath(string name)
    {
        Directory.CreateDirectory(_root);
        return Path.Combine(_root, name);
    }
}

