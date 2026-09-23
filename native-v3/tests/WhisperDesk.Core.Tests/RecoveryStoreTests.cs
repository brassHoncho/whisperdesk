using Microsoft.Data.Sqlite;
using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

[Collection("RecoverySerial")]
public sealed class RecoveryStoreTests
{
    [Theory]
    [InlineData("descriptor_version=2")]
    [InlineData("created_utc='2025-01-02T03:04:05.0000000z'")]
    [InlineData("state='future_state'")]
    [InlineData("revision='not-a-guid'")]
    [InlineData("wav_leaf='not-a-canonical-leaf'")]
    [InlineData("sessions_volume_hex='FFFFFFFFFFFFFFFF'")]
    [InlineData("accepted_samples=0")]
    [InlineData("committed_samples=accepted_samples+1")]
    [InlineData("wav_bytes=wav_bytes+1")]
    [InlineData("wav_sha256=upper(wav_sha256)")]
    [InlineData("provider_kind='Cloud'")]
    [InlineData("provider_id=replace(hex(zeroblob(129)),'00','p')")]
    [InlineData("model_sha256=upper(model_sha256)")]
    [InlineData("expected_model_bytes=-1")]
    [InlineData("requested_device=33")]
    [InlineData("runtime_selection='future-runtime'")]
    [InlineData("profile=replace(hex(zeroblob(129)),'00','p')")]
    [InlineData("vocabulary_json='[{\"id\":1,\"profile\":\"default\",\"spoken\":\"s\",\"replacement\":\"r\",\"extra\":1}]'")]
    [InlineData("vocabulary_json='[{\"id\":1,\"id\":1,\"profile\":\"default\",\"spoken\":\"s\",\"replacement\":\"r\"}]'")]
    public async Task PublicOpenRejectsEachMalformedSelectedDescriptorField(string mutation)
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (session, capture) = await fixture.CreateRegisteredAsync();
        var selection = session.Descriptor!.Selection;
        await session.DisposeAsync();
        await using (var connection = new SqliteConnection($"Data Source={fixture.Paths.Database};Pooling=False"))
        {
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = $"PRAGMA ignore_check_constraints=ON; UPDATE pending_recordings SET {mutation}";
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        var opened = await fixture.Service.OpenSelectedAsync(selection);

        Assert.Equal(RecoveryResultCode.UnavailableMetadata, opened.Code);
        Assert.Null(opened.Session);
        Assert.True(File.Exists(capture.Artifact.Path));
        await using var verify = new SqliteConnection($"Data Source={fixture.Paths.Database};Mode=ReadOnly;Pooling=False");
        await verify.OpenAsync();
        var count = verify.CreateCommand();
        count.CommandText = "SELECT count(*) FROM pending_recordings";
        Assert.Equal(1L, await count.ExecuteScalarAsync());
    }

    [Theory]
    [InlineData("descriptor_version", "X'31'", "blob", 1)]
    [InlineData("created_utc", "X'32303235'", "blob", 4)]
    [InlineData("state", "X'70656E64696E67'", "blob", 7)]
    [InlineData("revision", "X'00'", "blob", 1)]
    [InlineData("wav_leaf", "X'00'", "blob", 1)]
    [InlineData("sessions_volume_hex", "X'00'", "blob", 1)]
    [InlineData("accepted_samples", "X'34'", "blob", 1)]
    [InlineData("wav_sha256", "X'00'", "blob", 1)]
    [InlineData("provider_kind", "X'00'", "blob", 1)]
    [InlineData("provider_id", "X'00'", "blob", 1)]
    [InlineData("model_sha256", "X'00'", "blob", 1)]
    [InlineData("expected_model_bytes", "X'30'", "blob", 1)]
    [InlineData("requested_device", "X'2D31'", "blob", 2)]
    [InlineData("runtime_selection", "X'00'", "blob", 1)]
    [InlineData("profile", "X'00'", "blob", 1)]
    [InlineData("vocabulary_json", "X'5B5D'", "blob", 2)]
    public async Task SelectedOpenRejectsWrongStorageClassBeforeMaterializationAndPreservesRowAndAudio(
        string field, string expression, string expectedType, long expectedLength)
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (session, capture) = await fixture.CreateRegisteredAsync();
        var selection = session.Descriptor!.Selection;
        await session.DisposeAsync();
        var audio = await File.ReadAllBytesAsync(capture.Artifact.Path);
        await MutatePendingAsync(fixture, $"{field}={expression}");

