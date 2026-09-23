using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WhisperDesk.Core;

namespace WhisperDesk_App;

public sealed partial class MainPage
{
    private bool _appearanceSaving;
    private bool _appearanceInitializing;
    internal Window? IndicatorWindow => _hud;
    private bool AppearanceAvailable => !_terminal && !_loading && _startupSucceeded &&
        _appSession.AppearanceLoaded && !_dataBusy && !_legacyReconciliationBlocked &&
        !SettingsNavigationBlocked && !_appearanceSaving;

    private void InitializeAppearanceControls()
    {
        _appearanceInitializing = true;
        try { AppearanceThemeBox.SelectedIndex = (int)_appSession.Appearance.Theme; }
        finally { _appearanceInitializing = false; }
        AppearanceStatusText.Text = _appSession.Appearance.Recognized
            ? "Applies to Settings, the recording indicator, and the clipboard palette."
            : "The saved appearance is not recognized. Following Windows until you explicitly save a new choice.";
        try { ((App)Application.Current).ApplyAppearance(); }
        catch { ShowAppearanceRefreshFailure(); }
    }

    private async void AppearanceTheme_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_appearanceInitializing || _loading || AppearanceThemeBox.SelectedIndex < 0) return;
        await SaveAppearanceAsync((AppearanceTheme)AppearanceThemeBox.SelectedIndex);
    }

    private void RefreshAppearanceControls()
    {
        if (AppearanceThemeBox is null) return;
        AppearanceThemeBox.IsEnabled = SaveAppearanceButton.IsEnabled = AppearanceAvailable;
    }

    internal void ShowAppearanceRefreshFailure()
    {
        if (!_terminal && AppearanceStatusText is not null)
            AppearanceStatusText.Text = "The saved appearance could not be applied to every window. Restart WhisperDesk to try again.";
    }

    private async void SaveAppearance_Click(object sender, RoutedEventArgs e)
    {
        if (AppearanceThemeBox.SelectedIndex is >= 0 and <= 2)
            await SaveAppearanceAsync((AppearanceTheme)AppearanceThemeBox.SelectedIndex);
    }

    private async Task SaveAppearanceAsync(AppearanceTheme theme)
    {
        using var work = _lifetime.Enter();
        if (work is null || !AppearanceAvailable) return;
        _appearanceSaving = true;
        RefreshAppearanceControls();
        AppearanceStatusText.Text = "Saving appearance…";
        var saved = false;
        try
        {
            saved = await _appSession.SaveAppearanceAsync(theme);
            if (_terminal) return;
            if (!saved)
            {
                RestoreSavedAppearanceSelection();
                AppearanceStatusText.Text = "Appearance could not be saved because local data is busy. The saved choice is still in use.";
                return;
            }
            ((App)Application.Current).ApplyAppearance();
            AppearanceStatusText.Text = "Appearance applied and saved. High contrast follows Windows accessibility settings.";
        }
        catch
        {
            RestoreSavedAppearanceSelection();
            if (!_terminal) AppearanceStatusText.Text = saved
                ? "Appearance saved, but a window could not refresh. Restart WhisperDesk to apply it."
                : "Appearance could not be saved. Your previous choice is still in use.";
        }
        finally { _appearanceSaving = false; if (!_terminal) RefreshAppearanceControls(); }
    }

    private void RestoreSavedAppearanceSelection()
    {
        _appearanceInitializing = true;
        try { AppearanceThemeBox.SelectedIndex = (int)_appSession.Appearance.Theme; }
        finally { _appearanceInitializing = false; }
    }
}
