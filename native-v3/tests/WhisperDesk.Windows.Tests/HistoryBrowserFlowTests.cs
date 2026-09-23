using WhisperDesk.Core;
using WhisperDesk_App;
using Xunit;

namespace WhisperDesk.Windows.Tests;

public sealed class HistoryBrowserFlowTests
{
    [Fact]
    public async Task Loads205RowsAcrossThreePagesInOrder()
    {
        var pages = new Queue<TranscriptPage>([
            Page(0, 100, "page-2"),
            Page(100, 100, "page-3"),
            Page(200, 5, null)]);
        var flow = new HistoryBrowserFlow((_, _, _) => Task.FromResult(pages.Dequeue()));

        await flow.RefreshAsync(null);
        await flow.LoadMoreAsync();
        await flow.LoadMoreAsync();

        Assert.Equal(205, flow.Snapshot.Rows.Count);
        Assert.Equal(Enumerable.Range(0, 205).Select(RowId), flow.Snapshot.Rows.Select(row => row.Id));
        Assert.False(flow.Snapshot.CanLoadMore);
        Assert.Contains("205 transcripts loaded", flow.Snapshot.Status);
    }

    [Fact]
    public async Task SupersededSearchIgnoresLateResponse()
    {
        var oldEntered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOld = new TaskCompletionSource<TranscriptPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var flow = new HistoryBrowserFlow((search, _, token) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                oldEntered.TrySetResult(token);
                return releaseOld.Task;
            }
            return Task.FromResult(Page(900, 1, null));
        });

        var oldLoad = flow.RefreshAsync("old");
        var oldToken = await oldEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await flow.RefreshAsync("new");

        Assert.True(oldToken.IsCancellationRequested);
        Assert.Equal("row-900", Assert.Single(flow.Snapshot.Rows).Id);
        releaseOld.TrySetResult(Page(0, 1, null));
        await oldLoad.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("row-900", Assert.Single(flow.Snapshot.Rows).Id);
    }

    [Fact]
    public async Task RepeatedLoadMoreDoesNotStartParallelQuery()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<TranscriptPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var flow = new HistoryBrowserFlow((_, cursor, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1) return Task.FromResult(Page(0, 1, "older"));
            entered.TrySetResult();
            return release.Task;
        });

        await flow.RefreshAsync(null);
        var first = flow.LoadMoreAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var second = flow.LoadMoreAsync();

        Assert.True(second.IsCompletedSuccessfully);
        Assert.Equal(2, calls);
        release.TrySetResult(Page(1, 1, null));
        await first.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(2, flow.Snapshot.Rows.Count);
    }

    [Fact]
    public async Task FailedOlderPagePreservesRowsAndRetriesSameCursor()
    {
        var cursor = new TranscriptPageCursor("", "2026-09-19T12:00:00Z", "row-000");
        var calls = 0;
        var flow = new HistoryBrowserFlow((_, received, _) =>
        {
            if (received is null) return Task.FromResult(new TranscriptPage([Row(0)], cursor));
            if (Interlocked.Increment(ref calls) == 1) throw new InvalidOperationException("older page failed");
            Assert.Same(cursor, received);
            return Task.FromResult(new TranscriptPage([Row(1)], null));
        });

        await flow.RefreshAsync(null);
        await Assert.ThrowsAsync<InvalidOperationException>(() => flow.LoadMoreAsync());
        Assert.Equal(["row-000"], flow.Snapshot.Rows.Select(row => row.Id));
        Assert.True(flow.Snapshot.CanLoadMore);
        Assert.Contains("could not be loaded", flow.Snapshot.Status);

        await flow.LoadMoreAsync();
        Assert.Equal(["row-000", "row-001"], flow.Snapshot.Rows.Select(row => row.Id));
        Assert.False(flow.Snapshot.CanLoadMore);
    }

    [Fact]
    public async Task CloseCancelsAndIgnoresLateResponse()
    {
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<TranscriptPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var flow = new HistoryBrowserFlow((_, _, token) =>
        {
            entered.TrySetResult(token);
            return release.Task;
        });

        var load = flow.RefreshAsync(null);
        var token = await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        flow.Close();
        release.TrySetResult(Page(0, 1, null));
        await load.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(token.IsCancellationRequested);
        Assert.Empty(flow.Snapshot.Rows);
        Assert.False(flow.Snapshot.Loading);
        Assert.False(flow.Snapshot.CanLoadMore);
        Assert.Equal("History closed.", flow.Snapshot.Status);
    }

    [Fact]
    public async Task ContainsIncludesRowsLoadedOnLaterPages()
    {
        var flow = new HistoryBrowserFlow((_, cursor, _) => Task.FromResult(
            cursor is null ? Page(0, 1, "older") : Page(1, 1, null)));

        await flow.RefreshAsync(null);
        Assert.False(flow.Contains("row-001"));
        await flow.LoadMoreAsync();
        Assert.True(flow.Contains("row-001"));
    }

    private static TranscriptPage Page(int start, int count, string? next)
    {
        var rows = Enumerable.Range(start, count).Select(Row).ToArray();
        var cursor = next is null ? null : new TranscriptPageCursor("", $"2026-09-19T12:{start:00}:00Z", rows[^1].Id);
        return new TranscriptPage(rows, cursor);
    }

    private static TranscriptRecord Row(int index) =>
        new(RowId(index), $"text-{index}", new DateTimeOffset(2026, 9, 19, 12, 0, 0, TimeSpan.Zero), "local");

    private static string RowId(int index) => $"row-{index:D3}";
}
