using Microsoft.UI.Dispatching;

namespace WhisperDesk_App;

public partial class App
{
    private bool _activationAttached;

    private void AttachResidentActivation()
    {
        if (_activationAttached) return;
        _activationAttached = true;
        var dispatcher = DispatcherQueue.GetForCurrentThread();
        Program.Activations.Attach(action => dispatcher.TryEnqueue(() => action()), RevealExistingInstance);
    }

    private void RevealExistingInstance()
    {
        try
        {
            EnsureSettingsVisible();
            if (Session?.Lifetime.IsClosing != true)
                (_window as MainWindow)?.SettingsPage?.OpenTraySettings();
        }
        catch (Exception error)
        {
            if (_window is not null) _window.Title = "WhisperDesk — activation needs attention: " + error.Message;
        }
    }
}
