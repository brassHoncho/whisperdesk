using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace WhisperDesk.Core;

public sealed record NativeRestorePreview(
    DataTransferCategories AvailableCategories,
    int HistoryRows,
    int VocabularyRows,
    int SnippetRows,
    int SettingValues);

public sealed record NativeRestoreReport(
    int ImportedHistory,
    int ImportedVocabulary,
    int ImportedSnippets,
    int AppliedSettings,
    int AlreadyPresentHistory,
    int AlreadyImportedVocabulary,
    int AlreadyImportedSnippets,
    string SourceBackupFileName,
    string NativeBackupFileName);

public sealed class NativeRestoreOutcomeUncertainException : IOException
{
    internal NativeRestoreOutcomeUncertainException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>A validated, private, locked snapshot of one native JSON export.</summary>
public sealed class NativeRestorePlan : IAsyncDisposable
{
    private readonly FileStream _snapshot;
    private bool _keepSnapshot;
    private bool _disposed;
    private readonly SemaphoreSlim _useGate = new(1, 1);

    internal NativeRestorePlan(string ownerRoot, string snapshotPath, FileStream snapshot, string sourceId, NativeRestorePreview preview)
    {
        OwnerRoot = ownerRoot;
        SnapshotPath = snapshotPath;
        _snapshot = snapshot;
        SourceId = sourceId;
        Preview = preview;
    }

    public NativeRestorePreview Preview { get; }
    internal string OwnerRoot { get; }
    internal string SnapshotPath { get; }
    internal string SourceId { get; }
    internal FileStream Snapshot => !_disposed ? _snapshot : throw new ObjectDisposedException(nameof(NativeRestorePlan));
    internal SemaphoreSlim UseGate => _useGate;
    internal void KeepSnapshot() => _keepSnapshot = true;

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await _snapshot.DisposeAsync().ConfigureAwait(false);
        _useGate.Dispose();
        if (!_keepSnapshot)
            try { File.Delete(SnapshotPath); } catch { /* An incomplete private snapshot may need manual cleanup. */ }
    }
}

public sealed partial class NativeDataTransfer
{
    private const long MaxNativeJsonBytes = 1024L * 1024 * 1024;
    private const int MaxNativeJsonRows = 100_000;
    private const int MaxNativeJsonFieldBytes = 8 * 1024 * 1024;
    private const long MaxNativeJsonPayloadBytes = 256L * 1024 * 1024;

