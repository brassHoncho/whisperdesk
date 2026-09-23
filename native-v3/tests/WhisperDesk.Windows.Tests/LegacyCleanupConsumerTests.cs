using WhisperDesk.Core;
using WhisperDesk_App;
using Xunit;

namespace WhisperDesk.Windows.Tests;

public sealed class LegacyCleanupConsumerTests
{
    public static IEnumerable<object[]> CleanupPreferenceIds() =>
        new[]
        {
            LegacyPreferenceId.CleanupEnabled,
            LegacyPreferenceId.CleanupSmartSpacing,
            LegacyPreferenceId.CleanupDisabledApps,
            LegacyPreferenceId.CleanupPerAppInstructions,
        }.Select(id => new object[] { id });

    [Theory]
    [MemberData(nameof(CleanupPreferenceIds))]
    public async Task EachCleanupPreferenceSelectsTheCleanupConsumerOnce(LegacyPreferenceId id)
    {
        var calls = 0;
        var result = await ReconcileAsync([id], _ =>
        {
            calls++;
            return Task.FromResult(LegacyImportReconciliationResult.Success());
        });

        Assert.True(result.Reconciled);
        Assert.Equal("all", result.Consumer);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task UnrelatedPreferenceDoesNotSelectCleanup()
    {
        var calls = 0;
        var result = await ReconcileAsync([LegacyPreferenceId.Container], _ =>
        {
            calls++;
            return Task.FromResult(LegacyImportReconciliationResult.Success());
        });

        Assert.True(result.Reconciled);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task MissingCleanupAdapterFailsReconciliation()
    {
        var result = await ReconcileAsync([LegacyPreferenceId.CleanupEnabled], null);

        Assert.False(result.Reconciled);
        Assert.Equal("cleanup", result.Consumer);
    }

    [Fact]
    public async Task FailingCleanupAdapterFailsReconciliation()
    {
        var result = await ReconcileAsync([LegacyPreferenceId.CleanupPerAppInstructions], _ =>
            Task.FromResult(LegacyImportReconciliationResult.Failed("cleanup", "cleanup publication failed.")));

        Assert.False(result.Reconciled);
        Assert.Equal("cleanup", result.Consumer);
    }

    [Fact]
    public async Task CancelledCleanupAdapterFailsReconciliation()
    {
        var result = await ReconcileAsync([LegacyPreferenceId.CleanupSmartSpacing], _ =>
            Task.FromCanceled<LegacyImportReconciliationResult>(new CancellationToken(true)));

        Assert.False(result.Reconciled);
        Assert.Equal("cleanup", result.Consumer);
        Assert.Contains("cancelled", result.Detail!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RetryInvokesCleanupPublicationAgainAndSucceeds()
    {
        var publications = 0;
        var adapter = new Func<CancellationToken, Task<LegacyImportReconciliationResult>>(_ =>
        {
            publications++;
            return Task.FromResult(publications == 1
                ? LegacyImportReconciliationResult.Failed("cleanup", "transient failure.")
                : LegacyImportReconciliationResult.Success("cleanup"));
        });
        var reconciler = new LegacyImportConsumerReconciler();
        var affected = new LegacyImportAffectedState(
            new HashSet<LegacyPreferenceId> { LegacyPreferenceId.CleanupDisabledApps },
            DataTransferCategories.None);
        var adapters = new LegacyImportConsumerAdapters(Cleanup: adapter);

        var first = await reconciler.ReconcileAsync(affected, adapters);
        var second = await reconciler.ReconcileAsync(affected, adapters);

        Assert.False(first.Reconciled);
        Assert.True(second.Reconciled);
        Assert.Equal("all", second.Consumer);
        Assert.Equal(2, publications);
    }

    [Fact]
    public async Task MultipleCleanupFieldsArePublishedTogetherOnce()
    {
        var calls = 0;
        var result = await ReconcileAsync(CleanupPreferenceIds().Select(row => (LegacyPreferenceId)row[0]), _ =>
        {
            calls++;
            return Task.FromResult(LegacyImportReconciliationResult.Success());
        });
        Assert.True(result.Reconciled);
        Assert.Equal(1, calls);
    }

    private static Task<LegacyImportReconciliationResult> ReconcileAsync(
        IEnumerable<LegacyPreferenceId> ids,
        Func<CancellationToken, Task<LegacyImportReconciliationResult>>? cleanup)
    {
        var affected = new LegacyImportAffectedState(ids.ToHashSet(), DataTransferCategories.None);
        return new LegacyImportConsumerReconciler().ReconcileAsync(
            affected, new LegacyImportConsumerAdapters(Cleanup: cleanup));
    }

    [Fact]
    public async Task ImportControllerKeepsReservationUntilCleanupReloadSucceedsWithoutReimporting()
    {
        var imports = 0;
        var reads = 0;
        var retained = 0;
        var released = 0;
        var controller = new LegacyPreferencesImportController(
            (_, _, _) =>
            {
                imports++;
                return Task.FromResult(new LegacyImportExecutionResult(LegacyImportExecutionStatus.Committed,
                    new LegacyPreferenceImportResult([LegacyPreferenceId.CleanupDisabledApps], [], true,
                        LegacyPreferencesCommitStatus.Committed)));
            },
            (_, _) => throw new InvalidOperationException("A committed import does not need outcome resolution."),
            _ => { retained++; return Task.CompletedTask; },
            () => { released++; return Task.CompletedTask; },
            new LegacyImportConsumerReconciler(),
            (_, _) => new LegacyImportConsumerAdapters(Cleanup: _ =>
                ++reads == 1
                    ? Task.FromException<LegacyImportReconciliationResult>(new IOException("Synthetic read failure"))
                    : Task.FromResult(LegacyImportReconciliationResult.Success("cleanup"))));

        var first = await controller.ExecuteAsync(null, null);
        Assert.Equal(LegacyImportControllerState.ReconciliationBlocked, first.State);
        Assert.Equal(1, retained);
        Assert.Equal(0, released);
        var second = await controller.RetryAsync();
        Assert.Equal(LegacyImportControllerState.Completed, second.State);
        Assert.Equal(2, reads);
        Assert.Equal(1, imports);
        Assert.Equal(1, released);
    }

    [Fact]
    public async Task CleanupPreviewDoesNotExposeInstructionTextAndRequiresExplicitSelection()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskCleanupPreviewTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var source = Path.Combine(root, "legacy.db");
            await LegacyPreferencesImportAppFlowTests.CreateLegacyDatabaseAsync(source,
                """{"app_cleanup":{"disabled_apps":["notes.exe"],"per_app_instructions":{"notes.exe":"PRIVATE INSTRUCTION"}}}""");
            var paths = new AppPaths(Path.Combine(root, "native"));
            await new NativeStore(paths).InitializeAsync();
            await using var plan = await new NativeDataTransfer(paths).PrepareLegacyImportAsync(source,
                new LegacyPreferencesImportOptions
                {
                    Selected = new HashSet<LegacyPreferenceId>
                    { LegacyPreferenceId.CleanupDisabledApps, LegacyPreferenceId.CleanupPerAppInstructions }
                });
            var items = LegacyPreferencesImportAppFlow.BuildPreviewItems(plan);
            Assert.Equal(2, items.Count);
            Assert.All(items, item => Assert.False(item.IsSelected));
            var instruction = Assert.Single(items, item => item.Id == LegacyPreferenceId.CleanupPerAppInstructions);
            Assert.Contains("1 stored instruction", instruction.LegacyValue);
            Assert.Contains("inactive", instruction.LegacyValue);
            Assert.DoesNotContain("PRIVATE INSTRUCTION", instruction.ToString());
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }
}
