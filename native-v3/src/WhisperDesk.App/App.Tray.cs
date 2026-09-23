using Microsoft.UI.Windowing;
using WhisperDesk.Windows;

namespace WhisperDesk_App;

public partial class App
{
    private readonly NativeExitFlow _exit = new();
    private readonly NativeExitRequest _exitRequest = new();

    private TrayMenuState ReadTrayState() => (_window as MainWindow)?.SettingsPage?.GetTrayState()
        ?? new(TrayCommand.StartRecording, false, UnavailableReason: "WhisperDesk is starting…");

    private async void ExecuteTrayCommand(TrayCommand command)
    {
        try
        {
            // Exit must not take a lifetime lease that its own shutdown would await.
            if (command == TrayCommand.Exit) { await RequestExitAsync(); return; }
            using var work = Session?.Lifetime.Enter();
            if (work is null) return;
            if (command == TrayCommand.Settings) { OpenSettings(); return; }
            if (command == TrayCommand.Clipboard) { await OpenPaletteAsync(); return; }
            if (_window is MainWindow window && window.SettingsPage is { } page)
            {
                if (command is TrayCommand.PauseShortcuts or TrayCommand.ResumeShortcuts)
                { page.ExecuteShortcutPause(command); return; }
                await page.ExecuteTrayRecordingAsync(command);
            }
        }
        catch (Exception error)
        {
            if (Session?.Lifetime.IsClosing == true)
            {
                if (_window is not null) { _window.Title = "WhisperDesk — cleanup needs attention: " + error.Message; _window.Activate(); }
            }
            else ShowTrayAttention(error.Message);
        }
    }

    private void OpenSettings()
    {
        EnsureSettingsVisible();
        (_window as MainWindow)?.SettingsPage?.OpenTraySettings();
    }

    internal void EnsureSettingsVisible()
    {
        DismissPalette();
        if (_window is MainWindow window)
        {
            if (window.AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
                presenter.Restore();
            window.AppWindow.Show();
            window.Activate();
        }
        else _window?.Activate();
    }

    private void ShowTrayAttention(string message)
    {
        EnsureSettingsVisible();
        (_window as MainWindow)?.SettingsPage?.ShowTrayAttention(message);
    }

    internal bool SettingsVisible => _window?.AppWindow.IsVisible == true;

    internal void HideSettings()
    {
        if (_window is not MainWindow window) return;
        var flow = new NativeSettingsVisibility(window.AppWindow.Hide, EnsureSettingsVisible,
            message => window.SettingsPage?.ShowSettingsVisibilityAttention(message));
        flow.TryHide(window.SettingsPage?.GetSettingsHideState(Session?.TrayMenu?.Available == true)
            ?? new(true, false, false));
    }

    internal Task RequestExitAsync() => _exitRequest.RunAsync(
        () => (_window as MainWindow)?.SettingsPage?.ConfirmExitAsync() ?? Task.FromResult(true),
        CommitExitAsync);

    private async Task CommitExitAsync()
    {
        BeginPaletteShutdown();
        // Exit may need retained-audio/cleanup acknowledgement on the page's XamlRoot.
        // Reveal the existing owner before shutdown can await any such interaction.
        try { EnsureSettingsVisible(); }
        catch { /* A window presentation fault must not skip recorder shutdown. */ }
        var outcome = await _exit.RunAsync(
            () => _settingsShutdown?.Invoke() ?? Task.CompletedTask,
            StopRecorderForExitAsync,
            () => Session?.RetireResourcesAsync() ?? Task.CompletedTask);
        try { await ClosePaletteWindowAsync(); }
        catch (Exception error)
        {
            outcome = new(false, outcome.RecorderStopped,
                string.Join(Environment.NewLine, new[] { outcome.Attention, "Clipboard cleanup: " + error.Message }
                    .Where(message => !string.IsNullOrWhiteSpace(message))));
        }
        if (outcome.Completed)
        {
            if (_window is MainWindow window) window.CompleteExit();
            else _window?.Close();
            return;
        }
        if (_window is not null)
        {
            _window.Title = "WhisperDesk — cleanup needs attention";
            _window.AppWindow.Show();
            _window.Activate();
        }
        (_window as MainWindow)?.SettingsPage?.ShowExitAttention(outcome);
    }

    private async Task StopRecorderForExitAsync()
    {
        if (Session is not { } session) return;
        // A page failure may precede its usual shortcut retirement. Stop admission
        // without destroying the HWND needed by outstanding RightCtrl observers.
        await NativeExitFlow.StopInputsAsync(
            () => session.StopRecorderAsync(),
            () => session.InputHost?.StopShortcuts());
    }
}
