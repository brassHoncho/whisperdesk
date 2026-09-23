using WhisperDesk.Core;

namespace WhisperDesk_App;

internal sealed record HistoryBrowserSnapshot(IReadOnlyList<TranscriptRecord> Rows, bool Loading,
    bool CanLoadMore, string Status);

/// <summary>One captured search and its ordered pages; superseded loads never publish.</summary>
internal sealed class HistoryBrowserFlow(
    Func<string, TranscriptPageCursor?, CancellationToken, Task<TranscriptPage>> load)
{
    private readonly object _gate = new();
    private string _search = "";
    private TranscriptPageCursor? _cursor;
    private CancellationTokenSource? _active;
    private bool _closed;
    private HistoryBrowserSnapshot _snapshot = new([], false, false, "History has not been loaded.");
    internal HistoryBrowserSnapshot Snapshot { get { lock (_gate) return _snapshot; } }

    internal Task RefreshAsync(string? search)
    {
        CancellationTokenSource? previous;
        CancellationTokenSource owner;
        string captured;
        lock (_gate)
        {
            if (_closed) return Task.CompletedTask;
            previous = _active;
            owner = _active = new();
            captured = _search = string.IsNullOrWhiteSpace(search) ? "" : search;
            _cursor = null;
            _snapshot = new([], true, false, "Loading History…");
        }
        Cancel(previous);
        return LoadAsync(owner, captured, null, append: false);
    }

    internal Task LoadMoreAsync()
    {
        CancellationTokenSource owner;
        string captured;
        TranscriptPageCursor cursor;
        lock (_gate)
        {
            if (_closed || _active is not null || _cursor is null) return Task.CompletedTask;
            owner = _active = new();
            captured = _search; cursor = _cursor;
            _snapshot = _snapshot with { Loading = true, CanLoadMore = false, Status = "Loading older results…" };
        }
        return LoadAsync(owner, captured, cursor, append: true);
    }

    internal bool Contains(string id)
    {
        lock (_gate) return !_closed && _snapshot.Rows.Any(row => row.Id == id);
    }

    internal void Close()
    {
        CancellationTokenSource? previous;
        lock (_gate)
        {
            _closed = true;
            previous = _active; _active = null; _cursor = null;
            _snapshot = _snapshot with { Loading = false, CanLoadMore = false, Status = "History closed." };
        }
        Cancel(previous);
    }

    private async Task LoadAsync(CancellationTokenSource owner, string search, TranscriptPageCursor? cursor, bool append)
    {
        try
        {
            var page = await load(search, cursor, owner.Token).ConfigureAwait(false);
            lock (_gate)
            {
                if (_closed || !ReferenceEquals(_active, owner) || owner.IsCancellationRequested) return;
                var rows = append ? _snapshot.Rows.Concat(page.Rows).ToArray() : page.Rows.ToArray();
                // Deletion/insertion may occur between pages; never duplicate a displayed row.
                rows = rows.DistinctBy(row => row.Id, StringComparer.Ordinal).ToArray();
                _cursor = page.NextCursor;
                var noun = search.Length == 0 ? "transcripts" : "matching transcripts";
                var status = rows.Length == 0 ? "No transcripts match this view."
                    : $"{rows.Length} {noun} loaded. " + (page.HasMore ? "Older results are available." : "End of results.");
                _snapshot = new(Array.AsReadOnly(rows), false, page.HasMore, status);
            }
        }
        catch (OperationCanceledException) when (owner.IsCancellationRequested) { }
        catch
        {
            lock (_gate)
            {
                if (_closed || !ReferenceEquals(_active, owner)) return;
                _snapshot = _snapshot with { Loading = false, CanLoadMore = append && _cursor is not null,
                    Status = append ? "Older results could not be loaded. Try again." : "History could not be loaded. Select Refresh to try again." };
            }
            throw;
        }
        finally
        {
            lock (_gate) if (ReferenceEquals(_active, owner)) _active = null;
            owner.Dispose();
        }
    }

    private static void Cancel(CancellationTokenSource? owner)
    {
        try { owner?.Cancel(); } catch (ObjectDisposedException) { }
    }
}
