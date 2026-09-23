using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace WhisperDesk.Core;

[Flags]
public enum DataTransferCategories
{
    None = 0,
    History = 1,
    Vocabulary = 2,
    Snippets = 4,
    Settings = 8,
    AllUserContent = History | Vocabulary | Snippets,
    All = AllUserContent | Settings
}

public enum DataTransferIssueCategory
{
    FileBackedTranscriptSkipped,
    MissingTranscriptContent,
    InvalidRowSkipped,
    UnknownRecordTypeSkipped,
    LegacySettingsNotImported,
    LegacyProfilesNotImported,
    LicenseNotImported,
    CloudConsentNotImported
}

public sealed record DataTransferProgress(string Category, int ProcessedRows);

public sealed class LegacyImportOptions
{
    public DataTransferCategories Categories { get; init; } = DataTransferCategories.AllUserContent;
    public TimeZoneInfo LegacyLocalTimeZone { get; init; } = TimeZoneInfo.Local;
    public int MaxRowsPerCategory { get; init; } = 100_000;
    public long MaxSourceBytes { get; init; } = 1024L * 1024 * 1024;
    public int MaxFieldBytes { get; init; } = 8 * 1024 * 1024;
    public long MaxPayloadBytes { get; init; } = 256L * 1024 * 1024;
    public Func<DataTransferProgress, CancellationToken, ValueTask>? ProgressCallback { get; init; }
}

public sealed record NativeExportFlushProgress(int FlushCount, int PendingBytesBeforeFlush);

public sealed class NativeExportOptions
{
    public DataTransferCategories Categories { get; init; } = DataTransferCategories.All;
    public int FlushThresholdBytes { get; init; } = 64 * 1024;
    public Func<NativeExportFlushProgress, CancellationToken, ValueTask>? FlushProgressCallback { get; init; }
    internal NativeExportTestHooks? TestHooks { get; init; }
}

internal sealed record NativeExportTestHooks(
    Func<FileStream, CaptureArtifact>? IdentityReader = null,
    Func<ValueTask>? AfterOutputClosedAsync = null,
    Func<CaptureArtifact, ValueTask>? BeforeCleanupAsync = null);

/// <summary>Internal-only deterministic seams around the actual SQLite transaction.</summary>
internal sealed record LegacyImportTestHooks(
    Func<SqliteTransaction, CancellationToken, Task>? CommitAsync = null,
    Func<SqliteTransaction, CancellationToken, Task>? RollbackAsync = null,
    Func<Task>? ReadbackFaultAsync = null,
    bool CommitFailureSettlesRollback = false,
    Func<ValueTask>? BeforeDestinationOpenAsync = null,
    long? AggregateBytesOverride = null,
    Func<ValueTask>? BeforeDestinationSqliteOpenAsync = null,
    Func<ValueTask>? BeforeSnapshotSqliteOpenAsync = null,
    Func<ValueTask>? BeforeTransactionBeginAsync = null,
    Func<ValueTask>? BeforeCommitSnapshotSqliteOpenAsync = null,
    Func<ValueTask>? BeforePrecommitAsync = null,
    Func<ValueTask>? AfterSnapshotCreatedAsync = null,
    Func<ValueTask>? BeforeSnapshotProtectionAsync = null,
    Action? BeforeSnapshotReferenceAcquisition = null);

public sealed class NativeExportIncompleteException : IOException
{
    internal const string FixedMessage = "The export did not complete. A partial file may remain in the selected folder; review it before sharing.";

    internal NativeExportIncompleteException(bool wasCancelled) : base(FixedMessage) => WasCancelled = wasCancelled;

    public bool WasCancelled { get; }
}

public sealed class LegacyDataPreview
{
    public required int HistoryRows { get; init; }
    public required int VocabularyRows { get; init; }
    public required int SnippetRows { get; init; }
    public required int UnknownRecordRows { get; init; }
    public required IReadOnlyCollection<DataTransferIssueCategory> Issues { get; init; }
}

public sealed class LegacyImportReport
{
    public int ImportedHistory { get; internal set; }
    public int ImportedVocabulary { get; internal set; }
    public int ImportedSnippets { get; internal set; }
    public int AlreadyImportedHistory { get; internal set; }
    public int AlreadyImportedVocabulary { get; internal set; }
    public int AlreadyImportedSnippets { get; internal set; }
    public int SkippedFileBacked { get; internal set; }
    public int SkippedMissingContent { get; internal set; }
    public int SkippedInvalid { get; internal set; }
    public int SkippedUnknownType { get; internal set; }
    public string? LegacyBackupFileName { get; internal set; }
    public string? NativeBackupFileName { get; internal set; }
    public IReadOnlyCollection<DataTransferIssueCategory> Issues => _issues;
    internal HashSet<DataTransferIssueCategory> MutableIssues => _issues;
    private readonly HashSet<DataTransferIssueCategory> _issues = [];
    public int ImportedTotal => ImportedHistory + ImportedVocabulary + ImportedSnippets;
    public int AlreadyImportedTotal => AlreadyImportedHistory + AlreadyImportedVocabulary + AlreadyImportedSnippets;
}

public sealed record NativeExportReport(int ExportedHistory, int ExportedVocabulary, int ExportedSnippets, int ExportedSettings);

