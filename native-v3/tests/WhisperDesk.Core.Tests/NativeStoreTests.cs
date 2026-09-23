using Microsoft.Data.Sqlite;
using System.Runtime.InteropServices;
using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class NativeStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "WhisperDeskTests", Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    [Fact]
    public async Task RealSqliteCrudAndSearchRoundTrips()
    {
        var paths = new AppPaths(_root); var store = new NativeStore(paths); await store.InitializeAsync();
        await store.SetSettingAsync("theme", "dark"); Assert.Equal("dark", await store.GetSettingAsync("theme"));
        await store.AddTranscriptAsync(new("one", "Unicode café dictation", DateTimeOffset.UtcNow, "local"));
        Assert.Single(await store.ListTranscriptsAsync("café"));
        var vocabularyId = await store.AddVocabularyAsync("default", "codex", "Codex");
        await store.UpdateVocabularyAsync(new(vocabularyId, "default", "code x", "Codex"));
        Assert.Equal("code x", Assert.Single(await store.ListVocabularyAsync("default")).Spoken);
        var snippetId = await store.AddSnippetAsync("sig", "Regards");
        await store.UpdateSnippetAsync(new(snippetId, "signature", "Thanks"));
        Assert.Equal("Thanks", Assert.Single(await store.ListSnippetsAsync()).Content);
        await store.DeleteTranscriptAsync("one"); await store.DeleteVocabularyAsync(vocabularyId); await store.DeleteSnippetAsync(snippetId); await store.DeleteSettingAsync("theme");
        Assert.Empty(await store.ListTranscriptsAsync()); Assert.Empty(await store.ListVocabularyAsync()); Assert.Empty(await store.ListSnippetsAsync()); Assert.Null(await store.GetSettingAsync("theme"));
    }

    [Fact]
    public async Task BatchSettingsFailureRollsBackEveryValue()
    {
        var paths = new AppPaths(_root); var store = new NativeStore(paths); await store.InitializeAsync();
        await store.SetSettingsAsync(new Dictionary<string, string>
        {
            ["runtime"] = "old-runtime", ["model"] = "old-model", ["hash"] = "old-hash", ["provider"] = "WhisperCpp"
        });
        await using (var connection = new SqliteConnection($"Data Source={paths.Database}"))
        {
            await connection.OpenAsync(); var command = connection.CreateCommand();
            command.CommandText = "CREATE TRIGGER fail_hash BEFORE UPDATE ON settings WHEN NEW.key='hash' BEGIN SELECT RAISE(ABORT,'forced batch failure'); END;";
            await command.ExecuteNonQueryAsync();
        }

        await Assert.ThrowsAsync<SqliteException>(() => store.SetSettingsAsync(new Dictionary<string, string>
        {
            ["runtime"] = "new-runtime", ["model"] = "new-model", ["hash"] = "new-hash", ["provider"] = "Nemo"
        }));

        var actual = await store.GetSettingsAsync(["runtime", "model", "hash", "provider"]);
        Assert.Equal("old-runtime", actual["runtime"]);
        Assert.Equal("old-model", actual["model"]);
        Assert.Equal("old-hash", actual["hash"]);
        Assert.Equal("WhisperCpp", actual["provider"]);
    }

    [Fact]
    public async Task BatchSettingsReaderNeverObservesMixedProviderTuple()
    {
        var paths = new AppPaths(_root); var store = new NativeStore(paths); await store.InitializeAsync();
        var first = new Dictionary<string, string>
        {
            ["runtime"] = "runtime-a", ["model"] = "model-a", ["hash"] = "hash-a", ["provider"] = "Nemo"
        };
        var second = new Dictionary<string, string>
        {
            ["runtime"] = "runtime-b", ["model"] = "model-b", ["hash"] = "hash-b", ["provider"] = "WhisperCpp"
        };
        await store.SetSettingsAsync(first);

        var writer = Task.Run(async () =>
        {
            for (var index = 0; index < 200; index++)
                await store.SetSettingsAsync(index % 2 == 0 ? second : first);
        });
        for (var index = 0; index < 400; index++)
        {
            var snapshot = await store.GetSettingsAsync(["runtime", "model", "hash", "provider"]);
            var values = new[] { snapshot["runtime"], snapshot["model"], snapshot["hash"], snapshot["provider"] };
            Assert.True(values.SequenceEqual(new string?[] { "runtime-a", "model-a", "hash-a", "Nemo" }) ||
                        values.SequenceEqual(new string?[] { "runtime-b", "model-b", "hash-b", "WhisperCpp" }),
                $"Observed mixed settings tuple: {string.Join(", ", values)}");
        }
        await writer;
    }

    [Fact]
    public async Task NewerSchemaIsRejected()
    {
        var paths = new AppPaths(_root); paths.EnsureCreated();
        await using (var c = new SqliteConnection($"Data Source={paths.Database}"))
        { await c.OpenAsync(); var cmd = c.CreateCommand(); cmd.CommandText = "CREATE TABLE metadata(key TEXT PRIMARY KEY,value TEXT NOT NULL); INSERT INTO metadata VALUES('schema_version','99');"; await cmd.ExecuteNonQueryAsync(); }
        await Assert.ThrowsAsync<InvalidOperationException>(() => new NativeStore(paths).InitializeAsync());
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("invalid")]
    public async Task ExplicitUnsupportedSchemaIsRejected(string version)
    {
        var paths = new AppPaths(_root); paths.EnsureCreated();
        await using (var c = new SqliteConnection($"Data Source={paths.Database}"))
        { await c.OpenAsync(); var cmd = c.CreateCommand(); cmd.CommandText = "CREATE TABLE metadata(key TEXT PRIMARY KEY,value TEXT NOT NULL); INSERT INTO metadata VALUES('schema_version',$version);"; cmd.Parameters.AddWithValue("$version", version); await cmd.ExecuteNonQueryAsync(); }
        await Assert.ThrowsAsync<InvalidOperationException>(() => new NativeStore(paths).InitializeAsync());
    }

    [Fact]
    public async Task SchemaOneMigratesTransactionallyToCurrentSchemaAndPreservesImportMappings()
    {
        var paths = new AppPaths(_root); paths.EnsureCreated();
        await using (var connection = new SqliteConnection($"Data Source={paths.Database}"))
        {
            await connection.OpenAsync(); var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE metadata(key TEXT PRIMARY KEY,value TEXT NOT NULL);
                INSERT INTO metadata VALUES('schema_version','1');
                CREATE TABLE settings(key TEXT PRIMARY KEY,value TEXT NOT NULL);
                CREATE TABLE transcripts(id TEXT PRIMARY KEY,text TEXT NOT NULL,created_utc TEXT NOT NULL,provider_id TEXT NOT NULL);
                CREATE TABLE vocabulary(id INTEGER PRIMARY KEY AUTOINCREMENT,profile TEXT NOT NULL,spoken TEXT NOT NULL,replacement TEXT NOT NULL);
                CREATE TABLE snippets(id INTEGER PRIMARY KEY AUTOINCREMENT,name TEXT NOT NULL,content TEXT NOT NULL);
                INSERT INTO transcripts VALUES('keep','existing','2025-01-01T00:00:00Z','local');
                """;
            await command.ExecuteNonQueryAsync();
        }

        await new NativeStore(paths).InitializeAsync();

        await using var verify = new SqliteConnection($"Data Source={paths.Database};Mode=ReadOnly");
        await verify.OpenAsync(); var query = verify.CreateCommand();
        query.CommandText = "SELECT value FROM metadata WHERE key='schema_version'; SELECT count(*) FROM data_import_sources; SELECT count(*) FROM data_import_map; SELECT text FROM transcripts WHERE id='keep';";
        await using var reader = await query.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync()); Assert.Equal("3", reader.GetString(0));
        Assert.True(await reader.NextResultAsync()); Assert.True(await reader.ReadAsync()); Assert.Equal(0, reader.GetInt64(0));
        Assert.True(await reader.NextResultAsync()); Assert.True(await reader.ReadAsync()); Assert.Equal(0, reader.GetInt64(0));
        Assert.True(await reader.NextResultAsync()); Assert.True(await reader.ReadAsync()); Assert.Equal("existing", reader.GetString(0));
    }

    [Fact]
    public async Task SchemaTwoMigratesToThreeWithPendingRecoveryTableAndPreservesExistingData()
    {
        var paths = new AppPaths(_root); paths.EnsureCreated();
        await using (var connection = new SqliteConnection($"Data Source={paths.Database};Pooling=False"))
        {
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE metadata(key TEXT PRIMARY KEY,value TEXT NOT NULL);
                INSERT INTO metadata VALUES('schema_version','2');
                CREATE TABLE settings(key TEXT PRIMARY KEY,value TEXT NOT NULL);
                CREATE TABLE transcripts(id TEXT PRIMARY KEY,text TEXT NOT NULL,created_utc TEXT NOT NULL,provider_id TEXT NOT NULL);
                CREATE INDEX ix_transcripts_created ON transcripts(created_utc DESC);
                CREATE TABLE vocabulary(id INTEGER PRIMARY KEY AUTOINCREMENT,profile TEXT NOT NULL,spoken TEXT NOT NULL,replacement TEXT NOT NULL);
                CREATE TABLE snippets(id INTEGER PRIMARY KEY AUTOINCREMENT,name TEXT NOT NULL,content TEXT NOT NULL);
                CREATE TABLE data_import_sources(source_id TEXT PRIMARY KEY,first_import_utc TEXT NOT NULL,last_import_utc TEXT NOT NULL);
                CREATE TABLE data_import_map(source_id TEXT NOT NULL,source_table TEXT NOT NULL,legacy_id TEXT NOT NULL,native_id TEXT NOT NULL,imported_utc TEXT NOT NULL,PRIMARY KEY(source_id,source_table,legacy_id),FOREIGN KEY(source_id) REFERENCES data_import_sources(source_id) ON DELETE CASCADE);
                CREATE INDEX ix_data_import_map_native ON data_import_map(source_table,native_id);
                INSERT INTO transcripts VALUES('keep','existing','2025-01-01T00:00:00.0000000Z','local');
                INSERT INTO data_import_sources VALUES('source','2025-01-01T00:00:00.0000000Z','2025-01-01T00:00:00.0000000Z');
                """;
            await command.ExecuteNonQueryAsync();
        }

        await new NativeStore(paths).InitializeAsync();

        await using var verify = new SqliteConnection($"Data Source={paths.Database};Mode=ReadOnly;Pooling=False");
        await verify.OpenAsync();
        var query = verify.CreateCommand();
        query.CommandText = "SELECT value FROM metadata WHERE key='schema_version'; SELECT count(*) FROM pending_recordings; SELECT text FROM transcripts WHERE id='keep'; SELECT count(*) FROM data_import_sources WHERE source_id='source';";
        await using var reader = await query.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync()); Assert.Equal("3", reader.GetString(0));
        Assert.True(await reader.NextResultAsync()); Assert.True(await reader.ReadAsync()); Assert.Equal(0, reader.GetInt64(0));
        Assert.True(await reader.NextResultAsync()); Assert.True(await reader.ReadAsync()); Assert.Equal("existing", reader.GetString(0));
        Assert.True(await reader.NextResultAsync()); Assert.True(await reader.ReadAsync()); Assert.Equal(1, reader.GetInt64(0));
    }

    [Fact]
    public async Task FailedSchemaThreeDdlRollsBackVersionAndPreservesSchemaTwoData()
    {
        var paths = new AppPaths(_root); paths.EnsureCreated();
        await using (var connection = new SqliteConnection($"Data Source={paths.Database};Pooling=False"))
        {
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE metadata(key TEXT PRIMARY KEY,value TEXT NOT NULL);
                INSERT INTO metadata VALUES('schema_version','2');
                CREATE TABLE settings(key TEXT PRIMARY KEY,value TEXT NOT NULL);
                CREATE TABLE transcripts(id TEXT PRIMARY KEY,text TEXT NOT NULL,created_utc TEXT NOT NULL,provider_id TEXT NOT NULL);
                CREATE INDEX ix_transcripts_created ON transcripts(created_utc DESC);
                CREATE TABLE vocabulary(id INTEGER PRIMARY KEY AUTOINCREMENT,profile TEXT NOT NULL,spoken TEXT NOT NULL,replacement TEXT NOT NULL);
                CREATE TABLE snippets(id INTEGER PRIMARY KEY AUTOINCREMENT,name TEXT NOT NULL,content TEXT NOT NULL);
                CREATE TABLE data_import_sources(source_id TEXT PRIMARY KEY,first_import_utc TEXT NOT NULL,last_import_utc TEXT NOT NULL);
                CREATE TABLE data_import_map(source_id TEXT NOT NULL,source_table TEXT NOT NULL,legacy_id TEXT NOT NULL,native_id TEXT NOT NULL,imported_utc TEXT NOT NULL,PRIMARY KEY(source_id,source_table,legacy_id),FOREIGN KEY(source_id) REFERENCES data_import_sources(source_id) ON DELETE CASCADE);
                CREATE INDEX ix_data_import_map_native ON data_import_map(source_table,native_id);
                CREATE VIEW pending_recordings AS SELECT 'collision' AS recording_id;
                INSERT INTO transcripts VALUES('keep','existing','2025-01-01T00:00:00.0000000Z','local');
                """;
            await command.ExecuteNonQueryAsync();
        }

        await Assert.ThrowsAsync<SqliteException>(() => new NativeStore(paths).InitializeAsync());

        await using var verify = new SqliteConnection($"Data Source={paths.Database};Mode=ReadOnly;Pooling=False");
        await verify.OpenAsync();
        var version = verify.CreateCommand(); version.CommandText = "SELECT value FROM metadata WHERE key='schema_version'";
        Assert.Equal("2", await version.ExecuteScalarAsync());
        var history = verify.CreateCommand(); history.CommandText = "SELECT text FROM transcripts WHERE id='keep'";
        Assert.Equal("existing", await history.ExecuteScalarAsync());
        var collision = verify.CreateCommand(); collision.CommandText = "SELECT type FROM sqlite_schema WHERE name='pending_recordings'";
        Assert.Equal("view", await collision.ExecuteScalarAsync());
    }

    [Fact]
    public async Task ExistingUnrecognizedDatabaseFailsClosedBeforeCreatingNativeMetadata()
    {
        var legacy = Path.Combine(_root, "legacy.db"); Directory.CreateDirectory(_root);
        await using (var connection = new SqliteConnection($"Data Source={legacy};Pooling=False"))
        {
            await connection.OpenAsync(); var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE schema_info(key TEXT PRIMARY KEY,value TEXT NOT NULL); INSERT INTO schema_info VALUES('version','5');";
            await command.ExecuteNonQueryAsync();
        }
        var before = ReadAllBytesShared(legacy);
        var paths = new AppPaths(Path.Combine(_root, "native")); paths.EnsureCreated();
        Assert.True(CreateHardLink(paths.Database, legacy, IntPtr.Zero), $"CreateHardLink failed: {Marshal.GetLastWin32Error()}");

        await Assert.ThrowsAsync<InvalidOperationException>(() => new NativeStore(paths).InitializeAsync());

        Assert.Equal(before, ReadAllBytesShared(legacy));
        await using var verify = new SqliteConnection($"Data Source={legacy};Mode=ReadOnly;Pooling=False"); await verify.OpenAsync();
        var query = verify.CreateCommand(); query.CommandText = "SELECT count(*) FROM sqlite_schema WHERE type='table' AND name='metadata'";
        Assert.Equal(0L, await query.ExecuteScalarAsync());
    }

    [Fact]
    public async Task HardlinkedEmptyNativePathFailsClosedBeforeInitialization()
    {
        var source = Path.Combine(_root, "empty-source.db"); Directory.CreateDirectory(_root); await File.WriteAllBytesAsync(source, []);
        var paths = new AppPaths(Path.Combine(_root, "native")); paths.EnsureCreated();
        Assert.True(CreateHardLink(paths.Database, source, IntPtr.Zero), $"CreateHardLink failed: {Marshal.GetLastWin32Error()}");

        await Assert.ThrowsAsync<InvalidOperationException>(() => new NativeStore(paths).InitializeAsync());

        Assert.Empty(ReadAllBytesShared(source));
    }

    [Fact]
    public async Task SingleLinkMetadataOnlyDatabaseWithoutVersionFailsClosedAndRemainsByteIdentical()
    {
        var paths = new AppPaths(_root); paths.EnsureCreated();
        await using (var connection = new SqliteConnection($"Data Source={paths.Database};Pooling=False"))
        {
            await connection.OpenAsync(); var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE metadata(key TEXT PRIMARY KEY,value TEXT NOT NULL); INSERT INTO metadata VALUES('unrelated','preserve');";
            await command.ExecuteNonQueryAsync();
        }
        var before = ReadAllBytesShared(paths.Database);

        await Assert.ThrowsAsync<InvalidOperationException>(() => new NativeStore(paths).InitializeAsync());

        Assert.Equal(before, ReadAllBytesShared(paths.Database));
        await using var verify = new SqliteConnection($"Data Source={paths.Database};Mode=ReadOnly;Pooling=False"); await verify.OpenAsync();
        var schema = verify.CreateCommand(); schema.CommandText = "SELECT group_concat(name || ':' || type,'|') FROM sqlite_schema WHERE name NOT LIKE 'sqlite_%' ORDER BY name";
        Assert.Equal("metadata:table", await schema.ExecuteScalarAsync());
        var value = verify.CreateCommand(); value.CommandText = "SELECT value FROM metadata WHERE key='unrelated'";
        Assert.Equal("preserve", await value.ExecuteScalarAsync());
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string newFileName, string existingFileName, IntPtr securityAttributes);

    private static byte[] ReadAllBytesShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var memory = new MemoryStream(); stream.CopyTo(memory); return memory.ToArray();
    }
}
