using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Dispatching;
using WhisperDesk.Windows;

namespace WhisperDesk_App;

public partial class App : Application
{
    private Window? _window;
    private Func<Task>? _settingsShutdown;
    internal Window? MainWindow => _window;
    internal NativeAppSession? Session { get; private set; }
    internal RecorderVadLaunchResult RecorderVadLaunch { get; private set; } = new(true, false, null, null, null);
    internal InsertionPreviewLaunchResult InsertionLaunch { get; private set; } = new(true, false, null, null);
    public App() => InitializeComponent();
    internal void RegisterSettingsShutdown(Func<Task> shutdown)
    {
        if (_settingsShutdown is not null) throw new InvalidOperationException("A settings surface is already attached.");
        _settingsShutdown = shutdown ?? throw new ArgumentNullException(nameof(shutdown));
    }
    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        // A resident session's launch profile is immutable. Do not reparse another
        // activation into different preview/data-root facts while it is running.
        if (Session is not null) { RevealExistingInstance(); return; }
        var commandLine = Environment.GetCommandLineArgs();
        if (Program.StartupError is { } startupError)
        {
            if (Program.LaunchIdentity?.IsSmoke == true)
            {
                var failure = SmokeOptions.Parse(commandLine) with { IsSmoke = true, Options = null, Error = startupError };
                Environment.Exit(await SmokeRunner.WriteArgumentFailureAsync(failure));
                return;
            }
            ShowRecorderLaunchError(startupError, "No additional recording session or local data was opened.");
            return;
        }
#if WHISPERDESK_INSERTION_ENGINEERING_PREVIEW
        const bool insertionCapable = true;
#else
        const bool insertionCapable = false;
#endif
        InsertionLaunch = InsertionPreviewLaunch.Parse(commandLine, insertionCapable,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WhisperDesk"));
        if (!InsertionLaunch.Accepted)
        {
            ShowRecorderLaunchError(InsertionLaunch.Error ?? "The controlled insertion preview could not start.");
            return;
        }
#if WHISPERDESK_VAD_ENGINEERING_PREVIEW
        const bool previewCapableBuild = true;
#else
        const bool previewCapableBuild = false;
#endif
        RecorderVadLaunch = RecorderVadAppFlow.ValidateLaunch(commandLine, previewCapableBuild,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WhisperDesk"));
        if (!RecorderVadLaunch.Accepted)
        {
            ShowRecorderLaunchError(RecorderVadLaunch.Error ?? "The requested recorder preview could not start.");
            return;
        }

        var parsed = SmokeOptions.Parse(commandLine);
        if (parsed.IsSmoke)
        {
            Environment.Exit(parsed.Options is not null
                ? await SmokeRunner.RunAsync(parsed.Options)
                : await SmokeRunner.WriteArgumentFailureAsync(parsed));
            return;
        }
        try
        {
            var root = Program.LaunchIdentity?.DataRoot ?? (RecorderVadLaunch.EngineeringPreview ? RecorderVadLaunch.DataRoot
                : InsertionLaunch.Enabled ? InsertionLaunch.DataRoot : CommandLineDataRoot(commandLine));
            Session = new NativeAppSession(root, RecorderVadLaunch.EngineeringPreview,
                RecorderVadLaunch.EngineeringPreview ? RecorderVadLaunch.RuntimeParent : null);
            var session = Session;
            session.CreateResidentInput(() => new ResidentInputHost(
                new UiHotkeyDispatcher(DispatcherQueue.GetForCurrentThread()), new UiHotkeyTimer(),
                () => session.Lifetime.IsClosing));
            _window = new MainWindow();
            InitializeAppearance();
            AttachResidentActivation();
            var tray = session.CreateTrayMenu(() => new ResidentTrayMenu(session.InputHost!.Handle,
                Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"), session.InputHost.Dispatcher,
                ReadTrayState, ExecuteTrayCommand, ShowTrayAttention, () => session.Lifetime.IsClosing));
            tray.Install(); // The session already owns partial registration/cleanup.
            var page = ((MainWindow)_window).SettingsPage
                ?? throw new InvalidOperationException("The Settings surface could not initialize.");
            var startup = await page.InitializeAsync();
#if WHISPERDESK_VAD_ENGINEERING_PREVIEW || WHISPERDESK_INSERTION_ENGINEERING_PREVIEW || WHISPERDESK_GRAMMAR_ENGINEERING_PREVIEW || WHISPERDESK_VOICE_EDIT_ENGINEERING_PREVIEW
            const bool engineeringPreview = true;
#else
            const bool engineeringPreview = false;
#endif
            if (session.Lifetime.IsClosing) return;
            if (startup.ShouldShowSettings(false, tray.Available, engineeringPreview)) EnsureSettingsVisible();
            // An explicit Settings request or attention during initialization stays
            // visible. Successful completion never hides an already-open window.
            if (SettingsVisible) page.PresentStartup(startup);
        }
        catch (Exception error)
        {
            // Even a partially constructed page borrows App-owned resources. Retire
            // them when window construction fails rather than losing their owner.
            try
            {
                // Registered before page timers/Loaded work can start, even when
                // MainWindow construction has not returned its reference yet.
                if (_settingsShutdown is not null) await _settingsShutdown();
                if (Session is not null) await Session.RetireResourcesAsync();
            }
            catch (Exception cleanupError)
            {
                var cleanupDetail = cleanupError.Message;
                // A failed page save/cancellation must not skip the independent
                // recorder stop. Do not wait for a UI drain whose cleanup failed.
                if (Session is not null)
                {
                    _ = Session.BeginShutdown(); // Close admission; failed UI cleanup cannot safely await its drain here.
                    try { await Session.StopRecorderAsync(); }
                    catch (Exception stopError) { cleanupDetail += " Recorder cleanup: " + stopError.Message; }
                }
                ShowRecorderLaunchError("WhisperDesk could not open: " + error.Message +
                    " Cleanup also needs attention: " + cleanupDetail,
                    "Recording commands are disabled. Existing local data has not been discarded.");
                return;
            }
            ShowRecorderLaunchError("WhisperDesk could not open: " + error.Message,
                "Recording is stopped. Existing local data has not been discarded.");
        }
    }

    private static string? CommandLineDataRoot(string[] arguments)
    {
        var index = Array.IndexOf(arguments, "--data-root");
        return index >= 0 && index + 1 < arguments.Length ? arguments[index + 1] : null;
    }

    private void ShowRecorderLaunchError(string message, string detail = "No recording or local data was opened.")
    {
        _window = new Window { Title = "WhisperDesk — launch unavailable" };
        _window.Content = new Border
        {
            Padding = new Thickness(28),
            Child = new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    new TextBlock { Text = "WhisperDesk could not start", FontSize = 24, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold },
                    new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                    new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap }
                }
            }
        };
        _window.Activate();
        AttachResidentActivation();
    }
}