public sealed partial class NativeDataTransfer
{
    private const int LegacySchemaVersion = 5;
    private const int ExportSchemaVersion = 1;
    private const long DefaultMaxSourceBytes = 1024L * 1024 * 1024;
    private const int MaxExportFlushThresholdBytes = 64 * 1024;
    private static readonly Regex HasExplicitOffset = new(@"(?:Z|[+-]\d{2}:?\d{2})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private readonly AppPaths _paths;
    private readonly LegacyImportTestHooks? _legacyImportTestHooks;

    public NativeDataTransfer(AppPaths paths) => _paths = paths ?? throw new ArgumentNullException(nameof(paths));

    internal NativeDataTransfer(AppPaths paths, LegacyImportTestHooks legacyImportTestHooks)
        : this(paths) => _legacyImportTestHooks = legacyImportTestHooks ?? throw new ArgumentNullException(nameof(legacyImportTestHooks));

    public async Task<LegacyDataPreview> PreviewLegacyAsync(string sourceDatabase, CancellationToken cancellationToken = default)
    {
        var source = ValidateSourcePath(sourceDatabase);
        ValidateSourceSize(source, DefaultMaxSourceBytes);
        await using var connection = await OpenReadOnlyAsync(source, cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await ValidateLegacyAsync(connection, cancellationToken).ConfigureAwait(false);
        var issues = await InspectDeferredSettingsAsync(connection, cancellationToken).ConfigureAwait(false);
        var preview = new LegacyDataPreview
        {
            HistoryRows = await ScalarIntAsync(connection, "SELECT count(*) FROM records WHERE type='transcript'", cancellationToken).ConfigureAwait(false),
            VocabularyRows = await ScalarIntAsync(connection, "SELECT count(*) FROM vocabulary", cancellationToken).ConfigureAwait(false),
            SnippetRows = await ScalarIntAsync(connection, "SELECT count(*) FROM snippets", cancellationToken).ConfigureAwait(false),
            UnknownRecordRows = await ScalarIntAsync(connection, "SELECT count(*) FROM records WHERE type<>'transcript'", cancellationToken).ConfigureAwait(false),
            Issues = issues
        };
        await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
        return preview;
    }

    public Task<LegacyImportReport> ImportLegacyAsync(
        string sourceDatabase,
        DataTransferCategories categories,
        CancellationToken cancellationToken = default) =>
        ImportLegacyAsync(sourceDatabase, new LegacyImportOptions { Categories = categories }, cancellationToken);

    public async Task<LegacyImportReport> ImportLegacyAsync(
        string sourceDatabase,
        LegacyImportOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ValidateImportOptions(options);
        var source = ValidateSourcePath(sourceDatabase);
        ValidateSourceSize(source, options.MaxSourceBytes);

        // Validation is deliberately before any backup directory or native database write.
        await using (var validation = await OpenReadOnlyAsync(source, cancellationToken).ConfigureAwait(false))
        {
            await ValidateLegacyAsync(validation, cancellationToken).ConfigureAwait(false);
            await ValidateBoundsAsync(validation, options, cancellationToken).ConfigureAwait(false);
        }

        var store = new NativeStore(_paths);
        await store.InitializeAsync(cancellationToken).ConfigureAwait(false);
        var backupDirectory = Path.Combine(_paths.Root, "Backups");
        Directory.CreateDirectory(backupDirectory);
        var legacyBackup = NewBackupPath(backupDirectory, "legacy");
        await BackupSqliteAsync(source, legacyBackup, options.MaxSourceBytes, "legacy-backup", options.ProgressCallback, cancellationToken).ConfigureAwait(false);
        var nativeBackup = NewBackupPath(backupDirectory, "native");
        await BackupSqliteAsync(_paths.Database, nativeBackup, DefaultMaxSourceBytes, "native-backup", options.ProgressCallback, cancellationToken).ConfigureAwait(false);

        var sourceId = ComputeSourceId(source);
        var report = new LegacyImportReport
        {
            LegacyBackupFileName = Path.GetFileName(legacyBackup),
            NativeBackupFileName = Path.GetFileName(nativeBackup)
        };

        await using var snapshot = await OpenReadOnlyAsync(legacyBackup, cancellationToken).ConfigureAwait(false);
        await ValidateLegacyAsync(snapshot, cancellationToken).ConfigureAwait(false);
        await ValidateBoundsAsync(snapshot, options, cancellationToken).ConfigureAwait(false);
        var inputBudget = new InputBudget(options.MaxFieldBytes, options.MaxPayloadBytes);
        await ReportProgressAsync(options, "length-validation-start", 0, cancellationToken).ConfigureAwait(false);
        await ValidateSelectedFieldLengthsAsync(snapshot, options.Categories, inputBudget, cancellationToken).ConfigureAwait(false);
        await ReportProgressAsync(options, "length-validation-complete", 0, cancellationToken).ConfigureAwait(false);
        foreach (var issue in await InspectDeferredSettingsAsync(snapshot, cancellationToken).ConfigureAwait(false)) report.MutableIssues.Add(issue);
        await using var destination = await OpenNativeAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await destination.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            await UpsertSourceAsync(destination, transaction, sourceId, now, cancellationToken).ConfigureAwait(false);
            var processed = 0;
            if (options.Categories.HasFlag(DataTransferCategories.History))
                processed = await ImportHistoryAsync(snapshot, destination, transaction, sourceId, now, options, report, processed, cancellationToken).ConfigureAwait(false);
            if (options.Categories.HasFlag(DataTransferCategories.Vocabulary))
                processed = await ImportVocabularyAsync(snapshot, destination, transaction, sourceId, now, options, report, processed, cancellationToken).ConfigureAwait(false);
            if (options.Categories.HasFlag(DataTransferCategories.Snippets))
                await ImportSnippetsAsync(snapshot, destination, transaction, sourceId, now, options, report, processed, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return report;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    public async Task<NativeExportReport> ExportAsync(
        string outputPath,
        DataTransferCategories categories,
        CancellationToken cancellationToken = default) =>
        await ExportAsync(outputPath, new NativeExportOptions { Categories = categories }, cancellationToken).ConfigureAwait(false);

    public async Task<NativeExportReport> ExportAsync(
        string outputPath,
        NativeExportOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ValidateExportOptions(options);
        var categories = options.Categories;
        if (string.IsNullOrWhiteSpace(outputPath)) throw new ArgumentException("An explicit export path is required.", nameof(outputPath));
        var output = Path.GetFullPath(outputPath);
        if (PathsEqual(output, _paths.Database)) throw new ArgumentException("The native database cannot be used as an export destination.", nameof(outputPath));
        var directory = Path.GetDirectoryName(output) ?? throw new ArgumentException("The export path has no parent directory.", nameof(outputPath));
        if (!Directory.Exists(directory)) throw new DirectoryNotFoundException("The export directory does not exist.");

        await new NativeStore(_paths).InitializeAsync(cancellationToken).ConfigureAwait(false);
        NativeExportFile? exportFile = null;
        CaptureArtifact? artifact = null;
        SqliteConnection? connection = null;
        System.Data.Common.DbTransaction? transaction = null;
        Utf8JsonWriter? writer = null;
        NativeExportReport? report = null;
        Exception? failure = null;
        try
        {
            exportFile = NativeExportFile.Create(output, options.TestHooks);
            artifact = exportFile.CaptureIdentity();
            connection = await OpenNativeReadOnlyAsync(cancellationToken).ConfigureAwait(false);
            transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            writer = new Utf8JsonWriter(exportFile.Stream, new JsonWriterOptions { Indented = true });
            var flushState = new ExportFlushState();
            writer.WriteStartObject();
            writer.WriteString("schema", "whisperdesk-native-data");
            writer.WriteNumber("version", ExportSchemaVersion);
            writer.WriteString("exportedUtc", DateTimeOffset.UtcNow);
            WriteSelectedCategories(writer, categories);
            var history = categories.HasFlag(DataTransferCategories.History)
                ? await WriteHistoryAsync(connection, writer, exportFile.Stream, options, flushState, cancellationToken).ConfigureAwait(false) : 0;
            var vocabulary = categories.HasFlag(DataTransferCategories.Vocabulary)
                ? await WriteVocabularyAsync(connection, writer, exportFile.Stream, options, flushState, cancellationToken).ConfigureAwait(false) : 0;
            var snippets = categories.HasFlag(DataTransferCategories.Snippets)
                ? await WriteSnippetsAsync(connection, writer, exportFile.Stream, options, flushState, cancellationToken).ConfigureAwait(false) : 0;
            var settings = categories.HasFlag(DataTransferCategories.Settings)
                ? await WriteSafeSettingsAsync(connection, writer, exportFile.Stream, options, flushState, cancellationToken).ConfigureAwait(false) : 0;
            writer.WriteEndObject();
            await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            await exportFile.Stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            report = new(history, vocabulary, snippets, settings);
        }
        catch (Exception error)
        {
            failure = error;
        }

        if (writer is not null)
            failure = await SettleExportResourceAsync(failure, () => writer.DisposeAsync().AsTask()).ConfigureAwait(false);
        if (transaction is not null)
        {
            failure = await SettleExportResourceAsync(failure, () => transaction.RollbackAsync(CancellationToken.None)).ConfigureAwait(false);
            failure = await SettleExportResourceAsync(failure, () => transaction.DisposeAsync().AsTask()).ConfigureAwait(false);
        }
        if (connection is not null)
            failure = await SettleExportResourceAsync(failure, () => connection.DisposeAsync().AsTask()).ConfigureAwait(false);
        if (exportFile is not null)
            failure = await SettleExportResourceAsync(failure, () => exportFile.CloseAsync().AsTask()).ConfigureAwait(false);

        if (failure is null) return report!;
        if (exportFile is null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            throw new InvalidOperationException();
        }

        if (artifact is null)
            throw new NativeExportIncompleteException(failure is OperationCanceledException);

        if (options.TestHooks?.BeforeCleanupAsync is not null)
            failure = await SettleExportResourceAsync(failure, () => options.TestHooks.BeforeCleanupAsync(artifact).AsTask()).ConfigureAwait(false);
        if (CaptureArtifactCleanup.Delete(artifact) != ArtifactCleanupResult.Deleted)
            throw new NativeExportIncompleteException(failure is OperationCanceledException);

        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure!).Throw();
        throw new InvalidOperationException();
    }

    private static async Task<Exception?> SettleExportResourceAsync(Exception? primary, Func<Task> settle)
    {
        try { await settle().ConfigureAwait(false); }
        catch (Exception error) { primary ??= error; }
        return primary;
    }

    private async Task<int> ImportHistoryAsync(
        SqliteConnection source, SqliteConnection destination, SqliteTransaction transaction, string sourceId, string now,
        LegacyImportOptions options, LegacyImportReport report, int processed, CancellationToken ct)
    {
        var command = source.CreateCommand();
        command.CommandText = "SELECT id,type,content,file_path,created_at FROM records ORDER BY rowid";
        await ReportProgressAsync(options, "history-values", processed, ct).ConfigureAwait(false);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            var type = reader.IsDBNull(1) ? null : reader.GetString(1);
            if (!string.Equals(type, "transcript", StringComparison.Ordinal))
            {
                report.SkippedUnknownType++; report.MutableIssues.Add(DataTransferIssueCategory.UnknownRecordTypeSkipped); continue;
            }
            var legacyId = reader.IsDBNull(0) ? null : reader.GetString(0);
            if (string.IsNullOrWhiteSpace(legacyId)) { report.SkippedInvalid++; report.MutableIssues.Add(DataTransferIssueCategory.InvalidRowSkipped); continue; }
            if (!reader.IsDBNull(3) && !string.IsNullOrWhiteSpace(reader.GetString(3)))
            {
                report.SkippedFileBacked++; report.MutableIssues.Add(DataTransferIssueCategory.FileBackedTranscriptSkipped); continue;
            }
            if (reader.IsDBNull(2))
            {
                report.SkippedMissingContent++; report.MutableIssues.Add(DataTransferIssueCategory.MissingTranscriptContent); continue;
            }
            var text = reader.GetString(2);
            if (string.IsNullOrWhiteSpace(text) || reader.IsDBNull(4) || !TryLegacyTimestamp(reader.GetString(4), options.LegacyLocalTimeZone, out var createdUtc))
            {
                report.SkippedInvalid++; report.MutableIssues.Add(DataTransferIssueCategory.InvalidRowSkipped); continue;
            }
            if (await MappingExistsAsync(destination, transaction, sourceId, "records", legacyId, ct).ConfigureAwait(false))
            {
                report.AlreadyImportedHistory++; continue;
            }
            var nativeId = DeterministicTranscriptId(sourceId, legacyId);
            await ExecuteAsync(destination, transaction,
                "INSERT INTO transcripts(id,text,created_utc,provider_id) VALUES($id,$text,$created,'legacy')", ct,
                ("$id", nativeId), ("$text", text), ("$created", createdUtc.ToString("O", CultureInfo.InvariantCulture))).ConfigureAwait(false);
            await InsertMappingAsync(destination, transaction, sourceId, "records", legacyId, nativeId, now, ct).ConfigureAwait(false);
            report.ImportedHistory++;
            await ReportProgressAsync(options, "history", ++processed, ct).ConfigureAwait(false);
        }
        return processed;
    }

    private async Task<int> ImportVocabularyAsync(
        SqliteConnection source, SqliteConnection destination, SqliteTransaction transaction, string sourceId, string now,
        LegacyImportOptions options, LegacyImportReport report, int processed, CancellationToken ct)
    {
        var command = source.CreateCommand(); command.CommandText = "SELECT CAST(id AS TEXT),profile,spoken,replacement FROM vocabulary ORDER BY id";
        await ReportProgressAsync(options, "vocabulary-values", processed, ct).ConfigureAwait(false);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            if (reader.IsDBNull(0) || reader.IsDBNull(1) || reader.IsDBNull(2) || reader.IsDBNull(3))
            { report.SkippedInvalid++; report.MutableIssues.Add(DataTransferIssueCategory.InvalidRowSkipped); continue; }
            var legacyId = reader.GetString(0);
            var profile = reader.GetString(1); var spoken = reader.GetString(2); var replacement = reader.GetString(3);
            if (string.IsNullOrWhiteSpace(profile) || string.IsNullOrWhiteSpace(spoken) || string.IsNullOrWhiteSpace(replacement))
            { report.SkippedInvalid++; report.MutableIssues.Add(DataTransferIssueCategory.InvalidRowSkipped); continue; }
            if (await MappingExistsAsync(destination, transaction, sourceId, "vocabulary", legacyId, ct).ConfigureAwait(false))
            { report.AlreadyImportedVocabulary++; continue; }
            var nativeId = await InsertAndGetIdAsync(destination, transaction,
                "INSERT INTO vocabulary(profile,spoken,replacement) VALUES($profile,$spoken,$replacement)", ct,
                ("$profile", profile), ("$spoken", spoken), ("$replacement", replacement)).ConfigureAwait(false);
            await InsertMappingAsync(destination, transaction, sourceId, "vocabulary", legacyId, nativeId.ToString(CultureInfo.InvariantCulture), now, ct).ConfigureAwait(false);
            report.ImportedVocabulary++;
            await ReportProgressAsync(options, "vocabulary", ++processed, ct).ConfigureAwait(false);
        }
        return processed;
    }

    private async Task ImportSnippetsAsync(
        SqliteConnection source, SqliteConnection destination, SqliteTransaction transaction, string sourceId, string now,
        LegacyImportOptions options, LegacyImportReport report, int processed, CancellationToken ct)
    {
        var command = source.CreateCommand(); command.CommandText = "SELECT id,name,content FROM snippets ORDER BY rowid";
        await ReportProgressAsync(options, "snippets-values", processed, ct).ConfigureAwait(false);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            if (reader.IsDBNull(0) || reader.IsDBNull(1) || reader.IsDBNull(2))
            { report.SkippedInvalid++; report.MutableIssues.Add(DataTransferIssueCategory.InvalidRowSkipped); continue; }
            var legacyId = reader.GetString(0); var name = reader.GetString(1); var content = reader.GetString(2);
            if (string.IsNullOrWhiteSpace(legacyId) || string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(content))
            { report.SkippedInvalid++; report.MutableIssues.Add(DataTransferIssueCategory.InvalidRowSkipped); continue; }
            if (await MappingExistsAsync(destination, transaction, sourceId, "snippets", legacyId, ct).ConfigureAwait(false))
            { report.AlreadyImportedSnippets++; continue; }
            var nativeId = await InsertAndGetIdAsync(destination, transaction,
                "INSERT INTO snippets(name,content) VALUES($name,$content)", ct, ("$name", name), ("$content", content)).ConfigureAwait(false);
            await InsertMappingAsync(destination, transaction, sourceId, "snippets", legacyId, nativeId.ToString(CultureInfo.InvariantCulture), now, ct).ConfigureAwait(false);
            report.ImportedSnippets++;
            await ReportProgressAsync(options, "snippets", ++processed, ct).ConfigureAwait(false);
        }
    }

