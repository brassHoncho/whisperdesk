using Microsoft.Data.Sqlite;
using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class HistoryPaginationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "WhisperDeskHistoryTests", Guid.NewGuid().ToString("N"));
    private static readonly DateTimeOffset Timestamp = new(2026, 9, 19, 12, 0, 0, TimeSpan.Zero);

    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    [Fact]
    public async Task All205RowsIncludingTimestampTiesAreReachableExactlyOnce()
    {
        var store = await CreateAsync(205);
        var first = await store.ListTranscriptPageAsync();
        var second = await store.ListTranscriptPageAsync(cursor: first.NextCursor);
        var third = await store.ListTranscriptPageAsync(cursor: second.NextCursor);

        Assert.Equal(100, first.Rows.Count);
        Assert.Equal(100, second.Rows.Count);
        Assert.Equal(5, third.Rows.Count);
        Assert.True(first.HasMore);
        Assert.True(second.HasMore);
        Assert.False(third.HasMore);
        Assert.Null(third.NextCursor);
        Assert.Equal(ExpectedIds(205), first.Rows.Concat(second.Rows).Concat(third.Rows).Select(row => row.Id));
    }

    [Fact]
    public async Task SearchPagesReachAllMatchesAndRejectAnotherSearchCursor()
    {
        var store = await CreateAsync(205);
        await store.AddTranscriptAsync(new("nonmatch", "Other content", Timestamp.AddDays(1), "local"));
        var first = await store.ListTranscriptPageAsync("MATCH");
        await Assert.ThrowsAsync<ArgumentException>(() => store.ListTranscriptPageAsync("Other", first.NextCursor));
        var second = await store.ListTranscriptPageAsync("MATCH", first.NextCursor);
        var third = await store.ListTranscriptPageAsync("MATCH", second.NextCursor);

        Assert.Equal(ExpectedIds(205), first.Rows.Concat(second.Rows).Concat(third.Rows).Select(row => row.Id));
        Assert.False(third.HasMore);
        Assert.Equal("nonmatch", Assert.Single((await store.ListTranscriptPageAsync("Other")).Rows).Id);
    }

    [Fact]
    public async Task DeletingBoundaryAndLaterRowDoesNotSkipRemainingOlderResults()
    {
        var store = await CreateAsync(205);
        var first = await store.ListTranscriptPageAsync();
        await store.DeleteTranscriptAsync(first.Rows[^1].Id);
        await store.DeleteTranscriptAsync("row-005");
        var second = await store.ListTranscriptPageAsync(cursor: first.NextCursor);
        Assert.Equal("Original match 104", second.Rows[0].Text);
        await store.DeleteTranscriptAsync(second.Rows[0].Id);
        var third = await store.ListTranscriptPageAsync(cursor: second.NextCursor);

        Assert.Equal(ExpectedIds(205).Skip(100).Where(id => id != "row-005"), second.Rows.Concat(third.Rows).Select(row => row.Id));
        Assert.False(third.HasMore);
        Assert.Empty((await store.ListTranscriptPageAsync("match 104")).Rows);
    }

    [Fact]
    public async Task CursorRetainsExactLegacyTimestampTextUsedByDatabaseSort()
    {
        var store = await CreateAsync(0);
        await using (var connection = new SqliteConnection($"Data Source={new AppPaths(_root).Database}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO transcripts VALUES('b','legacy','2026-09-19T12:00:00Z','local');
                INSERT INTO transcripts VALUES('a','legacy','2026-09-19T12:00:00Z','local');
                INSERT INTO transcripts VALUES('c','normalized','2026-09-19T12:00:00.0000000Z','local');
                """;
            await command.ExecuteNonQueryAsync();
        }
        var first = await store.ListTranscriptPageAsync(limit: 1);
        var second = await store.ListTranscriptPageAsync(cursor: first.NextCursor, limit: 1);
        var third = await store.ListTranscriptPageAsync(cursor: second.NextCursor, limit: 1);
        Assert.Equal(new[] { "b", "a", "c" }, first.Rows.Concat(second.Rows).Concat(third.Rows).Select(row => row.Id));
        Assert.False(third.HasMore);
    }

    [Fact]
    public async Task EmptyAndExactPageResultsDoNotAdvertiseAnotherPage()
    {
        var store = await CreateAsync(100);
        var exact = await store.ListTranscriptPageAsync();
        Assert.Equal(100, exact.Rows.Count);
        Assert.False(exact.HasMore);
        var empty = await store.ListTranscriptPageAsync("absent");
        Assert.Empty(empty.Rows);
        Assert.False(empty.HasMore);
    }

    [Fact]
    public async Task WhitespaceSearchesShareTheUnfilteredCursorAndCancellationIsHonored()
    {
        var store = await CreateAsync(2);
        var first = await store.ListTranscriptPageAsync(" \t", limit: 1);
        var second = await store.ListTranscriptPageAsync(null, first.NextCursor, limit: 1);
        Assert.Equal("row-000", Assert.Single(second.Rows).Id);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.ListTranscriptPageAsync(ct: cancellation.Token));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(1001)]
    public async Task InvalidPageSizeIsRejected(int limit)
    {
        var store = await CreateAsync(0);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.ListTranscriptPageAsync(limit: limit));
    }

    private async Task<NativeStore> CreateAsync(int count)
    {
        var store = new NativeStore(new AppPaths(_root));
        await store.InitializeAsync();
        for (var index = 0; index < count; index++)
            await store.AddTranscriptAsync(new($"row-{index:D3}", $"Original match {index}", Timestamp.AddMinutes(index / 75), "local"));
        return store;
    }

    private static IEnumerable<string> ExpectedIds(int count) => Enumerable.Range(0, count).Reverse().Select(index => $"row-{index:D3}");
}
