using System.Text;
using System.Text.Json;
using System.Runtime.InteropServices;
using System.ComponentModel;
using WhisperDesk.Core;
using Microsoft.Data.Sqlite;

namespace WhisperDesk.Core.Tests;

public sealed class LegacyPreferencesImportTests
{
    [Fact]
    public async Task SnapshotNoDeletePinBlocksReplacementWhileSQLiteReadsOwnedObject()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Exception? replacement = null; string? snapshot = null;
        try
        {
            var sourcePath = Path.Combine(root, "legacy.db"); await CreateMinimalLegacyDatabase(sourcePath, "Pinned");
            var paths = new AppPaths(Path.Combine(root, "native"));
            var transfer = new NativeDataTransfer(paths, new LegacyImportTestHooks(BeforeSnapshotSqliteOpenAsync: () =>
            {
                snapshot = Directory.EnumerateFiles(Path.Combine(paths.Root, "Backups"), "legacy-preferences-*.db").Single();
                try { File.Move(snapshot, snapshot + ".moved"); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { replacement = ex; }
                return ValueTask.CompletedTask;
            }));
            await using var plan = await transfer.PrepareLegacyImportAsync(sourcePath, new LegacyPreferencesImportOptions
            {
                Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile }
            });
            Assert.NotNull(snapshot);
            Assert.NotNull(replacement);
            Assert.True(File.Exists(snapshot!));
            var result = await transfer.CommitPreparedLegacyImportAsync(plan, new LegacyPreferencesImportDecisions([
                new(LegacyPreferenceId.ActiveVocabularyProfile, true)]));
            Assert.Equal(LegacyPreferencesCommitStatus.Committed, result.Outcome);
            Assert.Equal("Pinned", await new NativeStore(paths).GetSettingAsync(VocabularyEditorState.ActiveProfileSettingKey));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task SnapshotReadProtectionBlocksExternalWriteAndRenameAfterPreparation()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var sourcePath = Path.Combine(root, "legacy.db"); await CreateMinimalLegacyDatabase(sourcePath, "Protected");
            var paths = new AppPaths(Path.Combine(root, "native")); var transfer = new NativeDataTransfer(paths);
            await using var plan = await transfer.PrepareLegacyImportAsync(sourcePath, new LegacyPreferencesImportOptions
            {
                Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile }
            });
            var writeFailure = Record.Exception(() =>
            {
                using var writer = new FileStream(plan.SnapshotPath, FileMode.Open, FileAccess.Write, FileShare.None);
                writer.SetLength(0);
            });
            var renameFailure = Record.Exception(() => File.Move(plan.SnapshotPath, plan.SnapshotPath + ".moved"));
            Assert.NotNull(writeFailure);
            Assert.NotNull(renameFailure);
            var result = await transfer.CommitPreparedLegacyImportAsync(plan, new LegacyPreferencesImportDecisions([
                new(LegacyPreferenceId.ActiveVocabularyProfile, true)]));
            Assert.Equal(LegacyPreferencesCommitStatus.Committed, result.Outcome);
            Assert.Equal("Protected", await new NativeStore(paths).GetSettingAsync(VocabularyEditorState.ActiveProfileSettingKey));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task DestinationNoDeletePinBlocksSubstitutionAfterIdentityValidation()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Exception? replacement = null;
        try
        {
            var sourcePath = Path.Combine(root, "legacy.db"); await CreateMinimalLegacyDatabase(sourcePath, "DestinationPinned");
            var paths = new AppPaths(Path.Combine(root, "native"));
            var transfer = new NativeDataTransfer(paths, new LegacyImportTestHooks(BeforeDestinationSqliteOpenAsync: () =>
            {
                var displaced = paths.Database + ".moved";
                try { File.Move(paths.Database, displaced); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { replacement = ex; }
                return ValueTask.CompletedTask;
            }));
            await using var plan = await transfer.PrepareLegacyImportAsync(sourcePath, new LegacyPreferencesImportOptions
            {
                Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile }
            });
            var result = await transfer.CommitPreparedLegacyImportAsync(plan, new LegacyPreferencesImportDecisions([
                new(LegacyPreferenceId.ActiveVocabularyProfile, true)]));
            Assert.NotNull(replacement);
            Assert.Equal(LegacyPreferencesCommitStatus.Committed, result.Outcome);
            Assert.Equal("DestinationPinned", await new NativeStore(paths).GetSettingAsync(VocabularyEditorState.ActiveProfileSettingKey));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task GrandparentNoDeleteChainBlocksRenameAtDestinationOpenBoundary()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Exception? renameFailure = null;
        try
        {
            var sourcePath = Path.Combine(root, "legacy.db"); await CreateMinimalLegacyDatabase(sourcePath, "GrandparentPinned");
            var nativeRoot = Path.Combine(root, "native"); var paths = new AppPaths(nativeRoot);
            var transfer = new NativeDataTransfer(paths, new LegacyImportTestHooks(BeforeDestinationSqliteOpenAsync: () =>
            {
                try { Directory.Move(root, root + ".moved"); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { renameFailure = ex; }
                return ValueTask.CompletedTask;
            }));
            await using var plan = await transfer.PrepareLegacyImportAsync(sourcePath, new LegacyPreferencesImportOptions
            {
                Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile }
            });
            var result = await transfer.CommitPreparedLegacyImportAsync(plan, new LegacyPreferencesImportDecisions([
                new(LegacyPreferenceId.ActiveVocabularyProfile, true)]));
            Assert.NotNull(renameFailure);
            Assert.Equal(LegacyPreferencesCommitStatus.Committed, result.Outcome);
            Assert.Equal("GrandparentPinned", await new NativeStore(paths).GetSettingAsync(VocabularyEditorState.ActiveProfileSettingKey));
        }
        finally { try { Directory.Delete(root, true); } catch { } try { Directory.Delete(root + ".moved", true); } catch { } }
    }