    private static async Task ValidateSelectedFieldLengthsAsync(
        SqliteConnection source,
        DataTransferCategories categories,
        InputBudget budget,
        CancellationToken ct)
    {
        if (categories.HasFlag(DataTransferCategories.History))
            await ValidateLengthQueryAsync(source, """
                SELECT octet_length(id),octet_length(type),octet_length(content),octet_length(content_preview),octet_length(file_path),octet_length(created_at)
                FROM records ORDER BY rowid
                """, 6, budget, ct).ConfigureAwait(false);
        if (categories.HasFlag(DataTransferCategories.Vocabulary))
            await ValidateLengthQueryAsync(source, """
                SELECT octet_length(id),octet_length(profile),octet_length(spoken),octet_length(replacement)
                FROM vocabulary ORDER BY id
                """, 4, budget, ct).ConfigureAwait(false);
        if (categories.HasFlag(DataTransferCategories.Snippets))
            await ValidateLengthQueryAsync(source, """
                SELECT octet_length(id),octet_length(name),octet_length(content)
                FROM snippets ORDER BY rowid
                """, 3, budget, ct).ConfigureAwait(false);
    }

    private static async Task ValidateLengthQueryAsync(
        SqliteConnection source,
        string sql,
        int fieldCount,
        InputBudget budget,
        CancellationToken ct)
    {
        var command = source.CreateCommand(); command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            budget.Reserve(reader, fieldCount);
        }
    }

    private sealed class InputBudget(int maximumFieldBytes, long maximumBytes)
    {
        private long _bytes;

        public void Reserve(SqliteDataReader reader, int fieldCount)
        {
            for (var column = 0; column < fieldCount; column++)
            {
                if (reader.IsDBNull(column)) continue;
                var length = reader.GetInt64(column);
                if (length < 0 || length > maximumFieldBytes)
                    throw new InvalidDataException("A legacy field exceeds the safe field-size limit.");
                ReserveLength(length);
            }
        }

        public void ReserveLength(long length)
        {
            if (length < 0 || length > maximumFieldBytes)
                throw new InvalidDataException("A legacy field exceeds the safe field-size limit.");
            _bytes = checked(_bytes + length);
            if (_bytes > maximumBytes) throw new InvalidDataException("The selected import exceeds the safe payload limit.");
        }
    }

    private static async ValueTask ReportProgressAsync(LegacyImportOptions options, string category, int processed, CancellationToken ct)
    {
        if (options.ProgressCallback is not null) await options.ProgressCallback(new(category, processed), ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
    }

    private static async Task<int> WriteHistoryAsync(SqliteConnection connection, Utf8JsonWriter writer, Stream stream, NativeExportOptions options, ExportFlushState flushState, CancellationToken ct)
    {
        writer.WriteStartArray("history");
        var command = connection.CreateCommand(); command.CommandText = "SELECT id,text,created_utc,provider_id FROM transcripts ORDER BY created_utc DESC,id";
        var count = 0; await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested(); writer.WriteStartObject(); writer.WriteString("id", reader.GetString(0)); writer.WriteString("text", reader.GetString(1));
            writer.WriteString("createdUtc", reader.GetString(2)); writer.WriteString("providerId", reader.GetString(3)); writer.WriteEndObject(); count++;
            await FlushIfNeededAsync(writer, stream, options, flushState, ct).ConfigureAwait(false);
        }
        writer.WriteEndArray(); return count;
    }

    private static async Task<int> WriteVocabularyAsync(SqliteConnection connection, Utf8JsonWriter writer, Stream stream, NativeExportOptions options, ExportFlushState flushState, CancellationToken ct)
    {
        writer.WriteStartArray("vocabulary"); var command = connection.CreateCommand(); command.CommandText = "SELECT profile,spoken,replacement FROM vocabulary ORDER BY id";
        var count = 0; await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false)) { ct.ThrowIfCancellationRequested(); writer.WriteStartObject(); writer.WriteString("profile", reader.GetString(0)); writer.WriteString("spoken", reader.GetString(1)); writer.WriteString("replacement", reader.GetString(2)); writer.WriteEndObject(); count++; await FlushIfNeededAsync(writer, stream, options, flushState, ct).ConfigureAwait(false); }
        writer.WriteEndArray(); return count;
    }

    private static async Task<int> WriteSnippetsAsync(SqliteConnection connection, Utf8JsonWriter writer, Stream stream, NativeExportOptions options, ExportFlushState flushState, CancellationToken ct)
    {
        writer.WriteStartArray("snippets"); var command = connection.CreateCommand(); command.CommandText = "SELECT name,content FROM snippets ORDER BY id";
        var count = 0; await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false)) { ct.ThrowIfCancellationRequested(); writer.WriteStartObject(); writer.WriteString("name", reader.GetString(0)); writer.WriteString("content", reader.GetString(1)); writer.WriteEndObject(); count++; await FlushIfNeededAsync(writer, stream, options, flushState, ct).ConfigureAwait(false); }
        writer.WriteEndArray(); return count;
    }

    private static async Task<int> WriteSafeSettingsAsync(SqliteConnection connection, Utf8JsonWriter writer, Stream stream, NativeExportOptions options, ExportFlushState flushState, CancellationToken ct)
    {
        writer.WriteStartObject("settings"); var count = 0;
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        var vadPresent = false;
        var vadOversized = false;
        var command = connection.CreateCommand();
        command.CommandText = "SELECT key,octet_length(value),value FROM settings WHERE key IN ('hotkey_enabled','history_retention_days','active_vocabulary_profile','microphone','vad_enabled','vad_auto_stop','vad_trailing_silence_ms')";
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var key = reader.GetString(0);
                var isVad = key is RecorderVadSettings.EnabledKey or RecorderVadSettings.AutoStopKey or RecorderVadSettings.TrailingSilenceMsKey;
                if (isVad)
                {
                    vadPresent = true;
                    if (!reader.IsDBNull(1) && reader.GetInt64(1) > 1024)
                    {
                        vadOversized = true;
                        continue;
                    }
                }
                if (!reader.IsDBNull(1) && reader.GetInt64(1) <= 1024 && !reader.IsDBNull(2)) values[key] = reader.GetString(2);
            }
        if (values.TryGetValue("hotkey_enabled", out var hotkey) && bool.TryParse(hotkey, out var hotkeyValue)) { writer.WriteBoolean("hotkeyEnabled", hotkeyValue); count++; }
        if (values.TryGetValue("history_retention_days", out var retention) && int.TryParse(retention, NumberStyles.None, CultureInfo.InvariantCulture, out var days) && days is >= 1 and <= 36_500) { writer.WriteNumber("historyRetentionDays", days); count++; }
        if (values.TryGetValue("active_vocabulary_profile", out var profile) && !string.IsNullOrWhiteSpace(profile) && profile.Length <= 256) { writer.WriteString("activeVocabularyProfile", profile); count++; }
        if (values.TryGetValue("microphone", out var microphone) && !string.IsNullOrWhiteSpace(microphone) && microphone.Length <= 1024) { writer.WriteString("microphoneId", microphone); count++; }
        if (vadPresent && !vadOversized)
        {
            var vad = RecorderVadSettings.FromSettings(values);
            if (vad.IsValid)
            {
                writer.WriteBoolean("vadEnabled", vad.Options.Enabled);
                writer.WriteBoolean("vadAutoStop", vad.Options.AutoStop);
                writer.WriteNumber("vadTrailingSilenceMs", vad.Options.TrailingSilenceMs);
                count += 3;
            }
        }
        writer.WriteEndObject(); await FlushIfNeededAsync(writer, stream, options, flushState, ct).ConfigureAwait(false); return count;
    }

    private sealed class ExportFlushState { public int Count { get; set; } }

    private static async ValueTask FlushIfNeededAsync(Utf8JsonWriter writer, Stream stream, NativeExportOptions options, ExportFlushState state, CancellationToken ct)
    {
        var pending = writer.BytesPending;
        if (pending < options.FlushThresholdBytes) return;
        await writer.FlushAsync(ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
        var progress = new NativeExportFlushProgress(++state.Count, pending);
        if (options.FlushProgressCallback is not null) await options.FlushProgressCallback(progress, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
    }

    private static void WriteSelectedCategories(Utf8JsonWriter writer, DataTransferCategories categories)
    {
        writer.WriteStartArray("categories");
        if (categories.HasFlag(DataTransferCategories.History)) writer.WriteStringValue("history");
        if (categories.HasFlag(DataTransferCategories.Vocabulary)) writer.WriteStringValue("vocabulary");
        if (categories.HasFlag(DataTransferCategories.Snippets)) writer.WriteStringValue("snippets");
        if (categories.HasFlag(DataTransferCategories.Settings)) writer.WriteStringValue("settings");
        writer.WriteEndArray();
    }

    private string ValidateSourcePath(string sourceDatabase)
    {
        if (string.IsNullOrWhiteSpace(sourceDatabase)) throw new ArgumentException("An explicit legacy database path is required.", nameof(sourceDatabase));
        var fullPath = Path.GetFullPath(sourceDatabase);
        if (!File.Exists(fullPath)) throw new FileNotFoundException("The selected legacy database does not exist.");
        var source = PhysicalFileIdentity.ResolveExistingFile(fullPath);
        var physicalDestination = PhysicalFileIdentity.ResolveProspectivePath(_paths.Database);
        if (PathsEqual(source.FinalPath, physicalDestination) || PhysicalFileIdentity.RefersToSameFile(source, _paths.Database))
            throw new ArgumentException("The native destination cannot be used as legacy input, including through a file or directory alias.", nameof(sourceDatabase));
        return source.FinalPath;
    }

    private static void ValidateImportOptions(LegacyImportOptions options)
    {
        if (options.Categories == DataTransferCategories.None || (options.Categories & ~DataTransferCategories.AllUserContent) != 0)
            throw new ArgumentOutOfRangeException(nameof(options), "Legacy import supports only history, vocabulary, and snippets.");
        if (options.MaxRowsPerCategory < 1) throw new ArgumentOutOfRangeException(nameof(options.MaxRowsPerCategory));
        if (options.MaxSourceBytes < 1) throw new ArgumentOutOfRangeException(nameof(options.MaxSourceBytes));
        if (options.MaxPayloadBytes < 1) throw new ArgumentOutOfRangeException(nameof(options.MaxPayloadBytes));
        if (options.MaxFieldBytes < 1) throw new ArgumentOutOfRangeException(nameof(options.MaxFieldBytes));
        ArgumentNullException.ThrowIfNull(options.LegacyLocalTimeZone);
    }

    private static void ValidateExportOptions(NativeExportOptions options)
    {
        var categories = options.Categories;
        if (categories == DataTransferCategories.None || (categories & ~DataTransferCategories.All) != 0)
            throw new ArgumentOutOfRangeException(nameof(categories));
        if (options.FlushThresholdBytes is < 1 or > MaxExportFlushThresholdBytes)
            throw new ArgumentOutOfRangeException(nameof(options.FlushThresholdBytes));
    }

    private static async Task ValidateLegacyAsync(SqliteConnection connection, CancellationToken ct)
    {
        var versionCommand = connection.CreateCommand(); versionCommand.CommandText = "SELECT value FROM schema_info WHERE key='version'";
        object? raw;
        try { raw = await versionCommand.ExecuteScalarAsync(ct).ConfigureAwait(false); }
        catch (SqliteException exception) { throw new InvalidDataException("The selected database is not a supported legacy database.", exception); }
        if (raw is not string text || !int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var version) || version != LegacySchemaVersion)
            throw new InvalidDataException("Only legacy database schema 5 is supported.");
        await RequireColumnsAsync(connection, "records", ["id", "type", "content", "content_preview", "file_path", "created_at"], ct).ConfigureAwait(false);
        await RequireColumnsAsync(connection, "vocabulary", ["id", "profile", "spoken", "replacement"], ct).ConfigureAwait(false);
        await RequireColumnsAsync(connection, "snippets", ["id", "name", "content"], ct).ConfigureAwait(false);
        await RequireColumnsAsync(connection, "settings", ["key", "value"], ct).ConfigureAwait(false);
        var integrity = connection.CreateCommand(); integrity.CommandText = "PRAGMA integrity_check";
        if (!string.Equals(await integrity.ExecuteScalarAsync(ct).ConfigureAwait(false) as string, "ok", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The selected legacy database failed its integrity check.");
    }

    private static async Task RequireColumnsAsync(SqliteConnection connection, string table, string[] required, CancellationToken ct)
    {
        var command = connection.CreateCommand(); command.CommandText = $"PRAGMA table_info({table})";
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase); await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false)) found.Add(reader.GetString(1));
        if (required.Any(column => !found.Contains(column))) throw new InvalidDataException($"The legacy {table} table is incompatible.");
    }

    private static async Task ValidateBoundsAsync(SqliteConnection source, LegacyImportOptions options, CancellationToken ct)
    {
        if (options.Categories.HasFlag(DataTransferCategories.History) && await ScalarIntAsync(source, "SELECT count(*) FROM records", ct).ConfigureAwait(false) > options.MaxRowsPerCategory)
            throw new InvalidDataException("Legacy history exceeds the safe row limit.");
        if (options.Categories.HasFlag(DataTransferCategories.Vocabulary) && await ScalarIntAsync(source, "SELECT count(*) FROM vocabulary", ct).ConfigureAwait(false) > options.MaxRowsPerCategory)
            throw new InvalidDataException("Legacy vocabulary exceeds the safe row limit.");
        if (options.Categories.HasFlag(DataTransferCategories.Snippets) && await ScalarIntAsync(source, "SELECT count(*) FROM snippets", ct).ConfigureAwait(false) > options.MaxRowsPerCategory)
            throw new InvalidDataException("Legacy snippets exceed the safe row limit.");
    }

    private static void ValidateSourceSize(string source, long maximumBytes)
    {
        long total = 0;
        foreach (var path in new[] { source, source + "-wal", source + "-shm" })
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                total = checked(total + stream.Length);
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            if (total > maximumBytes) throw new InvalidDataException("The selected database exceeds the safe snapshot-size limit.");
        }
    }

    private static async Task<HashSet<DataTransferIssueCategory>> InspectDeferredSettingsAsync(SqliteConnection connection, CancellationToken ct)
    {
        var issues = new HashSet<DataTransferIssueCategory>();
        if (await ScalarIntAsync(connection, "SELECT count(*) FROM settings", ct).ConfigureAwait(false) != 0)
            issues.Add(DataTransferIssueCategory.LegacySettingsNotImported);
        if (await ScalarIntAsync(connection, "SELECT count(*) FROM settings WHERE lower(key) LIKE '%license%' OR lower(key) LIKE '%activation%'", ct).ConfigureAwait(false) != 0)
            issues.Add(DataTransferIssueCategory.LicenseNotImported);
        if (await ScalarIntAsync(connection, "SELECT count(*) FROM settings WHERE lower(key) LIKE '%cloud%' OR lower(key) LIKE '%consent%' OR lower(key) LIKE '%api_key%'", ct).ConfigureAwait(false) != 0)
            issues.Add(DataTransferIssueCategory.CloudConsentNotImported);
        if (await ScalarIntAsync(connection, "SELECT count(*) FROM settings WHERE lower(key) LIKE '%profile%'", ct).ConfigureAwait(false) != 0)
            issues.Add(DataTransferIssueCategory.LegacyProfilesNotImported);
        return issues;
    }

    private static async Task UpsertSourceAsync(SqliteConnection connection, SqliteTransaction transaction, string sourceId, string now, CancellationToken ct) =>
        await ExecuteAsync(connection, transaction, """
            INSERT INTO data_import_sources(source_id,first_import_utc,last_import_utc) VALUES($source,$now,$now)
            ON CONFLICT(source_id) DO UPDATE SET last_import_utc=excluded.last_import_utc
            """, ct, ("$source", sourceId), ("$now", now)).ConfigureAwait(false);

    private static async Task<bool> MappingExistsAsync(SqliteConnection connection, SqliteTransaction transaction, string sourceId, string table, string legacyId, CancellationToken ct)
    {
        var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT 1 FROM data_import_map WHERE source_id=$source AND source_table=$table AND legacy_id=$legacy LIMIT 1";
        command.Parameters.AddWithValue("$source", sourceId); command.Parameters.AddWithValue("$table", table); command.Parameters.AddWithValue("$legacy", legacyId);
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null;
    }

    private static Task InsertMappingAsync(SqliteConnection connection, SqliteTransaction transaction, string sourceId, string table, string legacyId, string nativeId, string now, CancellationToken ct) =>
        ExecuteAsync(connection, transaction,
            "INSERT INTO data_import_map(source_id,source_table,legacy_id,native_id,imported_utc) VALUES($source,$table,$legacy,$native,$now)", ct,
            ("$source", sourceId), ("$table", table), ("$legacy", legacyId), ("$native", nativeId), ("$now", now));

    private static async Task ExecuteAsync(SqliteConnection connection, SqliteTransaction transaction, string sql, CancellationToken ct, params (string Name, object Value)[] values)
    {
        var command = connection.CreateCommand(); command.Transaction = transaction; command.CommandText = sql;
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task<long> InsertAndGetIdAsync(SqliteConnection connection, SqliteTransaction transaction, string sql, CancellationToken ct, params (string Name, object Value)[] values)
    {
        var command = connection.CreateCommand(); command.Transaction = transaction; command.CommandText = sql + "; SELECT last_insert_rowid();";
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value);
        return (long)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
    }

    private static bool TryLegacyTimestamp(string value, TimeZoneInfo localZone, out DateTimeOffset result)
    {
        if (HasExplicitOffset.IsMatch(value) && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var offset))
        { result = offset.ToUniversalTime(); return true; }
        if (DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var local))
        {
            local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
            if (!localZone.IsInvalidTime(local)) { result = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, localZone), TimeSpan.Zero); return true; }
        }
        result = default; return false;
    }

    private static string ComputeSourceId(string sourcePath)
    {
        var canonical = Path.GetFullPath(sourcePath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToUpperInvariant();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("whisperdesk-legacy-source-v1\0" + canonical))).ToLowerInvariant();
    }

    private static string DeterministicTranscriptId(string sourceId, string legacyId) =>
        "legacy-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sourceId + "\0records\0" + legacyId))).ToLowerInvariant();

    private static string NewBackupPath(string directory, string prefix) =>
        Path.Combine(directory, $"{prefix}-{DateTimeOffset.UtcNow:yyyyMMddTHHmmssfffZ}-{Guid.NewGuid():N}.db");

    private static async Task BackupSqliteAsync(
        string sourcePath,
        string destinationPath,
        long maximumBytes,
        string progressCategory,
        Func<DataTransferProgress, CancellationToken, ValueTask>? progressCallback,
        CancellationToken ct,
        PreparedImportFileLease? precreatedDestination = null)
    {
        ct.ThrowIfCancellationRequested();
        ValidateSourceSize(sourcePath, maximumBytes);
        var owned = precreatedDestination is null;
        var sourceBuilder = new SqliteConnectionStringBuilder { DataSource = sourcePath, Mode = SqliteOpenMode.ReadOnly, Cache = SqliteCacheMode.Private, Pooling = false, DefaultTimeout = 0 };
        var destinationBuilder = new SqliteConnectionStringBuilder { DataSource = destinationPath, Mode = SqliteOpenMode.ReadWriteCreate, Cache = SqliteCacheMode.Private, Pooling = false, DefaultTimeout = 0 };
        try
        {
            if (precreatedDestination is null)
                using (new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
            await using var source = new SqliteConnection(sourceBuilder.ToString()); await source.OpenAsync(ct).ConfigureAwait(false);
            await using var destination = new SqliteConnection(destinationBuilder.ToString()); await destination.OpenAsync(ct).ConfigureAwait(false);
            var sourceBusy = source.CreateCommand(); sourceBusy.CommandText = "PRAGMA busy_timeout=0"; await sourceBusy.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            var destinationBusy = destination.CreateCommand(); destinationBusy.CommandText = "PRAGMA busy_timeout=0"; await destinationBusy.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            var pageSizeCommand = source.CreateCommand(); pageSizeCommand.CommandText = "PRAGMA page_size";
            var pageSize = (long)(await pageSizeCommand.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
            var backup = SQLitePCL.raw.sqlite3_backup_init(destination.Handle, "main", source.Handle, "main");
            if (backup is null || backup.IsInvalid) throw new IOException("SQLite could not initialize the private backup.");
            try
            {
                var busyRetries = 0;
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    var result = SQLitePCL.raw.sqlite3_backup_step(backup, 32);
                    var pageCount = SQLitePCL.raw.sqlite3_backup_pagecount(backup);
                    if (pageCount < 0 || checked((long)pageCount * pageSize) > maximumBytes)
                        throw new InvalidDataException("The database snapshot exceeds the safe size limit.");
                    var remaining = SQLitePCL.raw.sqlite3_backup_remaining(backup);
                    if (progressCallback is not null)
                        await progressCallback(new(progressCategory, Math.Max(0, pageCount - remaining)), ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    if (result == SQLitePCL.raw.SQLITE_DONE) break;
                    if (result == SQLitePCL.raw.SQLITE_OK) { busyRetries = 0; await Task.Yield(); continue; }
                    if (result is SQLitePCL.raw.SQLITE_BUSY or SQLitePCL.raw.SQLITE_LOCKED)
                    {
                        if (++busyRetries > 500) throw new IOException("SQLite backup remained busy beyond the bounded retry period.");
                        await Task.Delay(10, ct).ConfigureAwait(false);
                        continue;
                    }
                    throw new IOException($"SQLite backup failed with result code {result}.");
                }
            }
            finally
            {
                SQLitePCL.raw.sqlite3_backup_finish(backup);
            }
        }
        catch
        {
            if (owned) try { File.Delete(destinationPath); } catch { }
            throw;
        }
    }

    private static async Task<SqliteConnection> OpenReadOnlyAsync(string path, CancellationToken ct)
    {
        var builder = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Cache = SqliteCacheMode.Private, Pooling = false };
        var connection = new SqliteConnection(builder.ToString()); await connection.OpenAsync(ct).ConfigureAwait(false); return connection;
    }

    private async Task<SqliteConnection> OpenNativeAsync(CancellationToken ct)
    {
        var builder = new SqliteConnectionStringBuilder { DataSource = _paths.Database, Mode = SqliteOpenMode.ReadWrite, Cache = SqliteCacheMode.Private, Pooling = false };
        var connection = new SqliteConnection(builder.ToString()); await connection.OpenAsync(ct).ConfigureAwait(false); return connection;
    }

    private async Task<SqliteConnection> OpenNativeReadOnlyAsync(CancellationToken ct) => await OpenReadOnlyAsync(_paths.Database, ct).ConfigureAwait(false);

    private static async Task<int> ScalarIntAsync(SqliteConnection connection, string sql, CancellationToken ct)
    {
        var command = connection.CreateCommand(); command.CommandText = sql;
        return checked((int)(long)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!);
    }

    private static bool PathsEqual(string left, string right) => string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);
}