    public async Task<NativeRestorePlan> PrepareNativeRestoreAsync(string sourceFile, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sourceFile)) throw new ArgumentException("Select a native JSON export.", nameof(sourceFile));
        var fullPath = Path.GetFullPath(sourceFile);
        if (!File.Exists(fullPath)) throw new FileNotFoundException("The selected export does not exist.", fullPath);
        var sourceIdentity = PhysicalFileIdentity.ResolveExistingFile(fullPath);
        if (PhysicalFileIdentity.RefersToSameFile(sourceIdentity, _paths.Database))
            throw new ArgumentException("The native database cannot be used as an export source.", nameof(sourceFile));
        ValidateSourceSize(sourceIdentity.FinalPath, MaxNativeJsonBytes);

        var backupDirectory = Path.Combine(_paths.Root, "Backups");
        Directory.CreateDirectory(backupDirectory);
        var snapshotPath = Path.Combine(backupDirectory, $"native-export-{DateTimeOffset.UtcNow:yyyyMMddTHHmmssfffZ}-{Guid.NewGuid():N}.json");
        FileStream? snapshot = null;
        try
        {
            await using (var source = new FileStream(sourceIdentity.FinalPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous))
            await using (var output = new FileStream(snapshotPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous))
            {
                if (source.Length > MaxNativeJsonBytes) throw new InvalidDataException("The selected export exceeds the safe size limit.");
                var copied = 0L;
                var buffer = new byte[64 * 1024];
                while (true)
                {
                    var count = await source.ReadAsync(buffer, ct).ConfigureAwait(false);
                    if (count == 0) break;
                    copied = checked(copied + count);
                    if (copied > MaxNativeJsonBytes) throw new InvalidDataException("The selected export exceeds the safe size limit.");
                    await output.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
                }
                await output.FlushAsync(ct).ConfigureAwait(false);
            }
            snapshot = new FileStream(snapshotPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous);
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(snapshot, ct).ConfigureAwait(false)).ToLowerInvariant();
            snapshot.Position = 0;
            var preview = await ParseNativeExportAsync(snapshot, null, ct).ConfigureAwait(false);
            snapshot.Position = 0;
            return new NativeRestorePlan(Path.GetFullPath(_paths.Root), snapshotPath, snapshot, "native-json-v1-" + hash, preview);
        }
        catch
        {
            if (snapshot is not null) await snapshot.DisposeAsync().ConfigureAwait(false);
            try { File.Delete(snapshotPath); } catch { }
            throw;
        }
    }

    public async Task<NativeRestoreReport> RestoreNativeAsync(NativeRestorePlan plan, DataTransferCategories categories, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (!PathsEqual(plan.OwnerRoot, _paths.Root)) throw new ArgumentException("The restore plan belongs to another data location.", nameof(plan));
        if (categories == DataTransferCategories.None || (categories & ~plan.Preview.AvailableCategories) != 0)
            throw new ArgumentOutOfRangeException(nameof(categories), "Select at least one category included in the export.");
        if (!await plan.UseGate.WaitAsync(0, ct).ConfigureAwait(false))
            throw new InvalidOperationException("This restore plan is already in use.");
        try { return await RestoreNativeCoreAsync(plan, categories, ct).ConfigureAwait(false); }
        finally { plan.UseGate.Release(); }
    }

    private async Task<NativeRestoreReport> RestoreNativeCoreAsync(NativeRestorePlan plan, DataTransferCategories categories, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await new NativeStore(_paths).InitializeAsync(ct).ConfigureAwait(false);
        var nativeBackup = NewBackupPath(Path.Combine(_paths.Root, "Backups"), "native");
        await BackupSqliteAsync(_paths.Database, nativeBackup, DefaultMaxSourceBytes, "native-backup", null, ct).ConfigureAwait(false);
        var importedHistory = 0; var importedVocabulary = 0; var importedSnippets = 0; var appliedSettings = 0;
        var existingHistory = 0; var existingVocabulary = 0; var existingSnippets = 0;
        await using var destination = await OpenNativeAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await destination.BeginTransactionAsync(ct).ConfigureAwait(false);
        var commitStarted = false;
        try
        {
            var now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            await UpsertSourceAsync(destination, transaction, plan.SourceId, now, ct).ConfigureAwait(false);
            plan.Snapshot.Position = 0;
            var restoredSettings = new Dictionary<string, string>(StringComparer.Ordinal);
            var repeatPreview = await ParseNativeExportAsync(plan.Snapshot, async (category, ordinal, values) =>
            {
                if (!categories.HasFlag(category)) return;
                if (category == DataTransferCategories.History)
                {
                    var id = values["id"].StringValue!;
                    await using var existing = destination.CreateCommand();
                    existing.Transaction = transaction;
                    existing.CommandText = "SELECT text,created_utc,provider_id FROM transcripts WHERE id=$id";
                    existing.Parameters.AddWithValue("$id", id);
                    await using var reader = await existing.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    if (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        if (reader.GetString(0) != values["text"].StringValue || reader.GetString(1) != values["createdUtc"].StringValue || reader.GetString(2) != values["providerId"].StringValue)
                            throw new InvalidDataException("A transcript ID already exists with different content. Nothing was restored; keep the existing history or use a different destination.");
                        existingHistory++;
                    }
                    else
                    {
                        await reader.DisposeAsync().ConfigureAwait(false);
                        await ExecuteAsync(destination, transaction,
                            "INSERT INTO transcripts(id,text,created_utc,provider_id) VALUES($id,$text,$created,$provider)", ct,
                            ("$id", id), ("$text", values["text"].StringValue!), ("$created", values["createdUtc"].StringValue!), ("$provider", values["providerId"].StringValue!)).ConfigureAwait(false);
                        importedHistory++;
                    }
                    return;
                }
                var table = category == DataTransferCategories.Vocabulary ? "native_json_v1_vocabulary" : "native_json_v1_snippets";
                var sourceOrdinal = ordinal.ToString(CultureInfo.InvariantCulture);
                var mappedId = await ReadNativeRestoreMappingAsync(destination, transaction, plan.SourceId, table, sourceOrdinal, ct).ConfigureAwait(false);
                if (mappedId is not null && await MappedNativeRowMatchesAsync(destination, transaction, category, mappedId, values, ct).ConfigureAwait(false))
                {
                    if (category == DataTransferCategories.Vocabulary) existingVocabulary++; else existingSnippets++;
                    return;
                }
                long nativeId;
                if (category == DataTransferCategories.Vocabulary)
                {
                    nativeId = await InsertAndGetIdAsync(destination, transaction,
                        "INSERT INTO vocabulary(profile,spoken,replacement) VALUES($profile,$spoken,$replacement)", ct,
                        ("$profile", values["profile"].StringValue!), ("$spoken", values["spoken"].StringValue!), ("$replacement", values["replacement"].StringValue!)).ConfigureAwait(false);
                    importedVocabulary++;
                }
                else
                {
                    nativeId = await InsertAndGetIdAsync(destination, transaction,
                        "INSERT INTO snippets(name,content) VALUES($name,$content)", ct,
                        ("$name", values["name"].StringValue!), ("$content", values["content"].StringValue!)).ConfigureAwait(false);
                    importedSnippets++;
                }
                if (mappedId is null)
                    await InsertMappingAsync(destination, transaction, plan.SourceId, table, sourceOrdinal,
                        nativeId.ToString(CultureInfo.InvariantCulture), now, ct).ConfigureAwait(false);
                else
                    await ExecuteAsync(destination, transaction,
                        "UPDATE data_import_map SET native_id=$native,imported_utc=$now WHERE source_id=$source AND source_table=$table AND legacy_id=$ordinal", ct,
                        ("$native", nativeId.ToString(CultureInfo.InvariantCulture)), ("$now", now),
                        ("$source", plan.SourceId), ("$table", table), ("$ordinal", sourceOrdinal)).ConfigureAwait(false);
            }, ct, restoredSettings).ConfigureAwait(false);
            if (repeatPreview != plan.Preview) throw new InvalidDataException("The reviewed export snapshot changed; no data was restored.");
            if (categories.HasFlag(DataTransferCategories.Settings))
            {
                foreach (var (key, value) in restoredSettings)
                {
                    await ExecuteAsync(destination, transaction,
                        "INSERT INTO settings(key,value) VALUES($key,$value) ON CONFLICT(key) DO UPDATE SET value=excluded.value", ct,
                        ("$key", key), ("$value", value)).ConfigureAwait(false);
                    appliedSettings++;
                }
            }
            ct.ThrowIfCancellationRequested();
            commitStarted = true;
            // Cancellation is checked before commit. Once SQLite begins committing,
            // an exception may leave the durable outcome unknown to this process.
            try { await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception error)
            {
                plan.KeepSnapshot();
                throw new NativeRestoreOutcomeUncertainException(
                    "WhisperDesk could not confirm whether the restore committed. Restart and inspect the data before retrying.", error);
            }
            plan.KeepSnapshot();
            return new NativeRestoreReport(importedHistory, importedVocabulary, importedSnippets, appliedSettings,
                existingHistory, existingVocabulary, existingSnippets, Path.GetFileName(plan.SnapshotPath), Path.GetFileName(nativeBackup));
        }
        catch when (!commitStarted)
        {
            try { await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception error)
            {
                plan.KeepSnapshot();
                throw new NativeRestoreOutcomeUncertainException(
                    "WhisperDesk could not confirm rollback. Restart and inspect the data before retrying.", error);
            }
            throw;
        }
    }

    private static async Task<string?> ReadNativeRestoreMappingAsync(SqliteConnection connection, SqliteTransaction transaction,
        string sourceId, string table, string ordinal, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT native_id FROM data_import_map WHERE source_id=$source AND source_table=$table AND legacy_id=$ordinal";
        command.Parameters.AddWithValue("$source", sourceId);
        command.Parameters.AddWithValue("$table", table);
        command.Parameters.AddWithValue("$ordinal", ordinal);
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
    }

    private static async Task<bool> MappedNativeRowMatchesAsync(SqliteConnection connection, SqliteTransaction transaction,
        DataTransferCategories category, string nativeId, IReadOnlyDictionary<string, BoundedJsonToken> values, CancellationToken ct)
    {
        if (!long.TryParse(nativeId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id < 1)
            throw new InvalidDataException("An imported entry has an invalid native identity.");
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = category == DataTransferCategories.Vocabulary
            ? "SELECT profile,spoken,replacement FROM vocabulary WHERE id=$id"
            : "SELECT name,content FROM snippets WHERE id=$id";
        command.Parameters.AddWithValue("$id", id);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false)) return false;
        var same = category == DataTransferCategories.Vocabulary
            ? reader.GetString(0) == values["profile"].StringValue &&
              reader.GetString(1) == values["spoken"].StringValue &&
              reader.GetString(2) == values["replacement"].StringValue
            : reader.GetString(0) == values["name"].StringValue &&
              reader.GetString(1) == values["content"].StringValue;
        if (!same) throw new InvalidDataException("A previously restored entry was edited. Nothing was overwritten; resolve this conflict before restoring again.");
        return true;
    }

    private static async Task<NativeRestorePreview> ParseNativeExportAsync(
        Stream source,
        Func<DataTransferCategories, int, IReadOnlyDictionary<string, BoundedJsonToken>, Task>? onRow,
        CancellationToken ct,
        Dictionary<string, string>? restoredSettings = null)
    {
        var input = new BoundedJsonTokenStream(source);
        RequireType(await NextAsync(input, ct).ConfigureAwait(false), JsonTokenType.StartObject);
        var topLevel = new HashSet<string>(StringComparer.Ordinal);
        var available = DataTransferCategories.None;
        var declared = DataTransferCategories.None;
        var history = 0; var vocabulary = 0; var snippets = 0; var settingCount = 0;
        long decodedBytes = 0;
        while (true)
        {
            var property = await NextAsync(input, ct).ConfigureAwait(false);
            if (property.Type == JsonTokenType.EndObject) break;
            RequireType(property, JsonTokenType.PropertyName);
            var name = property.StringValue!;
            if (!topLevel.Add(name)) throw new InvalidDataException("The export contains a duplicate property.");
            switch (name)
            {
                case "schema":
                    if (RequireString(await NextAsync(input, ct).ConfigureAwait(false)) != "whisperdesk-native-data")
                        throw new InvalidDataException("The selected file is not a native WhisperDesk export.");
                    break;
                case "version":
                    var version = await NextAsync(input, ct).ConfigureAwait(false);
                    RequireType(version, JsonTokenType.Number);
                    if (version.IntegerValue != ExportSchemaVersion) throw new InvalidDataException("This export version is unsupported.");
                    break;
                case "exportedUtc":
                    ValidateUtc(RequireString(await NextAsync(input, ct).ConfigureAwait(false)));
                    break;
                case "categories":
                    RequireType(await NextAsync(input, ct).ConfigureAwait(false), JsonTokenType.StartArray);
                    while (true)
                    {
                        var item = await NextAsync(input, ct).ConfigureAwait(false);
                        if (item.Type == JsonTokenType.EndArray) break;
                        var category = CategoryName(RequireString(item));
                        if ((declared & category) != 0) throw new InvalidDataException("The export repeats a category.");
                        declared |= category;
                    }
                    break;
                case "history":
                case "vocabulary":
                case "snippets":
                    var rowCategory = CategoryName(name);
                    available |= rowCategory;
                    RequireType(await NextAsync(input, ct).ConfigureAwait(false), JsonTokenType.StartArray);
                    var count = 0;
                    while (true)
                    {
                        var item = await NextAsync(input, ct).ConfigureAwait(false);
                        if (item.Type == JsonTokenType.EndArray) break;
                        RequireType(item, JsonTokenType.StartObject);
                        if (++count > MaxNativeJsonRows) throw new InvalidDataException("The export contains too many rows.");
                        var row = await ReadScalarObjectAsync(input, ct).ConfigureAwait(false);
                        ValidateNativeRow(rowCategory, row, ref decodedBytes);
                        if (onRow is not null) await onRow(rowCategory, count - 1, row).ConfigureAwait(false);
                        ct.ThrowIfCancellationRequested();
                    }
                    if (rowCategory == DataTransferCategories.History) history = count;
                    else if (rowCategory == DataTransferCategories.Vocabulary) vocabulary = count;
                    else snippets = count;
                    break;
                case "settings":
                    available |= DataTransferCategories.Settings;
                    RequireType(await NextAsync(input, ct).ConfigureAwait(false), JsonTokenType.StartObject);
                    var settings = await ReadScalarObjectBodyAsync(input, ct).ConfigureAwait(false);
                    ValidateNativeSettings(settings, ref decodedBytes, restoredSettings);
                    settingCount = settings.Count;
                    break;
                default:
                    throw new InvalidDataException("The export contains an unexpected category or property.");
            }
        }
        if (!topLevel.IsSupersetOf(["schema", "version", "exportedUtc", "categories"]) ||
            declared == DataTransferCategories.None || declared != available)
            throw new InvalidDataException("The export category list does not match its data.");
        if (await input.ReadAsync(ct).ConfigureAwait(false) is not null)
            throw new InvalidDataException("The export contains trailing JSON content.");
        return new NativeRestorePreview(available, history, vocabulary, snippets, settingCount);
    }

    private static async Task<Dictionary<string, BoundedJsonToken>> ReadScalarObjectAsync(BoundedJsonTokenStream input, CancellationToken ct) =>
        await ReadScalarObjectBodyAsync(input, ct).ConfigureAwait(false);

    private static async Task<Dictionary<string, BoundedJsonToken>> ReadScalarObjectBodyAsync(BoundedJsonTokenStream input, CancellationToken ct)
    {
        var values = new Dictionary<string, BoundedJsonToken>(StringComparer.Ordinal);
        while (true)
        {
            var property = await NextAsync(input, ct).ConfigureAwait(false);
            if (property.Type == JsonTokenType.EndObject) return values;
            RequireType(property, JsonTokenType.PropertyName);
            if (values.Count >= 8 || property.StringValue!.Length > 64)
                throw new InvalidDataException("An export row has too many or oversized properties.");
            var value = await NextAsync(input, ct).ConfigureAwait(false);
            if (value.Type is not (JsonTokenType.String or JsonTokenType.Number or JsonTokenType.True or JsonTokenType.False))
                throw new InvalidDataException("An export row has an invalid value type.");
            if (!values.TryAdd(property.StringValue!, value))
                throw new InvalidDataException("An export row contains a duplicate property.");
        }
    }

    private static void ValidateNativeRow(DataTransferCategories category, IReadOnlyDictionary<string, BoundedJsonToken> row, ref long decodedBytes)
    {
        string[] expected = category switch
        {
            DataTransferCategories.History => ["id", "text", "createdUtc", "providerId"],
            DataTransferCategories.Vocabulary => ["profile", "spoken", "replacement"],
            DataTransferCategories.Snippets => ["name", "content"],
            _ => throw new InvalidDataException("Unsupported export row.")
        };
        if (row.Count != expected.Length || expected.Any(key => !row.ContainsKey(key)))
            throw new InvalidDataException("An export row has missing or unexpected fields.");
        foreach (var key in expected)
        {
            var value = RequireString(row[key]);
            ReserveField(value, ref decodedBytes, key is "id" or "providerId" ? 512 : MaxNativeJsonFieldBytes);
        }
        if (category == DataTransferCategories.History)
        {
            if (string.IsNullOrWhiteSpace(row["id"].StringValue) || string.IsNullOrWhiteSpace(row["providerId"].StringValue))
                throw new InvalidDataException("A transcript is missing its identity or provider.");
            ValidateUtc(row["createdUtc"].StringValue!);
        }
    }

    private static void ValidateNativeSettings(
        IReadOnlyDictionary<string, BoundedJsonToken> values,
        ref long decodedBytes,
        Dictionary<string, string>? destination)
    {
        foreach (var (key, token) in values)
        {
            string nativeKey;
            string text;
            switch (key)
            {
                case "hotkeyEnabled": nativeKey = "hotkey_enabled"; text = RequireBoolean(token) ? "true" : "false"; break;
                case "historyRetentionDays":
                    nativeKey = "history_retention_days";
                    text = RequireInteger(token, 1, 36_500).ToString(CultureInfo.InvariantCulture);
                    break;
                case "activeVocabularyProfile":
                    nativeKey = "active_vocabulary_profile"; text = RequireString(token);
                    if (string.IsNullOrWhiteSpace(text) || text.Length > 256) throw new InvalidDataException("The export has an invalid vocabulary profile.");
                    break;
                case "microphoneId":
                    nativeKey = "microphone"; text = RequireString(token);
                    if (string.IsNullOrWhiteSpace(text) || text.Length > 1024) throw new InvalidDataException("The export has an invalid microphone choice.");
                    break;
                case "vadEnabled": nativeKey = RecorderVadSettings.EnabledKey; text = RequireBoolean(token) ? "true" : "false"; break;
                case "vadAutoStop": nativeKey = RecorderVadSettings.AutoStopKey; text = RequireBoolean(token) ? "true" : "false"; break;
                case "vadTrailingSilenceMs":
                    nativeKey = RecorderVadSettings.TrailingSilenceMsKey;
                    text = RequireInteger(token, 200, 10_000).ToString(CultureInfo.InvariantCulture);
                    break;
                default: throw new InvalidDataException("The export contains an unsupported preference.");
            }
            ReserveField(text, ref decodedBytes, 1024);
            destination?.Add(nativeKey, text);
        }
        var vadCount = values.Keys.Count(static key => key.StartsWith("vad", StringComparison.Ordinal));
        if (vadCount is not (0 or 3))
            throw new InvalidDataException("The export has an incomplete or invalid voice detection setting group.");
    }

    private static void ReserveField(string value, ref long total, int maximum)
    {
        var size = Encoding.UTF8.GetByteCount(value);
        if (size > maximum) throw new InvalidDataException("An export field exceeds the safe size limit.");
        total = checked(total + size);
        if (total > MaxNativeJsonPayloadBytes) throw new InvalidDataException("The export exceeds the safe decoded payload limit.");
    }

    private static void ValidateUtc(string value)
    {
        if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed) ||
            parsed.Offset != TimeSpan.Zero || !(value.EndsWith('Z') || value.EndsWith("+00:00", StringComparison.Ordinal)))
            throw new InvalidDataException("The export contains an invalid UTC timestamp.");
    }

    private static DataTransferCategories CategoryName(string value) => value switch
    {
        "history" => DataTransferCategories.History,
        "vocabulary" => DataTransferCategories.Vocabulary,
        "snippets" => DataTransferCategories.Snippets,
        "settings" => DataTransferCategories.Settings,
        _ => throw new InvalidDataException("The export contains an unknown category.")
    };

    private static async ValueTask<BoundedJsonToken> NextAsync(BoundedJsonTokenStream input, CancellationToken ct) =>
        await input.ReadAsync(ct).ConfigureAwait(false) ?? throw new InvalidDataException("The export ended before its JSON was complete.");

    private static void RequireType(BoundedJsonToken token, JsonTokenType expected)
    {
        if (token.Type != expected) throw new InvalidDataException("The export has an unexpected JSON value.");
    }

    private static string RequireString(BoundedJsonToken token)
    {
        RequireType(token, JsonTokenType.String);
        return token.StringValue!;
    }

    private static bool RequireBoolean(BoundedJsonToken token)
    {
        if (token.Type is not (JsonTokenType.True or JsonTokenType.False))
            throw new InvalidDataException("The export has an invalid boolean preference.");
        return token.BooleanValue!.Value;
    }

    private static long RequireInteger(BoundedJsonToken token, long minimum, long maximum)
    {
        RequireType(token, JsonTokenType.Number);
        var value = token.IntegerValue!.Value;
        if (value < minimum || value > maximum) throw new InvalidDataException("The export has an out-of-range numeric preference.");
        return value;
    }
}
