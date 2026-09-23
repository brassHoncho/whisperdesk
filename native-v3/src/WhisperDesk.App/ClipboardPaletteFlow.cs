using WhisperDesk.Core;
using WhisperDesk.Windows;

namespace WhisperDesk_App;

internal sealed record ClipboardPaletteSnapshot(bool Open, bool Busy,
    IReadOnlyList<PaletteEntry> Rows, string Status, bool CanApply = false, string ApplyStatus = "", bool InteractionBlocked = false);

// All commands and continuations run on the owning UI dispatcher. No background polling.
internal sealed class ClipboardPaletteFlow(
    TerminalOperations lifetime, SemaphoreSlim dataGate, Func<bool> available,
    Func<string, CancellationToken, Task<IReadOnlyList<PaletteEntry>>> load,
    Func<string, string, CancellationToken, Task<PaletteEntry?>> read,
    Func<string, LocalClipboardWriteStatus> publish)
{
    private CancellationTokenSource? _query;
    private CancellationTokenSource? _copy;
    private long _generation;
    private bool _closed;
    internal ClipboardPaletteSnapshot Snapshot { get; private set; } = new(false, false, [], "");
    internal event Action? Changed;

    internal void Hide()
    {
        _generation++;
        var previous = _query;
        _query = null;
        Snapshot = new(false, false, [], "");
        previous?.Cancel();
        _copy?.Cancel();
        Changed?.Invoke();
    }

    internal void Close() { _closed = true; Hide(); }

    internal async Task SearchAsync(string search, bool opening = false)
    {
        using var work = lifetime.Enter();
        if (work is null || _closed || !available() || (!opening && !Snapshot.Open)) return;
        var previous = _query;
        using var source = new CancellationTokenSource();
        _query = source;
        var generation = ++_generation;
        previous?.Cancel();
        _copy?.Cancel();
        Snapshot = new(true, true, [], "Searching…");
        try
        {
            Changed?.Invoke();
            if (!opening) await Task.Delay(150, source.Token);
            await dataGate.WaitAsync(source.Token);
            IReadOnlyList<PaletteEntry> rows;
            try
            {
                if (!Current(generation) || !available()) return;
                rows = await load(search, source.Token);
            }
            finally { dataGate.Release(); }
            if (!Current(generation) || !available()) return;
            Snapshot = new(true, false, rows, rows.Count == 0
                ? (string.IsNullOrWhiteSpace(search) ? "No saved text yet. Your transcriptions and snippets will appear here." : "No matches. Try a different search.")
                : "Recent transcriptions and saved snippets · Up to 100 matches");
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        catch
        {
            if (Current(generation)) Snapshot = new(true, false, [], "Could not load saved text. Search again to retry.");
        }
        finally
        {
            if (ReferenceEquals(_query, source)) _query = null;
            if (Current(generation) && !available()) Hide();
            if (Current(generation)) Changed?.Invoke();
        }
    }

    internal Task CopyAsync(PaletteEntry row) => ExecuteSelectionAsync(row, "Copying…", (current, _) =>
        Task.FromResult(publish(current.Text) switch
        {
            LocalClipboardWriteStatus.Copied => "Copied. Paste into your app when ready.",
            LocalClipboardWriteStatus.Busy => "Clipboard busy. Try Copy again.",
            LocalClipboardWriteStatus.CopiedPersistenceUnconfirmed => "Copied. Paste before closing WhisperDesk; clipboard persistence could not be confirmed.",
            _ => "Copy unavailable. Try Copy again."
        }));

    internal Task ApplyAsync(PaletteEntry row, Func<PaletteEntry, CancellationToken, Task<string>> apply)
        => ExecuteSelectionAsync(row, "Applying…", apply);

    private async Task ExecuteSelectionAsync(PaletteEntry row, string working,
        Func<PaletteEntry, CancellationToken, Task<string>> execute)
    {
        using var work = lifetime.Enter();
        if (work is null || _closed || !Snapshot.Open || Snapshot.Busy || !available()) return;
        if (!Snapshot.Rows.Contains(row)) return;
        if (!row.HasUsableText)
        {
            Snapshot = Snapshot with { Status = "This item has no usable text. Choose another result." };
            Changed?.Invoke();
            return;
        }
        var generation = _generation;
        using var source = new CancellationTokenSource();
        _copy = source;
        Snapshot = Snapshot with { Busy = true, Status = working };
        try
        {
            Changed?.Invoke();
            await dataGate.WaitAsync(source.Token);
            try
            {
                if (!Current(generation) || !available()) return;
                var current = await read(row.Kind, row.Id, source.Token);
                if (!Current(generation) || !available()) return;
                if (current is null || current.Text != row.Text || current.Title != row.Title)
                {
                    Snapshot = Snapshot with { Rows = [], Status = "This item changed or was removed. Search again to refresh." };
                    return;
                }
                if (!current.HasUsableText)
                {
                    Snapshot = Snapshot with { Status = "This item has no usable text. Choose another result." };
                    return;
                }
                // Invoke immediately after validation; retain data ownership until
                // Apply settles so removal/import cannot race delivery.
                var status = await execute(current, source.Token);
                if (Current(generation)) Snapshot = Snapshot with { Status = status };
            }
            finally { dataGate.Release(); }
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        catch
        {
            if (Current(generation)) Snapshot = Snapshot with { Status = working == "Copying…"
                ? "Could not copy this item. Try again." : "Apply did not complete. Check your app before trying again." };
        }
        finally
        {
            if (ReferenceEquals(_copy, source)) _copy = null;
            if (Current(generation) && !available()) Hide();
            if (Current(generation))
            {
                Snapshot = Snapshot with { Busy = false };
                Changed?.Invoke();
            }
        }
    }

    private bool Current(long generation) => generation == _generation && Snapshot.Open && !_closed && !lifetime.IsClosing;
}
