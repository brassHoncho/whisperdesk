using Microsoft.Data.Sqlite;

namespace WhisperDesk.Core;

public sealed record TranscriptRecord(string Id, string Text, DateTimeOffset CreatedUtc, string ProviderId);
public sealed record VocabularyEntry(long Id, string Profile, string Spoken, string Replacement);
public sealed record Snippet(long Id, string Name, string Content)
{
    public bool HasUsableText => !string.IsNullOrWhiteSpace(Content);
    public string DisplayContent => HasUsableText ? Content : "No usable text is saved in this snippet.";
}

public sealed partial class NativeStore
{
    public const int SupportedSchemaVersion = 3;
    private readonly string _connectionString;
    private readonly string _databasePath;

    public NativeStore(AppPaths paths)
    {
        paths.EnsureCreated();
        _databasePath = paths.Database;
        _connectionString = new SqliteConnectionStringBuilder { DataSource = paths.Database, Mode = SqliteOpenMode.ReadWriteCreate }.ToString();
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (File.Exists(_databasePath))
        {
            var identity = PhysicalFileIdentity.ResolveExistingFile(_databasePath);
            if (identity.NumberOfLinks != 1 || !string.Equals(Path.GetFullPath(_databasePath), Path.GetFullPath(identity.FinalPath), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The native database path is a file or directory alias; no changes were made.");
        }
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = "SELECT count(*) FROM sqlite_schema WHERE type='table' AND name NOT LIKE 'sqlite_%'";
        var existingTableCount = (long)(await command.ExecuteScalarAsync(cancellationToken))!;
        command.CommandText = "SELECT count(*) FROM sqlite_schema WHERE type='table' AND name='metadata'";
        var hasMetadata = (long)(await command.ExecuteScalarAsync(cancellationToken))! != 0;
        if (existingTableCount != 0 && !hasMetadata)
            throw new InvalidOperationException("The existing database is not a recognized native WhisperDesk database; no changes were made.");

        command.CommandText = "CREATE TABLE IF NOT EXISTS metadata(key TEXT PRIMARY KEY, value TEXT NOT NULL);";
        await command.ExecuteNonQueryAsync(cancellationToken);
        command.CommandText = "SELECT value FROM metadata WHERE key='schema_version'";
        var value = await command.ExecuteScalarAsync(cancellationToken) as string;
        if (value is null && existingTableCount > 0)
            throw new InvalidOperationException("The existing database has no native schema version; no changes were made.");
        var version = 0;
        if (value is not null && (!int.TryParse(value, out version) || version < 1 || version > SupportedSchemaVersion))
            throw new InvalidOperationException($"Database schema '{value}' is unsupported; expected schema 1 through {SupportedSchemaVersion}.");

        command.CommandText = """
            CREATE TABLE IF NOT EXISTS settings(key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS transcripts(id TEXT PRIMARY KEY, text TEXT NOT NULL, created_utc TEXT NOT NULL, provider_id TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS ix_transcripts_created ON transcripts(created_utc DESC);
            CREATE TABLE IF NOT EXISTS vocabulary(id INTEGER PRIMARY KEY AUTOINCREMENT, profile TEXT NOT NULL, spoken TEXT NOT NULL, replacement TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS snippets(id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL, content TEXT NOT NULL);
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);

        if (version < 2)
        {
            command.CommandText = """
                CREATE TABLE data_import_sources(
                    source_id TEXT PRIMARY KEY,
                    first_import_utc TEXT NOT NULL,
                    last_import_utc TEXT NOT NULL
                );
                CREATE TABLE data_import_map(
                    source_id TEXT NOT NULL,
                    source_table TEXT NOT NULL,
                    legacy_id TEXT NOT NULL,
                    native_id TEXT NOT NULL,
                    imported_utc TEXT NOT NULL,
                    PRIMARY KEY(source_id,source_table,legacy_id),
                    FOREIGN KEY(source_id) REFERENCES data_import_sources(source_id) ON DELETE CASCADE
                );
                CREATE INDEX ix_data_import_map_native ON data_import_map(source_table,native_id);
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        if (version < 3)
        {
            command.CommandText = """
                CREATE TABLE pending_recordings(
                    recording_id TEXT PRIMARY KEY NOT NULL,
                    descriptor_version INTEGER NOT NULL,
                    created_utc TEXT NOT NULL,
                    reason TEXT NOT NULL,
                    state TEXT NOT NULL,
                    revision TEXT NOT NULL,
                    wav_leaf TEXT NOT NULL,
                    sessions_volume_hex TEXT NOT NULL,
                    sessions_file_hex TEXT NOT NULL,
                    database_volume_hex TEXT NOT NULL,
                    database_file_hex TEXT NOT NULL,
                    wav_volume_hex TEXT NOT NULL,
                    wav_file_hex TEXT NOT NULL,
                    accepted_samples INTEGER NOT NULL,
                    committed_samples INTEGER NOT NULL,
                    wav_bytes INTEGER NOT NULL,
                    wav_sha256 TEXT NOT NULL,
                    provider_kind TEXT NOT NULL,
                    provider_id TEXT NOT NULL,
                    model_sha256 TEXT NOT NULL,
                    expected_model_bytes INTEGER NOT NULL,
                    requested_device INTEGER NOT NULL,
                    runtime_selection TEXT NOT NULL,
                    profile TEXT NOT NULL,
                    vocabulary_json TEXT NOT NULL,
                    CHECK(descriptor_version = 1),
                    CHECK(length(CAST(recording_id AS BLOB)) = 36),
                    CHECK(length(CAST(created_utc AS BLOB)) = 28),
                    CHECK(reason = 'no_speech'),
                    CHECK(state IN ('pending','discard_requested','saved_cleanup_pending')),
                    CHECK(length(CAST(revision AS BLOB)) = 36),
                    CHECK(length(CAST(wav_leaf AS BLOB)) = 77),
                    CHECK(length(sessions_volume_hex) = 16 AND length(sessions_file_hex) = 16),
                    CHECK(length(database_volume_hex) = 16 AND length(database_file_hex) = 16),
                    CHECK(length(wav_volume_hex) = 16 AND length(wav_file_hex) = 16),
                    CHECK(accepted_samples > 0 AND accepted_samples <= 28800000),
                    CHECK(committed_samples = accepted_samples),
                    CHECK(wav_bytes = 44 + accepted_samples * 2 AND wav_bytes <= 57600044),
                    CHECK(length(wav_sha256) = 64),
                    CHECK(provider_kind IN ('WhisperCpp','Nemo','NemoNative')),
                    CHECK(length(CAST(provider_id AS BLOB)) BETWEEN 1 AND 512),
                    CHECK(length(model_sha256) = 64),
                    CHECK(expected_model_bytes >= 0),
                    CHECK(requested_device BETWEEN -1 AND 32),
                    CHECK(runtime_selection IN ('','builtin-speech-cpu-v1')),
                    CHECK(length(CAST(profile AS BLOB)) <= 1024),
                    CHECK(length(CAST(vocabulary_json AS BLOB)) <= 2097152)
                );
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        if (version < SupportedSchemaVersion)
        {
            command.CommandText = value is null
                ? "INSERT INTO metadata(key,value) VALUES('schema_version',$version)"
                : "UPDATE metadata SET value=$version WHERE key='schema_version'";
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$version", SupportedSchemaVersion.ToString(System.Globalization.CultureInfo.InvariantCulture));
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    public Task SetSettingAsync(string key, string value, CancellationToken ct = default) => ExecuteAsync(
        "INSERT INTO settings(key,value) VALUES($key,$value) ON CONFLICT(key) DO UPDATE SET value=excluded.value", ct, ("$key", key), ("$value", value));

    public async Task SetSettingsAsync(IReadOnlyDictionary<string, string> settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = "INSERT INTO settings(key,value) VALUES($key,$value) ON CONFLICT(key) DO UPDATE SET value=excluded.value";
        var key = command.Parameters.Add("$key", SqliteType.Text);
        var value = command.Parameters.Add("$value", SqliteType.Text);
        foreach (var setting in settings)
        {
            if (string.IsNullOrEmpty(setting.Key)) throw new ArgumentException("Setting keys cannot be empty.", nameof(settings));
            key.Value = setting.Key;
            value.Value = setting.Value ?? throw new ArgumentException("Setting values cannot be null.", nameof(settings));
            await command.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
    }

    public async Task<string?> GetSettingAsync(string key, CancellationToken ct = default)
    {
        await using var c = await OpenAsync(ct); await using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT value FROM settings WHERE key=$key"; cmd.Parameters.AddWithValue("$key", key);
        return await cmd.ExecuteScalarAsync(ct) as string;
    }

    public async Task<IReadOnlyDictionary<string, string?>> GetSettingsAsync(
        IReadOnlyCollection<string> keys,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var result = keys.Distinct(StringComparer.Ordinal).ToDictionary(static key => key, static _ => (string?)null, StringComparer.Ordinal);
        if (result.Count == 0) return result;
        if (result.Keys.Any(string.IsNullOrEmpty)) throw new ArgumentException("Setting keys cannot be empty.", nameof(keys));

        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        var parameterNames = new List<string>(result.Count);
        var index = 0;
        foreach (var requestedKey in result.Keys)
        {
            var parameterName = $"$key{index++}";
            parameterNames.Add(parameterName);
            command.Parameters.AddWithValue(parameterName, requestedKey);
        }
        command.CommandText = $"SELECT key,value FROM settings WHERE key IN ({string.Join(',', parameterNames)})";
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) result[reader.GetString(0)] = reader.GetString(1);
        return result;
    }

    public Task DeleteSettingAsync(string key, CancellationToken ct = default) => ExecuteAsync("DELETE FROM settings WHERE key=$key", ct, ("$key", key));

    public Task AddTranscriptAsync(TranscriptRecord item, CancellationToken ct = default) => ExecuteAsync(
        "INSERT INTO transcripts(id,text,created_utc,provider_id) VALUES($id,$text,$created,$provider)", ct,
        ("$id", item.Id), ("$text", item.Text), ("$created", item.CreatedUtc.UtcDateTime.ToString("O")), ("$provider", item.ProviderId));

    public async Task<IReadOnlyList<TranscriptRecord>> ListTranscriptsAsync(string? search = null, int limit = 100, CancellationToken ct = default)
    {
        if (limit is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(limit));
        await using var c = await OpenAsync(ct); await using var cmd = c.CreateCommand();
        cmd.CommandText = string.IsNullOrWhiteSpace(search)
            ? "SELECT id,text,created_utc,provider_id FROM transcripts ORDER BY created_utc DESC LIMIT $limit"
            : "SELECT id,text,created_utc,provider_id FROM transcripts WHERE instr(lower(text),lower($search))>0 ORDER BY created_utc DESC LIMIT $limit";
        cmd.Parameters.AddWithValue("$limit", limit);
        if (!string.IsNullOrWhiteSpace(search)) cmd.Parameters.AddWithValue("$search", search);
        var output = new List<TranscriptRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) output.Add(new(reader.GetString(0), reader.GetString(1), DateTimeOffset.Parse(reader.GetString(2)), reader.GetString(3)));
        return output;
    }

    public Task DeleteTranscriptAsync(string id, CancellationToken ct = default) => ExecuteAsync("DELETE FROM transcripts WHERE id=$id", ct, ("$id", id));

    public async Task<long> AddVocabularyAsync(string profile, string spoken, string replacement, CancellationToken ct = default) =>
        await InsertAndGetIdAsync("INSERT INTO vocabulary(profile,spoken,replacement) VALUES($profile,$spoken,$replacement)", ct,
            ("$profile", profile), ("$spoken", spoken), ("$replacement", replacement));

    public async Task<IReadOnlyList<VocabularyEntry>> ListVocabularyAsync(string? profile = null, CancellationToken ct = default)
    {
        await using var c = await OpenAsync(ct); await using var cmd = c.CreateCommand();
        cmd.CommandText = profile is null ? "SELECT id,profile,spoken,replacement FROM vocabulary ORDER BY id" : "SELECT id,profile,spoken,replacement FROM vocabulary WHERE profile=$profile ORDER BY id";
        if (profile is not null) cmd.Parameters.AddWithValue("$profile", profile);
        var output = new List<VocabularyEntry>(); await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) output.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
        return output;
    }

    public Task UpdateVocabularyAsync(VocabularyEntry item, CancellationToken ct = default) => ExecuteAsync(
        "UPDATE vocabulary SET profile=$profile,spoken=$spoken,replacement=$replacement WHERE id=$id", ct,
        ("$profile", item.Profile), ("$spoken", item.Spoken), ("$replacement", item.Replacement), ("$id", item.Id));
    public Task DeleteVocabularyAsync(long id, CancellationToken ct = default) => ExecuteAsync("DELETE FROM vocabulary WHERE id=$id", ct, ("$id", id));

    public async Task<long> AddSnippetAsync(string name, string content, CancellationToken ct = default) =>
        await InsertAndGetIdAsync("INSERT INTO snippets(name,content) VALUES($name,$content)", ct, ("$name", name), ("$content", content));

    public async Task<IReadOnlyList<Snippet>> ListSnippetsAsync(CancellationToken ct = default)
    {
        await using var c = await OpenAsync(ct); await using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT id,name,content FROM snippets ORDER BY id";
        var output = new List<Snippet>(); await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) output.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2)));
        return output;
    }
    public Task UpdateSnippetAsync(Snippet item, CancellationToken ct = default) => ExecuteAsync("UPDATE snippets SET name=$name,content=$content WHERE id=$id", ct, ("$name", item.Name), ("$content", item.Content), ("$id", item.Id));
    public Task DeleteSnippetAsync(long id, CancellationToken ct = default) => ExecuteAsync("DELETE FROM snippets WHERE id=$id", ct, ("$id", id));

    private async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        var c = new SqliteConnection(_connectionString); await c.OpenAsync(ct); return c;
    }

    internal string DatabasePath => _databasePath;

    private async Task ExecuteAsync(string sql, CancellationToken ct, params (string Name, object Value)[] values)
    {
        await using var c = await OpenAsync(ct); await using var cmd = c.CreateCommand(); cmd.CommandText = sql;
        foreach (var (name, value) in values) cmd.Parameters.AddWithValue(name, value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task<long> InsertAndGetIdAsync(string sql, CancellationToken ct, params (string Name, object Value)[] values)
    {
        await using var c = await OpenAsync(ct); await using var cmd = c.CreateCommand(); cmd.CommandText = sql + "; SELECT last_insert_rowid();";
        foreach (var (name, value) in values) cmd.Parameters.AddWithValue(name, value);
        return (long)(await cmd.ExecuteScalarAsync(ct))!;
    }
}
