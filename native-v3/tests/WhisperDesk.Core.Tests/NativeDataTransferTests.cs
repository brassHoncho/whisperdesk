using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

[Collection("NativeDataTransferSerial")]
public sealed class NativeDataTransferTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "WhisperDeskTransferTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    [Fact]
    public async Task WalImportIsCompleteIdempotentIncrementalAndLeavesSourceBytesUnchanged()
    {
        await using var source = await LegacyFixture.CreateAsync(Path.Combine(_root, "legacy.db"));
        await source.AddRecordAsync("r1", "transcript", "First café 🌍", null, null, "2025-01-02T03:04:05");
        await source.AddVocabularyAsync(7, "general", "code x", "Codex");
        await source.AddSnippetAsync("s1", "Greeting", "Hej 🌍");
        var beforeDatabase = Hash(source.Path);
        var beforeWal = Hash(source.Path + "-wal");

        var paths = new AppPaths(Path.Combine(_root, "native"));
        var transfer = new NativeDataTransfer(paths);
        var selected = DataTransferCategories.History | DataTransferCategories.Vocabulary | DataTransferCategories.Snippets;
        var first = await transfer.ImportLegacyAsync(source.Path, selected);
        var second = await transfer.ImportLegacyAsync(source.Path, selected);
        await source.UpdateRecordContentAsync("r1", "changed legacy text must not overwrite native history");
        await source.AddRecordAsync("r2", "transcript", "Second", null, null, "2025-01-03T03:04:05Z");
        var third = await transfer.ImportLegacyAsync(source.Path, selected);

        var store = new NativeStore(paths);
        var transcripts = await store.ListTranscriptsAsync(limit: 100);
        Assert.Equal(2, transcripts.Count);
        Assert.Contains(transcripts, item => item.Text == "First café 🌍");
        Assert.Single(await store.ListVocabularyAsync());
        Assert.Single(await store.ListSnippetsAsync());
        Assert.Equal(3, first.ImportedTotal);
        Assert.Equal(3, second.AlreadyImportedTotal);
        Assert.Equal(1, third.ImportedTotal);
        Assert.Equal(beforeDatabase, Hash(source.Path));
        Assert.NotEqual(beforeWal, Hash(source.Path + "-wal")); // changed only by the fixture's deliberate r2 commit
        Assert.True(Directory.EnumerateFiles(Path.Combine(paths.Root, "Backups"), "legacy-*.db").Count() >= 3);
        Assert.True(Directory.EnumerateFiles(Path.Combine(paths.Root, "Backups"), "native-*.db").Count() >= 3);
    }

    [Fact]
    public async Task ReadOnlyPreviewAndImportDoNotModifySourceOrWal()
    {
        await using var source = await LegacyFixture.CreateAsync(Path.Combine(_root, "legacy.db"));
        await source.AddRecordAsync("wal-only", "transcript", "Committed in WAL", null, null, "2025-01-02T03:04:05Z");
        var beforeDatabase = Hash(source.Path);
        var beforeWal = Hash(source.Path + "-wal");
        var transfer = new NativeDataTransfer(new AppPaths(Path.Combine(_root, "native")));

        var preview = await transfer.PreviewLegacyAsync(source.Path);
        var report = await transfer.ImportLegacyAsync(source.Path, DataTransferCategories.History);

        Assert.Equal(1, preview.HistoryRows);
        Assert.Equal(1, report.ImportedHistory);
        Assert.Equal(beforeDatabase, Hash(source.Path));
        Assert.Equal(beforeWal, Hash(source.Path + "-wal"));
    }

    [Fact]
    public async Task ImportSkipsUnknownNullInvalidAndFileBackedRowsWithoutUsingPreview()
    {
        await using var source = await LegacyFixture.CreateAsync(Path.Combine(_root, "legacy.db"));
        await source.AddRecordAsync("file", "transcript", null, "PREVIEW MUST NOT IMPORT", "Transcripts/secret.txt", "2025-01-02T03:04:05Z");
        await source.AddRecordAsync("null", "transcript", null, "preview", null, "2025-01-02T03:04:05Z");
        await source.AddRecordAsync("empty", "transcript", "", null, null, "2025-01-02T03:04:05Z");
        await source.AddRecordAsync("date", "transcript", "bad date", null, null, "not-a-date");
        await source.AddRecordAsync("other", "reference", "not supported", null, null, "2025-01-02T03:04:05Z");
        var paths = new AppPaths(Path.Combine(_root, "native"));

        var report = await new NativeDataTransfer(paths).ImportLegacyAsync(source.Path, DataTransferCategories.History);

        Assert.Empty(await new NativeStore(paths).ListTranscriptsAsync());
        Assert.Equal(1, report.SkippedFileBacked);
        Assert.Equal(1, report.SkippedMissingContent);
        Assert.Equal(2, report.SkippedInvalid);
        Assert.Equal(1, report.SkippedUnknownType);
        Assert.DoesNotContain("PREVIEW", JsonSerializer.Serialize(report));
    }

    [Theory]
    [InlineData("4")]
    [InlineData("6")]
    [InlineData("invalid")]
    public async Task UnsupportedLegacySchemaIsRejectedWithoutCreatingBackups(string version)
    {
        await using var source = await LegacyFixture.CreateAsync(Path.Combine(_root, "legacy.db"), version);
        var paths = new AppPaths(Path.Combine(_root, "native"));
        var transfer = new NativeDataTransfer(paths);

        await Assert.ThrowsAsync<InvalidDataException>(() => transfer.ImportLegacyAsync(source.Path, DataTransferCategories.History));

        Assert.False(Directory.Exists(Path.Combine(paths.Root, "Backups")));
    }

    [Fact]
    public async Task CancellationInsideDestinationTransactionRollsBackEverySelectedCategory()
    {
        await using var source = await LegacyFixture.CreateAsync(Path.Combine(_root, "legacy.db"));
        await source.AddRecordAsync("r1", "transcript", "one", null, null, "2025-01-02T03:04:05Z");
        await source.AddVocabularyAsync(1, "general", "one", "1");
        await source.AddSnippetAsync("s1", "one", "1");
        var paths = new AppPaths(Path.Combine(_root, "native"));
        var cancellation = new CancellationTokenSource();
        var options = new LegacyImportOptions
        {
            Categories = DataTransferCategories.AllUserContent,
            ProgressCallback = (progress, ignoredCancellation) =>
            {
                if (progress.Category == "history" && progress.ProcessedRows == 1) cancellation.Cancel();
                return ValueTask.CompletedTask;
            }
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new NativeDataTransfer(paths).ImportLegacyAsync(source.Path, options, cancellation.Token));

        var store = new NativeStore(paths);
        Assert.Empty(await store.ListTranscriptsAsync());
        Assert.Empty(await store.ListVocabularyAsync());
        Assert.Empty(await store.ListSnippetsAsync());
        Assert.Empty(await ReadMappingsAsync(paths.Database));
    }

    [Fact]
    public async Task InjectedDestinationFailureRollsBackRealSqliteTransaction()
    {
        await using var source = await LegacyFixture.CreateAsync(Path.Combine(_root, "legacy.db"));
        await source.AddRecordAsync("r1", "transcript", "one", null, null, "2025-01-02T03:04:05Z");
        await source.AddRecordAsync("r2", "transcript", "two", null, null, "2025-01-02T03:04:06Z");
        var paths = new AppPaths(Path.Combine(_root, "native"));
        var options = new LegacyImportOptions
        {
            Categories = DataTransferCategories.History,
            ProgressCallback = (progress, _) => progress.Category == "history" && progress.ProcessedRows == 1
                ? ValueTask.FromException(new IOException("synthetic destination failure"))
                : ValueTask.CompletedTask
        };

        await Assert.ThrowsAsync<IOException>(() => new NativeDataTransfer(paths).ImportLegacyAsync(source.Path, options));

        Assert.Empty(await new NativeStore(paths).ListTranscriptsAsync());
        Assert.Empty(await ReadMappingsAsync(paths.Database));
    }

    [Fact]
    public async Task ExistingNativeDataIsBackedUpAndPreservedBeforeImport()
    {
        await using var source = await LegacyFixture.CreateAsync(Path.Combine(_root, "legacy.db"));
        await source.AddRecordAsync("r1", "transcript", "legacy", null, null, "2025-01-02T03:04:05Z");
        var paths = new AppPaths(Path.Combine(_root, "native"));
        var store = new NativeStore(paths);
        await store.InitializeAsync();
        await store.AddTranscriptAsync(new("native", "keep me", DateTimeOffset.UtcNow, "local"));

        await new NativeDataTransfer(paths).ImportLegacyAsync(source.Path, DataTransferCategories.History);

        Assert.Equal(2, (await store.ListTranscriptsAsync(limit: 100)).Count);
        var backup = Assert.Single(Directory.EnumerateFiles(Path.Combine(paths.Root, "Backups"), "native-*.db"));
        await using var backupConnection = new SqliteConnection($"Data Source={backup};Mode=ReadOnly");
        await backupConnection.OpenAsync();
        var command = backupConnection.CreateCommand();
        command.CommandText = "SELECT text FROM transcripts WHERE id='native'";
        Assert.Equal("keep me", await command.ExecuteScalarAsync());
    }

    [Fact]
    public async Task ImportNeverTransfersLegacySettingsLicenseOrCloudConsent()
    {
        await using var source = await LegacyFixture.CreateAsync(Path.Combine(_root, "legacy.db"));
        await source.AddSettingAsync("cloud.consent", "true");
        await source.AddSettingAsync("license_activated", "true");
        await source.AddSettingAsync("provider_api_key", "\"secret\"");
        await source.AddSettingAsync("storage.retention_days", "30");
        var paths = new AppPaths(Path.Combine(_root, "native"));

        var report = await new NativeDataTransfer(paths).ImportLegacyAsync(source.Path, DataTransferCategories.AllUserContent);

        var store = new NativeStore(paths);
        Assert.Null(await store.GetSettingAsync("cloud.consent"));
        Assert.Null(await store.GetSettingAsync("license_activated"));
        Assert.Null(await store.GetSettingAsync("provider_api_key"));
        Assert.Null(await store.GetSettingAsync("storage.retention_days"));
        Assert.Contains(DataTransferIssueCategory.LegacySettingsNotImported, report.Issues);
        Assert.Contains(DataTransferIssueCategory.LicenseNotImported, report.Issues);
        Assert.Contains(DataTransferIssueCategory.CloudConsentNotImported, report.Issues);
    }

    [Fact]
    public async Task ExportWritesAllRowsUnicodeAndOnlyTypedSafeSettings()
    {
        var paths = new AppPaths(Path.Combine(_root, "native"));
        var store = new NativeStore(paths);
        await store.InitializeAsync();
        for (var i = 0; i < 1_105; i++)
            await store.AddTranscriptAsync(new($"t{i}", i == 1_104 ? "Unicode café 🌍" : $"text {i}", DateTimeOffset.UtcNow.AddSeconds(i), "local"));
        await store.AddVocabularyAsync("general", "code x", "Codex");
        await store.AddSnippetAsync("👋", "Hej 🌍");
        await store.SetSettingAsync("hotkey_enabled", "true");
        await store.SetSettingAsync("history_retention_days", "30");
        await store.SetSettingAsync("active_vocabulary_profile", "general");
        await store.SetSettingAsync("microphone", "device-α");
        await store.SetSettingAsync("cloud_consent", "true");
        await store.SetSettingAsync("api_key", "secret");
        await store.SetSettingAsync("runtime", @"C:\secret\runtime.exe");
        var output = Path.Combine(_root, "export.json");

        var report = await new NativeDataTransfer(paths).ExportAsync(output, DataTransferCategories.All);

        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(output));
        Assert.Equal("whisperdesk-native-data", json.RootElement.GetProperty("schema").GetString());
        Assert.Equal(1, json.RootElement.GetProperty("version").GetInt32());
        Assert.Equal(1_105, json.RootElement.GetProperty("history").GetArrayLength());
        Assert.Equal("Unicode café 🌍", json.RootElement.GetProperty("history")[0].GetProperty("text").GetString());
        Assert.Equal(1_105, report.ExportedHistory);
        Assert.Equal("device-α", json.RootElement.GetProperty("settings").GetProperty("microphoneId").GetString());
        var serialized = json.RootElement.GetRawText();
        Assert.DoesNotContain("secret", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("cloud_consent", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("runtime", serialized, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ActiveVocabularyProfileExportAndLegacyHistoricalNamesKeepExistingBoundaries()
    {
        var paths = new AppPaths(Path.Combine(_root, "native-profile-export"));
        var store = new NativeStore(paths);
        await store.InitializeAsync();
        var historical = new string('h', 300);
        await store.AddVocabularyAsync(historical, "legacy spoken", "legacy replacement");
        await store.SetSettingAsync(VocabularyEditorState.ActiveProfileSettingKey, "Empty 🚀");
        var selectedOutput = Path.Combine(_root, "profile-selected.json");

        await new NativeDataTransfer(paths).ExportAsync(selectedOutput, DataTransferCategories.Vocabulary | DataTransferCategories.Settings);

        using (var json = JsonDocument.Parse(await File.ReadAllBytesAsync(selectedOutput)))
        {
            Assert.Equal("Empty 🚀", json.RootElement.GetProperty("settings").GetProperty("activeVocabularyProfile").GetString());
            Assert.Equal(historical, json.RootElement.GetProperty("vocabulary")[0].GetProperty("profile").GetString());
        }

        var vocabularyOnlyOutput = Path.Combine(_root, "profile-vocabulary-only.json");
        await new NativeDataTransfer(paths).ExportAsync(vocabularyOnlyOutput, DataTransferCategories.Vocabulary);
        using (var json = JsonDocument.Parse(await File.ReadAllBytesAsync(vocabularyOnlyOutput)))
            Assert.False(json.RootElement.TryGetProperty("settings", out _));

        await store.SetSettingAsync(VocabularyEditorState.ActiveProfileSettingKey, historical);
        var overLimitOutput = Path.Combine(_root, "profile-over-limit.json");
        await new NativeDataTransfer(paths).ExportAsync(overLimitOutput, DataTransferCategories.Vocabulary | DataTransferCategories.Settings);
        using (var json = JsonDocument.Parse(await File.ReadAllBytesAsync(overLimitOutput)))
        {
            Assert.False(json.RootElement.GetProperty("settings").TryGetProperty("activeVocabularyProfile", out _));
            Assert.Equal(historical, json.RootElement.GetProperty("vocabulary")[0].GetProperty("profile").GetString());
        }

        await using var legacy = await LegacyFixture.CreateAsync(Path.Combine(_root, "legacy-profile.db"));
        await legacy.AddVocabularyAsync(1, " Historical ", "spoken", "replacement");
        await legacy.AddSettingAsync(VocabularyEditorState.ActiveProfileSettingKey, "must-not-import");
        var importPaths = new AppPaths(Path.Combine(_root, "native-profile-import"));
        await new NativeDataTransfer(importPaths).ImportLegacyAsync(legacy.Path, DataTransferCategories.Vocabulary);
        var importedStore = new NativeStore(importPaths);

        Assert.Equal(" Historical ", Assert.Single(await importedStore.ListVocabularyAsync()).Profile);
        Assert.Null(await importedStore.GetSettingAsync(VocabularyEditorState.ActiveProfileSettingKey));
    }

    [Fact]
    public async Task ExportVadWritesTypedTupleAlongsideExistingSettingsWithoutLeakingPrivateMarkers()
    {
        var paths = new AppPaths(Path.Combine(_root, "native-vad-all"));
        var store = new NativeStore(paths);
        await store.InitializeAsync();
        await store.SetSettingAsync("hotkey_enabled", "true");
        await store.SetSettingAsync("history_retention_days", "30");
        await store.SetSettingAsync("active_vocabulary_profile", "general");
        await store.SetSettingAsync("microphone", "device-α");
        await store.SetSettingAsync(RecorderVadSettings.EnabledKey, "true");
        await store.SetSettingAsync(RecorderVadSettings.AutoStopKey, "true");
        await store.SetSettingAsync(RecorderVadSettings.TrailingSilenceMsKey, "2200");
        await store.SetSettingAsync("api_key", "api-secret-marker");
        await store.SetSettingAsync("cloud_consent", "true");
        await store.SetSettingAsync("license_activated", "license-secret-marker");
        await store.SetSettingAsync("runtime", @"C:\secret\runtime-marker.exe");
        var output = Path.Combine(_root, "vad-all.json");

        var report = await new NativeDataTransfer(paths).ExportAsync(output, DataTransferCategories.Settings);

        using var json = JsonDocument.Parse(await File.ReadAllBytesAsync(output));
        Assert.Equal("whisperdesk-native-data", json.RootElement.GetProperty("schema").GetString());
        Assert.Equal(1, json.RootElement.GetProperty("version").GetInt32());
        var settings = json.RootElement.GetProperty("settings");
        Assert.True(settings.TryGetProperty("hotkeyEnabled", out var hotkey));
        Assert.True(settings.TryGetProperty("historyRetentionDays", out var retention));
        Assert.True(settings.TryGetProperty("activeVocabularyProfile", out var profile));
        Assert.True(settings.TryGetProperty("microphoneId", out var microphone));
        Assert.True(settings.TryGetProperty("vadEnabled", out var vadEnabled));
        Assert.True(settings.TryGetProperty("vadAutoStop", out var vadAutoStop));
        Assert.True(settings.TryGetProperty("vadTrailingSilenceMs", out var vadTrailingSilenceMs));
        Assert.True(hotkey.GetBoolean());
        Assert.Equal(30, retention.GetInt32());
        Assert.Equal("general", profile.GetString());
        Assert.Equal("device-α", microphone.GetString());
        Assert.True(vadEnabled.GetBoolean());
        Assert.True(vadAutoStop.GetBoolean());
        Assert.Equal(2200, vadTrailingSilenceMs.GetInt32());
        Assert.Equal(7, report.ExportedSettings);
        var serialized = json.RootElement.GetRawText();
        Assert.DoesNotContain("api-secret-marker", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("cloud_consent", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("license-secret-marker", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("runtime-marker", serialized, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExportVadOmitsTupleWhenNoVadRowsExistAndRetainsUnrelatedSettings()
    {
        var paths = new AppPaths(Path.Combine(_root, "native-vad-absent"));
        var store = new NativeStore(paths);
        await store.InitializeAsync();
        await store.SetSettingAsync("microphone", "device-absent");
        var output = Path.Combine(_root, "vad-absent.json");

        var report = await new NativeDataTransfer(paths).ExportAsync(output, DataTransferCategories.Settings);

        using var json = JsonDocument.Parse(await File.ReadAllBytesAsync(output));
        var settings = json.RootElement.GetProperty("settings");
        Assert.False(settings.TryGetProperty("vadEnabled", out _));
        Assert.False(settings.TryGetProperty("vadAutoStop", out _));
        Assert.False(settings.TryGetProperty("vadTrailingSilenceMs", out _));
        Assert.Equal("device-absent", settings.GetProperty("microphoneId").GetString());
        Assert.Equal(1, report.ExportedSettings);
    }

    [Fact]
    public async Task ExportVadUsesSharedParserDefaultsForPartialTuple()
    {
        var paths = new AppPaths(Path.Combine(_root, "native-vad-partial"));
        var store = new NativeStore(paths);
        await store.InitializeAsync();
        await store.SetSettingAsync(RecorderVadSettings.EnabledKey, "true");
        var output = Path.Combine(_root, "vad-partial.json");

        var report = await new NativeDataTransfer(paths).ExportAsync(output, DataTransferCategories.Settings);

        using var json = JsonDocument.Parse(await File.ReadAllBytesAsync(output));
        var settings = json.RootElement.GetProperty("settings");
        Assert.True(settings.TryGetProperty("vadEnabled", out var vadEnabled));
        Assert.True(settings.TryGetProperty("vadAutoStop", out var vadAutoStop));
        Assert.True(settings.TryGetProperty("vadTrailingSilenceMs", out var vadTrailingSilenceMs));
        Assert.True(vadEnabled.GetBoolean());
        Assert.False(vadAutoStop.GetBoolean());
        Assert.Equal(2200, vadTrailingSilenceMs.GetInt32());
        Assert.Equal(3, report.ExportedSettings);
    }

    [Theory]
    [InlineData(RecorderVadSettings.AutoStopKey, "TRUE")]
    [InlineData(RecorderVadSettings.TrailingSilenceMsKey, "199")]
    [InlineData(RecorderVadSettings.TrailingSilenceMsKey, "10001")]
    public async Task ExportVadOmitsEntireTupleForMalformedOrOutOfRangeCompanion(string invalidKey, string invalidValue)
    {
        var paths = new AppPaths(Path.Combine(_root, "native-vad-invalid-" + invalidKey));
        var store = new NativeStore(paths);
        await store.InitializeAsync();
        await store.SetSettingAsync("microphone", "safe-unrelated");
        await store.SetSettingAsync(RecorderVadSettings.EnabledKey, "true");
        await store.SetSettingAsync(invalidKey, invalidValue);
        var output = Path.Combine(_root, "vad-invalid-" + invalidKey + ".json");

        var report = await new NativeDataTransfer(paths).ExportAsync(output, DataTransferCategories.Settings);

        using var json = JsonDocument.Parse(await File.ReadAllBytesAsync(output));
        var settings = json.RootElement.GetProperty("settings");
        Assert.False(settings.TryGetProperty("vadEnabled", out _));
        Assert.False(settings.TryGetProperty("vadAutoStop", out _));
        Assert.False(settings.TryGetProperty("vadTrailingSilenceMs", out _));
        Assert.Equal("safe-unrelated", settings.GetProperty("microphoneId").GetString());
        Assert.Equal(1, report.ExportedSettings);
        Assert.DoesNotContain(invalidValue, settings.GetRawText(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(RecorderVadSettings.TrailingSilenceMsKey)]
    [InlineData(RecorderVadSettings.AutoStopKey)]
    public async Task ExportVadOmitsEntireTupleForOversizedCompanionWithoutExposingItsValue(string oversizedKey)
    {
        var paths = new AppPaths(Path.Combine(_root, "native-vad-oversized-" + oversizedKey));
        var store = new NativeStore(paths);
        await store.InitializeAsync();
        await store.SetSettingAsync("microphone", "safe-oversized");
        await store.SetSettingAsync(RecorderVadSettings.EnabledKey, "true");
        var oversized = new string('9', 1025);
        await store.SetSettingAsync(oversizedKey, oversized);
        var output = Path.Combine(_root, "vad-oversized-" + oversizedKey + ".json");

        var report = await new NativeDataTransfer(paths).ExportAsync(output, DataTransferCategories.Settings);

        using var json = JsonDocument.Parse(await File.ReadAllBytesAsync(output));
        var settings = json.RootElement.GetProperty("settings");
        Assert.False(settings.TryGetProperty("vadEnabled", out _));
        Assert.False(settings.TryGetProperty("vadAutoStop", out _));
        Assert.False(settings.TryGetProperty("vadTrailingSilenceMs", out _));
        Assert.Equal("safe-oversized", settings.GetProperty("microphoneId").GetString());
        Assert.Equal(1, report.ExportedSettings);
        Assert.DoesNotContain(oversized, json.RootElement.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExportVadOmitsSettingsWhenSettingsCategoryIsNotSelected()
    {
        var paths = new AppPaths(Path.Combine(_root, "native-vad-category"));
        var store = new NativeStore(paths);
        await store.InitializeAsync();
        await store.SetSettingAsync(RecorderVadSettings.EnabledKey, "true");
        var output = Path.Combine(_root, "vad-category.json");

        var report = await new NativeDataTransfer(paths).ExportAsync(output, DataTransferCategories.Vocabulary);

        using var json = JsonDocument.Parse(await File.ReadAllBytesAsync(output));
        Assert.False(json.RootElement.TryGetProperty("settings", out _));
        Assert.Equal(0, report.ExportedSettings);
    }

    [Fact]
    public async Task ExportRefusesOverwriteDatabaseInputAndEmptySelection()
    {
        var paths = new AppPaths(Path.Combine(_root, "native"));
        await new NativeStore(paths).InitializeAsync();
        var transfer = new NativeDataTransfer(paths);
        var existing = Path.Combine(_root, "existing.json");
        await File.WriteAllTextAsync(existing, "keep");

        await Assert.ThrowsAsync<IOException>(() => transfer.ExportAsync(existing, DataTransferCategories.History));
        await Assert.ThrowsAsync<ArgumentException>(() => transfer.ExportAsync(paths.Database, DataTransferCategories.History));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => transfer.ExportAsync(Path.Combine(_root, "none.json"), DataTransferCategories.None));
        Assert.Equal("keep", await File.ReadAllTextAsync(existing));
    }

    [Fact]
    public async Task ImportRefusesNativeDatabaseAsItsOwnLegacyInput()
    {
        var paths = new AppPaths(Path.Combine(_root, "native"));
        await new NativeStore(paths).InitializeAsync();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            new NativeDataTransfer(paths).ImportLegacyAsync(paths.Database, DataTransferCategories.History));
    }

    [Fact]
    public async Task ImportHasNoNormalHistoryCapAndInterpretsNaiveTimesInSelectedLocalZone()
    {
        await using var source = await LegacyFixture.CreateAsync(Path.Combine(_root, "legacy.db"));
        await source.AddManyRecordsAsync(1_005);
        await source.AddRecordAsync("naive", "transcript", "time", null, null, "2025-01-02T03:04:05");
        var paths = new AppPaths(Path.Combine(_root, "native"));
        var fixtureZone = TimeZoneInfo.CreateCustomTimeZone("Fixture UTC-5", TimeSpan.FromHours(-5), "Fixture UTC-5", "Fixture UTC-5");

        var report = await new NativeDataTransfer(paths).ImportLegacyAsync(source.Path, new LegacyImportOptions
        {
            Categories = DataTransferCategories.History,
            LegacyLocalTimeZone = fixtureZone
        });

        var all = await ReadAllTranscriptsAsync(paths.Database);
        Assert.Equal(1_006, report.ImportedHistory);
        Assert.Equal(1_006, all.Count);
        Assert.Equal(DateTimeOffset.Parse("2025-01-02T08:04:05Z"), Assert.Single(all, item => item.Text == "time").CreatedUtc);
    }

    [Fact]
    public async Task RowAndPayloadBoundsFailWithoutPartialDestinationRows()
    {
        await using var source = await LegacyFixture.CreateAsync(Path.Combine(_root, "legacy.db"));
        await source.AddRecordAsync("r1", "transcript", "one", null, null, "2025-01-02T03:04:05Z");
        await source.AddRecordAsync("r2", "transcript", "two", null, null, "2025-01-02T03:04:06Z");
        var rowPaths = new AppPaths(Path.Combine(_root, "row-native"));
        await Assert.ThrowsAsync<InvalidDataException>(() => new NativeDataTransfer(rowPaths).ImportLegacyAsync(source.Path, new LegacyImportOptions
        {
            Categories = DataTransferCategories.History,
            MaxRowsPerCategory = 1
        }));
        Assert.False(File.Exists(rowPaths.Database));

        var payloadPaths = new AppPaths(Path.Combine(_root, "payload-native"));
        await Assert.ThrowsAsync<InvalidDataException>(() => new NativeDataTransfer(payloadPaths).ImportLegacyAsync(source.Path, new LegacyImportOptions
        {
            Categories = DataTransferCategories.History,
            MaxPayloadBytes = 2
        }));
        Assert.Empty(await new NativeStore(payloadPaths).ListTranscriptsAsync());
        Assert.Empty(await ReadMappingsAsync(payloadPaths.Database));
    }

    [Fact]
    public async Task HardlinkAliasToNativeDestinationIsRejectedBeforeAnyWrite()
    {
        await using var source = await LegacyFixture.CreateAsync(Path.Combine(_root, "legacy.db"));
        await source.AddRecordAsync("r1", "transcript", "source stays intact", null, null, "2025-01-02T03:04:05Z");
        var beforeDatabase = Hash(source.Path); var beforeWal = Hash(source.Path + "-wal");
        var paths = new AppPaths(Path.Combine(_root, "native")); paths.EnsureCreated();
        Assert.True(CreateHardLink(paths.Database, source.Path, IntPtr.Zero), $"CreateHardLink failed: {Marshal.GetLastWin32Error()}");

        await Assert.ThrowsAsync<ArgumentException>(() =>
            new NativeDataTransfer(paths).ImportLegacyAsync(source.Path, DataTransferCategories.History));

        Assert.Equal(beforeDatabase, Hash(source.Path)); Assert.Equal(beforeWal, Hash(source.Path + "-wal"));
        var command = source.Connection.CreateCommand(); command.CommandText = "SELECT value FROM schema_info WHERE key='version'";
        Assert.Equal("5", await command.ExecuteScalarAsync());
        Assert.False(Directory.Exists(Path.Combine(paths.Root, "Backups")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SubstantialOversizedIdOrContentIsRejectedBeforeRawProjectionWithBoundedNativeAllocation(bool oversizedId)
    {
        await using var source = await LegacyFixture.CreateAsync(Path.Combine(_root, "legacy.db"));
        const int oversizedBytes = 12 * 1024 * 1024;
        await source.AddRecordAsync(
            oversizedId ? new string('i', oversizedBytes) : "normal-id",
            oversizedId ? "reference" : "transcript",
            oversizedId ? "ignored" : new string('c', oversizedBytes),
            "preview",
            oversizedId ? "ignored.txt" : null,
            "2025-01-02T03:04:05Z");
        var paths = new AppPaths(Path.Combine(_root, "native"));
        var stages = new List<string>();
        var nativeBefore = 0; var allocationMeasurementStarted = false;

        await Assert.ThrowsAsync<InvalidDataException>(() => new NativeDataTransfer(paths).ImportLegacyAsync(source.Path, new LegacyImportOptions
        {
            Categories = DataTransferCategories.History,
            MaxSourceBytes = 128L * 1024 * 1024,
            MaxFieldBytes = 64 * 1024,
            MaxPayloadBytes = 64L * 1024 * 1024,
            ProgressCallback = (progress, ignoredCancellation) =>
            {
                stages.Add(progress.Category);
                if (progress.Category == "length-validation-start")
                {
                    Assert.Equal(SQLitePCL.raw.SQLITE_OK, SQLitePCL.raw.sqlite3_status(SQLitePCL.raw.SQLITE_STATUS_MEMORY_USED, out nativeBefore, out _, 1));
                    allocationMeasurementStarted = true;
                }
                return ValueTask.CompletedTask;
            }
        }));

        Assert.True(allocationMeasurementStarted);
        Assert.Equal(SQLitePCL.raw.SQLITE_OK, SQLitePCL.raw.sqlite3_status(SQLitePCL.raw.SQLITE_STATUS_MEMORY_USED, out _, out var nativeHighWater, 0));
        Assert.InRange(nativeHighWater - nativeBefore, 0, 8 * 1024 * 1024);
        Assert.DoesNotContain("history-values", stages);
        Assert.Empty(await new NativeStore(paths).ListTranscriptsAsync());
        Assert.Empty(await ReadMappingsAsync(paths.Database));
    }

    [Fact]
    public async Task SourceSizeLimitIncludesLargeUnrelatedTablesBeforeNativeWrites()
    {
        await using var source = await LegacyFixture.CreateAsync(Path.Combine(_root, "legacy.db"));
        await source.AddRecordAsync("small", "transcript", "small", null, null, "2025-01-02T03:04:05Z");
        await source.AddUnrelatedBlobAsync(2 * 1024 * 1024);
        var paths = new AppPaths(Path.Combine(_root, "native"));

        await Assert.ThrowsAsync<InvalidDataException>(() => new NativeDataTransfer(paths).ImportLegacyAsync(source.Path, new LegacyImportOptions
        {
            Categories = DataTransferCategories.History,
            MaxSourceBytes = 256 * 1024
        }));

        Assert.False(File.Exists(paths.Database));
        Assert.False(Directory.Exists(Path.Combine(paths.Root, "Backups")));
    }

    [Fact]
    public async Task CancellationDuringIncrementalBackupRemovesIncompleteBackupAndPreservesSource()
    {
        await using var source = await LegacyFixture.CreateAsync(Path.Combine(_root, "legacy.db"));
        await source.AddRecordAsync("small", "transcript", "small", null, null, "2025-01-02T03:04:05Z");
        await source.AddUnrelatedBlobAsync(4 * 1024 * 1024);
        var beforeDatabase = Hash(source.Path); var beforeWal = Hash(source.Path + "-wal");
        var paths = new AppPaths(Path.Combine(_root, "native")); var cancellation = new CancellationTokenSource();
        var options = new LegacyImportOptions
        {
            Categories = DataTransferCategories.History,
            ProgressCallback = (progress, _) =>
            {
                if (progress.Category == "legacy-backup") cancellation.Cancel();
                return ValueTask.CompletedTask;
            }
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new NativeDataTransfer(paths).ImportLegacyAsync(source.Path, options, cancellation.Token));

        Assert.Equal(beforeDatabase, Hash(source.Path)); Assert.Equal(beforeWal, Hash(source.Path + "-wal"));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(paths.Root, "Backups"), "legacy-*.db"));
    }

    [Fact]
    public async Task ExportFlushesBoundedChunksAndDeletesOutputWhenFlushCallbackFails()
    {
        var paths = new AppPaths(Path.Combine(_root, "native")); var store = new NativeStore(paths); await store.InitializeAsync();
        for (var index = 0; index < 40; index++)
            await store.AddTranscriptAsync(new($"t-{index}", new string('x', 80), DateTimeOffset.UtcNow.AddSeconds(index), "local"));
        var successful = Path.Combine(_root, "chunked.json"); var flushes = new List<NativeExportFlushProgress>();
        var transfer = new NativeDataTransfer(paths);

        await transfer.ExportAsync(successful, new NativeExportOptions
        {
            Categories = DataTransferCategories.History,
            FlushThresholdBytes = 256,
            FlushProgressCallback = (progress, _) => { flushes.Add(progress); return ValueTask.CompletedTask; }
        });

        Assert.True(flushes.Count > 1);
        Assert.All(flushes, progress => Assert.InRange(progress.PendingBytesBeforeFlush, 256, 768));
        using (JsonDocument.Parse(await File.ReadAllTextAsync(successful))) { }

        var failed = Path.Combine(_root, "failed.json");
        var failedFlushes = 0;
        await Assert.ThrowsAsync<IOException>(() => transfer.ExportAsync(failed, new NativeExportOptions
        {
            Categories = DataTransferCategories.History,
            FlushThresholdBytes = 128,
            FlushProgressCallback = (_, _) =>
            {
                failedFlushes++;
                if (failedFlushes == 1) return ValueTask.CompletedTask;
                Assert.True(new FileInfo(failed).Length > 0);
                return ValueTask.FromException(new IOException("synthetic export write failure"));
            }
        }));
        Assert.Equal(2, failedFlushes);
        Assert.False(File.Exists(failed));
    }

    [Fact]
    public async Task ExportCancellationAfterPartialWriteDeletesOwnedOutputAndPreservesCancellation()
    {
        var paths = await CreateExportFixtureAsync("cancel selected text");
        var store = new NativeStore(paths);
        for (var index = 0; index < 8; index++)
            await store.AddTranscriptAsync(new($"cancel-{index}", new string('c', 80), DateTimeOffset.UtcNow.AddSeconds(index), "local"));
        var output = Path.Combine(_root, "cancelled.json");
        using var cancellation = new CancellationTokenSource();
        var flushes = 0;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new NativeDataTransfer(paths).ExportAsync(output, new NativeExportOptions
        {
            Categories = DataTransferCategories.History,
            FlushThresholdBytes = 1,
            FlushProgressCallback = (_, _) =>
            {
                flushes++;
                if (flushes == 1) return ValueTask.CompletedTask;
                Assert.True(new FileInfo(output).Length > 0);
                cancellation.Cancel();
                return ValueTask.CompletedTask;
            }
        }, cancellation.Token));

        Assert.Equal(2, flushes);
        Assert.False(File.Exists(output));
    }

    [Fact]
    public async Task ExportReplacementAfterOutputCloseSurvivesWithSanitizedIncompleteOutcome()
    {
        var paths = await CreateExportFixtureAsync("selected private transcript");
        var output = Path.Combine(_root, "replacement.json");
        var displaced = Path.Combine(_root, "displaced-partial.json");
        var options = FailingExportOptions(
            new NativeExportTestHooks(BeforeCleanupAsync: _ =>
            {
                File.Move(output, displaced);
                File.WriteAllText(output, "replacement bytes");
                return ValueTask.CompletedTask;
            }));

        var error = await Assert.ThrowsAsync<NativeExportIncompleteException>(() =>
            new NativeDataTransfer(paths).ExportAsync(output, options));

        Assert.False(error.WasCancelled);
        Assert.Equal(NativeExportIncompleteException.FixedMessage, error.Message);
        Assert.Null(error.InnerException);
        Assert.Equal("replacement bytes", await File.ReadAllTextAsync(output));
        Assert.DoesNotContain("selected private transcript", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(output, error.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExportHardlinkAddedAfterClosePreservesBothNamesWithIncompleteOutcome()
    {
        var paths = await CreateExportFixtureAsync("hardlink selected text");
        var output = Path.Combine(_root, "hardlink.json");
        var alias = Path.Combine(_root, "hardlink-alias.json");
        var options = FailingExportOptions(
            new NativeExportTestHooks(BeforeCleanupAsync: _ =>
            {
                Assert.True(CreateHardLink(alias, output, IntPtr.Zero), $"CreateHardLink failed: {Marshal.GetLastWin32Error()}");
                return ValueTask.CompletedTask;
            }));

        await Assert.ThrowsAsync<NativeExportIncompleteException>(() =>
            new NativeDataTransfer(paths).ExportAsync(output, options));

        Assert.True(File.Exists(output));
        Assert.True(File.Exists(alias));
    }

    [Fact]
    public async Task ExportCancellationWithUnconfirmedCleanupReportsCancelledIncompleteOutcome()
    {
        var paths = await CreateExportFixtureAsync(new string('c', 160));
        var output = Path.Combine(_root, "cancelled-preserved.json");
        var alias = Path.Combine(_root, "cancelled-preserved-alias.json");
        using var cancellation = new CancellationTokenSource();
        var options = new NativeExportOptions
        {
            Categories = DataTransferCategories.History,
            FlushThresholdBytes = 1,
            FlushProgressCallback = (_, _) =>
            {
                cancellation.Cancel();
                return ValueTask.CompletedTask;
            },
            TestHooks = new NativeExportTestHooks(BeforeCleanupAsync: _ =>
            {
                Assert.True(CreateHardLink(alias, output, IntPtr.Zero), $"CreateHardLink failed: {Marshal.GetLastWin32Error()}");
                return ValueTask.CompletedTask;
            })
        };

        var error = await Assert.ThrowsAsync<NativeExportIncompleteException>(() =>
            new NativeDataTransfer(paths).ExportAsync(output, options, cancellation.Token));

        Assert.True(error.WasCancelled);
        Assert.Equal(NativeExportIncompleteException.FixedMessage, error.Message);
        Assert.True(File.Exists(output));
        Assert.True(File.Exists(alias));
    }

    [Fact]
    public async Task ExportDeleteSharingConflictPreservesOutputWithoutRetryOrHandleLeak()
    {
        var paths = await CreateExportFixtureAsync("sharing selected text");
        var output = Path.Combine(_root, "sharing.json");
        FileStream? blocker = null;
        var hookCalls = 0;
        var options = FailingExportOptions(
            new NativeExportTestHooks(BeforeCleanupAsync: _ =>
            {
                hookCalls++;
                blocker = new FileStream(output, FileMode.Open, FileAccess.Read, FileShare.Read);
                return ValueTask.CompletedTask;
            }));

        try
        {
            await Assert.ThrowsAsync<NativeExportIncompleteException>(() =>
                new NativeDataTransfer(paths).ExportAsync(output, options));
            Assert.Equal(1, hookCalls);
            Assert.True(File.Exists(output));
        }
        finally
        {
            blocker?.Dispose();
        }

        using var exclusive = new FileStream(output, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Fact]
    public async Task ExportUnknownIdentityStopsBeforeContentAndPreservesPossibleEmptyArtifact()
    {
        var paths = await CreateExportFixtureAsync("must never reach output");
        var output = Path.Combine(_root, "unknown-identity.json");
        var options = new NativeExportOptions
        {
            Categories = DataTransferCategories.History,
            TestHooks = new NativeExportTestHooks(
                IdentityReader: _ => throw new IOException("private identity detail: must never reach output"))
        };

        var error = await Assert.ThrowsAsync<NativeExportIncompleteException>(() =>
            new NativeDataTransfer(paths).ExportAsync(output, options));

        Assert.False(error.WasCancelled);
        Assert.Equal(NativeExportIncompleteException.FixedMessage, error.Message);
        Assert.Null(error.InnerException);
        Assert.True(File.Exists(output));
        Assert.Equal(0, new FileInfo(output).Length);
        Assert.DoesNotContain("must never reach output", error.ToString(), StringComparison.Ordinal);
        using var exclusive = new FileStream(output, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Fact]
    public async Task ExportOutputDisposalFailureStillClosesHandleAndDeletesConfirmedArtifact()
    {
        var paths = await CreateExportFixtureAsync("dispose selected text");
        var output = Path.Combine(_root, "dispose-confirmed.json");
        var closeFailure = new IOException("synthetic output close failure");
        var options = new NativeExportOptions
        {
            Categories = DataTransferCategories.History,
            TestHooks = new NativeExportTestHooks(AfterOutputClosedAsync: () => ValueTask.FromException(closeFailure))
        };

        var error = await Assert.ThrowsAsync<IOException>(() =>
            new NativeDataTransfer(paths).ExportAsync(output, options));

        Assert.Same(closeFailure, error);
        Assert.False(File.Exists(output));
    }

    [Fact]
    public async Task ExportOutputDisposalFailureWithHardlinkReturnsIncompleteOutcomeAfterClosingRealHandle()
    {
        var paths = await CreateExportFixtureAsync("dispose selected text");
        var output = Path.Combine(_root, "dispose-preserved.json");
        var alias = Path.Combine(_root, "dispose-preserved-alias.json");
        var options = new NativeExportOptions
        {
            Categories = DataTransferCategories.History,
            TestHooks = new NativeExportTestHooks(
                AfterOutputClosedAsync: () => ValueTask.FromException(new IOException("synthetic output close failure")),
                BeforeCleanupAsync: _ =>
                {
                    Assert.True(CreateHardLink(alias, output, IntPtr.Zero), $"CreateHardLink failed: {Marshal.GetLastWin32Error()}");
                    return ValueTask.CompletedTask;
                })
        };

        await Assert.ThrowsAsync<NativeExportIncompleteException>(() =>
            new NativeDataTransfer(paths).ExportAsync(output, options));

        Assert.True(File.Exists(output));
        Assert.True(File.Exists(alias));
        using var exclusive = new FileStream(output, FileMode.Open, FileAccess.ReadWrite, FileShare.Read | FileShare.Write | FileShare.Delete);
    }

    [Fact]
    public async Task SuccessfulExportClosesOutputAndRetainsValidJsonWithoutCleanup()
    {
        var paths = await CreateExportFixtureAsync("successful selected text");
        var output = Path.Combine(_root, "success-closed.json");

        var report = await new NativeDataTransfer(paths).ExportAsync(output, DataTransferCategories.History);

        Assert.Equal(1, report.ExportedHistory);
        using (var exclusive = new FileStream(output, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        using (var json = JsonDocument.Parse(exclusive))
            Assert.Equal("successful selected text", json.RootElement.GetProperty("history")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task ExportThroughDirectoryAliasUsesResolvedIdentityForConfirmedCleanupWhereSupported()
    {
        var paths = await CreateExportFixtureAsync("alias selected text");
        var physical = Path.Combine(_root, "physical-export");
        var alias = Path.Combine(_root, "alias-export");
        Directory.CreateDirectory(physical);
        try { Directory.CreateSymbolicLink(alias, physical); }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or PlatformNotSupportedException) { return; }
        var output = Path.Combine(alias, "failed.json");
        string? capturedPhysicalPath = null;
        var options = FailingExportOptions(
            new NativeExportTestHooks(BeforeCleanupAsync: artifact =>
            {
                capturedPhysicalPath = artifact.Path;
                return ValueTask.CompletedTask;
            }));

        await Assert.ThrowsAsync<IOException>(() => new NativeDataTransfer(paths).ExportAsync(output, options));

        Assert.Equal(Path.Combine(physical, "failed.json"), capturedPhysicalPath, ignoreCase: true);
        Assert.False(File.Exists(output));
    }

    private async Task<AppPaths> CreateExportFixtureAsync(string text)
    {
        var paths = new AppPaths(Path.Combine(_root, "native-" + Guid.NewGuid().ToString("N")));
        var store = new NativeStore(paths);
        await store.InitializeAsync();
        await store.AddTranscriptAsync(new(Guid.NewGuid().ToString("N"), text, DateTimeOffset.UtcNow, "local"));
        return paths;
    }

    private static NativeExportOptions FailingExportOptions(NativeExportTestHooks? hooks = null) => new()
    {
        Categories = DataTransferCategories.History,
        FlushThresholdBytes = 1,
        FlushProgressCallback = (_, _) => ValueTask.FromException(new IOException("synthetic export failure")),
        TestHooks = hooks
    };

    private static string Hash(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static async Task<IReadOnlyList<string>> ReadMappingsAsync(string database)
    {
        await using var connection = new SqliteConnection($"Data Source={database};Mode=ReadOnly");
        await connection.OpenAsync();
        var command = connection.CreateCommand();
        command.CommandText = "SELECT source_table || ':' || legacy_id FROM data_import_map ORDER BY source_table,legacy_id";
        var values = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) values.Add(reader.GetString(0));
        return values;
    }

    private static async Task<IReadOnlyList<TranscriptRecord>> ReadAllTranscriptsAsync(string database)
    {
        await using var connection = new SqliteConnection($"Data Source={database};Mode=ReadOnly");
        await connection.OpenAsync();
        var command = connection.CreateCommand();
        command.CommandText = "SELECT id,text,created_utc,provider_id FROM transcripts ORDER BY id";
        var values = new List<TranscriptRecord>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) values.Add(new(reader.GetString(0), reader.GetString(1), DateTimeOffset.Parse(reader.GetString(2)), reader.GetString(3)));
        return values;
    }

    private sealed class LegacyFixture : IAsyncDisposable
    {
        private readonly SqliteConnection _writer;
        private LegacyFixture(string path, SqliteConnection writer) { Path = path; _writer = writer; }
        public string Path { get; }
        public SqliteConnection Connection => _writer;

        public static async Task<LegacyFixture> CreateAsync(string path, string version = "5")
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            var writer = new SqliteConnection($"Data Source={path};Pooling=False");
            await writer.OpenAsync();
            var command = writer.CreateCommand();
            command.CommandText = "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0;";
            await command.ExecuteNonQueryAsync();
            command.CommandText = """
                CREATE TABLE schema_info(key TEXT PRIMARY KEY,value TEXT NOT NULL);
                INSERT INTO schema_info VALUES('version',$version);
                CREATE TABLE settings(key TEXT PRIMARY KEY,value TEXT NOT NULL,updated_at TEXT NOT NULL);
                CREATE TABLE records(id TEXT PRIMARY KEY,type TEXT NOT NULL,content TEXT,content_preview TEXT,file_path TEXT,created_at TEXT NOT NULL);
                CREATE TABLE vocabulary(id INTEGER PRIMARY KEY,profile TEXT,spoken TEXT,replacement TEXT);
                CREATE TABLE snippets(id TEXT PRIMARY KEY,name TEXT,content TEXT);
                """;
            command.Parameters.AddWithValue("$version", version);
            await command.ExecuteNonQueryAsync();
            return new(path, writer);
        }

        public Task AddRecordAsync(string id, string type, string? content, string? preview, string? filePath, string createdAt) => ExecuteAsync(
            "INSERT INTO records(id,type,content,content_preview,file_path,created_at) VALUES($id,$type,$content,$preview,$file,$created)",
            ("$id", id), ("$type", type), ("$content", content), ("$preview", preview), ("$file", filePath), ("$created", createdAt));

        public Task AddVocabularyAsync(long id, string? profile, string? spoken, string? replacement) => ExecuteAsync(
            "INSERT INTO vocabulary(id,profile,spoken,replacement) VALUES($id,$profile,$spoken,$replacement)",
            ("$id", id), ("$profile", profile), ("$spoken", spoken), ("$replacement", replacement));

        public Task AddSnippetAsync(string id, string? name, string? content) => ExecuteAsync(
            "INSERT INTO snippets(id,name,content) VALUES($id,$name,$content)", ("$id", id), ("$name", name), ("$content", content));

        public Task AddSettingAsync(string key, string value) => ExecuteAsync(
            "INSERT INTO settings(key,value,updated_at) VALUES($key,$value,'2025-01-01T00:00:00')", ("$key", key), ("$value", value));

        public Task UpdateRecordContentAsync(string id, string content) => ExecuteAsync(
            "UPDATE records SET content=$content WHERE id=$id", ("$content", content), ("$id", id));

        public async Task AddManyRecordsAsync(int count)
        {
            await using var transaction = await _writer.BeginTransactionAsync();
            for (var index = 0; index < count; index++)
            {
                var command = _writer.CreateCommand(); command.Transaction = (SqliteTransaction)transaction;
                command.CommandText = "INSERT INTO records(id,type,content,created_at) VALUES($id,'transcript',$content,'2025-01-01T00:00:00Z')";
                command.Parameters.AddWithValue("$id", $"many-{index}"); command.Parameters.AddWithValue("$content", $"text-{index}");
                await command.ExecuteNonQueryAsync();
            }
            await transaction.CommitAsync();
        }

        public async Task AddUnrelatedBlobAsync(int byteCount)
        {
            var command = _writer.CreateCommand();
            command.CommandText = "CREATE TABLE IF NOT EXISTS unrelated(payload BLOB NOT NULL); INSERT INTO unrelated(payload) VALUES(zeroblob($bytes));";
            command.Parameters.AddWithValue("$bytes", byteCount); await command.ExecuteNonQueryAsync();
        }

        private async Task ExecuteAsync(string sql, params (string Name, object? Value)[] values)
        {
            var command = _writer.CreateCommand(); command.CommandText = sql;
            foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
            await command.ExecuteNonQueryAsync();
        }

        public async ValueTask DisposeAsync() => await _writer.DisposeAsync();
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string newFileName, string existingFileName, IntPtr securityAttributes);
}

[CollectionDefinition("NativeDataTransferSerial", DisableParallelization = true)]
public sealed class NativeDataTransferSerialCollection;
