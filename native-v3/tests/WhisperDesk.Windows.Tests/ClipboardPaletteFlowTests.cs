using WhisperDesk.Core;
using WhisperDesk.Windows;
using WhisperDesk_App;
using Xunit;

namespace WhisperDesk.Windows.Tests;

public sealed class ClipboardPaletteFlowTests
{
    private static readonly PaletteEntry Row = new("row-1", "transcript", "Original", "Original text", "Now");

    [Fact]
    public async Task ApplyHoldsDataGateThroughSettlementAndNeverWritesClipboard()
    {
        var gate = new SemaphoreSlim(1, 1);
        var harness = new Harness(gate: gate);
        await harness.OpenAsync(Row);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applying = harness.Flow.ApplyAsync(Row, async (row, _) =>
        {
            Assert.Equal(Row, row); entered.SetResult(); await release.Task; return "Applied.";
        });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(gate.Wait(0));
        Assert.True(harness.Flow.Snapshot.Busy);
        release.SetResult();
        await applying.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, gate.CurrentCount);
        Assert.Equal(0, harness.PublishCalls);
        Assert.Equal("Applied.", harness.Flow.Snapshot.Status);
    }

    [Fact]
    public async Task ChangedRowNeverReachesApplyAndHiddenWorkCannotPublishLaterStatus()
    {
        var stale = new Harness(read: (_, _, _) => Task.FromResult<PaletteEntry?>(Row with { Text = "changed" }));
        await stale.OpenAsync(Row);
        var calls = 0;
        await stale.Flow.ApplyAsync(Row, (_, _) => { calls++; return Task.FromResult("wrong"); });
        Assert.Equal(0, calls);
        var current = new Harness();
        await current.OpenAsync(Row);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applying = current.Flow.ApplyAsync(Row, async (_, token) =>
        { entered.SetResult(); await release.Task; Assert.True(token.IsCancellationRequested); return "late"; });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        current.Flow.Hide(); release.SetResult();
        await applying.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(current.Flow.Snapshot.Open);
        Assert.NotEqual("late", current.Flow.Snapshot.Status);
    }

    [Fact]
    public async Task HiddenSearchCannotPublishAfterReopenWithNewerResults()
    {
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource<IReadOnlyList<PaletteEntry>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var newer = new PaletteEntry("row-2", "snippet", "New", "New text", "Saved snippet");
        var calls = 0;
        var harness = new Harness(load: (_, _) =>
        {
            calls++;
            if (calls == 1) { firstEntered.SetResult(); return releaseFirst.Task; }
            return Task.FromResult<IReadOnlyList<PaletteEntry>>([newer]);
        });

        var stale = harness.Flow.SearchAsync("old", opening: true);
        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        harness.Flow.Hide();
        var current = harness.Flow.SearchAsync("new", opening: true);
        releaseFirst.SetResult([Row]);
        await Task.WhenAll(stale, current).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(harness.Flow.Snapshot.Open);
        Assert.False(harness.Flow.Snapshot.Busy);
        Assert.Equal(newer, Assert.Single(harness.Flow.Snapshot.Rows));
        Assert.DoesNotContain(Row, harness.Flow.Snapshot.Rows);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HideOrCloseCancelsInFlightCopyAndNeverPublishes(bool close)
    {
        var readEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var harness = new Harness(read: async (_, _, token) =>
        {
            readEntered.SetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                cancellationObserved.TrySetResult();
                throw;
            }
            return Row;
        });
        await harness.OpenAsync(Row);
        var copy = harness.Flow.CopyAsync(Row);
        await readEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        if (close) harness.Flow.Close(); else harness.Flow.Hide();

        await cancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await copy.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, harness.PublishCalls);
        Assert.False(harness.Flow.Snapshot.Open);
        Assert.Empty(harness.Flow.Snapshot.Rows);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangedOrDeletedExactItemClearsRowsAndReportsRefresh(bool deleted)
    {
        var current = deleted ? null : Row with { Text = "Changed text" };
        var harness = new Harness(read: (_, _, _) => Task.FromResult(current));
        await harness.OpenAsync(Row);

        await harness.Flow.CopyAsync(Row);

        Assert.Equal(0, harness.PublishCalls);
        Assert.Empty(harness.Flow.Snapshot.Rows);
        Assert.False(harness.Flow.Snapshot.Busy);
        Assert.Contains("changed or was removed", harness.Flow.Snapshot.Status, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(LocalClipboardWriteStatus.Copied, "Copied. Paste into your app when ready.")]
    [InlineData(LocalClipboardWriteStatus.Busy, "Clipboard busy. Try Copy again.")]
    [InlineData(LocalClipboardWriteStatus.CopiedPersistenceUnconfirmed, "Copied. Paste before closing WhisperDesk; clipboard persistence could not be confirmed.")]
    [InlineData(LocalClipboardWriteStatus.Unavailable, "Copy unavailable. Try Copy again.")]
    public async Task ClipboardOutcomeProducesTruthfulStatus(LocalClipboardWriteStatus outcome, string expected)
    {
        var harness = new Harness(publish: _ => outcome);
        await harness.OpenAsync(Row);

        await harness.Flow.CopyAsync(Row);

        Assert.Equal(1, harness.PublishCalls);
        Assert.Equal(expected, harness.Flow.Snapshot.Status);
        Assert.False(harness.Flow.Snapshot.Busy);
    }

    [Fact]
    public async Task ShutdownCancellationSettlesCopyAndLifetimeDrain()
    {
        var readEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var harness = new Harness(read: async (_, _, token) =>
        {
            readEntered.SetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                cancellationObserved.TrySetResult();
                throw;
            }
            return Row;
        });
        await harness.OpenAsync(Row);
        var copy = harness.Flow.CopyAsync(Row);
        await readEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var drain = harness.Lifetime.CloseAsync();
        harness.Flow.Close();

        await cancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.WhenAll(copy, drain).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(harness.Lifetime.IsClosing);
        Assert.Equal(0, harness.PublishCalls);
        await harness.Flow.CopyAsync(Row);
        Assert.Equal(0, harness.PublishCalls);
    }

    [Fact]
    public async Task EmptyAndFailedSearchStatusesDescribeActualOutcome()
    {
        var empty = new Harness(load: (_, _) => Task.FromResult<IReadOnlyList<PaletteEntry>>([]));
        await empty.Flow.SearchAsync("missing", opening: true);
        Assert.Equal("No matches. Try a different search.", empty.Flow.Snapshot.Status);

        var failed = new Harness(load: (_, _) => throw new IOException("database unavailable"));
        await failed.Flow.SearchAsync("text", opening: true);
        Assert.Equal("Could not load saved text. Search again to retry.", failed.Flow.Snapshot.Status);
        Assert.False(failed.Flow.Snapshot.Busy);
    }

    [Fact]
    public async Task AdmissionLossDuringSearchHidesInsteadOfLeavingBusySurface()
    {
        var loadEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLoad = new TaskCompletionSource<IReadOnlyList<PaletteEntry>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var harness = new Harness(load: (_, _) =>
        {
            loadEntered.SetResult();
            return releaseLoad.Task;
        });
        var search = harness.Flow.SearchAsync("", opening: true);
        await loadEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        harness.Available = false;
        releaseLoad.SetResult([Row]);
        await search.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(harness.Flow.Snapshot.Open);
        Assert.False(harness.Flow.Snapshot.Busy);
        Assert.Empty(harness.Flow.Snapshot.Rows);
    }

    [Fact]
    public async Task HideCancelsCopyWhileWaitingForDataGateWithoutReadingOrPublishing()
    {
        using var gate = new SemaphoreSlim(1, 1);
        var readCalls = 0;
        var harness = new Harness(
            read: (_, _, _) => { readCalls++; return Task.FromResult<PaletteEntry?>(Row); },
            gate: gate);
        await harness.OpenAsync(Row);
        await gate.WaitAsync();
        try
        {
            var copy = harness.Flow.CopyAsync(Row);
            Assert.True(harness.Flow.Snapshot.Busy);
            harness.Flow.Hide();
            await copy.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(0, readCalls);
            Assert.Equal(0, harness.PublishCalls);
            Assert.False(harness.Flow.Snapshot.Open);
        }
        finally { gate.Release(); }
    }

    private sealed class Harness
    {
        internal TerminalOperations Lifetime { get; } = new();
        internal ClipboardPaletteFlow Flow { get; }
        internal int PublishCalls { get; private set; }
        internal bool Available { get; set; } = true;

        internal Harness(
            Func<string, CancellationToken, Task<IReadOnlyList<PaletteEntry>>>? load = null,
            Func<string, string, CancellationToken, Task<PaletteEntry?>>? read = null,
            Func<string, LocalClipboardWriteStatus>? publish = null,
            SemaphoreSlim? gate = null)
        {
            Flow = new(Lifetime, gate ?? new SemaphoreSlim(1, 1), () => Available,
                load ?? ((_, _) => Task.FromResult<IReadOnlyList<PaletteEntry>>([Row])),
                read ?? ((_, _, _) => Task.FromResult<PaletteEntry?>(Row)),
                text =>
                {
                    PublishCalls++;
                    return publish?.Invoke(text) ?? LocalClipboardWriteStatus.Copied;
                });
        }

        internal async Task OpenAsync(PaletteEntry row)
        {
            await Flow.SearchAsync("", opening: true);
            Assert.Contains(row, Flow.Snapshot.Rows);
        }
    }
}
