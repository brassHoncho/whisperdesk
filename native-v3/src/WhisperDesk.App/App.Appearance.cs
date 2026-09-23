using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.UI.ViewManagement;
using WhisperDesk.Core;

namespace WhisperDesk_App;

public partial class App
{
    private UISettings? _appearanceUiSettings;
    private AccessibilitySettings? _appearanceAccessibility;
    private readonly ResidentActivationFlow _appearanceUpdates = new();

    private void InitializeAppearance()
    {
        if (_window is not null) _window.Closed += (_, _) => CloseAppearance();
        try
        {
            _appearanceUiSettings = new();
            _appearanceAccessibility = new();
            var dispatcher = DispatcherQueue.GetForCurrentThread();
            _appearanceUpdates.Attach(action => dispatcher.TryEnqueue(() => action()), RefreshAppearance);
            _appearanceUiSettings.ColorValuesChanged += AppearanceColorsChanged;
            _appearanceAccessibility.HighContrastChanged += AppearanceContrastChanged;
            RefreshAppearance();
        }
        catch { (_window as MainWindow)?.SettingsPage?.ShowAppearanceRefreshFailure(); }
    }

    private void AppearanceColorsChanged(UISettings sender, object args) => QueueAppearanceRefresh();
    private void AppearanceContrastChanged(AccessibilitySettings sender, object args) => QueueAppearanceRefresh();

    private void QueueAppearanceRefresh()
    {
        try { _appearanceUpdates.Request(); }
        catch { /* A retiring dispatcher must not fault a Windows event callback. */ }
    }

    private void CloseAppearance()
    {
        _appearanceUpdates.Close();
        try { if (_appearanceUiSettings is not null) _appearanceUiSettings.ColorValuesChanged -= AppearanceColorsChanged; }
        catch { /* The closed coalescer already makes late callbacks inert. */ }
        try { if (_appearanceAccessibility is not null) _appearanceAccessibility.HighContrastChanged -= AppearanceContrastChanged; }
        catch { /* Event detachment cannot prevent the window from closing. */ }
    }

    internal void ApplyInitialWindowAppearance(Window window)
    {
        try { ApplyWindowAppearance(window); }
        catch { (_window as MainWindow)?.SettingsPage?.ShowAppearanceRefreshFailure(); }
    }

    internal void ApplyWindowAppearance(Window window)
    {
        var preference = Session?.Appearance.Theme ?? AppearanceTheme.System;
        var dark = preference == AppearanceTheme.Dark;
        if (preference == AppearanceTheme.System)
        {
            // Windows' documented foreground-color test reflects its app color mode.
            var foreground = (_appearanceUiSettings ??= new()).GetColorValue(UIColorType.Foreground);
            dark = 5 * foreground.G + 2 * foreground.R + foreground.B > 8 * 128;
        }
        if (window.Content is FrameworkElement root)
            root.RequestedTheme = dark ? ElementTheme.Dark : ElementTheme.Light;
        if (AppWindowTitleBar.IsCustomizationSupported())
            window.AppWindow.TitleBar.PreferredTheme =
                _appearanceAccessibility is null || _appearanceAccessibility.HighContrast || preference == AppearanceTheme.System
                    ? TitleBarTheme.UseDefaultAppMode : dark ? TitleBarTheme.Dark : TitleBarTheme.Light;
    }

    internal void ApplyAppearance()
    {
        if (Session is not { Lifetime.IsClosing: false }) return;
        // A failed surface must not prevent refreshing the remaining surfaces.
        List<Exception>? errors = null;
        foreach (var window in new[] { _window, _paletteWindow, (_window as MainWindow)?.SettingsPage?.IndicatorWindow })
        {
            if (window is null) continue;
            try { ApplyWindowAppearance(window); }
            catch (Exception error) { (errors ??= []).Add(error); }
        }
        if (errors is not null) throw new AggregateException(errors);
    }

    private void RefreshAppearance()
    {
        try { ApplyAppearance(); }
        catch { (_window as MainWindow)?.SettingsPage?.ShowAppearanceRefreshFailure(); }
    }
}
