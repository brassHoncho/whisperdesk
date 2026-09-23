using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using WhisperDesk.Windows;

namespace WhisperDesk_App;

public static class Program
{
    internal static ResidentActivationFlow Activations { get; } = new();
    internal static ResidentInstanceIdentity? LaunchIdentity { get; private set; }
    internal static string? StartupError { get; private set; }

    [STAThread]
    private static int Main(string[] args)
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
#if WHISPERDESK_VAD_ENGINEERING_PREVIEW
        const bool vadCapable = true;
#else
        const bool vadCapable = false;
#endif
#if WHISPERDESK_INSERTION_ENGINEERING_PREVIEW
        const bool insertionCapable = true;
#else
        const bool insertionCapable = false;
#endif
        LaunchIdentity = ResidentInstanceIdentity.Resolve(Environment.GetCommandLineArgs(), vadCapable, insertionCapable,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WhisperDesk"));
        ResidentRootLease? rootLease = null;
        AppInstance? registered = null;
        try
        {
            if (LaunchIdentity.Accepted)
            {
                if (!LaunchIdentity.IsSmoke)
                {
                    var current = AppInstance.GetCurrent();
                    // Subscribe before claiming the key: another process may redirect immediately.
                    current.Activated += OnActivated;
                    registered = current;
                    var owner = AppInstance.FindOrRegisterForKey("WhisperDesk.Native." + LaunchIdentity.InstanceKey);
                    if (!owner.IsCurrent)
                    {
                        var arguments = current.GetActivatedEventArgs();
                        ResidentRedirectWait.Run(() => owner.RedirectActivationToAsync(arguments).AsTask());
                        return 0; // No XAML, settings, recorder or store in a redirected process.
                    }
                }
                rootLease = ResidentRootLease.TryAcquire(LaunchIdentity.InstanceKey!, LaunchIdentity.DataRoot!);
                if (rootLease is null)
                    StartupError = "WhisperDesk is already using this data folder in another running build or test. Close that instance before trying again.";
            }
            else StartupError = LaunchIdentity.Error;
        }
        catch (Exception error)
        {
            // Registration/redirection failure is never permission to create a second session.
            StartupError = "WhisperDesk could not connect to its running instance. No new recording session was started. " + error.Message;
        }

        try
        {
            Application.Start(parameters =>
            {
                var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
                SynchronizationContext.SetSynchronizationContext(context);
                _ = new App();
            });
            return StartupError is null ? 0 : 1;
        }
        finally
        {
            Activations.Close();
            if (registered is not null) registered.Activated -= OnActivated;
            rootLease?.Dispose();
            // Keep SDK registration until process termination, including failed cleanup.
        }
    }

    private static void OnActivated(object? sender, AppActivationArguments args)
    {
        if (args.Kind == ExtendedActivationKind.Launch) Activations.Request();
    }

}
