using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WhisperDesk.Core;

namespace WhisperDesk_App;

public sealed partial class MainPage
{
    private HistoryBrowserFlow _historyBrowser = null!;
    private readonly ObservableCollection<HistoryView> _historyRows = [];

    private void InitializeHistoryBrowser()
    {
        _historyBrowser = new(async (search, cursor, token) =>
        {
            await _uiDataGate.WaitAsync(token);
            try
            {
                token.ThrowIfCancellationRequested();
                return await _store.ListTranscriptPageAsync(search, cursor, ct: token);
            }
            finally { _uiDataGate.Release(); }
        });
        HistoryList.ItemsSource = _historyRows;
    }

    private async Task LoadHistoryAsync()
    {
        if (_terminal) return;
        var pending = _historyBrowser.RefreshAsync(HistorySearch.Text);
        RenderHistoryBrowser();
        try { await pending; }
        finally { if (!_terminal) RenderHistoryBrowser(); }
    }

    private void RenderHistoryBrowser()
    {
        if (_terminal || _historyBrowser is null) return;
        var view = _historyBrowser.Snapshot;
        if (_historyRows.Count > view.Rows.Count || !_historyRows.Select(row => row.Id)
            .SequenceEqual(view.Rows.Take(_historyRows.Count).Select(row => row.Id))) _historyRows.Clear();
        foreach (var row in view.Rows.Skip(_historyRows.Count))
            _historyRows.Add(new(row.Id, row.Text, $"{row.CreatedUtc.LocalDateTime:g} · {row.ProviderId}"));
        HistoryBrowseStatus.Text = view.Status;
        HistoryLoadMoreButton.IsEnabled = !_dataBusy && !view.Loading && view.CanLoadMore;
        HistoryRefreshButton.IsEnabled = !_dataBusy && !view.Loading;
    }

    private async void HistorySearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        using var work = _lifetime.Enter();
        if (work is null || _terminal || _dataBusy || _historyBrowser is null) return;
        try { await LoadHistoryAsync(); }
        catch (Exception error) { ShowError("History search failed", error); }
    }

    private async void HistoryRefresh_Click(object sender, RoutedEventArgs e)
    {
        using var work = _lifetime.Enter();
        if (work is null || _terminal || _dataBusy) return;
        try { await LoadHistoryAsync(); }
        catch (Exception error) { ShowError("History could not be refreshed", error); }
    }

    private async void HistoryLoadMore_Click(object sender, RoutedEventArgs e)
    {
        using var work = _lifetime.Enter();
        if (work is null || _terminal || _dataBusy) return;
        var pending = _historyBrowser.LoadMoreAsync();
        RenderHistoryBrowser();
        try { await pending; }
        catch (Exception error) { ShowError("Older History could not be loaded", error); }
        finally { if (!_terminal) RenderHistoryBrowser(); }
    }

    private void HistoryCopy_Click(object sender, RoutedEventArgs e)
    {
        if (_terminal || _dataBusy) return;
        if ((sender as Button)?.DataContext is HistoryView row && row.HasUsableText && _historyBrowser.Contains(row.Id)) Copy(row.Text);
    }

    private async void HistoryDelete_Click(object sender, RoutedEventArgs e)
    {
        using var work = _lifetime.Enter();
        if (work is null || _terminal || _dataBusy || (sender as Button)?.DataContext is not HistoryView row) return;
        await _uiDataGate.WaitAsync();
        try
        {
            if (_terminal || _dataBusy || !_historyBrowser.Contains(row.Id)) return;
            ((App)Application.Current).DismissPalette();
            await _store.DeleteTranscriptAsync(row.Id);
        }
        catch (Exception error) { ShowError("Transcript could not be deleted", error); }
        finally { _uiDataGate.Release(); }
        if (!_terminal && !_dataBusy)
            try { await LoadHistoryAsync(); }
            catch (Exception error) { ShowError("History could not be refreshed", error); }
    }

    private sealed record HistoryView(string Id, string Text, string Detail)
    {
        public bool HasUsableText => !string.IsNullOrWhiteSpace(Text);
        public string DisplayText => HasUsableText ? Text : "No recognized text was saved for this transcript.";
        public override string ToString() => $"{Detail} · {Text}";
    }
}