    [Fact]
    public void PreparedLeaseRejectsSyntheticReparseDirectoryWhenSupported()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var target = Path.Combine(root, "target"); var link = Path.Combine(root, "link");
        Directory.CreateDirectory(target);
        try
        {
            try { Directory.CreateSymbolicLink(link, target); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or NotSupportedException)
            {
                Assert.Fail($"NEEDS_CONTEXT: this host cannot create the required unprivileged synthetic link ({ex.GetType().Name}: {ex.Message})");
            }
            Assert.True((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0);
            Assert.Throws<IOException>(() => PreparedImportFileLease.CreateForBackup(Path.Combine(link, "snapshot.db"), deleteOnDispose: true));
        }
        finally { try { Directory.Delete(link); } catch { } try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void CleanupDispositionRemovesOwnedObjectWithoutTouchingReplacementSentinel()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "owned.db");
            using var lease = PreparedImportFileLease.CreateForBackup(path, deleteOnDispose: true);
            var moved = path + ".moved";
            Assert.True(lease.TryDeleteOwned(out var failure, () =>
            {
                File.Move(path, moved);
                File.WriteAllText(path, "sentinel");
            }));
            Assert.Null(failure);
            Assert.True(File.Exists(path));
            Assert.Equal("sentinel", File.ReadAllText(path));
            Assert.False(File.Exists(moved));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void CreateNewSnapshotOwnershipRejectsExistingPathWithoutChangingIt()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "existing.db"); File.WriteAllText(path, "original");
            var failure = Record.Exception(() => PreparedImportFileLease.CreateForBackup(path, deleteOnDispose: true));
            Assert.NotNull(failure);
            Assert.IsType<Win32Exception>(failure);
            Assert.IsNotType<LegacyPreferencesPreparationException>(failure);
            Assert.Equal("original", File.ReadAllText(path));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void CreateNewSetupFailureDisposesObjectBeforeLeaseReturns()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "created.db");
            Assert.Throws<IOException>(() => PreparedImportFileLease.CreateForBackup(path, deleteOnDispose: true,
                beforeReturn: () => throw new IOException("synthetic setup failure before lease return")));
            Assert.False(File.Exists(path));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void ReferenceAcquisitionFailureReportsFiniteCleanupUnavailable()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "reference-failure.db");
        const string marker = "synthetic-reference-marker";
        try
        {
            var failure = Assert.Throws<LegacyPreferencesPreparationException>(() => PreparedImportFileLease.CreateForBackup(
                path, deleteOnDispose: true,
                beforeReferenceAcquisition: () => throw new IOException(marker)));
            Assert.Equal(LegacyPreferencesPreparationFailureReason.SnapshotReference, failure.Reason);
            Assert.Equal(LegacyPreferencesPreparationCleanupStatus.Unavailable, failure.CleanupStatus);
            Assert.False(failure.WasCancelled);
            Assert.Null(failure.InnerException);
            Assert.DoesNotContain(marker, failure.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(path, failure.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(path));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task ReadProtectionFailureWithHeldWriterReturnsNoUsablePlan()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        FileStream? incompatibleWriter = null; string? snapshotPath = null;
        const string marker = "synthetic-held-writer-marker";
        try
        {
            var sourcePath = Path.Combine(root, "legacy.db"); await CreateMinimalLegacyDatabase(sourcePath, "ProtectionFailure");
            var paths = new AppPaths(Path.Combine(root, "native"));
            var transfer = new NativeDataTransfer(paths, new LegacyImportTestHooks(BeforeSnapshotProtectionAsync: () =>
            {
                snapshotPath = Directory.EnumerateFiles(Path.Combine(paths.Root, "Backups"), "legacy-preferences-*.db").Single();
                incompatibleWriter = new FileStream(snapshotPath, FileMode.Open, FileAccess.Write, FileShare.None);
                return ValueTask.FromException(new IOException(marker));
            }));
            var failure = await Assert.ThrowsAsync<LegacyPreferencesPreparationException>(() => transfer.PrepareLegacyImportAsync(sourcePath,
                new LegacyPreferencesImportOptions { Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile } }));
            Assert.NotNull(incompatibleWriter);
            Assert.Equal(LegacyPreferencesPreparationFailureReason.SnapshotProtection, failure.Reason);
            Assert.Equal(LegacyPreferencesPreparationCleanupStatus.Retained, failure.CleanupStatus);
            Assert.False(failure.WasCancelled);
            Assert.Null(failure.InnerException);
            Assert.DoesNotContain(marker, failure.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(paths.Root, failure.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.NotNull(snapshotPath);
            Assert.True(File.Exists(snapshotPath!));
            Assert.Null(await new NativeStore(paths).GetSettingAsync(VocabularyEditorState.ActiveProfileSettingKey));
            Assert.Equal(0L, await CountImportMapsAsync(paths));
        }
        finally
        {
            incompatibleWriter?.Dispose();
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public async Task CancellationWithHeldWriterReportsFiniteRetainedSnapshot()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        FileStream? incompatibleWriter = null; string? snapshotPath = null;
        const string marker = "synthetic-cancel-marker";
        try
        {
            var sourcePath = Path.Combine(root, "legacy.db"); await CreateMinimalLegacyDatabase(sourcePath, "ProtectionCancellation");
            var paths = new AppPaths(Path.Combine(root, "native"));
            var transfer = new NativeDataTransfer(paths, new LegacyImportTestHooks(BeforeSnapshotProtectionAsync: () =>
            {
                snapshotPath = Directory.EnumerateFiles(Path.Combine(paths.Root, "Backups"), "legacy-preferences-*.db").Single();
                incompatibleWriter = new FileStream(snapshotPath, FileMode.Open, FileAccess.Write, FileShare.None);
                return ValueTask.FromException(new OperationCanceledException(marker));
            }));
            var failure = await Assert.ThrowsAsync<LegacyPreferencesPreparationException>(() => transfer.PrepareLegacyImportAsync(sourcePath,
                new LegacyPreferencesImportOptions { Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile } }));
            Assert.True(failure.WasCancelled);
            Assert.Equal(LegacyPreferencesPreparationCleanupStatus.Retained, failure.CleanupStatus);
            Assert.Null(failure.InnerException);
            Assert.DoesNotContain(marker, failure.ToString(), StringComparison.Ordinal);
            Assert.NotNull(snapshotPath);
            Assert.True(File.Exists(snapshotPath!));
        }
        finally
        {
            incompatibleWriter?.Dispose();
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Theory]
    [InlineData("destination-open")]
    [InlineData("transaction-begin")]
    [InlineData("snapshot-open")]
    [InlineData("precommit")]
    public async Task NonCancellationPostBackupFaultsReturnFiniteBackupDisclosure(string boundary)
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var sourcePath = Path.Combine(root, "legacy.db"); await CreateMinimalLegacyDatabase(sourcePath, "FaultBoundary");
            var paths = new AppPaths(Path.Combine(root, "native"));
            var hooks = new LegacyImportTestHooks(
                BeforeDestinationSqliteOpenAsync: boundary == "destination-open" ? (() => ValueTask.FromException(new IOException("synthetic destination open fault"))) : null,
                BeforeTransactionBeginAsync: boundary == "transaction-begin" ? (() => ValueTask.FromException(new IOException("synthetic transaction begin fault"))) : null,
                BeforeCommitSnapshotSqliteOpenAsync: boundary == "snapshot-open" ? (() => ValueTask.FromException(new IOException("synthetic snapshot open fault"))) : null,
                BeforePrecommitAsync: boundary == "precommit" ? (() => ValueTask.FromException(new IOException("synthetic precommit fault"))) : null);
            var transfer = new NativeDataTransfer(paths, hooks);
            await using var plan = await transfer.PrepareLegacyImportAsync(sourcePath, new LegacyPreferencesImportOptions
            {
                Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile }
            });
            var result = await transfer.CommitPreparedLegacyImportAsync(plan, new LegacyPreferencesImportDecisions([
                new(LegacyPreferenceId.ActiveVocabularyProfile, true)]));
            Assert.Equal(LegacyPreferencesCommitStatus.NotCommitted, result.Outcome);
            Assert.False(result.Committed);
            Assert.False(string.IsNullOrWhiteSpace(result.NativeBackupFileName));
            Assert.True(File.Exists(Path.Combine(paths.Root, "Backups", result.NativeBackupFileName!)));
            Assert.Null(await new NativeStore(paths).GetSettingAsync(VocabularyEditorState.ActiveProfileSettingKey));
            Assert.Equal(0L, await CountImportMapsAsync(paths));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task FailureImmediatelyAfterSnapshotCreateCleansOwnedObject()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var sourcePath = Path.Combine(root, "legacy.db"); await CreateMinimalLegacyDatabase(sourcePath, "CreateFailure");
            var paths = new AppPaths(Path.Combine(root, "native"));
            var transfer = new NativeDataTransfer(paths, new LegacyImportTestHooks(
                AfterSnapshotCreatedAsync: () => ValueTask.FromException(new IOException("synthetic post-create failure"))));
            await Assert.ThrowsAsync<IOException>(() => transfer.PrepareLegacyImportAsync(sourcePath,
                new LegacyPreferencesImportOptions { Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile } }));
            var backups = Path.Combine(paths.Root, "Backups");
            Assert.False(Directory.Exists(backups) && Directory.EnumerateFiles(backups, "legacy-preferences-*.db").Any());
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task PreparedSnapshotDisposalDeletesOwnedFileAfterClosingLifetime()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var sourcePath = Path.Combine(root, "legacy.db");
            await CreateMinimalLegacyDatabase(sourcePath, "Sales");
            var paths = new AppPaths(Path.Combine(root, "native"));
            var transfer = new NativeDataTransfer(paths);
            var plan = await transfer.PrepareLegacyImportAsync(sourcePath, new LegacyPreferencesImportOptions
            {
                Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile }
            });
            var snapshot = plan.SnapshotPath;
            plan.Dispose();
            Assert.False(File.Exists(snapshot));
            Assert.Null(plan.SnapshotCleanupFailure);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task PreparedSnapshotHardlinkIsRetainedWithFiniteCleanupFailure()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var sourcePath = Path.Combine(root, "legacy.db");
            await CreateMinimalLegacyDatabase(sourcePath, "Sales");
            var plan = await new NativeDataTransfer(new AppPaths(Path.Combine(root, "native"))).PrepareLegacyImportAsync(sourcePath,
                new LegacyPreferencesImportOptions { Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile } });
            var snapshot = plan.SnapshotPath;
            var alias = Path.Combine(root, "snapshot-alias.db");
            Assert.True(CreateHardLink(alias, snapshot, IntPtr.Zero));
            plan.Dispose();
            Assert.Equal("SnapshotIdentityChanged", plan.SnapshotCleanupFailure);
            Assert.True(File.Exists(snapshot));
            File.SetAttributes(alias, FileAttributes.Normal);
            File.SetAttributes(snapshot, FileAttributes.Normal);
            File.Delete(alias);
            File.Delete(snapshot);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task InvalidPreparedSnapshotReleasesOwnedHandleAndRemovesSnapshot()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var sourcePath = Path.Combine(root, "invalid.db");
            await using (var source = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = sourcePath }.ToString()))
            {
                await source.OpenAsync();
                await using var command = source.CreateCommand();
                command.CommandText = "CREATE TABLE unrelated(value TEXT);";
                await command.ExecuteNonQueryAsync();
            }
            var paths = new AppPaths(Path.Combine(root, "native"));
            await Assert.ThrowsAnyAsync<Exception>(() => new NativeDataTransfer(paths).PrepareLegacyImportAsync(sourcePath,
                new LegacyPreferencesImportOptions { Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile } }));
            var backups = Path.Combine(paths.Root, "Backups");
            Assert.False(Directory.Exists(backups) && Directory.EnumerateFiles(backups, "legacy-preferences-*.db").Any());
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task DestinationReplacementAtOpenBoundaryReturnsBackupAndNoWrites()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var sourcePath = Path.Combine(root, "legacy.db");
            await CreateMinimalLegacyDatabase(sourcePath, "Sales");
            var paths = new AppPaths(Path.Combine(root, "native"));
            var displaced = Path.Combine(root, "native-displaced.db");
            var transfer = new NativeDataTransfer(paths, new LegacyImportTestHooks(BeforeDestinationOpenAsync: () =>
            {
                File.Move(paths.Database, displaced);
                File.Copy(displaced, paths.Database);
                return ValueTask.CompletedTask;
            }));
            await using var plan = await transfer.PrepareLegacyImportAsync(sourcePath,
                new LegacyPreferencesImportOptions { Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile } });
            var result = await transfer.CommitPreparedLegacyImportAsync(plan, new LegacyPreferencesImportDecisions([
                new(LegacyPreferenceId.ActiveVocabularyProfile, true)]));
            Assert.Equal(LegacyPreferencesCommitStatus.NotCommitted, result.Outcome);
            Assert.False(result.Committed);
            Assert.False(result.IsSuccess);
            Assert.False(string.IsNullOrWhiteSpace(result.NativeBackupFileName));
            Assert.Null(await new NativeStore(paths).GetSettingAsync(VocabularyEditorState.ActiveProfileSettingKey));
            Assert.Equal(0L, await CountImportMapsAsync(paths));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task CancellationAfterBackupDisclosesBackupAndLeavesNoPartialImport()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var sourcePath = Path.Combine(root, "legacy.db");
            await CreateMinimalLegacyDatabase(sourcePath, "Sales");
            var paths = new AppPaths(Path.Combine(root, "native"));
            using var cancellation = new CancellationTokenSource();
            var transfer = new NativeDataTransfer(paths, new LegacyImportTestHooks(BeforeDestinationOpenAsync: () =>
            {
                cancellation.Cancel();
                return ValueTask.CompletedTask;
            }));
            await using var plan = await transfer.PrepareLegacyImportAsync(sourcePath,
                new LegacyPreferencesImportOptions { Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile } });
            var result = await transfer.CommitPreparedLegacyImportAsync(plan, new LegacyPreferencesImportDecisions([
                new(LegacyPreferenceId.ActiveVocabularyProfile, true)]), cancellation.Token);
            Assert.Equal(LegacyPreferencesCommitStatus.NotCommitted, result.Outcome);
            Assert.False(result.Committed);
            Assert.False(string.IsNullOrWhiteSpace(result.NativeBackupFileName));
            Assert.True(File.Exists(Path.Combine(paths.Root, "Backups", result.NativeBackupFileName!)));
            Assert.Null(await new NativeStore(paths).GetSettingAsync(VocabularyEditorState.ActiveProfileSettingKey));
            Assert.Equal(0L, await CountImportMapsAsync(paths));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task VocabularyDriftAfterPreviewRejectsBeforeAnyWrites()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var sourcePath = Path.Combine(root, "legacy.db"); await CreateMinimalLegacyDatabase(sourcePath, "Sales");
            var paths = new AppPaths(Path.Combine(root, "native")); var transfer = new NativeDataTransfer(paths);
            await using var plan = await transfer.PrepareLegacyImportAsync(sourcePath, new LegacyPreferencesImportOptions
            {
                Categories = DataTransferCategories.Vocabulary,
                Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile }
            });
            await new NativeStore(paths).AddVocabularyAsync("Sales", "new", "NEW");
            var result = await transfer.CommitPreparedLegacyImportAsync(plan, new LegacyPreferencesImportDecisions([
                new(LegacyPreferenceId.ActiveVocabularyProfile, true)]));
            Assert.Equal(LegacyPreferencesCommitStatus.NotCommitted, result.Outcome);
            Assert.Contains(result.Issues, issue => issue.Status == LegacyPreferenceStatus.PendingEditConflict);
            Assert.Null(await new NativeStore(paths).GetSettingAsync(VocabularyEditorState.ActiveProfileSettingKey));
            Assert.Equal(0L, await CountImportMapsAsync(paths));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task VocabularyImportSkipsMalformedRowsBeforeFinalDictionaryValidation()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var sourcePath = Path.Combine(root, "legacy.db"); await CreateMinimalLegacyDatabase(sourcePath, "Sales");
            await using (var source = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = sourcePath }.ToString()))
            {
                await source.OpenAsync(); await using var command = source.CreateCommand();
                command.CommandText = "INSERT INTO vocabulary(id,profile,spoken,replacement) VALUES(1,'Sales','valid','VALID'),(2,NULL,'bad','BAD'),(3,'Sales',NULL,'BAD'),(4,'Sales','', 'BAD');";
                await command.ExecuteNonQueryAsync();
            }
            var paths = new AppPaths(Path.Combine(root, "native")); var transfer = new NativeDataTransfer(paths);
            await using var plan = await transfer.PrepareLegacyImportAsync(sourcePath, new LegacyPreferencesImportOptions
            {
                Categories = DataTransferCategories.Vocabulary,
                Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile }
            });
            var result = await transfer.CommitPreparedLegacyImportAsync(plan, new LegacyPreferencesImportDecisions([
                new(LegacyPreferenceId.ActiveVocabularyProfile, true)]));
            Assert.Equal(LegacyPreferencesCommitStatus.Committed, result.Outcome);
            Assert.Equal(1, result.ImportedVocabulary);
            Assert.Single(await new NativeStore(paths).ListVocabularyAsync());
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task VocabularyDuplicateIdUsesOnlyFirstEligibleRowForFinalDictionary()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var sourcePath = Path.Combine(root, "legacy.db"); await CreateMinimalLegacyDatabase(sourcePath, "Sales");
            await using (var source = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = sourcePath }.ToString()))
            {
                await source.OpenAsync(); await using var command = source.CreateCommand();
                command.CommandText = "INSERT INTO vocabulary(id,profile,spoken,replacement) VALUES(11,'Sales','first','FIRST'),(11,'Sales','overflow',$replacement);";
                command.Parameters.AddWithValue("$replacement", new string('x', GrammarDictionary.MaximumTokenAsciiUnits + 1));
                await command.ExecuteNonQueryAsync();
            }
            var paths = new AppPaths(Path.Combine(root, "native")); var transfer = new NativeDataTransfer(paths);
            await using var plan = await transfer.PrepareLegacyImportAsync(sourcePath, new LegacyPreferencesImportOptions
            {
                Categories = DataTransferCategories.Vocabulary,
                Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile }
            });
            var result = await transfer.CommitPreparedLegacyImportAsync(plan, new LegacyPreferencesImportDecisions([
                new(LegacyPreferenceId.ActiveVocabularyProfile, true)]));
            Assert.Equal(LegacyPreferencesCommitStatus.Committed, result.Outcome);
            Assert.Equal(1, result.ImportedVocabulary);
            var row = Assert.Single(await new NativeStore(paths).ListVocabularyAsync());
            Assert.Equal("first", row.Spoken);
            Assert.Equal("FIRST", row.Replacement);
            Assert.Equal(1L, await CountImportMapsAsync(paths, "vocabulary"));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task VocabularyDuplicateIdSkipsInvalidFirstAndImportsValidLaterRow()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var sourcePath = Path.Combine(root, "legacy.db"); await CreateMinimalLegacyDatabase(sourcePath, "Sales");
            await using (var source = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = sourcePath }.ToString()))
            {
                await source.OpenAsync(); await using var command = source.CreateCommand();
                command.CommandText = "INSERT INTO vocabulary(id,profile,spoken,replacement) VALUES(12,NULL,'invalid','INVALID'),(12,'Sales','later','LATER');";
                await command.ExecuteNonQueryAsync();
            }
            var paths = new AppPaths(Path.Combine(root, "native")); var transfer = new NativeDataTransfer(paths);
            await using var plan = await transfer.PrepareLegacyImportAsync(sourcePath, new LegacyPreferencesImportOptions
            {
                Categories = DataTransferCategories.Vocabulary,
                Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile }
            });
            var result = await transfer.CommitPreparedLegacyImportAsync(plan, new LegacyPreferencesImportDecisions([
                new(LegacyPreferenceId.ActiveVocabularyProfile, true)]));
            Assert.Equal(LegacyPreferencesCommitStatus.Committed, result.Outcome);
            Assert.Equal(1, result.ImportedVocabulary);
            var row = Assert.Single(await new NativeStore(paths).ListVocabularyAsync());
            Assert.Equal("later", row.Spoken);
            Assert.Equal("LATER", row.Replacement);
            Assert.Equal(1L, await CountImportMapsAsync(paths, "vocabulary"));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Theory]
    [InlineData(DataTransferCategories.Vocabulary)]
    [InlineData(DataTransferCategories.None)]
    public async Task WithoutRowidVocabularySupportsContentOnlyAndSelectedPreferenceImports(DataTransferCategories categories)
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var contentOnly = categories == DataTransferCategories.Vocabulary;
        try
        {
            var sourcePath = Path.Combine(root, "legacy.db");
            await CreateMinimalLegacyDatabase(sourcePath, "Sales", withoutRowidVocabulary: true);
            await using (var source = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = sourcePath }.ToString()))
            {
                await source.OpenAsync(); await using var command = source.CreateCommand();
                command.CommandText = "INSERT INTO vocabulary(id,profile,spoken,replacement) VALUES(21,'Sales','without-rowid','WITHOUT ROWID');";
                await command.ExecuteNonQueryAsync();
            }
            var paths = new AppPaths(Path.Combine(root, "native")); var transfer = new NativeDataTransfer(paths);
            await using var plan = await transfer.PrepareLegacyImportAsync(sourcePath, new LegacyPreferencesImportOptions
            {
                Categories = categories,
                Selected = contentOnly ? new HashSet<LegacyPreferenceId>() : new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile }
            });
            var decisions = contentOnly
                ? new LegacyPreferencesImportDecisions([])
                : new LegacyPreferencesImportDecisions([new(LegacyPreferenceId.ActiveVocabularyProfile, true)]);
            var result = await transfer.CommitPreparedLegacyImportAsync(plan, decisions);
            Assert.Equal(LegacyPreferencesCommitStatus.Committed, result.Outcome);
            if (contentOnly)
            {
                Assert.Equal(1, result.ImportedVocabulary);
                Assert.Equal("without-rowid", Assert.Single(await new NativeStore(paths).ListVocabularyAsync()).Spoken);
                Assert.Equal(1L, await CountImportMapsAsync(paths, "vocabulary"));
            }
            else
            {
                Assert.Equal(0, result.ImportedVocabulary);
                Assert.Equal("Sales", await new NativeStore(paths).GetSettingAsync(VocabularyEditorState.ActiveProfileSettingKey));
                Assert.Equal(0L, await CountImportMapsAsync(paths, "vocabulary"));
            }
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task FinalGrammarExcludesMappedSourceVocabularyWhenNativeRowWasRemoved()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var sourcePath = Path.Combine(root, "legacy.db"); await CreateMinimalLegacyDatabase(sourcePath, "Sales");
            await using (var source = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = sourcePath }.ToString()))
            {
                await source.OpenAsync(); await using var command = source.CreateCommand();
                command.CommandText = "INSERT INTO vocabulary(id,profile,spoken,replacement) VALUES(7,'Sales','mapped', $replacement);";
                command.Parameters.AddWithValue("$replacement", new string('x', GrammarDictionary.MaximumTokenAsciiUnits + 1));
                await command.ExecuteNonQueryAsync();
            }
            var paths = new AppPaths(Path.Combine(root, "native")); var transfer = new NativeDataTransfer(paths);
            await using var plan = await transfer.PrepareLegacyImportAsync(sourcePath, new LegacyPreferencesImportOptions
            {
                Categories = DataTransferCategories.Vocabulary,
                Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile }
            });
            await using (var destination = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = paths.Database }.ToString()))
            {
                await destination.OpenAsync(); await using var command = destination.CreateCommand();
                command.CommandText = "INSERT INTO data_import_sources(source_id,first_import_utc,last_import_utc) VALUES($source,$now,$now); INSERT INTO data_import_map(source_id,source_table,legacy_id,native_id,imported_utc) VALUES($source,'vocabulary','7','removed-native',$now);";
                command.Parameters.AddWithValue("$source", plan.SourceId);
                command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O")); await command.ExecuteNonQueryAsync();
            }
            var result = await transfer.CommitPreparedLegacyImportAsync(plan, new LegacyPreferencesImportDecisions([
                new(LegacyPreferenceId.ActiveVocabularyProfile, true)]));
            Assert.Equal(LegacyPreferencesCommitStatus.Committed, result.Outcome);
            Assert.Equal(0, result.ImportedVocabulary);
            Assert.Equal("Sales", await new NativeStore(paths).GetSettingAsync(VocabularyEditorState.ActiveProfileSettingKey));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task FinalGrammarRejectsEligibleVocabularyBeyondDictionaryTokenBounds()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var sourcePath = Path.Combine(root, "legacy.db"); await CreateMinimalLegacyDatabase(sourcePath, "Sales");
            await using (var source = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = sourcePath }.ToString()))
            {
                await source.OpenAsync(); await using var command = source.CreateCommand();
                command.CommandText = "INSERT INTO vocabulary(id,profile,spoken,replacement) VALUES(8,'Sales','eligible', $replacement);";
                command.Parameters.AddWithValue("$replacement", new string('x', GrammarDictionary.MaximumTokenAsciiUnits + 1));
                await command.ExecuteNonQueryAsync();
            }
            var paths = new AppPaths(Path.Combine(root, "native")); var transfer = new NativeDataTransfer(paths);
            await using var plan = await transfer.PrepareLegacyImportAsync(sourcePath, new LegacyPreferencesImportOptions
            {
                Categories = DataTransferCategories.Vocabulary,
                Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile }
            });
            var result = await transfer.CommitPreparedLegacyImportAsync(plan, new LegacyPreferencesImportDecisions([
                new(LegacyPreferenceId.ActiveVocabularyProfile, true)]));
            Assert.Equal(LegacyPreferencesCommitStatus.NotCommitted, result.Outcome);
            Assert.Contains(result.Issues, issue => issue.Id == LegacyPreferenceId.Container && issue.Status == LegacyPreferenceStatus.Unavailable);
            Assert.False(result.Committed);
            Assert.Empty(await new NativeStore(paths).ListVocabularyAsync());
            Assert.Equal(0L, await CountImportMapsAsync(paths));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task PreparedSnapshotCommitsSelectedValueAndIgnoresLaterSourceEdits()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var sourcePath = Path.Combine(root, "legacy.db");
            await using (var source = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = sourcePath }.ToString()))
            {
                await source.OpenAsync();
                await using var command = source.CreateCommand();
                command.CommandText = """
                    CREATE TABLE schema_info(key TEXT PRIMARY KEY,value TEXT NOT NULL);
                    INSERT INTO schema_info(key,value) VALUES('version','5');
                    CREATE TABLE records(id TEXT,type TEXT,content TEXT,content_preview TEXT,file_path TEXT,created_at TEXT,metadata TEXT);
                    CREATE TABLE vocabulary(id INTEGER,profile TEXT,spoken TEXT,replacement TEXT);
                    CREATE TABLE snippets(id INTEGER,name TEXT,content TEXT);
                    CREATE TABLE settings(key TEXT PRIMARY KEY,value TEXT NOT NULL);
                    INSERT INTO settings(key,value) VALUES('app_config',$config);
                    """;
                command.Parameters.AddWithValue("$config", "{\"vocabulary\":{\"active_profile\":\"Sales\"}}");
                await command.ExecuteNonQueryAsync();
            }
            var paths = new AppPaths(Path.Combine(root, "native"));
            var transfer = new NativeDataTransfer(paths);
            await using var plan = await transfer.PrepareLegacyImportAsync(sourcePath, new LegacyPreferencesImportOptions
            {
                Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile }
            });
            await using (var source = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = sourcePath }.ToString()))
            {
                await source.OpenAsync();
                await using var command = source.CreateCommand();
                command.CommandText = "UPDATE settings SET value=$config WHERE key='app_config'";
                command.Parameters.AddWithValue("$config", "{\"vocabulary\":{\"active_profile\":\"Changed after preview\"}}");
                await command.ExecuteNonQueryAsync();
            }
            var result = await transfer.CommitPreparedLegacyImportAsync(plan, new LegacyPreferencesImportDecisions([
                new(LegacyPreferenceId.ActiveVocabularyProfile, true)], historyPrivacyAcknowledged: true));
            Assert.Contains(LegacyPreferenceId.ActiveVocabularyProfile, result.Imported);
            Assert.Equal("Sales", await new NativeStore(paths).GetSettingAsync(VocabularyEditorState.ActiveProfileSettingKey));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void ParsesAllowlistedFieldsWithExactNativeCodecs()
    {
        var result = LegacyPreferencesParser.ParseAppConfig("""{"schemaVersion":1,"hotkeys":{"record":"Ctrl+Alt+R"},"vocabulary":{"active_profile":"Sales  🚀"},"grammar":{"level":"high","custom_words":["Acme","café"],"enabled":false},"vad":{"enabled":true,"silence_threshold_ms":2400},"secrets":{"token":"must not escape"}}""");

        Assert.True(result.IsContainerValid);
        Assert.Equal("Ctrl+Alt+R", result.Values[LegacyPreferenceId.RecordingShortcut]);
        Assert.Equal("Sales  🚀", result.Values[LegacyPreferenceId.ActiveVocabularyProfile]);
        Assert.Equal("high", result.Values[LegacyPreferenceId.GrammarLevel]);
        Assert.Equal("[\"Acme\",\"caf\\u00E9\"]", result.Values[LegacyPreferenceId.GrammarCustomWords]);
        Assert.Equal("false", result.Values[LegacyPreferenceId.GrammarEnabled]);
        Assert.Equal("true", result.Values[LegacyPreferenceId.VadEnabled]);
        Assert.Equal("2400", result.Values[LegacyPreferenceId.VadTrailingSilence]);
        Assert.DoesNotContain("must not escape", result.Values.Values);
    }

    [Theory]
    [InlineData("{\"hotkeys\":{\"record\":\"Ctrl+R\",\"record\":\"Alt+R\"}}")]
    [InlineData("{\"schemaVersion\":2}")]
    [InlineData("{\"grammar\":{\"level\":\"MEDIUM\"}}")]
    [InlineData("{\"vad\":{\"silence_threshold_ms\":200.5}}")]
    public void RejectsAmbiguousOrCoercedValues(string json)
    {
        var result = LegacyPreferencesParser.ParseAppConfig(json);
        Assert.Contains(result.Issues, static issue => issue.Status == LegacyPreferenceStatus.Invalid);
    }

    [Fact]
    public void MultipleValidShortcutAlternativesRequireExplicitChoice()
    {
        var result = LegacyPreferencesParser.ParseAppConfig("{\"hotkeys\":{\"record\":\"Ctrl+R,Alt+R\"}}");
        Assert.DoesNotContain(LegacyPreferenceId.RecordingShortcut, result.Values.Keys);
        Assert.Contains(result.Issues, issue => issue.Id == LegacyPreferenceId.RecordingShortcut && issue.Status == LegacyPreferenceStatus.Invalid);
        Assert.Equal(2, result.ShortcutCandidates.Count);
    }

    [Theory]
    [InlineData("{\"vad\":{\"enabled\":true,\"silence_threshold_ms\":199}}")]
    [InlineData("{\"vocabulary\":{\"active_profile\":\"bad\u0001name\"}}")]
    public void InvalidFieldsAreIndependentAndNeverDefaulted(string json)
    {
        var result = LegacyPreferencesParser.ParseAppConfig(json);
        Assert.DoesNotContain(LegacyPreferenceId.VadTrailingSilence, result.Values.Keys);
        Assert.DoesNotContain(LegacyPreferenceId.ActiveVocabularyProfile, result.Values.Keys);
    }

    [Fact]
    public void EscapedDuplicateNamesInUnknownSubtreesInvalidateTheWholeContainer()
    {
        var result = LegacyPreferencesParser.ParseAppConfig("{\"unknown\":{\"name\":1,\"\\u006Eame\":2},\"vocabulary\":{\"active_profile\":\"Sales\"}}");

        Assert.False(result.IsContainerValid);
        Assert.Empty(result.Values);
    }

    [Fact]
    public void WrongAllowlistedTypesAreInvalidRatherThanMissing()
    {
        var result = LegacyPreferencesParser.ParseAppConfig("{\"hotkeys\":{\"record\":false},\"vocabulary\":{\"active_profile\":12},\"grammar\":{\"custom_words\":{}}}");

        Assert.Contains(result.Issues, issue => issue.Id == LegacyPreferenceId.RecordingShortcut && issue.Status == LegacyPreferenceStatus.Invalid);
        Assert.Contains(result.Issues, issue => issue.Id == LegacyPreferenceId.ActiveVocabularyProfile && issue.Status == LegacyPreferenceStatus.Invalid);
        Assert.Contains(result.Issues, issue => issue.Id == LegacyPreferenceId.GrammarCustomWords && issue.Status == LegacyPreferenceStatus.Invalid);
    }

    [Theory]
    [InlineData("{\"hotkeys\":[]}", LegacyPreferenceId.RecordingShortcut)]
    [InlineData("{\"vocabulary\":[]}", LegacyPreferenceId.ActiveVocabularyProfile)]
    [InlineData("{\"grammar\":[]}", LegacyPreferenceId.GrammarLevel)]
    [InlineData("{\"vad\":[]}", LegacyPreferenceId.VadEnabled)]
    public void AllowlistedSectionsRequireObjectsRatherThanAcceptingArrays(string json, LegacyPreferenceId expectedId)
    {
        var result = LegacyPreferencesParser.ParseAppConfig(json);

        Assert.Contains(result.Issues, issue => issue.Id == expectedId && issue.Status == LegacyPreferenceStatus.Invalid);
        Assert.DoesNotContain(result.Issues, issue => issue.Id == expectedId && issue.Status == LegacyPreferenceStatus.Missing);
    }

    [Fact]
    public void UnknownSubtreeTokenBudgetIsEnforcedWithoutReturningUnknownValues()
    {
        var json = "{\"unknown\":[" + string.Join(',', Enumerable.Repeat("0", 70_000)) + "]}";

        var result = LegacyPreferencesParser.ParseAppConfig(json);

        Assert.False(result.IsContainerValid);
        Assert.Empty(result.Values);
        Assert.DoesNotContain(result.Issues, issue => issue.Reason.Contains("0", StringComparison.Ordinal));
    }

    [Fact]
    public void IncompatibleInventoryIsFiniteStructuralAndNeverContainsSensitiveValues()
    {
        const string sentinel = "PRIVATE-SENTINEL-MUST-NOT-ESCAPE";
        var result = LegacyPreferencesParser.ParseAppConfig(
            "{\"dictation\":{\"privacy_mode\":true,\"smart_spacing_enabled\":false}," +
            "\"storage\":{\"save_transcripts\":false,\"content_root\":\"" + sentinel + "\"}," +
            "\"app_cleanup\":{\"enabled\":true}," +
            "\"transcription\":{\"model_size\":\"large\",\"device\":\"" + sentinel + "\"}," +
            "\"audio\":{\"input_device\":\"" + sentinel + "\"},\"start_on_boot\":true," +
            "\"models\":{\"manifest_url\":\"" + sentinel + "\"}}");

        Assert.Equal(7, result.Unsupported.Count);
        Assert.Equal(2, result.Unsupported.Single(x => x.Reason == LegacyUnsupportedReason.HistoryPrivacy).RecognizedSettingCount);
        Assert.DoesNotContain(result.Unsupported, x => x.Category == LegacyUnsupportedCategory.AppCleanupAndSpacing);
        Assert.Equal(3, result.Unsupported.Single(x => x.Reason == LegacyUnsupportedReason.ProviderModelLanguage).RecognizedSettingCount);
        Assert.Equal(1, result.Unsupported.Single(x => x.Reason == LegacyUnsupportedReason.AudioDevice).RecognizedSettingCount);
        Assert.Equal(1, result.Unsupported.Single(x => x.Reason == LegacyUnsupportedReason.ContentRootOrVault).RecognizedSettingCount);
        Assert.Equal(1, result.Unsupported.Single(x => x.Reason == LegacyUnsupportedReason.StartupOrIntegration).RecognizedSettingCount);
        Assert.True(result.RequiresHistoryPrivacyAcknowledgement);
        Assert.DoesNotContain(sentinel, result.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(sentinel, string.Join("|", result.Unsupported));
    }

    [Fact]
    public void UnselectedIncompatibleInspectionIsExplicitlyNotInspected()
    {
        var result = LegacyPreferencesParser.ParseAppConfig(
            "{\"storage\":{\"content_root\":\"PRIVATE\"}}",
            new HashSet<LegacyUnsupportedCategory>());

        Assert.All(result.Unsupported, item =>
        {
            Assert.Equal(LegacyUnsupportedInspectionStatus.NotInspected, item.Status);
            Assert.Equal(0, item.RecognizedSettingCount);
        });
        Assert.DoesNotContain("PRIVATE", result.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task PreparedImportCommitsSelectedContentAndSettingsInOneTransaction()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var sourcePath = Path.Combine(root, "legacy.db");
            await using (var source = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = sourcePath }.ToString()))
            {
                await source.OpenAsync();
                await using var command = source.CreateCommand();
                command.CommandText = """
                    CREATE TABLE schema_info(key TEXT PRIMARY KEY,value TEXT NOT NULL);
                    INSERT INTO schema_info(key,value) VALUES('version','5');
                    CREATE TABLE records(id TEXT,type TEXT,content TEXT,content_preview TEXT,file_path TEXT,created_at TEXT,metadata TEXT);
                    INSERT INTO records(id,type,content,content_preview,file_path,created_at,metadata) VALUES('r1','transcript','hello','hello',NULL,'2026-09-10T12:00:00Z','{}');
                    CREATE TABLE vocabulary(id INTEGER,profile TEXT,spoken TEXT,replacement TEXT);
                    INSERT INTO vocabulary(id,profile,spoken,replacement) VALUES(7,'Sales','acme','ACME');
                    CREATE TABLE snippets(id INTEGER,name TEXT,content TEXT);
                    INSERT INTO snippets(id,name,content) VALUES(3,'greet','hello');
                    CREATE TABLE settings(key TEXT PRIMARY KEY,value TEXT NOT NULL);
                    INSERT INTO settings(key,value) VALUES('app_config','{"vocabulary":{"active_profile":"Sales"}}');
                    """;
                await command.ExecuteNonQueryAsync();
            }
            var paths = new AppPaths(Path.Combine(root, "native"));
            var transfer = new NativeDataTransfer(paths);
            await using var plan = await transfer.PrepareLegacyImportAsync(sourcePath, new LegacyPreferencesImportOptions
            {
                Categories = DataTransferCategories.AllUserContent,
                Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile }
            });

            var result = await transfer.CommitPreparedLegacyImportAsync(plan, new LegacyPreferencesImportDecisions([
                new(LegacyPreferenceId.ActiveVocabularyProfile, true)], historyPrivacyAcknowledged: true));

            Assert.Equal(LegacyPreferencesCommitStatus.Committed, result.Outcome);
            Assert.True(result.IsSuccess);
            Assert.Contains(LegacyPreferenceId.ActiveVocabularyProfile, result.Imported);
            Assert.Equal(1, result.ImportedHistory);
            Assert.Equal(1, result.ImportedVocabulary);
            Assert.Equal(1, result.ImportedSnippets);
            var native = new NativeStore(paths);
            Assert.Single(await native.ListTranscriptsAsync());
            Assert.Single(await native.ListVocabularyAsync());
            Assert.Single(await native.ListSnippetsAsync());
            Assert.Equal("Sales", await native.GetSettingAsync(VocabularyEditorState.ActiveProfileSettingKey));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task ExplicitFinalContentSubsetImportsOnlyTheChosenPreparedCategory()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var sourcePath = Path.Combine(root, "legacy.db");
            await using (var source = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = sourcePath }.ToString()))
            {
                await source.OpenAsync(); await using var command = source.CreateCommand();
                command.CommandText = """
                    CREATE TABLE schema_info(key TEXT PRIMARY KEY,value TEXT NOT NULL);
                    INSERT INTO schema_info(key,value) VALUES('version','5');
                    CREATE TABLE records(id TEXT,type TEXT,content TEXT,content_preview TEXT,file_path TEXT,created_at TEXT,metadata TEXT);
                    CREATE TABLE vocabulary(id INTEGER,profile TEXT,spoken TEXT,replacement TEXT);
                    INSERT INTO vocabulary(id,profile,spoken,replacement) VALUES(7,'Sales','acme','ACME');
                    CREATE TABLE snippets(id INTEGER,name TEXT,content TEXT);
                    INSERT INTO snippets(id,name,content) VALUES(3,'greet','hello');
                    CREATE TABLE settings(key TEXT PRIMARY KEY,value TEXT NOT NULL);
                    INSERT INTO settings(key,value) VALUES('app_config','{"vocabulary":{"active_profile":"Sales"}}');
                    """;
                await command.ExecuteNonQueryAsync();
            }
            var paths = new AppPaths(Path.Combine(root, "native"));
            var transfer = new NativeDataTransfer(paths);
            await using var plan = await transfer.PrepareLegacyImportAsync(sourcePath, new LegacyPreferencesImportOptions
            {
                Categories = DataTransferCategories.Vocabulary | DataTransferCategories.Snippets,
                Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile }
            });
            var decisions = new LegacyPreferencesImportDecisions(
                [new(LegacyPreferenceId.ActiveVocabularyProfile, true)], true,
                DataTransferCategories.Snippets);
            var result = await transfer.CommitPreparedLegacyImportAsync(plan, decisions);
            Assert.Equal(LegacyPreferencesCommitStatus.Committed, result.Outcome);
            Assert.Equal(0, result.ImportedVocabulary);
            Assert.Equal(1, result.ImportedSnippets);
            var native = new NativeStore(paths);
            Assert.Empty(await native.ListVocabularyAsync());
            Assert.Single(await native.ListSnippetsAsync());
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task ExplicitFinalContentCategoryNotPreparedIsRejectedBeforeMutation()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var sourcePath = Path.Combine(root, "legacy.db"); await CreateMinimalLegacyDatabase(sourcePath, "Sales");
            var paths = new AppPaths(Path.Combine(root, "native"));
            var transfer = new NativeDataTransfer(paths);
            await using var plan = await transfer.PrepareLegacyImportAsync(sourcePath, new LegacyPreferencesImportOptions
            {
                Categories = DataTransferCategories.Vocabulary,
                Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile }
            });
            var result = await transfer.CommitPreparedLegacyImportAsync(plan,
                new LegacyPreferencesImportDecisions(
                    [new(LegacyPreferenceId.ActiveVocabularyProfile, true)], true,
                    DataTransferCategories.History));
            Assert.Equal(LegacyPreferencesCommitStatus.NotCommitted, result.Outcome);
            Assert.Contains(result.Issues, issue => issue.Status == LegacyPreferenceStatus.Invalid);
            Assert.Equal(0L, await CountImportMapsAsync(paths));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task PreparedStateIsImmutableAfterCallerSelectionAndDecisionMutation()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var sourcePath = Path.Combine(root, "legacy.db");
            await CreateMinimalLegacyDatabase(sourcePath, "Sales");
            var selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile };
            var paths = new AppPaths(Path.Combine(root, "native"));
            var transfer = new NativeDataTransfer(paths);
            var preparing = transfer.PrepareLegacyImportAsync(sourcePath, new LegacyPreferencesImportOptions { Selected = selected });
            selected.Clear();
            selected.Add(LegacyPreferenceId.RecordingShortcut);
            await using var plan = await preparing;
            Assert.Contains(LegacyPreferenceId.ActiveVocabularyProfile, plan.Selected);
            Assert.DoesNotContain(LegacyPreferenceId.RecordingShortcut, plan.Selected);
            if (plan.Selected is ICollection<LegacyPreferenceId> selectedCollection)
            {
                Assert.True(selectedCollection.IsReadOnly);
                Assert.Throws<NotSupportedException>(() => selectedCollection.Add(LegacyPreferenceId.RecordingShortcut));
            }
            if (plan.Destination is IDictionary<LegacyPreferenceId, string?> destinationDictionary)
            {
                Assert.True(destinationDictionary.IsReadOnly);
                Assert.Throws<NotSupportedException>(() => destinationDictionary.Add(LegacyPreferenceId.RecordingShortcut, null));
            }
            if (plan.RawDestination is IDictionary<string, string?> rawDestinationDictionary)
            {
                Assert.True(rawDestinationDictionary.IsReadOnly);
                Assert.Throws<NotSupportedException>(() => rawDestinationDictionary.Add("unexpected", null));
            }
            if (plan.Values is IDictionary<LegacyPreferenceId, string> valuesDictionary)
            {
                Assert.True(valuesDictionary.IsReadOnly);
                Assert.Throws<NotSupportedException>(() => valuesDictionary.Add(LegacyPreferenceId.RecordingShortcut, "Ctrl+R"));
            }

            var decisionList = new List<LegacyPreferenceDecision> { new(LegacyPreferenceId.ActiveVocabularyProfile, true) };
            var decisions = new LegacyPreferencesImportDecisions(decisionList);
            decisionList.Clear();
            decisionList.Add(new(LegacyPreferenceId.RecordingShortcut, true));
            Assert.True(decisions.ShouldImport(LegacyPreferenceId.ActiveVocabularyProfile));
            Assert.False(decisions.ShouldImport(LegacyPreferenceId.RecordingShortcut));
            if (decisions.Decisions is IDictionary<LegacyPreferenceId, LegacyPreferenceDecision> decisionDictionary)
            {
                Assert.True(decisionDictionary.IsReadOnly);
                Assert.Throws<NotSupportedException>(() => decisionDictionary.Add(LegacyPreferenceId.RecordingShortcut, new(LegacyPreferenceId.RecordingShortcut, true)));
            }
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Theory]
    [InlineData("{\"dictation\":{\"privacy_mode\":true},\"vocabulary\":{\"active_profile\":\"Sales\"}}")]
    [InlineData("{\"storage\":{\"save_transcripts\":false},\"vocabulary\":{\"active_profile\":\"Sales\"}}")]
    public async Task SourcePrivacyFactsCannotBeSuppressedByCallerOption(string config)
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var sourcePath = Path.Combine(root, "legacy.db");
            await CreateMinimalLegacyDatabase(sourcePath, "Sales");
            await SetLegacyAppConfigAndHistoryAsync(sourcePath, config);
            var paths = new AppPaths(Path.Combine(root, "native"));
            var transfer = new NativeDataTransfer(paths);
            await using var plan = await transfer.PrepareLegacyImportAsync(sourcePath, new LegacyPreferencesImportOptions
            {
                Categories = DataTransferCategories.History,
                Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile },
                RequireHistoryPrivacyAcknowledgement = false
            });
            Assert.True(plan.Parsed.RequiresHistoryPrivacyAcknowledgement);
            var rejected = await transfer.CommitPreparedLegacyImportAsync(plan, new LegacyPreferencesImportDecisions([
                new(LegacyPreferenceId.ActiveVocabularyProfile, true)]));
            Assert.False(rejected.Committed);
            Assert.Contains(rejected.Issues, issue => issue.Reason.Contains("privacy acknowledgement", StringComparison.Ordinal));
            Assert.Empty(await new NativeStore(paths).ListTranscriptsAsync());
            Assert.Equal(0L, await CountImportMapsAsync(paths));

            var accepted = await transfer.CommitPreparedLegacyImportAsync(plan, new LegacyPreferencesImportDecisions([
                new(LegacyPreferenceId.ActiveVocabularyProfile, true)], historyPrivacyAcknowledged: true));
            Assert.Equal(LegacyPreferencesCommitStatus.Committed, accepted.Outcome);
            Assert.Single(await new NativeStore(paths).ListTranscriptsAsync());
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task HistoryImportRequiresAcknowledgementWhenAppConfigWasNotInspected()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var sourcePath = Path.Combine(root, "legacy.db");
            await CreateMinimalLegacyDatabase(sourcePath, "Sales");
            await SetLegacyAppConfigAndHistoryAsync(sourcePath, "{\"secrets\":{\"sentinel\":\"PRIVATE\"}}");
            var paths = new AppPaths(Path.Combine(root, "native"));
            var transfer = new NativeDataTransfer(paths);
            await using var plan = await transfer.PrepareLegacyImportAsync(sourcePath, new LegacyPreferencesImportOptions
            {
                Categories = DataTransferCategories.History,
                Selected = new HashSet<LegacyPreferenceId>()
            });
            Assert.All(plan.Parsed.Unsupported, item => Assert.Equal(LegacyUnsupportedInspectionStatus.NotInspected, item.Status));
            var result = await transfer.CommitPreparedLegacyImportAsync(plan, new LegacyPreferencesImportDecisions([]));
            Assert.False(result.Committed);
            Assert.Contains(result.Issues, issue => issue.Reason.Contains("privacy acknowledgement", StringComparison.Ordinal));
            Assert.Empty(await new NativeStore(paths).ListTranscriptsAsync());
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task PreparedImportIsOwnerBoundAndCannotReplayAfterCommitAttempt()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var sourcePath = Path.Combine(root, "legacy.db");
            await CreateMinimalLegacyDatabase(sourcePath, "Sales");
            var first = new NativeDataTransfer(new AppPaths(Path.Combine(root, "native-a")));
            await using var plan = await first.PrepareLegacyImportAsync(sourcePath, new LegacyPreferencesImportOptions
            {
                Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile }
            });
            var foreign = new NativeDataTransfer(new AppPaths(Path.Combine(root, "native-b")));

            var ownerResult = await first.CommitPreparedLegacyImportAsync(plan, new LegacyPreferencesImportDecisions([
                new(LegacyPreferenceId.ActiveVocabularyProfile, true)]));
            Assert.True(ownerResult.Committed);

            var replayResult = await first.CommitPreparedLegacyImportAsync(plan, new LegacyPreferencesImportDecisions([
                new(LegacyPreferenceId.ActiveVocabularyProfile, true)]));
            Assert.False(replayResult.Committed);
            Assert.Contains(replayResult.Issues, issue => issue.Status == LegacyPreferenceStatus.AlreadyImported);

            var foreignResult = await foreign.CommitPreparedLegacyImportAsync(plan, new LegacyPreferencesImportDecisions([
                new(LegacyPreferenceId.ActiveVocabularyProfile, true)]));

            Assert.False(foreignResult.Committed);
            Assert.Contains(foreignResult.Issues, issue => issue.Status == LegacyPreferenceStatus.Invalid);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task RealCommitThenExceptionUsesMarkerReadbackAndPreservesImportSummary()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var sourcePath = Path.Combine(root, "legacy.db");
            await CreateMinimalLegacyDatabase(sourcePath, "Sales");
            var paths = new AppPaths(Path.Combine(root, "native"));
            var transfer = new NativeDataTransfer(paths, new LegacyImportTestHooks(
                CommitAsync: async (transaction, _) =>
                {
                    await transaction.CommitAsync();
                    throw new IOException("acknowledgement lost");
                }));
            await using var plan = await transfer.PrepareLegacyImportAsync(sourcePath, new LegacyPreferencesImportOptions
            {
                Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile }
            });
            var result = await transfer.CommitPreparedLegacyImportAsync(plan, new LegacyPreferencesImportDecisions([
                new(LegacyPreferenceId.ActiveVocabularyProfile, true)]));

            Assert.Equal(LegacyPreferencesCommitStatus.Committed, result.Outcome);
            Assert.True(result.Committed);
            Assert.Contains(LegacyPreferenceId.ActiveVocabularyProfile, result.Imported);
            Assert.False(string.IsNullOrWhiteSpace(result.NativeBackupFileName));
            Assert.Equal("Sales", await new NativeStore(paths).GetSettingAsync(VocabularyEditorState.ActiveProfileSettingKey));
            await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = paths.Database }.ToString());
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT count(*) FROM data_import_map WHERE source_table='settings' AND legacy_id='app_config:vocabulary.active_profile'";
            Assert.Equal(1L, (long)(await command.ExecuteScalarAsync())!);
            command.CommandText = "SELECT count(*) FROM metadata WHERE key=$key";
            command.Parameters.AddWithValue("$key", plan.OperationMarkerKey);
            Assert.Equal(1L, (long)(await command.ExecuteScalarAsync())!);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task RealRollbackThenExceptionReportsNotCommittedAndLeavesNoPartialWrites()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var sourcePath = Path.Combine(root, "legacy.db");
            await CreateMinimalLegacyDatabase(sourcePath, "Sales");
            var paths = new AppPaths(Path.Combine(root, "native"));
            var transfer = new NativeDataTransfer(paths, new LegacyImportTestHooks(
                CommitAsync: async (transaction, _) =>
                {
                    await transaction.RollbackAsync();
                    throw new IOException("rollback acknowledgement lost");
                }, CommitFailureSettlesRollback: true));
            await using var plan = await transfer.PrepareLegacyImportAsync(sourcePath, new LegacyPreferencesImportOptions
            {
                Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile }
            });
            var result = await transfer.CommitPreparedLegacyImportAsync(plan, new LegacyPreferencesImportDecisions([
                new(LegacyPreferenceId.ActiveVocabularyProfile, true)]));

            Assert.Equal(LegacyPreferencesCommitStatus.NotCommitted, result.Outcome);
            Assert.False(result.Committed);
            Assert.Empty(result.Imported);
            Assert.False(string.IsNullOrWhiteSpace(result.NativeBackupFileName));
            Assert.Null(await new NativeStore(paths).GetSettingAsync(VocabularyEditorState.ActiveProfileSettingKey));
            await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = paths.Database }.ToString());
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT count(*) FROM data_import_map WHERE source_table='settings'";
            Assert.Equal(0L, (long)(await command.ExecuteScalarAsync())!);
            command.CommandText = "SELECT count(*) FROM metadata WHERE key=$key";
            command.Parameters.AddWithValue("$key", plan.OperationMarkerKey);
            Assert.Equal(0L, (long)(await command.ExecuteScalarAsync())!);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task CommitThenExceptionWithUnavailableReadbackIsUncertainAndPlanCannotReplay()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var sourcePath = Path.Combine(root, "legacy.db");
            await CreateMinimalLegacyDatabase(sourcePath, "Sales");
            var paths = new AppPaths(Path.Combine(root, "native"));
            var transfer = new NativeDataTransfer(paths, new LegacyImportTestHooks(
                CommitAsync: async (transaction, _) =>
                {
                    await transaction.CommitAsync();
                    throw new IOException("acknowledgement lost");
                }, ReadbackFaultAsync: () => throw new IOException("readback unavailable")));
            await using var plan = await transfer.PrepareLegacyImportAsync(sourcePath, new LegacyPreferencesImportOptions
            {
                Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile }
            });
            var result = await transfer.CommitPreparedLegacyImportAsync(plan, new LegacyPreferencesImportDecisions([
                new(LegacyPreferenceId.ActiveVocabularyProfile, true)]));

            Assert.Equal(LegacyPreferencesCommitStatus.OutcomeUncertain, result.Outcome);
            Assert.False(result.Committed);
            Assert.Empty(result.Imported);
            Assert.NotNull(result.OutcomeReceipt);
            var unresolved = await transfer.ResolveLegacyImportOutcomeAsync(result.OutcomeReceipt);
            Assert.Equal(LegacyImportOutcomeResolutionStatus.OutcomeUncertain, unresolved.Status);
            Assert.Contains(LegacyPreferenceId.ActiveVocabularyProfile, unresolved.AffectedPreferences);
            Assert.Equal("Sales", await new NativeStore(paths).GetSettingAsync(VocabularyEditorState.ActiveProfileSettingKey));
            var replay = await transfer.CommitPreparedLegacyImportAsync(plan, new LegacyPreferencesImportDecisions([
                new(LegacyPreferenceId.ActiveVocabularyProfile, true)]));
            Assert.Equal(LegacyPreferencesCommitStatus.NotCommitted, replay.Outcome);
            Assert.Contains(replay.Issues, issue => issue.Status == LegacyPreferenceStatus.AlreadyImported);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task CommitThenExceptionReadbackRecoversFoundWithExactAffectedIdsAndCategories()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var readbackUnavailable = true;
        try
        {
            var sourcePath = Path.Combine(root, "legacy.db");
            await CreateMinimalLegacyDatabase(sourcePath, "Sales");
            await AddLegacyVocabularyAndLicenseAsync(sourcePath, CreateSyntheticLicenseCode(new string('a', 64)));
            var paths = new AppPaths(Path.Combine(root, "native"));
            var transfer = new NativeDataTransfer(paths, new LegacyImportTestHooks(
                CommitAsync: async (transaction, _) =>
                {
                    await transaction.CommitAsync();
                    throw new IOException("synthetic commit acknowledgement lost");
                },
                ReadbackFaultAsync: () => readbackUnavailable
                    ? Task.FromException(new IOException("synthetic readback unavailable"))
                    : Task.CompletedTask));
            await using var plan = await transfer.PrepareLegacyImportAsync(sourcePath, new LegacyPreferencesImportOptions
            {
                Categories = DataTransferCategories.Vocabulary,
                Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile }
            });

            var result = await transfer.CommitPreparedLegacyImportAsync(plan, new LegacyPreferencesImportDecisions([
                new(LegacyPreferenceId.ActiveVocabularyProfile, true)]));

            Assert.Equal(LegacyPreferencesCommitStatus.OutcomeUncertain, result.Outcome);
            Assert.NotNull(result.OutcomeReceipt);
            Assert.Contains(LegacyPreferenceId.ActiveVocabularyProfile, result.OutcomeReceipt!.AffectedPreferenceIds);
            Assert.Equal(DataTransferCategories.Vocabulary, result.OutcomeReceipt.AffectedContentCategories);

            readbackUnavailable = false;
            var resolved = await transfer.ResolveLegacyImportOutcomeAsync(result.OutcomeReceipt);
            Assert.Equal(LegacyImportOutcomeResolutionStatus.Committed, resolved.Status);
            Assert.Equal([LegacyPreferenceId.ActiveVocabularyProfile], resolved.AffectedPreferences);
            Assert.Equal(DataTransferCategories.Vocabulary, resolved.ContentCategories);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task UncertainReceiptUsesExplicitFinalContentSubset()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var sourcePath = Path.Combine(root, "legacy.db");
            await CreateMinimalLegacyDatabase(sourcePath, "Sales");
            await AddLegacyVocabularyAndLicenseAsync(sourcePath, CreateSyntheticLicenseCode(new string('b', 64)));
            await using (var source = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = sourcePath }.ToString()))
            {
                await source.OpenAsync();
                await using var command = source.CreateCommand();
                command.CommandText = "INSERT INTO snippets(id,name,content) VALUES(4,'welcome','hello');";
                await command.ExecuteNonQueryAsync();
            }
            var paths = new AppPaths(Path.Combine(root, "native"));
            var transfer = new NativeDataTransfer(paths, new LegacyImportTestHooks(
                CommitAsync: async (transaction, _) =>
                {
                    await transaction.CommitAsync();
                    throw new IOException("synthetic commit acknowledgement lost");
                },
                ReadbackFaultAsync: () => Task.FromException(new IOException("synthetic readback unavailable"))));
            await using var plan = await transfer.PrepareLegacyImportAsync(sourcePath, new LegacyPreferencesImportOptions
            {
                Categories = DataTransferCategories.Vocabulary | DataTransferCategories.Snippets,
                Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile }
            });

            var result = await transfer.CommitPreparedLegacyImportAsync(plan,
                new LegacyPreferencesImportDecisions(
                    [new(LegacyPreferenceId.ActiveVocabularyProfile, true)],
                    finalContentCategories: DataTransferCategories.Snippets));

            Assert.Equal(LegacyPreferencesCommitStatus.OutcomeUncertain, result.Outcome);
            Assert.NotNull(result.OutcomeReceipt);
            Assert.Equal(DataTransferCategories.Snippets, result.OutcomeReceipt!.AffectedContentCategories);
            Assert.Equal(0, result.ImportedVocabulary);
            // Counts are intentionally withheld while the durable marker is
            // unresolved; the receipt is the authoritative affected fact.
            Assert.Equal(0, result.ImportedSnippets);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task UncertainMixedContentReceiptExcludesPreparedButUncheckedSavedLicense()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var sourcePath = Path.Combine(root, "legacy.db");
            await CreateMinimalLegacyDatabase(sourcePath, "Sales");
            await AddLegacyVocabularyAndLicenseAsync(sourcePath, CreateSyntheticLicenseCode(new string('a', 64)));
            var paths = new AppPaths(Path.Combine(root, "native"));
            var native = new NativeStore(paths);
            var licenseStore = new NativeLicenseStore(
                new NativeStoreLicensePersistence(native),
                new OfflineLicenseVerifier(new AlwaysValidSignatureVerifier()),
                new PassthroughLicenseProtector(),
                new FixedFingerprintAcquisition(new string('a', 64)));
            var transfer = new NativeDataTransfer(paths, new LegacyImportTestHooks(
                CommitAsync: async (transaction, _) =>
                {
                    await transaction.CommitAsync();
                    throw new IOException("synthetic commit acknowledgement lost");
                },
                ReadbackFaultAsync: () => throw new IOException("synthetic readback unavailable")));
            await using var plan = await transfer.PrepareLegacyImportAsync(sourcePath, new LegacyPreferencesImportOptions
            {
                Categories = DataTransferCategories.Vocabulary,
                Selected = new HashSet<LegacyPreferenceId>
                {
                    LegacyPreferenceId.ActiveVocabularyProfile,
                    LegacyPreferenceId.SavedLicense
                },
                LicenseStore = licenseStore
            });
            Assert.NotNull(plan.LicensePreparation);

            var result = await transfer.CommitPreparedLegacyImportAsync(plan, new LegacyPreferencesImportDecisions([
                new(LegacyPreferenceId.ActiveVocabularyProfile, true)
            ]));

            Assert.Equal(LegacyPreferencesCommitStatus.OutcomeUncertain, result.Outcome);
            Assert.NotNull(result.OutcomeReceipt);
            Assert.Equal([LegacyPreferenceId.ActiveVocabularyProfile], result.OutcomeReceipt!.AffectedPreferenceIds);
            Assert.DoesNotContain(LegacyPreferenceId.SavedLicense, result.OutcomeReceipt.AffectedPreferenceIds);
            Assert.Equal(DataTransferCategories.Vocabulary, result.OutcomeReceipt.AffectedContentCategories);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task RollbackThenExceptionReadbackRecoversSettledAbsentAsNotCommitted()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var readbackUnavailable = true;
        try
        {
            var sourcePath = Path.Combine(root, "legacy.db");
            await CreateMinimalLegacyDatabase(sourcePath, "Sales");
            var paths = new AppPaths(Path.Combine(root, "native"));
            var transfer = new NativeDataTransfer(paths, new LegacyImportTestHooks(
                CommitAsync: async (transaction, _) =>
                {
                    await transaction.RollbackAsync();
                    throw new IOException("synthetic rollback acknowledgement lost");
                },
                ReadbackFaultAsync: () => readbackUnavailable
                    ? Task.FromException(new IOException("synthetic readback unavailable"))
                    : Task.CompletedTask,
                CommitFailureSettlesRollback: true));
            await using var plan = await transfer.PrepareLegacyImportAsync(sourcePath, new LegacyPreferencesImportOptions
            {
                Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile }
            });

            var result = await transfer.CommitPreparedLegacyImportAsync(plan, new LegacyPreferencesImportDecisions([
                new(LegacyPreferenceId.ActiveVocabularyProfile, true)]));

            Assert.Equal(LegacyPreferencesCommitStatus.OutcomeUncertain, result.Outcome);
            Assert.NotNull(result.OutcomeReceipt);
            readbackUnavailable = false;
            var resolved = await transfer.ResolveLegacyImportOutcomeAsync(result.OutcomeReceipt);
            Assert.Equal(LegacyImportOutcomeResolutionStatus.NotCommitted, resolved.Status);
            Assert.Contains(LegacyPreferenceId.ActiveVocabularyProfile, resolved.AffectedPreferences);
            Assert.Equal(DataTransferCategories.None, resolved.ContentCategories);
            Assert.Null(await new NativeStore(paths).GetSettingAsync(VocabularyEditorState.ActiveProfileSettingKey));
            Assert.Equal(0, await CountImportMapsAsync(paths));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task OutcomeReceiptPresentedToAnotherOwnerIsRejectedWithoutResolutionData()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var sourcePath = Path.Combine(root, "legacy.db");
            await CreateMinimalLegacyDatabase(sourcePath, "Sales");
            var paths = new AppPaths(Path.Combine(root, "native"));
            var readbackUnavailable = true;
            var owner = new NativeDataTransfer(paths, new LegacyImportTestHooks(
                CommitAsync: async (transaction, _) =>
                {
                    await transaction.CommitAsync();
                    throw new IOException("synthetic commit acknowledgement lost");
                },
                ReadbackFaultAsync: () => readbackUnavailable
                    ? Task.FromException(new IOException("synthetic readback unavailable"))
                    : Task.CompletedTask));
            await using var plan = await owner.PrepareLegacyImportAsync(sourcePath, new LegacyPreferencesImportOptions
            {
                Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile }
            });
            var result = await owner.CommitPreparedLegacyImportAsync(plan, new LegacyPreferencesImportDecisions([
                new(LegacyPreferenceId.ActiveVocabularyProfile, true)]));
            Assert.NotNull(result.OutcomeReceipt);

            var foreign = new NativeDataTransfer(paths);
            var resolved = await foreign.ResolveLegacyImportOutcomeAsync(result.OutcomeReceipt);
            Assert.Equal(LegacyImportOutcomeResolutionStatus.OutcomeUncertain, resolved.Status);
            Assert.Empty(resolved.AffectedPreferences);
            Assert.Equal(DataTransferCategories.None, resolved.ContentCategories);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task ReplacedDestinationKeepsOutcomeUncertainAndAffectedReceiptData()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var sourcePath = Path.Combine(root, "legacy.db");
            await CreateMinimalLegacyDatabase(sourcePath, "Sales");
            var paths = new AppPaths(Path.Combine(root, "native"));
            var transfer = new NativeDataTransfer(paths, new LegacyImportTestHooks(
                CommitAsync: async (transaction, _) =>
                {
                    await transaction.CommitAsync();
                    throw new IOException("synthetic commit acknowledgement lost");
                },
                ReadbackFaultAsync: () => Task.FromException(new IOException("synthetic readback unavailable"))));
            await using var plan = await transfer.PrepareLegacyImportAsync(sourcePath, new LegacyPreferencesImportOptions
            {
                Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile }
            });
            var result = await transfer.CommitPreparedLegacyImportAsync(plan, new LegacyPreferencesImportDecisions([
                new(LegacyPreferenceId.ActiveVocabularyProfile, true)]));
            Assert.NotNull(result.OutcomeReceipt);

            await plan.DisposeAsync();
            SqliteConnection.ClearAllPools();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            var displaced = paths.Database + ".displaced";
            File.Move(paths.Database, displaced);
            File.Copy(displaced, paths.Database);
            var resolved = await transfer.ResolveLegacyImportOutcomeAsync(result.OutcomeReceipt);
            Assert.Equal(LegacyImportOutcomeResolutionStatus.OutcomeUncertain, resolved.Status);
            Assert.Contains(LegacyPreferenceId.ActiveVocabularyProfile, resolved.AffectedPreferences);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task RepeatedReadOnlyResolutionNeverReplaysCommitOrChangesDurableMaps()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var readbackUnavailable = true;
        var commitCalls = 0;
        try
        {
            var sourcePath = Path.Combine(root, "legacy.db");
            await CreateMinimalLegacyDatabase(sourcePath, "Sales");
            var paths = new AppPaths(Path.Combine(root, "native"));
            var transfer = new NativeDataTransfer(paths, new LegacyImportTestHooks(
                CommitAsync: async (transaction, _) =>
                {
                    commitCalls++;
                    await transaction.CommitAsync();
                    throw new IOException("synthetic commit acknowledgement lost");
                },
                ReadbackFaultAsync: () => readbackUnavailable
                    ? Task.FromException(new IOException("synthetic readback unavailable"))
                    : Task.CompletedTask));
            await using var plan = await transfer.PrepareLegacyImportAsync(sourcePath, new LegacyPreferencesImportOptions
            {
                Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile }
            });
            var result = await transfer.CommitPreparedLegacyImportAsync(plan, new LegacyPreferencesImportDecisions([
                new(LegacyPreferenceId.ActiveVocabularyProfile, true)]));
            Assert.NotNull(result.OutcomeReceipt);

            var beforeValue = await new NativeStore(paths).GetSettingAsync(VocabularyEditorState.ActiveProfileSettingKey);
            var beforeMaps = await CountImportMapsAsync(paths);
            readbackUnavailable = false;
            var first = await transfer.ResolveLegacyImportOutcomeAsync(result.OutcomeReceipt);
            var second = await transfer.ResolveLegacyImportOutcomeAsync(result.OutcomeReceipt);
            Assert.Equal(LegacyImportOutcomeResolutionStatus.Committed, first.Status);
            Assert.Equal(first.Status, second.Status);
            Assert.Equal(first.AffectedPreferences, second.AffectedPreferences);
            Assert.Equal(first.ContentCategories, second.ContentCategories);
            Assert.Equal(1, commitCalls);
            Assert.Equal(beforeValue, await new NativeStore(paths).GetSettingAsync(VocabularyEditorState.ActiveProfileSettingKey));
            Assert.Equal(beforeMaps, await CountImportMapsAsync(paths));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task MixedImportHoldsLicenseGateUntilRealSqliteCommitSettles()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        TaskCompletionSource? release = null;
        try
        {
            var sourcePath = Path.Combine(root, "legacy.db");
            await CreateMinimalLegacyDatabase(sourcePath, "Sales");
            var code = CreateSyntheticLicenseCode(new string('a', 64));
            await AddLegacyVocabularyAndLicenseAsync(sourcePath, code);
            var paths = new AppPaths(Path.Combine(root, "native"));
            var native = new NativeStore(paths);
            var licenseStore = new NativeLicenseStore(
                new NativeStoreLicensePersistence(native),
                new OfflineLicenseVerifier(new AlwaysValidSignatureVerifier()),
                new PassthroughLicenseProtector(),
                new FixedFingerprintAcquisition(new string('a', 64)));
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var transfer = new NativeDataTransfer(paths, new LegacyImportTestHooks(
                CommitAsync: async (transaction, _) =>
                {
                    entered.SetResult();
                    await release.Task;
                    await transaction.CommitAsync();
                }));
            await using var plan = await transfer.PrepareLegacyImportAsync(sourcePath, new LegacyPreferencesImportOptions
            {
                Categories = DataTransferCategories.Vocabulary,
                Selected = new HashSet<LegacyPreferenceId>
                {
                    LegacyPreferenceId.ActiveVocabularyProfile,
                    LegacyPreferenceId.SavedLicense
                },
                LicenseStore = licenseStore
            });
            Assert.True(plan.LicensePreparation is not null, string.Join("; ", plan.Issues.Select(issue => $"{issue.Id}:{issue.Status}:{issue.Reason}")));

            var mixed = transfer.CommitPreparedLegacyImportAsync(plan, new LegacyPreferencesImportDecisions([
                new(LegacyPreferenceId.ActiveVocabularyProfile, true),
                new(LegacyPreferenceId.SavedLicense, true)]));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var queuedNormalStore = licenseStore.StoreAsync(code, DateOnly.FromDateTime(DateTime.Now), CancellationToken.None);
            await Task.Yield();
            Assert.False(queuedNormalStore.IsCompleted);
            Assert.Null(await native.GetSettingAsync(NativeLicenseStore.SettingKey));

            release.SetResult();
            var result = await mixed;
            var normalStore = await queuedNormalStore;
            Assert.Equal(LegacyPreferencesCommitStatus.Committed, result.Outcome);
            Assert.True(result.Committed);
            Assert.Contains(LegacyPreferenceId.ActiveVocabularyProfile, result.Imported);
            Assert.Contains(LegacyPreferenceId.SavedLicense, result.Imported);
            Assert.Equal(NativeLicenseStoreStatus.Stored, normalStore.Status);
            Assert.Equal("Sales", await native.GetSettingAsync(VocabularyEditorState.ActiveProfileSettingKey));
            Assert.NotNull(await native.GetSettingAsync(NativeLicenseStore.SettingKey));
            Assert.Single(await native.ListVocabularyAsync());
            await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = paths.Database }.ToString());
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT count(*) FROM data_import_map WHERE source_table='settings'";
            Assert.Equal(2L, (long)(await command.ExecuteScalarAsync())!);
            command.CommandText = "SELECT count(*) FROM data_import_map WHERE source_table='vocabulary'";
            Assert.Equal(1L, (long)(await command.ExecuteScalarAsync())!);
        }
        finally { try { release?.TrySetResult(); } catch { } try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task MixedImportHoldsNormalStoreBehindUnresolvedReadback()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        TaskCompletionSource? entered = null; TaskCompletionSource? release = null;
        try
        {
            var sourcePath = Path.Combine(root, "legacy.db"); await CreateMinimalLegacyDatabase(sourcePath, "Sales");
            var code = CreateSyntheticLicenseCode(new string('b', 64)); await AddLegacyVocabularyAndLicenseAsync(sourcePath, code);
            var paths = new AppPaths(Path.Combine(root, "native")); var native = new NativeStore(paths);
            var licenseStore = new NativeLicenseStore(new NativeStoreLicensePersistence(native), new OfflineLicenseVerifier(new AlwaysValidSignatureVerifier()),
                new PassthroughLicenseProtector(), new FixedFingerprintAcquisition(new string('b', 64)));
            entered = new(TaskCreationOptions.RunContinuationsAsynchronously); release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var transfer = new NativeDataTransfer(paths, new LegacyImportTestHooks(
                CommitAsync: async (transaction, _) => { await transaction.CommitAsync(); throw new IOException("synthetic commit acknowledgement lost"); },
                ReadbackFaultAsync: async () => { entered.SetResult(); await release.Task; throw new IOException("synthetic readback unavailable"); }));
            await using var plan = await transfer.PrepareLegacyImportAsync(sourcePath, new LegacyPreferencesImportOptions
            {
                Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.SavedLicense }, LicenseStore = licenseStore
            });
            var mixed = transfer.CommitPreparedLegacyImportAsync(plan, new LegacyPreferencesImportDecisions([
                new(LegacyPreferenceId.SavedLicense, true)]));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var queuedStore = licenseStore.StoreAsync(code, DateOnly.FromDateTime(DateTime.Now), CancellationToken.None);
            await Task.Yield(); Assert.False(queuedStore.IsCompleted);
            release.SetResult();
            var result = await mixed; var stored = await queuedStore;
            Assert.Equal(LegacyPreferencesCommitStatus.OutcomeUncertain, result.Outcome);
            Assert.Equal(NativeLicenseStoreStatus.Stored, stored.Status);
            Assert.False(result.Committed);
        }
        finally { try { release?.TrySetResult(); } catch { } try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task CommittedSettingsUseExactLegacySourceFieldPathMapIds()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var sourcePath = Path.Combine(root, "legacy.db");
            await CreateMinimalLegacyDatabase(sourcePath, "Sales");
            var paths = new AppPaths(Path.Combine(root, "native"));
            var transfer = new NativeDataTransfer(paths);
            await using var plan = await transfer.PrepareLegacyImportAsync(sourcePath, new LegacyPreferencesImportOptions
            {
                Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile }
            });
            var result = await transfer.CommitPreparedLegacyImportAsync(plan, new LegacyPreferencesImportDecisions([
                new(LegacyPreferenceId.ActiveVocabularyProfile, true)]));
            Assert.True(result.Committed);

            await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = paths.Database }.ToString());
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT legacy_id FROM data_import_map WHERE source_table='settings'";
            Assert.Equal("app_config:vocabulary.active_profile", (string?)await command.ExecuteScalarAsync());
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task SelectedSavedLicenseMapConflictRejectsWholeBatchWithoutOtherWrites()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var sourcePath = Path.Combine(root, "legacy.db");
            await CreateMinimalLegacyDatabase(sourcePath, "MappedLicense");
            var code = CreateSyntheticLicenseCode(new string('c', 64)); await AddLegacyVocabularyAndLicenseAsync(sourcePath, code);
            var paths = new AppPaths(Path.Combine(root, "native")); var native = new NativeStore(paths);
            var licenseStore = new NativeLicenseStore(new NativeStoreLicensePersistence(native), new OfflineLicenseVerifier(new AlwaysValidSignatureVerifier()),
                new PassthroughLicenseProtector(), new FixedFingerprintAcquisition(new string('c', 64)));
            var transfer = new NativeDataTransfer(paths);
            await using var plan = await transfer.PrepareLegacyImportAsync(sourcePath, new LegacyPreferencesImportOptions
            {
                LicenseStore = licenseStore,
                Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile, LegacyPreferenceId.SavedLicense }
            });
            await using (var destination = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = paths.Database }.ToString()))
            {
                await destination.OpenAsync(); await using var command = destination.CreateCommand();
                command.CommandText = "INSERT INTO data_import_sources(source_id,first_import_utc,last_import_utc) VALUES($source,$now,$now); INSERT INTO data_import_map(source_id,source_table,legacy_id,native_id,imported_utc) VALUES($source,'settings','_license_key','existing-license',$now);";
                command.Parameters.AddWithValue("$source", plan.SourceId);
                command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O")); await command.ExecuteNonQueryAsync();
            }
            var result = await transfer.CommitPreparedLegacyImportAsync(plan, new LegacyPreferencesImportDecisions([
                new(LegacyPreferenceId.ActiveVocabularyProfile, true), new(LegacyPreferenceId.SavedLicense, true)]));
            Assert.Equal(LegacyPreferencesCommitStatus.NotCommitted, result.Outcome);
            Assert.Contains(result.Issues, issue => issue.Id == LegacyPreferenceId.SavedLicense && issue.Status == LegacyPreferenceStatus.AlreadyImported);
            Assert.Null(await native.GetSettingAsync(VocabularyEditorState.ActiveProfileSettingKey));
            Assert.Null(await native.GetSettingAsync(NativeLicenseStore.SettingKey));
            Assert.Equal(1L, await CountImportMapsAsync(paths));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task MultipleShortcutCandidatesCommitOnlyTheExplicitChoice()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var sourcePath = Path.Combine(root, "legacy.db");
            await CreateMinimalLegacyDatabase(sourcePath, "Sales", "Ctrl+R,Alt+R");
            var paths = new AppPaths(Path.Combine(root, "native"));
            var transfer = new NativeDataTransfer(paths);
            await using var plan = await transfer.PrepareLegacyImportAsync(sourcePath, new LegacyPreferencesImportOptions
            {
                Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.RecordingShortcut }
            });
            var result = await transfer.CommitPreparedLegacyImportAsync(plan, new LegacyPreferencesImportDecisions([
                new(LegacyPreferenceId.RecordingShortcut, true, SelectedShortcutSource: "Alt+R") ]));
            Assert.True(result.Committed);
            Assert.Contains(LegacyPreferenceId.RecordingShortcut, result.Imported);
            Assert.Equal("Alt+R", await new NativeStore(paths).GetSettingAsync(RecordingShortcutSettings.ChordKey));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task LicenseDateChangingAfterPreparationRejectsAtCommitAdmission()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var sourcePath = Path.Combine(root, "legacy.db"); var today = DateOnly.FromDateTime(DateTime.Now); await CreateMinimalLegacyDatabase(sourcePath, "Sales");
            var code = CreateSyntheticLicenseCode(new string('c', 64), today.AddDays(-1)); await AddLegacyVocabularyAndLicenseAsync(sourcePath, code);
            var paths = new AppPaths(Path.Combine(root, "native")); var native = new NativeStore(paths);
            var licenseStore = new NativeLicenseStore(new NativeStoreLicensePersistence(native), new OfflineLicenseVerifier(new AlwaysValidSignatureVerifier()), new PassthroughLicenseProtector(), new FixedFingerprintAcquisition(new string('c', 64)));
            var transfer = new NativeDataTransfer(paths);
            await using var plan = await transfer.PrepareLegacyImportAsync(sourcePath, new LegacyPreferencesImportOptions
            {
                LocalDate = today.AddDays(-1), Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.SavedLicense }, LicenseStore = licenseStore
            });
            var result = await transfer.CommitPreparedLegacyImportAsync(plan, new LegacyPreferencesImportDecisions([new(LegacyPreferenceId.SavedLicense, true)]));
            Assert.Equal(LegacyPreferencesCommitStatus.NotCommitted, result.Outcome);
            Assert.Contains(result.Issues, issue => issue.Id == LegacyPreferenceId.SavedLicense && issue.Status == LegacyPreferenceStatus.Unavailable);
            Assert.Null(await native.GetSettingAsync(NativeLicenseStore.SettingKey));
            Assert.Equal(0L, await CountImportMapsAsync(paths));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task DestinationLicenseEnvelopeDriftRejectsWholeBatchBeforeWrites()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var sourcePath = Path.Combine(root, "legacy.db"); await CreateMinimalLegacyDatabase(sourcePath, "Sales");
            var code = CreateSyntheticLicenseCode(new string('d', 64)); await AddLegacyVocabularyAndLicenseAsync(sourcePath, code);
            var paths = new AppPaths(Path.Combine(root, "native")); var native = new NativeStore(paths);
            var licenseStore = new NativeLicenseStore(new NativeStoreLicensePersistence(native), new OfflineLicenseVerifier(new AlwaysValidSignatureVerifier()), new PassthroughLicenseProtector(), new FixedFingerprintAcquisition(new string('d', 64)));
            var transfer = new NativeDataTransfer(paths);
            await using var plan = await transfer.PrepareLegacyImportAsync(sourcePath, new LegacyPreferencesImportOptions
            {
                Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.SavedLicense }, LicenseStore = licenseStore
            });
            await native.SetSettingAsync(NativeLicenseStore.SettingKey, "wd-license:1:synthetic-drift");
            var result = await transfer.CommitPreparedLegacyImportAsync(plan, new LegacyPreferencesImportDecisions([new(LegacyPreferenceId.SavedLicense, true)]));
            Assert.Equal(LegacyPreferencesCommitStatus.NotCommitted, result.Outcome);
            Assert.Contains(result.Issues, issue => issue.Id == LegacyPreferenceId.SavedLicense && issue.Status == LegacyPreferenceStatus.DestinationConflict);
            Assert.Empty(result.Imported);
            Assert.Equal(0L, await CountImportMapsAsync(paths));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task ExistingSelectedMapRejectsWholeBatchWithoutOtherSelectedWrites()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var sourcePath = Path.Combine(root, "legacy.db"); await CreateMinimalLegacyDatabase(sourcePath, "Sales");
            await SetLegacyAppConfigAndHistoryAsync(sourcePath, "{\"vocabulary\":{\"active_profile\":\"Sales\"},\"grammar\":{\"level\":\"medium\",\"custom_words\":[],\"enabled\":true}}");
            var paths = new AppPaths(Path.Combine(root, "native")); var transfer = new NativeDataTransfer(paths);
            await using var plan = await transfer.PrepareLegacyImportAsync(sourcePath, new LegacyPreferencesImportOptions
            {
                Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile, LegacyPreferenceId.GrammarLevel }
            });
            await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = paths.Database }.ToString()))
            {
                await connection.OpenAsync(); await using var command = connection.CreateCommand();
                command.CommandText = "INSERT INTO data_import_sources(source_id,first_import_utc,last_import_utc) VALUES($source,$now,$now); INSERT INTO data_import_map(source_id,source_table,legacy_id,native_id,imported_utc) VALUES($source,'settings','app_config:vocabulary.active_profile','already',$now)";
                command.Parameters.AddWithValue("$source", plan.SourceId); command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O")); await command.ExecuteNonQueryAsync();
            }
            var result = await transfer.CommitPreparedLegacyImportAsync(plan, new LegacyPreferencesImportDecisions([
                new(LegacyPreferenceId.ActiveVocabularyProfile, true), new(LegacyPreferenceId.GrammarLevel, true)]));
            Assert.Equal(LegacyPreferencesCommitStatus.NotCommitted, result.Outcome);
            Assert.Contains(result.Issues, issue => issue.Status == LegacyPreferenceStatus.AlreadyImported);
            Assert.Null(await new NativeStore(paths).GetSettingAsync(GrammarSettingsCodec.LevelKey));
            Assert.Equal(1L, await CountImportMapsAsync(paths));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task VadAutoStopDriftAfterPreviewRejectsBeforeWrites()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var sourcePath = Path.Combine(root, "legacy.db"); await CreateMinimalLegacyDatabase(sourcePath, "Sales");
            await SetLegacyAppConfigAndHistoryAsync(sourcePath, "{\"vad\":{\"enabled\":true,\"silence_threshold_ms\":2200}}");
            var paths = new AppPaths(Path.Combine(root, "native")); var native = new NativeStore(paths); var transfer = new NativeDataTransfer(paths);
            await using var plan = await transfer.PrepareLegacyImportAsync(sourcePath, new LegacyPreferencesImportOptions
            {
                Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.VadEnabled }
            });
            await native.SetSettingAsync(RecorderVadSettings.AutoStopKey, "true");
            var result = await transfer.CommitPreparedLegacyImportAsync(plan, new LegacyPreferencesImportDecisions([new(LegacyPreferenceId.VadEnabled, true)]));
            Assert.Equal(LegacyPreferencesCommitStatus.NotCommitted, result.Outcome);
            Assert.Contains(result.Issues, issue => issue.Id == LegacyPreferenceId.VadEnabled && issue.Status == LegacyPreferenceStatus.PendingEditConflict);
            Assert.Null(await native.GetSettingAsync(RecorderVadSettings.EnabledKey));
            Assert.Equal(0L, await CountImportMapsAsync(paths));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task VadImportRetainsUnselectedNativeAutoStop()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var sourcePath = Path.Combine(root, "legacy.db"); await CreateMinimalLegacyDatabase(sourcePath, "Sales");
            await SetLegacyAppConfigAndHistoryAsync(sourcePath, "{\"vad\":{\"enabled\":true,\"silence_threshold_ms\":2200}}");
            var paths = new AppPaths(Path.Combine(root, "native")); var native = new NativeStore(paths); await native.InitializeAsync(); await native.SetSettingAsync(RecorderVadSettings.AutoStopKey, "true");
            var transfer = new NativeDataTransfer(paths);
            await using var plan = await transfer.PrepareLegacyImportAsync(sourcePath, new LegacyPreferencesImportOptions { Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.VadEnabled } });
            var result = await transfer.CommitPreparedLegacyImportAsync(plan, new LegacyPreferencesImportDecisions([new(LegacyPreferenceId.VadEnabled, true)]));
            Assert.Equal(LegacyPreferencesCommitStatus.Committed, result.Outcome);
            Assert.Equal("true", await native.GetSettingAsync(RecorderVadSettings.AutoStopKey));
            Assert.Equal("true", await native.GetSettingAsync(RecorderVadSettings.EnabledKey));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task SelectedMetadataShapeRejectsBlobBeforeRawProjection()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var sourcePath = Path.Combine(root, "legacy.db"); await CreateMinimalLegacyDatabase(sourcePath, "Sales");
            await using (var source = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = sourcePath }.ToString()))
            {
                await source.OpenAsync(); await using var command = source.CreateCommand();
                command.CommandText = "UPDATE settings SET value=CAST(X'0102' AS BLOB) WHERE key='app_config'; INSERT INTO settings(key,value) VALUES('_license_key',CAST(X'0304' AS BLOB));";
                await command.ExecuteNonQueryAsync();
            }
            var paths = new AppPaths(Path.Combine(root, "native"));
            await Assert.ThrowsAsync<InvalidDataException>(() => new NativeDataTransfer(paths).PrepareLegacyImportAsync(sourcePath, new LegacyPreferencesImportOptions
            {
                Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile, LegacyPreferenceId.SavedLicense }
            }));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task SelectedMetadataAggregateRejectsBeforeRawProjection()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskLegacyPreferenceTests", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var sourcePath = Path.Combine(root, "legacy.db"); await CreateMinimalLegacyDatabase(sourcePath, "Sales");
            await AddLegacyVocabularyAndLicenseAsync(sourcePath, CreateSyntheticLicenseCode(new string('e', 64)));
            var paths = new AppPaths(Path.Combine(root, "native"));
            var transfer = new NativeDataTransfer(paths, new LegacyImportTestHooks(AggregateBytesOverride: 100));
            await Assert.ThrowsAsync<InvalidDataException>(() => transfer.PrepareLegacyImportAsync(sourcePath, new LegacyPreferencesImportOptions
            {
                Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile, LegacyPreferenceId.SavedLicense }
            }));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    private static async Task SetLegacyAppConfigAndHistoryAsync(string sourcePath, string config)
    {
        await using var source = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = sourcePath }.ToString());
        await source.OpenAsync();
        await using var command = source.CreateCommand();
        command.CommandText = "UPDATE settings SET value=$config WHERE key='app_config'; INSERT INTO records(id,type,content,content_preview,file_path,created_at,metadata) VALUES('history-1','transcript','hello','hello',NULL,'2026-09-10T12:00:00Z','{}');";
        command.Parameters.AddWithValue("$config", config);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> CountImportMapsAsync(AppPaths paths, string? sourceTable = null)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = paths.Database }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sourceTable is null
            ? "SELECT count(*) FROM data_import_map"
            : "SELECT count(*) FROM data_import_map WHERE source_table=$sourceTable";
        if (sourceTable is not null) command.Parameters.AddWithValue("$sourceTable", sourceTable);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static string CreateSyntheticLicenseCode(string fingerprint, DateOnly? expires = null)
    {
        var expiry = expires is null ? "" : $",\"expires\":\"{expires.Value:yyyy-MM-dd}\"";
        var type = expires is null ? "lifetime" : "subscription";
        var payload = $"{{\"v\":2,\"email\":\"synthetic@example.test\",\"issued\":\"2026-09-10\",\"type\":\"{type}\",\"max_devices\":1{expiry},\"device\":\"{fingerprint}\"}}";
        var envelope = Encoding.UTF8.GetBytes(payload + "." + Convert.ToBase64String(new byte[64]));
        return Convert.ToBase64String(envelope).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static async Task AddLegacyVocabularyAndLicenseAsync(string sourcePath, string code)
    {
        await using var source = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = sourcePath }.ToString());
        await source.OpenAsync();
        await using var command = source.CreateCommand();
        command.CommandText = "INSERT INTO vocabulary(id,profile,spoken,replacement) VALUES(7,'Sales','acme','ACME'); INSERT INTO settings(key,value) VALUES('_license_key',$license);";
        command.Parameters.AddWithValue("$license", JsonSerializer.Serialize(code));
        await command.ExecuteNonQueryAsync();
    }

    private sealed class AlwaysValidSignatureVerifier : IOfflineEd25519Verifier
    {
        public bool Verify(ReadOnlySpan<byte> signedBytes, ReadOnlySpan<byte> signature) => true;
    }

    private sealed class PassthroughLicenseProtector : INativeLicenseDataProtector
    {
        public bool TryProtect(ReadOnlyMemory<byte> plaintext, out byte[] ciphertext)
        {
            ciphertext = plaintext.ToArray();
            return true;
        }

        public bool TryUnprotect(ReadOnlyMemory<byte> ciphertext, out byte[] plaintext)
        {
            plaintext = ciphertext.ToArray();
            return true;
        }
    }

    private sealed class FixedFingerprintAcquisition(string fingerprint) : INativeLicenseFingerprintAcquisition
    {
        public FingerprintAcquisitionResult GetSnapshot() =>
            new(FingerprintAcquisitionStatus.Ready, fingerprint, FingerprintBasis.Registry, []);
    }

    private static async Task CreateMinimalLegacyDatabase(string sourcePath, string profile, string? shortcut = null, bool withoutRowidVocabulary = false)
    {
        await using var source = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = sourcePath }.ToString());
        await source.OpenAsync();
        await using var command = source.CreateCommand();
        var vocabularyDefinition = withoutRowidVocabulary
            ? "CREATE TABLE vocabulary(id INTEGER PRIMARY KEY,profile TEXT,spoken TEXT,replacement TEXT) WITHOUT ROWID;"
            : "CREATE TABLE vocabulary(id INTEGER,profile TEXT,spoken TEXT,replacement TEXT);";
        command.CommandText = $"""
            CREATE TABLE schema_info(key TEXT PRIMARY KEY,value TEXT NOT NULL);
            INSERT INTO schema_info(key,value) VALUES('version','5');
            CREATE TABLE records(id TEXT,type TEXT,content TEXT,content_preview TEXT,file_path TEXT,created_at TEXT,metadata TEXT);
            {vocabularyDefinition}
            CREATE TABLE snippets(id INTEGER,name TEXT,content TEXT);
            CREATE TABLE settings(key TEXT PRIMARY KEY,value TEXT NOT NULL);
            INSERT INTO settings(key,value) VALUES('app_config',$config);
            """;
        var config = shortcut is null
            ? $"{{\"vocabulary\":{{\"active_profile\":\"{profile}\"}}}}"
            : $"{{\"hotkeys\":{{\"record\":\"{shortcut}\"}}}}";
        command.Parameters.AddWithValue("$config", config);
        await command.ExecuteNonQueryAsync();
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string fileName, string existingFileName, IntPtr securityAttributes);
}