        var opened = await fixture.Service.OpenSelectedAsync(selection);

        Assert.Equal(RecoveryResultCode.UnavailableMetadata, opened.Code);
        Assert.Null(opened.Session);
        Assert.Equal((expectedType, expectedLength), await ReadStorageShapeAsync(fixture, field));
        Assert.Equal(audio, await File.ReadAllBytesAsync(capture.Artifact.Path));
        Assert.Equal(1L, await CountPendingAsync(fixture));
    }

    [Fact]
    public async Task SelectedOpenRejectsGiantTextWithoutClrAllocationProportionalToPayload()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (session, capture) = await fixture.CreateRegisteredAsync();
        var selection = session.Descriptor!.Selection;
        await session.DisposeAsync();
        var audio = await File.ReadAllBytesAsync(capture.Artifact.Path);
        await MutatePendingAsync(fixture, "provider_id=hex(zeroblob(8000000))");
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var before = GC.GetTotalAllocatedBytes(precise: true);

        var opened = await fixture.Service.OpenSelectedAsync(selection);
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

        Assert.Equal(RecoveryResultCode.UnavailableMetadata, opened.Code);
        Assert.Null(opened.Session);
        Assert.True(allocated < 4 * 1024 * 1024, $"Selected refusal allocated {allocated:N0} managed bytes for a 16,000,000-byte payload.");
        Assert.Equal(("text", 16_000_000L), await ReadStorageShapeAsync(fixture, "provider_id"));
        Assert.Equal(audio, await File.ReadAllBytesAsync(capture.Artifact.Path));
        Assert.Equal(1L, await CountPendingAsync(fixture));
    }

    [Theory]
    [InlineData("ALTER TABLE pending_recordings ADD COLUMN unexpected TEXT")]
    [InlineData("CREATE TRIGGER pending_forbidden_open AFTER UPDATE ON pending_recordings BEGIN SELECT 1; END")]
    public async Task PublicOpenMapsOwnedSchemaRefusalToFixedUnavailableWithoutMutation(string ddl)
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (session, capture) = await fixture.CreateRegisteredAsync();
        var selection = session.Descriptor!.Selection;
        await session.DisposeAsync();
        await using (var connection = new SqliteConnection($"Data Source={fixture.Paths.Database};Pooling=False"))
        {
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = ddl;
            await command.ExecuteNonQueryAsync();
        }

        var opened = await fixture.Service.OpenSelectedAsync(selection);

        Assert.Equal(RecoveryResultCode.UnavailableMetadata, opened.Code);
        Assert.Null(opened.Session);
        Assert.True(File.Exists(capture.Artifact.Path));
    }

    [Fact]
    public async Task InboundForeignKeyToPendingIsRejectedAndDependentSentinelIsPreserved()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (session, capture) = await fixture.CreateRegisteredAsync();
        await using var owner = session;
        var id = owner.Descriptor!.RecordingId.ToString("D");
        await using (var connection = new SqliteConnection($"Data Source={fixture.Paths.Database};Pooling=False"))
        {
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = "PRAGMA foreign_keys=ON; CREATE TABLE dependent_sentinel(id TEXT PRIMARY KEY, pending_id TEXT NOT NULL REFERENCES pending_recordings(recording_id) ON DELETE CASCADE); INSERT INTO dependent_sentinel VALUES('sentinel',$id);";
            command.Parameters.AddWithValue("$id", id);
            await command.ExecuteNonQueryAsync();
        }

        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Service.ListAsync());
        Assert.True(File.Exists(capture.Artifact.Path));
        await using var verify = new SqliteConnection($"Data Source={fixture.Paths.Database};Mode=ReadOnly;Pooling=False");
        await verify.OpenAsync();
        var count = verify.CreateCommand();
        count.CommandText = "SELECT count(*) FROM dependent_sentinel";
        Assert.Equal(1L, await count.ExecuteScalarAsync());
    }

    [Theory]
    [InlineData(128, true)]
    [InlineData(129, false)]
    public async Task RecoveryTableInventoryHonorsExactBoundAndRefusesOneOver(int targetCount, bool admitted)
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (session, capture) = await fixture.CreateRegisteredAsync();
        await session.DisposeAsync();
        var audio = await File.ReadAllBytesAsync(capture.Artifact.Path);
        await AddSentinelAsync(fixture);
        await FillTableInventoryAsync(fixture, targetCount);

        if (admitted) Assert.Single((await fixture.Service.ListAsync()).Items);
        else await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.ListAsync());

        await AssertPendingSentinelAndAudioAsync(fixture, capture.Artifact.Path, audio);
    }

    [Theory]
    [InlineData(39)]
    [InlineData(40)]
    public async Task IncompatiblePendingColumnInventoryAtExactBoundAndOneOverPreservesEverything(int addedColumns)
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (session, capture) = await fixture.CreateRegisteredAsync();
        await session.DisposeAsync();
        var audio = await File.ReadAllBytesAsync(capture.Artifact.Path);
        await AddSentinelAsync(fixture);
        await AddPendingColumnsAsync(fixture, addedColumns);

        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Service.ListAsync());

        Assert.Equal(25 + addedColumns, await CountColumnsAsync(fixture, "pending_recordings"));
        await AssertPendingSentinelAndAudioAsync(fixture, capture.Artifact.Path, audio);
    }

    [Theory]
    [InlineData(256, true)]
    [InlineData(257, false)]
    public async Task ForeignKeysPerEntryHonorExactBoundAndEarlierRetentionRefusesOneOver(int foreignKeys, bool admitted)
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (session, capture) = await fixture.CreateRegisteredAsync();
        await session.DisposeAsync();
        var audio = await File.ReadAllBytesAsync(capture.Artifact.Path);
        await AddSentinelAsync(fixture);
        await CreateForeignKeyTableAsync(fixture, "recovery_fk_entry", foreignKeys);

        if (admitted) Assert.Single((await fixture.Service.ListAsync()).Items);
        else await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.ListAsync());

        Assert.Equal(foreignKeys, await CountForeignKeysAsync(fixture, "recovery_fk_entry"));
        await AssertPendingSentinelAndAudioAsync(fixture, capture.Artifact.Path, audio);
    }

    [Theory]
    [InlineData(1024, true)]
    [InlineData(1025, false)]
    public async Task AggregateForeignKeysHonorExactBoundAndEarlierRetentionRefusesOneOver(int targetCount, bool admitted)
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (session, capture) = await fixture.CreateRegisteredAsync();
        await session.DisposeAsync();
        var audio = await File.ReadAllBytesAsync(capture.Artifact.Path);
        await AddSentinelAsync(fixture);
        await FillForeignKeyInventoryAsync(fixture, targetCount);

        if (admitted) Assert.Single((await fixture.Service.ListAsync()).Items);
        else await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.ListAsync());

        Assert.Equal(targetCount, await CountAllForeignKeysAsync(fixture));
        await AssertPendingSentinelAndAudioAsync(fixture, capture.Artifact.Path, audio);
    }

    [Theory]
    [InlineData(256, true)]
    [InlineData(257, false)]
    public async Task IdentifierUtf16BoundDominatesUnreachableUtf8Bound(int utf16Units, bool admitted)
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (session, capture) = await fixture.CreateRegisteredAsync();
        await session.DisposeAsync();
        var audio = await File.ReadAllBytesAsync(capture.Artifact.Path);
        await AddSentinelAsync(fixture);
        var name = new string('\u0800', utf16Units);
        Assert.Equal(utf16Units * 3, System.Text.Encoding.UTF8.GetByteCount(name));
        await ExecuteAsync(fixture, $"CREATE TABLE {QuoteIdentifier(name)}(value TEXT)");

        if (admitted) Assert.Single((await fixture.Service.ListAsync()).Items);
        else await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.ListAsync());

        await AssertPendingSentinelAndAudioAsync(fixture, capture.Artifact.Path, audio);
    }

    [Fact]
    public async Task HostileSelectedDeviceReturnsFixedUnavailableAndPreservesData()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (session, capture) = await fixture.CreateRegisteredAsync();
        await using var owner = session;
        var selection = owner.Descriptor!.Selection;
        await owner.DisposeAsync();
        await using (var connection = new SqliteConnection($"Data Source={fixture.Paths.Database};Pooling=False"))
        {
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = "PRAGMA ignore_check_constraints=ON; UPDATE pending_recordings SET requested_device=9223372036854775807";
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        var opened = await fixture.Service.OpenSelectedAsync(selection);

        Assert.Equal(RecoveryResultCode.UnavailableMetadata, opened.Code);
        Assert.Null(opened.Session);
        Assert.True(File.Exists(capture.Artifact.Path));
    }

    [Fact]
    public async Task CompleteRegistrationPersistsBoundDescriptorAndBoundedListingCanReopenIt()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var recordingId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        var created = new DateTimeOffset(2025, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var (owner, capture) = await fixture.CreateRegisteredAsync(recordingId, created);
        await owner.DisposeAsync();

        var page = await fixture.Service.ListAsync();
        var item = Assert.Single(page.Items);
        Assert.True(item.IsAvailable);
        Assert.Equal(created, item.CreatedUtc);
        Assert.Equal("local-provider", item.ProviderId);
        Assert.Equal("default", item.Profile);
        Assert.Equal(RecoveryState.Pending, item.State);
        Assert.False(page.HasMore);
        Assert.Null(page.NextCursor);

        var opened = await fixture.Service.OpenSelectedAsync(Assert.IsType<RecoverySelection>(item.Selection));
        Assert.Equal(RecoveryResultCode.Success, opened.Code);
        Assert.NotNull(opened.Session);
        Assert.Equal(recordingId, opened.Session.Descriptor!.RecordingId);
        Assert.Equal(capture.AcceptedSamples, opened.Session.Descriptor.AcceptedSamples);
        Assert.Equal(RecoveryRegistrationKnowledge.Present, opened.Session.RegistrationKnowledge);
        await opened.Session.DisposeAsync();

        await using var connection = new SqliteConnection($"Data Source={fixture.Paths.Database};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        var command = connection.CreateCommand();
        command.CommandText = "SELECT state,reason,accepted_samples,committed_samples,wav_bytes,length(wav_sha256),vocabulary_json FROM pending_recordings WHERE recording_id=$id";
        command.Parameters.AddWithValue("$id", recordingId.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("pending", reader.GetString(0));
        Assert.Equal("no_speech", reader.GetString(1));
        Assert.Equal(4, reader.GetInt64(2));
        Assert.Equal(4, reader.GetInt64(3));
        Assert.Equal(52, reader.GetInt64(4));
        Assert.Equal(64, reader.GetInt64(5));
        Assert.Equal("[{\"id\":7,\"profile\":\"default\",\"spoken\":\"code x\",\"replacement\":\"Codex\"}]", reader.GetString(6));
    }

    [Fact]
    public async Task ListingCapsAtOneHundredUsesSignedRowIdCursorAndReachesLaterItems()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        RecoverySelection? firstSelection = null;
        for (var index = 0; index < 101; index++)
        {
            var (owner, _) = await fixture.CreateRegisteredAsync(createdUtc: new DateTimeOffset(2025, 1, 2, 3, 4, 5, TimeSpan.Zero).AddSeconds(index));
            firstSelection ??= owner.Descriptor!.Selection;
            await owner.DisposeAsync();
        }
        await using (var connection = new SqliteConnection($"Data Source={fixture.Paths.Database};Pooling=False"))
        {
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = "UPDATE pending_recordings SET rowid=-5 WHERE recording_id=$id";
            command.Parameters.AddWithValue("$id", firstSelection!.RecordingId.ToString("D"));
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        var first = await fixture.Service.ListAsync();
        Assert.Equal(100, first.Items.Count);
        Assert.True(first.HasMore);
        Assert.NotNull(first.NextCursor);
        Assert.Equal(firstSelection!.RecordingId, first.Items[0].Selection!.RecordingId);
        var later = await fixture.Service.ListAsync(first.NextCursor);
        Assert.Single(later.Items);
        Assert.False(later.HasMore);
        Assert.Null(later.NextCursor);
    }

    [Fact]
    public async Task OversizedMistypedRowCountsTowardPageButNeverReceivesSelectionToken()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (owner, _) = await fixture.CreateRegisteredAsync();
        await owner.DisposeAsync();
        await using (var connection = new SqliteConnection($"Data Source={fixture.Paths.Database};Pooling=False"))
        {
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = "PRAGMA ignore_check_constraints=ON; UPDATE pending_recordings SET provider_id=zeroblob(10000000);";
            await command.ExecuteNonQueryAsync();
        }

        var item = Assert.Single((await fixture.Service.ListAsync()).Items);

        Assert.False(item.IsAvailable);
        Assert.Null(item.Selection);
        Assert.Equal("Unavailable", item.ProviderId);
    }

    [Fact]
    public async Task MalformedHiddenDescriptorCountsTowardPageButNeverReceivesSelectionToken()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (owner, _) = await fixture.CreateRegisteredAsync();
        await owner.DisposeAsync();
        await using (var connection = new SqliteConnection($"Data Source={fixture.Paths.Database};Pooling=False"))
        {
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = "PRAGMA ignore_check_constraints=ON; UPDATE pending_recordings SET reason='not_no_speech';";
            await command.ExecuteNonQueryAsync();
        }

        var item = Assert.Single((await fixture.Service.ListAsync()).Items);

        Assert.False(item.IsAvailable);
        Assert.Null(item.Selection);
    }

    [Fact]
    public async Task MalformedVocabularyJsonCountsTowardPageButNeverReceivesSelectionToken()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (owner, _) = await fixture.CreateRegisteredAsync();
        await owner.DisposeAsync();
        await using (var connection = new SqliteConnection($"Data Source={fixture.Paths.Database};Pooling=False"))
        {
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = "PRAGMA ignore_check_constraints=ON; UPDATE pending_recordings SET vocabulary_json='not-json';";
            await command.ExecuteNonQueryAsync();
        }

        var item = Assert.Single((await fixture.Service.ListAsync()).Items);

        Assert.False(item.IsAvailable);
        Assert.Null(item.Selection);
    }

    [Fact]
    public async Task StaleRevisionAndStateSelectionCannotAcquireMutationAuthority()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (owner, _) = await fixture.CreateRegisteredAsync();
        var current = owner.Descriptor!.Selection;
        await owner.DisposeAsync();

        var staleRevision = await fixture.Service.OpenSelectedAsync(current with { Revision = Guid.NewGuid() });
        var staleState = await fixture.Service.OpenSelectedAsync(current with { State = RecoveryState.DiscardRequested });

        Assert.Equal(RecoveryResultCode.UnavailableMetadata, staleRevision.Code);
        Assert.Null(staleRevision.Session);
        Assert.Equal(RecoveryResultCode.UnavailableMetadata, staleState.Code);
        Assert.Null(staleState.Session);
        Assert.Single((await fixture.Service.ListAsync()).Items);
    }

    [Fact]
    public async Task SchemaThreeReinitializationIsIdempotentAndPreservesRecoverablePendingData()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (owner, capture) = await fixture.CreateRegisteredAsync();
        var selection = owner.Descriptor!.Selection;
        await owner.DisposeAsync();

        await fixture.Store.InitializeAsync();
        await fixture.Store.InitializeAsync();

        var page = await fixture.Service.ListAsync();
        Assert.Single(page.Items);
        Assert.Equal(selection, page.Items[0].Selection);
        Assert.True(File.Exists(capture.Artifact.Path));
        var reopened = await fixture.Service.OpenSelectedAsync(selection);
        Assert.Equal(RecoveryResultCode.Success, reopened.Code);
        Assert.Equal(RecoveryResultCode.Success, (await reopened.Session!.OpenReadAsync()).Code);
        await reopened.Session.DisposeAsync();
    }

    [Fact]
    public async Task RecoveryGuardRejectsTriggerOnOwnedPendingTableWithoutMutatingRowOrAudio()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (owner, capture) = await fixture.CreateRegisteredAsync();
        await owner.DisposeAsync();
        await using (var connection = new SqliteConnection($"Data Source={fixture.Paths.Database};Pooling=False"))
        {
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = "CREATE TRIGGER pending_forbidden AFTER UPDATE ON pending_recordings BEGIN SELECT 1; END;";
            await command.ExecuteNonQueryAsync();
        }

        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Service.ListAsync());

        Assert.True(File.Exists(capture.Artifact.Path));
        await using var verify = new SqliteConnection($"Data Source={fixture.Paths.Database};Mode=ReadOnly;Pooling=False");
        await verify.OpenAsync();
        var count = verify.CreateCommand();
        count.CommandText = "SELECT count(*) FROM pending_recordings";
        Assert.Equal(1L, await count.ExecuteScalarAsync());
    }

    [Theory]
    [InlineData("")]
    [InlineData("v1:+1")]
    [InlineData("v2:1")]
    [InlineData("v1:9223372036854775808")]
    public async Task MalformedOrNonCanonicalCursorIsRejectedBeforeQuery(string cursor)
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Service.ListAsync(cursor));
    }

    [Fact]
    public async Task PortableJsonExportDoesNotIncludeActualPendingRecoveryMetadata()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (owner, _) = await fixture.CreateRegisteredAsync();
        var descriptor = owner.Descriptor!;
        await owner.DisposeAsync();
        var output = Path.Combine(fixture.Root, "portable.json");

        await new NativeDataTransfer(fixture.Paths).ExportAsync(output, DataTransferCategories.All);
        var json = await File.ReadAllTextAsync(output);

        Assert.DoesNotContain("pending_recordings", json, StringComparison.Ordinal);
        Assert.DoesNotContain(descriptor.RecordingId.ToString("D"), json, StringComparison.Ordinal);
        Assert.DoesNotContain(descriptor.WavLeaf, json, StringComparison.Ordinal);
        Assert.Single((await fixture.Service.ListAsync()).Items);
    }

    [Fact]
    public async Task ActualLegacyImportPreservesPendingDescriptorAndAudioBytes()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (session, capture) = await fixture.CreateRegisteredAsync();
        var selection = session.Descriptor!.Selection;
        await session.DisposeAsync();
        var originalAudio = await File.ReadAllBytesAsync(capture.Artifact.Path);
        var legacy = Path.Combine(fixture.Root, "legacy-import.db");
        await using (var source = new SqliteConnection($"Data Source={legacy};Pooling=False"))
        {
            await source.OpenAsync();
            var command = source.CreateCommand();
            command.CommandText = """
                CREATE TABLE schema_info(key TEXT PRIMARY KEY,value TEXT NOT NULL);
                INSERT INTO schema_info VALUES('version','5');
                CREATE TABLE settings(key TEXT PRIMARY KEY,value TEXT NOT NULL,updated_at TEXT NOT NULL);
                CREATE TABLE records(id TEXT PRIMARY KEY,type TEXT NOT NULL,content TEXT,content_preview TEXT,file_path TEXT,created_at TEXT NOT NULL);
                CREATE TABLE vocabulary(id INTEGER PRIMARY KEY,profile TEXT,spoken TEXT,replacement TEXT);
                CREATE TABLE snippets(id TEXT PRIMARY KEY,name TEXT,content TEXT);
                INSERT INTO records VALUES('legacy-one','transcript','legacy text',NULL,NULL,'2025-01-02T03:04:05Z');
                """;
            await command.ExecuteNonQueryAsync();
        }

        var report = await new NativeDataTransfer(fixture.Paths).ImportLegacyAsync(legacy, DataTransferCategories.History);

        Assert.Equal(1, report.ImportedHistory);
        Assert.Single(await fixture.Store.ListTranscriptsAsync());
        Assert.Equal(selection, Assert.Single((await fixture.Service.ListAsync()).Items).Selection);
        Assert.Equal(originalAudio, await File.ReadAllBytesAsync(capture.Artifact.Path));
        var opened = await fixture.Service.OpenSelectedAsync(selection);
        Assert.Equal(RecoveryResultCode.Success, opened.Code);
        await using var owner = opened.Session!;
    }

    [Fact]
    public async Task SchemaThreeHistoryRetentionDeletesHistoryButPreservesPendingRowAndAudio()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        await fixture.Store.AddTranscriptAsync(new("old", "expired", new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero), "local"));
        var (owner, capture) = await fixture.CreateRegisteredAsync();
        await owner.DisposeAsync();
        var request = HistoryRetentionRequest.Create(
            HistoryRetentionPolicy.KeepDays(1),
            new DateTimeOffset(2025, 2, 1, 0, 0, 0, TimeSpan.Zero));

        var preview = await fixture.Store.PreviewHistoryRetentionAsync(request);
        var result = await fixture.Store.ApplyHistoryRetentionAsync(preview);

        Assert.Equal(HistoryRetentionApplyStatus.Committed, result.Status);
        Assert.Empty(await fixture.Store.ListTranscriptsAsync());
        Assert.True(File.Exists(capture.Artifact.Path));
        Assert.Single((await fixture.Service.ListAsync()).Items);
    }

    private static async Task MutatePendingAsync(RecoveryTestFixture fixture, string assignment)
    {
        await using var connection = new SqliteConnection($"Data Source={fixture.Paths.Database};Pooling=False");
        await connection.OpenAsync();
        var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA ignore_check_constraints=ON; UPDATE pending_recordings SET {assignment}";
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    private static async Task<(string Type, long Length)> ReadStorageShapeAsync(RecoveryTestFixture fixture, string field)
    {
        await using var connection = new SqliteConnection($"Data Source={fixture.Paths.Database};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        var command = connection.CreateCommand();
        command.CommandText = $"SELECT typeof({field}),length(CAST({field} AS BLOB)) FROM pending_recordings";
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetString(0), reader.GetInt64(1));
    }

    private static async Task<long> CountPendingAsync(RecoveryTestFixture fixture)
    {
        await using var connection = new SqliteConnection($"Data Source={fixture.Paths.Database};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM pending_recordings";
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task AddSentinelAsync(RecoveryTestFixture fixture) => await ExecuteAsync(
        fixture,
        "CREATE TABLE recovery_sentinel(id TEXT PRIMARY KEY,value TEXT NOT NULL); INSERT INTO recovery_sentinel VALUES('sentinel','unchanged')");

    private static async Task FillTableInventoryAsync(RecoveryTestFixture fixture, int targetCount)
    {
        var count = await ScalarLongAsync(fixture, "SELECT count(*) FROM pragma_table_list WHERE schema='main'");
        for (var index = count; index < targetCount; index++)
            await ExecuteAsync(fixture, $"CREATE TABLE recovery_inventory_{index}(value TEXT)");
        Assert.Equal(targetCount, await ScalarLongAsync(fixture, "SELECT count(*) FROM pragma_table_list WHERE schema='main'"));
    }

    private static async Task AddPendingColumnsAsync(RecoveryTestFixture fixture, int count)
    {
        for (var index = 0; index < count; index++)
            await ExecuteAsync(fixture, $"ALTER TABLE pending_recordings ADD COLUMN recovery_extra_{index} TEXT");
    }

    private static async Task<int> CountColumnsAsync(RecoveryTestFixture fixture, string table) => checked((int)await ScalarLongAsync(
        fixture,
        "SELECT count(*) FROM pragma_table_xinfo($table,'main')",
        ("$table", table)));

    private static async Task CreateForeignKeyTableAsync(RecoveryTestFixture fixture, string name, int foreignKeys)
    {
        var columns = Enumerable.Range(0, foreignKeys)
            .Select(index => $"fk_{index} TEXT REFERENCES settings(key)");
        await ExecuteAsync(fixture, $"CREATE TABLE {QuoteIdentifier(name)}(id TEXT PRIMARY KEY,{string.Join(',', columns)})");
    }

    private static async Task FillForeignKeyInventoryAsync(RecoveryTestFixture fixture, int targetCount)
    {
        var current = await CountAllForeignKeysAsync(fixture);
        var tableIndex = 0;
        while (current < targetCount)
        {
            var count = Math.Min(256, targetCount - current);
            await CreateForeignKeyTableAsync(fixture, $"recovery_fk_aggregate_{tableIndex++}", count);
            current += count;
        }
        Assert.Equal(targetCount, await CountAllForeignKeysAsync(fixture));
    }

    private static async Task<int> CountAllForeignKeysAsync(RecoveryTestFixture fixture)
    {
        await using var connection = new SqliteConnection($"Data Source={fixture.Paths.Database};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        var names = new List<string>();
        var inventory = connection.CreateCommand();
        inventory.CommandText = "SELECT name FROM pragma_table_list WHERE schema='main' AND type='table'";
        await using (var reader = await inventory.ExecuteReaderAsync())
            while (await reader.ReadAsync()) names.Add(reader.GetString(0));
        var total = 0;
        foreach (var name in names)
        {
            var command = connection.CreateCommand();
            command.CommandText = "SELECT count(*) FROM pragma_foreign_key_list($table,'main')";
            command.Parameters.AddWithValue("$table", name);
            total = checked(total + Convert.ToInt32(await command.ExecuteScalarAsync()));
        }
        return total;
    }

    private static async Task<int> CountForeignKeysAsync(RecoveryTestFixture fixture, string table) => checked((int)await ScalarLongAsync(
        fixture,
        "SELECT count(*) FROM pragma_foreign_key_list($table,'main')",
        ("$table", table)));

    private static async Task AssertPendingSentinelAndAudioAsync(RecoveryTestFixture fixture, string audioPath, byte[] audio)
    {
        Assert.Equal(1L, await CountPendingAsync(fixture));
        Assert.Equal("unchanged", await ScalarTextAsync(fixture, "SELECT value FROM recovery_sentinel WHERE id='sentinel'"));
        Assert.Equal(audio, await File.ReadAllBytesAsync(audioPath));
    }

    private static async Task ExecuteAsync(RecoveryTestFixture fixture, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={fixture.Paths.Database};Pooling=False");
        await connection.OpenAsync();
        var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> ScalarLongAsync(RecoveryTestFixture fixture, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new SqliteConnection($"Data Source={fixture.Paths.Database};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var parameter in parameters) command.Parameters.AddWithValue(parameter.Name, parameter.Value);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task<string> ScalarTextAsync(RecoveryTestFixture fixture, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={fixture.Paths.Database};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        var command = connection.CreateCommand();
        command.CommandText = sql;
        return (string)(await command.ExecuteScalarAsync())!;
    }

    private static string QuoteIdentifier(string value) => $"\"{value.Replace("\"", "\"\"")}\"";
}
