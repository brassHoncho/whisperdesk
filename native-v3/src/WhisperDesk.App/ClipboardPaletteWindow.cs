using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;
using WhisperDesk.Core;

namespace WhisperDesk_App;

internal sealed class ClipboardPaletteWindow : Window
{
    private readonly ClipboardPaletteView _view;
    private bool _closing;
    private bool _applyHidePending;

    internal ClipboardPaletteWindow(Action<string> search, Action<PaletteEntry> copy, Action dismiss, Action<PaletteEntry> apply)
    {
        try
        {
            Title = "WhisperDesk clipboard";
            _view = new(search, copy, dismiss, apply);
            Content = _view;
            ((App)Application.Current).ApplyInitialWindowAppearance(this);
            var presenter = OverlappedPresenter.CreateForToolWindow();
            presenter.IsResizable = false;
            presenter.SetBorderAndTitleBar(true, false);
            AppWindow.SetPresenter(presenter);
            AppWindow.IsShownInSwitchers = false;
            Activated += (_, args) =>
            {
                if (!_closing && args.WindowActivationState == WindowActivationState.Deactivated)
                {
                    if (_applyHidePending) { _applyHidePending = false; return; }
                    dismiss();
                }
            };
            AppWindow.Closing += (_, args) =>
            {
                if (_closing) return;
                args.Cancel = true;
                dismiss();
            };
        }
        catch { _closing = true; base.Close(); throw; }
    }

    internal string SearchText => _view.SearchText;
    internal void HideForApply() { _applyHidePending = true; AppWindow.Hide(); }
    internal void Render(ClipboardPaletteSnapshot snapshot)
    {
        if (_closing) return;
        _view.Render(snapshot);
        if (!snapshot.Open && AppWindow.IsVisible) AppWindow.Hide();
    }

    internal void ShowPalette()
    {
        if (_closing) return;
        _applyHidePending = false;
        var area = DisplayArea.GetFromWindowId(Microsoft.UI.Win32Interop.GetWindowIdFromWindow(GetForegroundWindow()), DisplayAreaFallback.Primary);
        var work = area.WorkArea;
        var outer = area.OuterBounds;
        var x = outer.X + work.X;
        var y = outer.Y + work.Y;
        AppWindow.Move(new PointInt32(x + work.Width / 2, y + work.Height / 2));
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var scale = Math.Max(96, GetDpiForWindow(hwnd)) / 96d;
        var width = Math.Min(work.Width, (int)Math.Round(540 * scale));
        var height = Math.Min(work.Height, (int)Math.Round(560 * scale));
        AppWindow.MoveAndResize(new RectInt32(x + (work.Width - width) / 2, y + (work.Height - height) / 2, width, height));
        AppWindow.Show();
        Activate();
        _view.FocusSearch();
    }

    internal new void Close() { _closing = true; base.Close(); }
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
}
