using System.Text.Json;
using Microsoft.Data.Sqlite;
using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class LegacyCleanupParserTests
{
    [Fact]
    public void ParsesImmediateKeysAndPreservesInstructionTextWithoutDefaults()
    {
        var result = LegacyPreferencesParser.ParseAppConfig("""
            {"app_cleanup":{"enabled":false,"disabled_apps":[" NotePad.EXE "],
            "per_app_instructions":{" Notes.EXE ":"  Keep\nthis.  "}},"dictation":{"smart_spacing_enabled":true}}
            """);
        Assert.Equal("false", result.Values[LegacyPreferenceId.CleanupEnabled]);
        Assert.Equal("true", result.Values[LegacyPreferenceId.CleanupSmartSpacing]);
        Assert.Equal("[\"notepad.exe\"]", result.Values[LegacyPreferenceId.CleanupDisabledApps]);
        using var instructions = JsonDocument.Parse(result.Values[LegacyPreferenceId.CleanupPerAppInstructions]);
        Assert.Equal("  Keep\nthis.  ", instructions.RootElement.GetProperty("notes.exe").GetString());
        var missing = LegacyPreferencesParser.ParseAppConfig("{\"app_cleanup\":{\"enabled\":false}}");
        Assert.False(missing.Values.ContainsKey(LegacyPreferenceId.CleanupDisabledApps));
        Assert.False(missing.Values.ContainsKey(LegacyPreferenceId.CleanupSmartSpacing));
        Assert.Contains(missing.Issues, x => x.Id == LegacyPreferenceId.CleanupDisabledApps && x.Status == LegacyPreferenceStatus.Missing);
    }

    [Theory]
    [InlineData("{\"app_cleanup.enabled\":true}", LegacyPreferenceId.CleanupEnabled)]
    [InlineData("{\"app_cleanup\":{\"per_app_instructions\":{\"note\":{\"exe\":\"wrong\"}}}}", LegacyPreferenceId.CleanupPerAppInstructions)]
    [InlineData("{\"app_cleanup\":{\"disabled_apps\":[[\"note.exe\"]]}}", LegacyPreferenceId.CleanupDisabledApps)]
    [InlineData("{\"app_cleanup\":{\"disabled_apps\":null}}", LegacyPreferenceId.CleanupDisabledApps)]
    [InlineData("{\"app_cleanup\":{\"disabled_apps\":[\"NOTE.EXE\",\"note.exe\"]}}", LegacyPreferenceId.CleanupDisabledApps)]
    [InlineData("{\"app_cleanup\":{\"disabled_apps\":[\"C:\\\\note.exe\"]}}", LegacyPreferenceId.CleanupDisabledApps)]
    [InlineData("{\"app_cleanup\":{\"per_app_instructions\":{\"NOTE.EXE\":\"a\",\"note.exe\":\"b\"}}}", LegacyPreferenceId.CleanupPerAppInstructions)]
    [InlineData("{\"app_cleanup\":{\"per_app_instructions\":{\"note.exe\":false}}}", LegacyPreferenceId.CleanupPerAppInstructions)]
    [InlineData("{\"app_cleanup\":{\"enabled\":\"true\"}}", LegacyPreferenceId.CleanupEnabled)]
    [InlineData("{\"dictation\":{\"smart_spacing_enabled\":1}}", LegacyPreferenceId.CleanupSmartSpacing)]
    [InlineData("{\"app_cleanup\":[]}", LegacyPreferenceId.CleanupEnabled)]
    public void RejectsUnsupportedShapesWithoutAnImportableValue(string json, LegacyPreferenceId id)
    {
        var result = LegacyPreferencesParser.ParseAppConfig(json);
        Assert.False(result.Values.ContainsKey(id));
        Assert.Contains(result.Issues, issue => issue.Id == id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PrivacySuppressesTrueFlagsOnly(bool flag)
    {
        var result = LegacyPreferencesParser.ParseAppConfig(JsonSerializer.Serialize(new
        {
            app_cleanup = new { enabled = flag, disabled_apps = new[] { "note.exe" } },
            dictation = new { smart_spacing_enabled = flag, privacy_mode = true }
        }));
        foreach (var id in new[] { LegacyPreferenceId.CleanupEnabled, LegacyPreferenceId.CleanupSmartSpacing })
        {
            if (flag)
            {
                Assert.False(result.Values.ContainsKey(id));
                Assert.Contains(result.Issues, issue => issue.Id == id && issue.Status == LegacyPreferenceStatus.Unavailable);
            }
            else Assert.Equal("false", result.Values[id]);
        }
        Assert.True(result.Values.ContainsKey(LegacyPreferenceId.CleanupDisabledApps));
        Assert.True(result.RequiresHistoryPrivacyAcknowledgement);
    }

    [Fact]
    public void BoundsCollectionAndInstructionSize()
    {
        var list = JsonSerializer.Serialize(new { app_cleanup = new { disabled_apps = Enumerable.Range(0, 65).Select(i => $"app{i}.exe") } });
        Assert.False(LegacyPreferencesParser.ParseAppConfig(list).Values.ContainsKey(LegacyPreferenceId.CleanupDisabledApps));
        var instructions = JsonSerializer.Serialize(new { app_cleanup = new { per_app_instructions = new Dictionary<string,string> { ["note.exe"] = new string('a', 4097) } } });
        Assert.False(LegacyPreferencesParser.ParseAppConfig(instructions).Values.ContainsKey(LegacyPreferenceId.CleanupPerAppInstructions));
    }
}

public sealed class LegacyCleanupImportTests
{
    [Fact]
    public async Task SelectedFieldsCommitAndUnselectedMissingKeysStayMissing()
    {
        using var fixture = await Fixture.Create("""{"app_cleanup":{"enabled":false,"disabled_apps":["NOTE.EXE"],"per_app_instructions":{"note.exe":" keep "}}} """);
        var ids = new[] { LegacyPreferenceId.CleanupEnabled, LegacyPreferenceId.CleanupDisabledApps, LegacyPreferenceId.CleanupPerAppInstructions };
        var result = await fixture.Import(ids);
        Assert.True(result.Committed);
        Assert.Equal(ids.Order(), result.Imported.Order());
        Assert.Equal("false", await fixture.Store.GetSettingAsync(CleanupSettingsCodec.EnabledKey));
        Assert.Null(await fixture.Store.GetSettingAsync(CleanupSettingsCodec.SmartSpacingKey));
        Assert.Equal("[\"note.exe\"]", await fixture.Store.GetSettingAsync(CleanupSettingsCodec.DisabledAppsKey));
        Assert.Equal(ids.Order(), result.OutcomeReceipt!.AffectedPreferenceIds.Order());
        Assert.Equal(fixture.SourceBytes, await File.ReadAllBytesAsync(fixture.Source));
        var repeat = await fixture.Import(ids, confirm: true);
        Assert.False(repeat.Committed);
        Assert.Contains(repeat.Issues, x => x.Status == LegacyPreferenceStatus.AlreadyImported);
    }

    [Fact]
    public async Task SingleFieldPreservesOtherExistingRawValues()
    {
        using var fixture = await Fixture.Create("""{"app_cleanup":{"enabled":false}}""");
        var saved = new Dictionary<string,string> { [CleanupSettingsCodec.DisabledAppsKey] = "[ \"other.exe\" ]", [CleanupSettingsCodec.PerAppInstructionsKey] = "{\"other.exe\":\" unchanged \"}", [CleanupSettingsCodec.SmartSpacingKey] = "true" };
        await fixture.Store.SetSettingsAsync(saved);
        Assert.True((await fixture.Import([LegacyPreferenceId.CleanupEnabled])).Committed);
        foreach (var pair in saved) Assert.Equal(pair.Value, await fixture.Store.GetSettingAsync(pair.Key));
    }

    [Theory]
    [InlineData(CleanupSettingsCodec.SmartSpacingKey, "false")]
    [InlineData(CleanupSettingsCodec.DisabledAppsKey, "[\"other.exe\"]")]
    [InlineData(CleanupSettingsCodec.PerAppInstructionsKey, "{\"other.exe\":\"changed\"}")]
    public async Task UnselectedBundleEditAfterPreviewRefusesCommit(string key, string value)
    {
        using var fixture = await Fixture.Create("""{"app_cleanup":{"enabled":false}}""");
        await using var plan = await fixture.Transfer.PrepareLegacyImportAsync(fixture.Source, new() { Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.CleanupEnabled } });
        await fixture.Store.SetSettingAsync(key, value);
        var result = await fixture.Transfer.CommitPreparedLegacyImportAsync(plan, new([new(LegacyPreferenceId.CleanupEnabled, true)]));
        Assert.False(result.Committed);
        Assert.Contains(result.Issues, x => x.Status == LegacyPreferenceStatus.PendingEditConflict);
        Assert.Null(await fixture.Store.GetSettingAsync(CleanupSettingsCodec.EnabledKey));
    }

    [Fact]
    public async Task HistoryAcknowledgementCannotEnablePrivacySuppressedCleanup()
    {
        using var fixture = await Fixture.Create("""{"app_cleanup":{"enabled":true},"dictation":{"privacy_mode":true}}""");
        await using var plan = await fixture.Transfer.PrepareLegacyImportAsync(fixture.Source,
            new() { Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.CleanupEnabled } });
        var result = await fixture.Transfer.CommitPreparedLegacyImportAsync(plan,
            new([new(LegacyPreferenceId.CleanupEnabled, true, ConfirmDestinationConflict: true, ConfirmRequiresNativeEnable: true)],
                historyPrivacyAcknowledged: true));
        Assert.False(result.Committed);
        Assert.Contains(result.Issues, x => x.Id == LegacyPreferenceId.CleanupEnabled && x.Status == LegacyPreferenceStatus.Unavailable);
        Assert.Null(await fixture.Store.GetSettingAsync(CleanupSettingsCodec.EnabledKey));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidFinalBundleRollsBackAllSelectedWritesAndImportMarkers(bool overCombinedLimit)
    {
        using var fixture = await Fixture.Create("""{"app_cleanup":{"enabled":false,"disabled_apps":["new.exe"]}}""");
        var prior = overCombinedLimit
            ? JsonSerializer.Serialize(Enumerable.Range(0, 64).ToDictionary(i => $"old{i}.exe", _ => "keep"))
            : "null";
        await fixture.Store.SetSettingAsync(CleanupSettingsCodec.PerAppInstructionsKey, prior);
        var ids = new[] { LegacyPreferenceId.CleanupEnabled, LegacyPreferenceId.CleanupDisabledApps };
        var failed = await fixture.Import(ids);
        Assert.False(failed.Committed);
        Assert.Equal(LegacyPreferencesCommitStatus.NotCommitted, failed.Outcome);
        Assert.Null(await fixture.Store.GetSettingAsync(CleanupSettingsCodec.EnabledKey));
        Assert.Null(await fixture.Store.GetSettingAsync(CleanupSettingsCodec.DisabledAppsKey));
        Assert.Equal(prior, await fixture.Store.GetSettingAsync(CleanupSettingsCodec.PerAppInstructionsKey));
        await fixture.Store.SetSettingAsync(CleanupSettingsCodec.PerAppInstructionsKey, "{}");
        Assert.True((await fixture.Import(ids)).Committed);
    }

    [Fact]
    public async Task ReplacementRequiresExplicitConfirmation()
    {
        using var fixture = await Fixture.Create("""{"app_cleanup":{"enabled":false}}""");
        await fixture.Store.SetSettingAsync(CleanupSettingsCodec.EnabledKey, "true");
        var result = await fixture.Import([LegacyPreferenceId.CleanupEnabled]);
        Assert.False(result.Committed);
        Assert.Contains(result.Issues, x => x.Status == LegacyPreferenceStatus.DestinationConflict);
        Assert.Equal("true", await fixture.Store.GetSettingAsync(CleanupSettingsCodec.EnabledKey));
        Assert.True((await fixture.Import([LegacyPreferenceId.CleanupEnabled], confirm: true)).Committed);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyCleanup", Guid.NewGuid().ToString("N"));
        public string Source { get; private set; } = "";
        public byte[] SourceBytes { get; private set; } = [];
        public NativeStore Store { get; private set; } = null!;
        public NativeDataTransfer Transfer { get; private set; } = null!;
        public static async Task<Fixture> Create(string config)
        {
            var fixture = new Fixture();
            try
            {
                Directory.CreateDirectory(fixture._root);
                fixture.Source = Path.Combine(fixture._root, "legacy.db");
                await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = fixture.Source, Pooling = false }.ToString()))
                {
                    await connection.OpenAsync();
                    await using var command = connection.CreateCommand();
                    command.CommandText = """
                        CREATE TABLE schema_info(key TEXT PRIMARY KEY,value TEXT NOT NULL);
                        INSERT INTO schema_info VALUES('version','5');
                        CREATE TABLE records(id TEXT,type TEXT,content TEXT,content_preview TEXT,file_path TEXT,created_at TEXT,metadata TEXT);
                        CREATE TABLE vocabulary(id INTEGER,profile TEXT,spoken TEXT,replacement TEXT);
                        CREATE TABLE snippets(id INTEGER,name TEXT,content TEXT);
                        CREATE TABLE settings(key TEXT PRIMARY KEY,value TEXT NOT NULL);
                        INSERT INTO settings VALUES('app_config',$config);
                        """;
                    command.Parameters.AddWithValue("$config", config);
                    await command.ExecuteNonQueryAsync();
                }
                fixture.SourceBytes = await File.ReadAllBytesAsync(fixture.Source);
                var paths = new AppPaths(Path.Combine(fixture._root, "native"));
                fixture.Store = new NativeStore(paths);
                await fixture.Store.InitializeAsync();
                fixture.Transfer = new NativeDataTransfer(paths);
                return fixture;
            }
            catch { fixture.Dispose(); throw; }
        }
        public async Task<LegacyPreferenceImportResult> Import(LegacyPreferenceId[] ids, bool confirm = false)
        {
            await using var plan = await Transfer.PrepareLegacyImportAsync(Source, new() { Selected = ids.ToHashSet() });
            return await Transfer.CommitPreparedLegacyImportAsync(plan, new(ids.Select(id => new LegacyPreferenceDecision(id, true, confirm))));
        }
        public void Dispose() { try { Directory.Delete(_root, true); } catch { } }
    }
}
