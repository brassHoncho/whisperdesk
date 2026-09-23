using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using WhisperDesk.Core;
using Windows.System;
using System.Runtime.InteropServices;

namespace WhisperDesk_App;

public sealed partial class ClipboardPaletteView : UserControl
{
    private readonly Action<string> _search;
    private readonly Action<PaletteEntry> _copy;
    private readonly Action _dismiss;
    private IReadOnlyList<PaletteEntry> _renderedRows = Array.Empty<PaletteEntry>();
    private bool _busy;
    private bool _canApply;
    internal string SearchText => SearchBox.Text;

    internal ClipboardPaletteView(Action<string> search, Action<PaletteEntry> copy, Action dismiss, Action<PaletteEntry> apply)
    {
        InitializeComponent();
        _search = search;
        _copy = copy;
        _dismiss = dismiss;

        SearchBox.TextChanged += SearchBox_TextChanged;
        SearchBox.KeyDown += KeyboardCommand_KeyDown;
        PaletteList.KeyDown += KeyboardCommand_KeyDown;
        PreviewKeyDown += (_, e) =>
        {
            // Held invocation modifiers must not turn a later Enter into Copy,
            // including when a native button owns keyboard focus.
            if (e.Key == VirtualKey.Enter && (ModifierPressed() || e.KeyStatus.WasKeyDown)) e.Handled = true;
        };
        AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(View_KeyDown), true);
        PaletteList.SelectionChanged += PaletteList_SelectionChanged;
        CopyButton.Click += (_, _) => CopySelected();
        CloseButton.Click += (_, _) => _dismiss();
        ApplyButton.Click += (_, _) => { if (!_busy && _canApply && PaletteList.SelectedItem is PaletteEntry { HasUsableText: true } row) apply(row); };
    }

    internal void Render(ClipboardPaletteSnapshot state)
    {
        Visibility = state.Open ? Visibility.Visible : Visibility.Collapsed;
        _busy = state.Busy;
        _canApply = state.CanApply;
        if (!string.Equals(StatusText.Text, state.Status, StringComparison.Ordinal)) StatusText.Text = state.Status;
        ApplyStatusText.Text = state.ApplyStatus;
        ApplyStatusText.Visibility = string.IsNullOrWhiteSpace(state.ApplyStatus) ? Visibility.Collapsed : Visibility.Visible;
        SearchBox.IsEnabled = !state.InteractionBlocked;

        if (!ReferenceEquals(_renderedRows, state.Rows))
        {
            _renderedRows = state.Rows;
            PaletteList.ItemsSource = _renderedRows;
            PaletteList.SelectedIndex = _renderedRows.Count == 0 ? -1 : 0;
            if (PaletteList.SelectedItem is { } selected)
                PaletteList.ScrollIntoView(selected);
        }

        if (!state.Open)
        {
            _renderedRows = Array.Empty<PaletteEntry>();
            PaletteList.ItemsSource = _renderedRows;
            PaletteList.SelectedIndex = -1;
            SelectedTextPreview.Text = string.Empty;
        }

        CopyButton.IsEnabled = !_busy && PaletteList.SelectedItem is PaletteEntry { HasUsableText: true };
        ApplyButton.IsEnabled = !_busy && _canApply && PaletteList.SelectedItem is PaletteEntry { HasUsableText: true };
    }

    internal void FocusSearch() => SearchBox.Focus(FocusState.Programmatic);

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _search(SearchBox.Text);
    }

    private void PaletteList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var selected = PaletteList.SelectedItem as PaletteEntry;
        SelectedTextPreview.Text = selected is null ? string.Empty : selected.HasUsableText
            ? selected.Text : "No usable text is available for this item.";
        CopyButton.IsEnabled = !_busy && selected is { HasUsableText: true };
        ApplyButton.IsEnabled = !_busy && _canApply && selected is { HasUsableText: true };
    }

    private void KeyboardCommand_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            if (!ModifierPressed() && !e.KeyStatus.WasKeyDown) CopySelected();
            e.Handled = true;
            return;
        }

        if (ReferenceEquals(sender, SearchBox) && e.Key is VirtualKey.Up or VirtualKey.Down)
        {
            FocusCurrentResult();
            e.Handled = true;
        }
    }

    private void View_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Escape) return;
        _dismiss();
        e.Handled = true;
    }

    private void FocusCurrentResult()
    {
        if (_busy || PaletteList.Items.Count == 0) return;
        if (PaletteList.SelectedIndex < 0)
            PaletteList.SelectedIndex = 0;
        if (PaletteList.SelectedItem is { } selected)
            PaletteList.ScrollIntoView(selected);
        PaletteList.Focus(FocusState.Programmatic);
    }

    private void CopySelected()
    {
        if (_busy || PaletteList.SelectedItem is not PaletteEntry { HasUsableText: true } selected) return;
        var capturedSelection = selected;
        _copy(capturedSelection);
    }

    private static bool ModifierPressed() => new[] { 0x10, 0x11, 0x12, 0x5b, 0x5c }
        .Any(key => (GetKeyState(key) & 0x8000) != 0);

    [DllImport("user32.dll")] private static extern short GetKeyState(int virtualKey);
}
