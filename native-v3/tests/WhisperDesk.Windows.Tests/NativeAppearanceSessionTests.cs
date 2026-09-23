using Microsoft.Data.Sqlite;
using WhisperDesk.Core;
using WhisperDesk_App;
using Xunit;

namespace WhisperDesk.Windows.Tests;

public sealed class NativeAppearanceSessionTests
{
    [Fact]
    public async Task SavedPreferenceReloadsWithoutCreatingRecorderSource()
    {
        using var root = new TemporaryRoot();
        var sourceCreations = 0;
        Func<IRecorderSource> sourceFactory = () =>
        {
            sourceCreations++;
            return new InertSource();
        };

        var writer = new NativeAppSession(root.Path, false, null, sourceFactory);
        await writer.InitializeAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(await writer.SaveAppearanceAsync(AppearanceTheme.Dark).WaitAsync(TimeSpan.FromSeconds(5)));
        await writer.RetireResourcesAsync().WaitAsync(TimeSpan.FromSeconds(5));

        var reader = new NativeAppSession(root.Path, false, null, sourceFactory);
        await reader.InitializeAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(reader.AppearanceLoaded);
        Assert.Equal(new NativeAppearance(AppearanceTheme.Dark, true), reader.Appearance);
        Assert.Equal(0, sourceCreations);
        await reader.RetireResourcesAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task UnknownSavedValueIsPreservedUntilExplicitSave()
    {
        using var root = new TemporaryRoot();
        var seed = await CreateStoreAsync(root.Path);
        await seed.SetSettingAsync(NativeAppearance.SettingKey, "sepia");
        var session = new NativeAppSession(root.Path, false, null, () => new InertSource());

        await session.InitializeAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new NativeAppearance(AppearanceTheme.System, false), session.Appearance);
        Assert.Equal("sepia", await session.Store.GetSettingAsync(NativeAppearance.SettingKey));

        Assert.True(await session.SaveAppearanceAsync(AppearanceTheme.Light).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(new NativeAppearance(AppearanceTheme.Light, true), session.Appearance);
        Assert.Equal("light", await session.Store.GetSettingAsync(NativeAppearance.SettingKey));
        await session.RetireResourcesAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task AppearanceSaveChangesOnlyItsOwnSetting()
    {
        using var root = new TemporaryRoot();
        var seed = await CreateStoreAsync(root.Path);
        await seed.SetSettingAsync("provider", "WhisperCpp");
        await seed.SetSettingAsync("microphone", "saved microphone");
        var session = new NativeAppSession(root.Path, false, null, () => new InertSource());
        await session.InitializeAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(await session.SaveAppearanceAsync(AppearanceTheme.Dark).WaitAsync(TimeSpan.FromSeconds(5)));

        var settings = await session.Store.GetSettingsAsync(["provider", "microphone", NativeAppearance.SettingKey]);
        Assert.Equal("WhisperCpp", settings["provider"]);
        Assert.Equal("saved microphone", settings["microphone"]);
        Assert.Equal("dark", settings[NativeAppearance.SettingKey]);
        await session.RetireResourcesAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task BusyDataGateAndClosingSessionRejectWithoutWriting()
    {
        using var root = new TemporaryRoot();
        var session = new NativeAppSession(root.Path, false, null, () => new InertSource());
        await session.InitializeAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await session.DataGate.WaitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            Assert.False(await session.SaveAppearanceAsync(AppearanceTheme.Dark).WaitAsync(TimeSpan.FromSeconds(1)));
        }
        finally
        {
            session.DataGate.Release();
        }
        Assert.Null(await session.Store.GetSettingAsync(NativeAppearance.SettingKey));
        Assert.Equal(new NativeAppearance(AppearanceTheme.System, true), session.Appearance);

        await session.BeginShutdown().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(await session.SaveAppearanceAsync(AppearanceTheme.Light).WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.Null(await session.Store.GetSettingAsync(NativeAppearance.SettingKey));
        Assert.Equal(new NativeAppearance(AppearanceTheme.System, true), session.Appearance);
        await session.RetireResourcesAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task PersistenceFailureDoesNotPublishRequestedAppearance()
    {
        using var root = new TemporaryRoot();
        var session = new NativeAppSession(root.Path, false, null, () => new InertSource());
        await session.InitializeAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await session.Store.SetSettingAsync(NativeAppearance.SettingKey, "light");
        Assert.True(await session.SaveAppearanceAsync(AppearanceTheme.Light).WaitAsync(TimeSpan.FromSeconds(5)));
        await InstallAppearanceAbortTriggerAsync(session.Paths.Database);

        await Assert.ThrowsAsync<SqliteException>(() =>
            session.SaveAppearanceAsync(AppearanceTheme.Dark).WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Equal(new NativeAppearance(AppearanceTheme.Light, true), session.Appearance);
        Assert.Equal("light", await session.Store.GetSettingAsync(NativeAppearance.SettingKey));
        await session.RetireResourcesAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static async Task<NativeStore> CreateStoreAsync(string root)
    {
        var store = new NativeStore(new AppPaths(root));
        await store.InitializeAsync();
        return store;
    }

    private static async Task InstallAppearanceAbortTriggerAsync(string databasePath)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWrite
        }.ToString();
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TRIGGER reject_appearance_update
            BEFORE UPDATE OF value ON settings
            WHEN OLD.key = 'appearance.theme'
            BEGIN
                SELECT RAISE(ABORT, 'appearance write rejected');
            END;
            """;
        await command.ExecuteNonQueryAsync();
    }

    private sealed class InertSource : IRecorderSource
    {
        public Task StartAsync(string selectedDevice, CaptureSamples samples, Action fault,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Capture must not start in an appearance session test.");
        public Task StopAsync() => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class TemporaryRoot : IDisposable
    {
        internal string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "WhisperDeskNativeAppearanceSessionTests", Guid.NewGuid().ToString("N"));

        internal TemporaryRoot() => Directory.CreateDirectory(Path);

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true);
        }
    }
}
