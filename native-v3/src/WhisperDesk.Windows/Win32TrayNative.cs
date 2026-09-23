using System.ComponentModel;
using System.Runtime.InteropServices;

namespace WhisperDesk.Windows;

public sealed class Win32TrayNative : ITrayNative
{
    private const uint NimAdd = 0x00000000;
    private const uint NimModify = 0x00000001;
    private const uint NimDelete = 0x00000002;
    private const uint NimSetFocus = 0x00000003;
    private const uint NimSetVersion = 0x00000004;
    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;
    private const uint NifShowTip = 0x00000080;
    private const uint NotifyIconVersion4 = 4;
    private const uint ImageIcon = 1;
    private const uint LrLoadFromFile = 0x00000010;
    private const uint MfString = 0x00000000;
    private const uint MfDisabled = 0x00000002;
    private const uint MfGray = 0x00000001;
    private const uint MfChecked = 0x00000008;
    private const uint MfSeparator = 0x00000800;
    private const uint TpmRightButton = 0x00000002;
    private const uint TpmNoNotify = 0x00000080;
    private const uint TpmRetCmd = 0x00000100;
    private const uint WmNull = 0x0000;
    private const int SmCxSmIcon = 49;
    private const int SmCySmIcon = 50;

    public uint RegisterTaskbarCreatedMessage()
    {
        var message = RegisterWindowMessageW("TaskbarCreated");
        if (message == 0) throw LastError("The taskbar restart message could not be registered.");
        return message;
    }

    public nint LoadIcon(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var width = GetSystemMetrics(SmCxSmIcon);
        var height = GetSystemMetrics(SmCySmIcon);
        var icon = LoadImageW(0, path, ImageIcon, width, height, LrLoadFromFile);
        if (icon == 0) throw LastError("The tray icon could not be loaded.");
        return icon;
    }

    public bool DestroyIcon(nint icon) => icon != 0 && DestroyIconNative(icon);

    public bool AddIcon(nint hwnd, uint iconId, uint callbackMessage, nint icon)
    {
        var data = CreateData(hwnd, iconId);
        data.Flags = NifMessage | NifIcon | NifTip | NifShowTip;
        data.CallbackMessage = callbackMessage;
        data.Icon = icon;
        data.Tip = "WhisperDesk";
        return ShellNotifyIconW(NimAdd, ref data);
    }

    public bool SetIconVersion4(nint hwnd, uint iconId)
    {
        var data = CreateData(hwnd, iconId);
        data.TimeoutOrVersion = NotifyIconVersion4;
        return ShellNotifyIconW(NimSetVersion, ref data);
    }

    public bool DeleteIcon(nint hwnd, uint iconId)
    {
        var data = CreateData(hwnd, iconId);
        return ShellNotifyIconW(NimDelete, ref data);
    }

    public void ReturnFocus(nint hwnd, uint iconId)
    {
        var data = CreateData(hwnd, iconId);
        _ = ShellNotifyIconW(NimSetFocus, ref data);
    }

    public TrayCommand ShowMenu(nint hwnd, uint iconId, IReadOnlyList<TrayMenuItem> items, int x, int y)
    {
        ArgumentNullException.ThrowIfNull(items);
        var menu = CreatePopupMenu();
        if (menu == 0) throw LastError("The tray menu could not be created.");

        try
        {
            var commands = new Dictionary<uint, TrayCommand>();
            for (var index = 0; index < items.Count; index++)
            {
                var item = items[index];
                if (item.Separator)
                {
                    if (!AppendMenuW(menu, MfSeparator, 0, null))
                        throw LastError("A tray menu separator could not be added.");
                    continue;
                }

                var commandId = checked((uint)index + 1);
                var flags = MfString | (item.Enabled ? 0 : MfDisabled | MfGray) | (item.Checked ? MfChecked : 0);
                if (!AppendMenuW(menu, flags, (nuint)commandId, item.Text))
                    throw LastError("A tray menu item could not be added.");
                commands.Add(commandId, item.Command);
            }

            ResolveMenuCoordinates(hwnd, iconId, ref x, ref y);
            _ = SetForegroundWindow(hwnd);
            uint selected;
            try
            {
                selected = TrackPopupMenuEx(menu, TpmRetCmd | TpmNoNotify | TpmRightButton,
                    x, y, hwnd, 0);
            }
            finally
            {
                _ = PostMessageW(hwnd, WmNull, 0, 0);
            }
            return commands.TryGetValue(selected, out var command) ? command : TrayCommand.None;
        }
        finally
        {
            if (!DestroyMenu(menu)) throw LastError("The tray menu could not be destroyed.");
        }
    }

