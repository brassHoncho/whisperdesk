using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;
using WhisperDesk.Core;

namespace WhisperDesk_App;

internal sealed class RecorderHud : Window
{
    private readonly RecorderHudView _view;
    private readonly nint _hwnd;
    private bool _closing;
    private RecorderIndicatorState? _state;
    private RecorderIndicatorCommand? _dismissed;
    private long _lastPlacementCheck;
    private IndicatorBounds? _bounds;

    internal RecorderHud(Action<RecorderIndicatorCommand> invoke)
    {
        try
        {
            Title = "WhisperDesk recording";
            _view = new RecorderHudView(invoke);
            Content = _view;
            ((App)Application.Current).ApplyInitialWindowAppearance(this);
            _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            var presenter = OverlappedPresenter.CreateForToolWindow();
            presenter.IsAlwaysOnTop = true;
            presenter.IsResizable = false;
            presenter.SetBorderAndTitleBar(false, false);
            AppWindow.SetPresenter(presenter);
            AppWindow.IsShownInSwitchers = false;
            var style = GetWindowLongPtr(_hwnd, -20);
            if (style == 0 && Marshal.GetLastWin32Error() != 0) throw new Win32Exception();
            // Keep clicks as well as initial Show(false) from activating this tool.
            if (SetWindowLongPtr(_hwnd, -20, style | (nint)0x08000080) == 0 &&
                Marshal.GetLastWin32Error() != 0) throw new Win32Exception();
            if (!SetWindowPos(_hwnd, 0, 0, 0, 0, 0, 0x0037)) throw new Win32Exception();
            AppWindow.Closing += (_, args) =>
            {
                if (_closing) return;
                args.Cancel = true;
                // A close message never cancels capture or discards audio.
                if (_state is { Attention: true })
                {
                    _dismissed = _state.Primary;
                    AppWindow.Hide();
                }
            };
        }
        catch
        {
            _closing = true;
            base.Close();
            throw;
        }
    }

    internal new void Close() { _closing = true; base.Close(); }

    internal void DismissAttention(RecorderIndicatorCommand command)
    {
        if (_closing || _state is not { Attention: true } || _state.Primary != command) return;
        _dismissed = command;
        AppWindow.Hide();
    }

    internal void Render(RecorderSnapshot snapshot, RecorderIndicatorState state)
    {
        if (_closing) return;
        _state = state;
        if (!state.Attention) _dismissed = null;
        if (!state.Visible || (state.Attention && state.Primary == _dismissed))
        {
            if (AppWindow.IsVisible) AppWindow.Hide();
            return;
        }
        _view.Render(snapshot, state);
        if (!AppWindow.IsVisible)
        {
            Place(useForegroundMonitor: true);
            AppWindow.Show(false);
        }
        else if (Environment.TickCount64 - _lastPlacementCheck >= 1000)
            Place(useForegroundMonitor: false);
    }

    private void Place(bool useForegroundMonitor)
    {
        _lastPlacementCheck = Environment.TickCount64;
        var target = useForegroundMonitor ? GetForegroundWindow() : _hwnd;
        var area = DisplayArea.GetFromWindowId(Microsoft.UI.Win32Interop.GetWindowIdFromWindow(target),
            DisplayAreaFallback.Primary);
        var work = area.WorkArea;
        var outer = area.OuterBounds;
        // WorkArea offsets are relative to OuterBounds; native positions are global.
        var workX = outer.X + work.X;
        var workY = outer.Y + work.Y;
        if (useForegroundMonitor)
            AppWindow.Move(new PointInt32(workX + work.Width / 2, workY + work.Height / 2));
        var next = IndicatorBounds.Place(workX, workY, work.Width, work.Height, GetDpiForWindow(_hwnd));
        if (_bounds != next || useForegroundMonitor)
        {
            AppWindow.MoveAndResize(new RectInt32(next.X, next.Y, next.Width, next.Height));
            _bounds = next;
        }
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern nint GetWindowLongPtr(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern nint SetWindowLongPtr(nint hwnd, int index, nint value);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
}
