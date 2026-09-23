namespace WhisperDesk.Windows;

/// <summary>A native notification icon and conventional command menu on the resident UI thread.</summary>
public sealed class ResidentTrayMenu : IDisposable
{
    public const uint CallbackMessage = 0x8000 + 0x574;
    public const uint IconId = 1;
    private const uint WmNcDestroy = 0x0082;
    private const uint WmContextMenu = 0x007b;
    private const uint NinSelect = 0x0400;
    private const uint NinKeySelect = 0x0401;
    private const nuint SubclassId = 0x57445452;
    private static readonly object RootGate = new();
    private static readonly Dictionary<nint, ResidentTrayMenu> NativeRoots = [];
    private readonly int _ownerThread = Environment.CurrentManagedThreadId;
    private readonly string _iconPath;
    private readonly ITrayNative _native;
    private readonly IHotkeyNative _messages;
    private readonly IHotkeyDispatcher _dispatcher;
    private readonly Func<TrayMenuState> _readState;
    private readonly Action<TrayCommand> _execute;
    private readonly Action<string> _attention;
    private readonly Func<bool> _isClosing;
    private readonly HotkeySubclassCallback _callback;
    private nint _hwnd, _icon;
    private uint _taskbarCreated;
    private bool _installed, _added, _version4, _terminal, _menuOpen;
    private long _generation;

    public bool Available => _added && _version4 && !_terminal && _hwnd != 0;

    public ResidentTrayMenu(nint hwnd, string iconPath, IHotkeyDispatcher dispatcher,
        Func<TrayMenuState> readState, Action<TrayCommand> execute, Action<string> attention,
        Func<bool> isClosing, ITrayNative? native = null, IHotkeyNative? messages = null)
    {
        if (hwnd == 0) throw new ArgumentException("A resident window is required.", nameof(hwnd));
        _hwnd = hwnd;
        _iconPath = iconPath;
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _readState = readState ?? throw new ArgumentNullException(nameof(readState));
        _execute = execute ?? throw new ArgumentNullException(nameof(execute));
        _attention = attention ?? throw new ArgumentNullException(nameof(attention));
        _isClosing = isClosing ?? throw new ArgumentNullException(nameof(isClosing));
        _native = native ?? new Win32TrayNative();
        _messages = messages ?? new Win32HotkeyNative();
        _callback = WindowMessage;
    }

    public bool Install()
    {
        AssertOwner();
        try { return InstallCore(); }
        catch (Exception error)
        {
            Report("Tray access is unavailable. Settings remains open. " + error.Message);
            return false;
        }
    }

    private bool InstallCore()
    {
        if (_terminal || _isClosing()) return false;
        if (_installed) return Available;
        _taskbarCreated = _native.RegisterTaskbarCreatedMessage();
        if (_taskbarCreated == 0 || !_messages.InstallSubclass(_hwnd, _callback, SubclassId))
        {
            Report("The tray message handler could not start. Settings remains available; restart WhisperDesk to try again.");
            return false;
        }
        _installed = true;
        lock (RootGate) NativeRoots.Add(_hwnd, this);
        return AddIcon();
    }

    private bool AddIcon()
    {
        if (_icon == 0) _icon = _native.LoadIcon(_iconPath);
        if (_icon == 0 || !_native.AddIcon(_hwnd, IconId, CallbackMessage, _icon))
        {
            Report("The tray icon is unavailable. Use the open Settings window; WhisperDesk will retry when Explorer restarts.");
            return false;
        }
        _added = true;
        _version4 = _native.SetIconVersion4(_hwnd, IconId);
        if (!_version4)
        {
            if (_native.DeleteIcon(_hwnd, IconId)) _added = false;
            Report("The tray icon could not enable keyboard and menu support. Use Settings and restart WhisperDesk.");
        }
        return Available;
    }

