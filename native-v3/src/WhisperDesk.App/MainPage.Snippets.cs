using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WhisperDesk.Core;

namespace WhisperDesk_App;

public sealed partial class MainPage
{
    private readonly SemaphoreSlim _snippetGate = new(1, 1);
    private long? _editingSnippetId;
    private bool _refreshingSnippets;

    private void SetSnippetBusy(bool busy)
    {
        if (_terminal) return;
        SnippetNameBox.IsEnabled = SnippetContentBox.IsEnabled = SnippetsList.IsEnabled =
            SaveSnippetButton.IsEnabled = NewSnippetButton.IsEnabled = !busy;
    }

    private async Task LoadSnippetsAsync()
    {
        if (_terminal) return;
        var rows = await _store.ListSnippetsAsync();
        if (_terminal) return;
        _refreshingSnippets = true;
        try
        {
            SnippetsList.ItemsSource = rows;
            SnippetsList.SelectedItem = rows.FirstOrDefault(row => row.Id == _editingSnippetId);
        }
        finally { _refreshingSnippets = false; }
    }

    private void SnippetsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_terminal || _dataBusy || _refreshingSnippets || SnippetsList.SelectedItem is not Snippet selected) return;
        _editingSnippetId = selected.Id;
        SnippetNameBox.Text = selected.Name;
        SnippetContentBox.Text = selected.Content;
    }

    private void NewSnippet_Click(object sender, RoutedEventArgs e) { if (!_terminal && !_dataBusy) ResetSnippetEditor(); }

    private void ResetSnippetEditor()
    {
        if (_terminal) return;
        _editingSnippetId = null;
        SnippetsList.SelectedItem = null;
        SnippetNameBox.Text = "";
        SnippetContentBox.Text = "";
    }

    private async void SaveSnippet_Click(object sender, RoutedEventArgs e)
    {
        using var work = _lifetime.Enter(); if (work is null) return;
        if (_terminal || _dataBusy) return;
        var name = SnippetNameBox.Text.Trim();
        var content = SnippetContentBox.Text;
        var id = _editingSnippetId;
        if (name.Length == 0 || string.IsNullOrWhiteSpace(content))
        {
            ShowError("Snippet needs a name and text", new ArgumentException("Fill in both fields before saving."));
            return;
        }
        if (!await _snippetGate.WaitAsync(0)) return;
        if (_terminal || _dataBusy) { _snippetGate.Release(); return; }
        SetSnippetBusy(true);
        try
        {
            await _uiDataGate.WaitAsync();
            try
            {
                if (_terminal || _dataBusy) return;
                ((App)Application.Current).DismissPalette();
                if (id.HasValue) await _store.UpdateSnippetAsync(new(id.Value, name, content));
                else await _store.AddSnippetAsync(name, content);
            }
            finally { _uiDataGate.Release(); }
            if (_terminal) return;
            ResetSnippetEditor();
            await LoadSnippetsAsync();
        }
        catch (Exception error) { ShowError("Snippet could not be saved", error); }
        finally { SetSnippetBusy(false); _snippetGate.Release(); }
    }

    private void CopySnippet_Click(object sender, RoutedEventArgs e)
    {
        if (_terminal || _dataBusy) return;
        if ((sender as Button)?.DataContext is Snippet { HasUsableText: true } snippet) Copy(snippet.Content);
    }

    private async void DeleteSnippet_Click(object sender, RoutedEventArgs e)
    {
        using var work = _lifetime.Enter(); if (work is null) return;
        if (_terminal || _dataBusy) return;
        if ((sender as Button)?.DataContext is not Snippet snippet || !await _snippetGate.WaitAsync(0)) return;
        if (_terminal || _dataBusy) { _snippetGate.Release(); return; }
        SetSnippetBusy(true);
        try
        {
            await _uiDataGate.WaitAsync();
            try
            {
                if (_terminal || _dataBusy) return;
                ((App)Application.Current).DismissPalette();
                await _store.DeleteSnippetAsync(snippet.Id);
            }
            finally { _uiDataGate.Release(); }
            if (_terminal) return;
            if (_editingSnippetId == snippet.Id) ResetSnippetEditor();
            await LoadSnippetsAsync();
        }
        catch (Exception error) { ShowError("Snippet could not be deleted", error); }
        finally { SetSnippetBusy(false); _snippetGate.Release(); }
    }
}