    private static void ResolveMenuCoordinates(nint hwnd, uint iconId, ref int x, ref int y)
    {
        if (x != -1 || y != -1) return;
        var identifier = new NotifyIconIdentifier
        {
            Size = (uint)Marshal.SizeOf<NotifyIconIdentifier>(),
            Window = hwnd,
            Id = iconId
        };
        if (ShellNotifyIconGetRect(ref identifier, out var rect) >= 0 &&
            (rect.Left != 0 || rect.Top != 0 || rect.Right != 0 || rect.Bottom != 0))
        {
            x = rect.Left + (rect.Right - rect.Left) / 2;
            y = rect.Top + (rect.Bottom - rect.Top) / 2;
            return;
        }

        if (!GetCursorPos(out var cursor)) throw LastError("The tray menu position could not be determined.");
        x = cursor.X;
        y = cursor.Y;
    }

    private static NotifyIconData CreateData(nint hwnd, uint iconId) => new()
    {
        Size = (uint)Marshal.SizeOf<NotifyIconData>(),
        Window = hwnd,
        Id = iconId,
        Tip = string.Empty,
        Info = string.Empty,
        InfoTitle = string.Empty
    };

    private static Win32Exception LastError(string message) =>
        new(Marshal.GetLastWin32Error(), message);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        internal uint Size;
        internal nint Window;
        internal uint Id;
        internal uint Flags;
        internal uint CallbackMessage;
        internal nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string Tip;
        internal uint State;
        internal uint StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] internal string Info;
        internal uint TimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] internal string InfoTitle;
        internal uint InfoFlags;
        internal Guid GuidItem;
        internal nint BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NotifyIconIdentifier
    {
        internal uint Size;
        internal nint Window;
        internal uint Id;
        internal Guid GuidItem;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { internal int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { internal int X, Y; }

    [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShellNotifyIconW(uint message, ref NotifyIconData data);

    [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconGetRect", SetLastError = true)]
    private static extern int ShellNotifyIconGetRect(ref NotifyIconIdentifier identifier, out NativeRect rect);

    [DllImport("user32.dll", EntryPoint = "RegisterWindowMessageW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterWindowMessageW(string message);

    [DllImport("user32.dll", EntryPoint = "LoadImageW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint LoadImageW(nint instance, string name, uint type, int width, int height, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetSystemMetrics")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll", EntryPoint = "DestroyIcon", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIconNative(nint icon);

    [DllImport("user32.dll", EntryPoint = "CreatePopupMenu", SetLastError = true)]
    private static extern nint CreatePopupMenu();

    [DllImport("user32.dll", EntryPoint = "AppendMenuW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenuW(nint menu, uint flags, nuint item, string? text);

    [DllImport("user32.dll", EntryPoint = "DestroyMenu", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(nint menu);

    [DllImport("user32.dll", EntryPoint = "TrackPopupMenuEx", SetLastError = true)]
    private static extern uint TrackPopupMenuEx(nint menu, uint flags, int x, int y, nint owner, nint parameters);

    [DllImport("user32.dll", EntryPoint = "SetForegroundWindow", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint hwnd);

    [DllImport("user32.dll", EntryPoint = "PostMessageW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(nint hwnd, uint message, nint wParam, nint lParam);

    [DllImport("user32.dll", EntryPoint = "GetCursorPos", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);
}