    private nint WindowMessage(nint hwnd, uint message, nint wParam, nint lParam)
    {
        if (message == WmNcDestroy)
        {
            var unexpected = !_terminal && !_isClosing();
            _terminal = true;
            _generation++;
            var result = Forward(hwnd, message, wParam, lParam);
            try
            {
                if (_added) _native.DeleteIcon(hwnd, IconId);
                if (_icon != 0 && _native.DestroyIcon(_icon)) _icon = 0;
            }
            catch { /* Session retirement still owns any unreleased icon handle. */ }
            _added = _version4 = _installed = false;
            _hwnd = 0;
            lock (RootGate) NativeRoots.Remove(hwnd);
            if (unexpected) Report("Tray access was interrupted. Settings is open; restart WhisperDesk to restore tray access.");
            return result;
        }
        try
        {
            if (!_terminal && !_isClosing() && _installed && message == _taskbarCreated)
            {
                // Explorer discarded the previous registration. Reuse our HWND/ID,
                // and negotiate v4 again for each successful add.
                _generation++;
                _added = _version4 = false;
                AddIcon();
                return 0;
            }
            if (message == CallbackMessage)
            {
                var packed = unchecked((uint)(long)lParam);
                var notification = packed & 0xffff;
                if (Available && !_isClosing() && packed >> 16 == IconId &&
                    notification is WmContextMenu or NinSelect or NinKeySelect)
                {
                    var point = unchecked((uint)(long)wParam);
                    // v4 does not define wParam coordinates for WM_CONTEXTMENU.
                    // Resolve that path from the notification icon's actual rect.
                    if (notification == WmContextMenu) ShowMenu(-1, -1);
                    else ShowMenu(unchecked((short)(point & 0xffff)), unchecked((short)(point >> 16)));
                }
                return 0;
            }
        }
        catch (Exception error) { Report("The tray menu could not complete: " + error.Message); }
        return Forward(hwnd, message, wParam, lParam);
    }

    private void ShowMenu(int x, int y)
    {
        if (_menuOpen) return;
        _menuOpen = true;
        var generation = _generation;
        try
        {
            var items = _readState().Items();
            var selected = _native.ShowMenu(_hwnd, IconId, items, x, y);
            if (selected == TrayCommand.None || !items.Any(item => item.Enabled && !item.Separator && item.Command == selected)) return;
            // Native popup processing has returned before any asynchronous command
            // runs. Revalidate explicit intent; stale Start must never become Stop.
            if (!_dispatcher.TryEnqueue(() =>
            {
                if (!Available || _isClosing() || generation != _generation) return;
                try { if (_readState().Allows(selected)) _execute(selected); }
                catch (Exception error) { Report("The tray command could not complete: " + error.Message); }
            })) Report("The tray command could not reach WhisperDesk. Use Settings to continue.");
        }
        finally
        {
            _menuOpen = false;
            if (Available) _native.ReturnFocus(_hwnd, IconId);
        }
    }

    public void Dispose()
    {
        AssertOwner();
        _terminal = true;
        _generation++;
        var failures = new List<string>();
        if (_added)
        {
            if (_native.DeleteIcon(_hwnd, IconId)) _added = _version4 = false;
            else failures.Add("the tray icon could not be removed");
        }
        // If shell deletion failed, retain NCDESTROY observation so no retry can
        // use this HWND after Windows recycles it for another window.
        if (_installed && !_added)
        {
            if (_messages.RemoveSubclass(_hwnd, _callback, SubclassId))
            {
                _installed = false;
                lock (RootGate) NativeRoots.Remove(_hwnd);
                _hwnd = 0;
            }
            else failures.Add("the dormant tray callback will remain until window destruction");
        }
        if (_icon != 0)
        {
            if (_native.DestroyIcon(_icon)) _icon = 0;
            else failures.Add("the tray image handle could not be released");
        }
        if (failures.Count > 0) throw new IOException("Tray cleanup needs attention: " + string.Join("; ", failures) + ".");
    }

    private nint Forward(nint hwnd, uint message, nint wParam, nint lParam)
    {
        try { return _messages.DefSubclassProc(hwnd, message, wParam, lParam); }
        catch { return 0; }
    }

    private void Report(string message)
    {
        try { _dispatcher.TryEnqueue(() => { try { if (!_isClosing()) _attention(message); } catch { } }); }
        catch { /* An unavailable dispatcher cannot safely activate any UI. */ }
    }

    private void AssertOwner()
    {
        if (Environment.CurrentManagedThreadId != _ownerThread)
            throw new InvalidOperationException("The tray must be accessed on its owning UI thread.");
    }
}
