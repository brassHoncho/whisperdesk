using Microsoft.UI.Xaml;
using Microsoft.UI.Windowing;
using System.Runtime.InteropServices;
using Windows.Graphics;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace WhisperDesk_App;

/// <summary>
/// The settings surface. Hiding this window leaves the resident session alive.
/// </summary>
public sealed partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        SizeInitialSettingsWindow();

        // Navigate the root frame to the main page on startup.
        RootFrame.Navigate(typeof(MainPage));
        AppWindow.Closing += Closing;
        AppWindow.Changed += (_, args) =>
        {
            if (args.DidVisibilityChange) SettingsPage?.SettingsVisibilityChanged();
        };
    }
    private void SizeInitialSettingsWindow()
    {
        // AppWindow coordinates are physical pixels; XAML layout uses DIPs.
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var scale = Math.Max(96, GetDpiForWindow(hwnd)) / 96d;
        var display = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        var work = display.WorkArea;
        var margin = (int)Math.Round(16 * scale);
        var width = Math.Min((int)Math.Round(1000 * scale), Math.Max(1, work.Width - 2 * margin));
        var height = Math.Min((int)Math.Round(720 * scale), Math.Max(1, work.Height - 2 * margin));
        AppWindow.MoveAndResize(new RectInt32(
            display.OuterBounds.X + work.X + (work.Width - width) / 2,
            display.OuterBounds.Y + work.Y + (work.Height - height) / 2, width, height));
    }
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
    internal MainPage? SettingsPage => RootFrame.Content as MainPage;
    internal void CompleteExit() { _closeReady = true; Close(); }
    private bool _closeReady;
    private void Closing(Microsoft.UI.Windowing.AppWindow sender, Microsoft.UI.Windowing.AppWindowClosingEventArgs args)
    {
        if (_closeReady) return;
        args.Cancel = true;
        try { ((App)Application.Current).HideSettings(); }
        catch { Title = "WhisperDesk — Settings could not be hidden"; }
    }
}
