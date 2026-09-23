using WhisperDesk.Core;
using WhisperDesk.Windows;

namespace WhisperDesk_App;

/// <summary>
/// Application-owned resources, independent of a settings page's construction.
/// UI command orchestration still migrates separately; construction never starts capture.
/// </summary>
internal sealed class NativeAppSession
{
    private readonly object _gate = new();
    private Task? _initialization;
    private Task? _retirement;
    private bool _settingsSurfaceClaimed;
    private Task _microphoneStop = Task.CompletedTask;

    internal AppPaths Paths { get; }
    internal NativeStore Store { get; }
    internal NativeRecorderComposition Recorder { get; }
    internal LiveRecorderCoordinator Sessions => Recorder.Coordinator;
    internal RecorderProviderCache Providers { get; } = new();
    internal NativeRecordingState RecordingState { get; } = new();
    internal NativeAppearance Appearance { get; private set; } = NativeAppearance.Read(null);
    internal bool AppearanceLoaded { get; private set; }
    // Session-only, UI-dispatcher-owned. Never written to saved preferences.
    internal bool ShortcutsPaused { get; set; }
    internal ResidentInputHost? InputHost { get; private set; }
    internal ResidentTrayMenu? TrayMenu { get; private set; }
    internal MicrophoneInventoryObserver? MicrophoneInventory { get; private set; }
    internal string? MicrophoneRecommendation { get; private set; }
    internal event Action? MicrophonesChanged;
    internal TerminalOperations Lifetime { get; } = new();
    internal SemaphoreSlim RecorderGate { get; } = new(1, 1);
    internal SemaphoreSlim SettingsGate { get; } = new(1, 1);
    internal SemaphoreSlim DataGate { get; } = new(1, 1);
    internal bool VadEngineeringPreview { get; }
    internal string? VadRuntimeParent { get; }

    internal NativeAppSession(string? dataRoot, bool vadEngineeringPreview, string? vadRuntimeParent,
        Func<IRecorderSource>? sourceFactory = null)
    {
#if !WHISPERDESK_VAD_ENGINEERING_PREVIEW
        if (vadEngineeringPreview) throw new InvalidOperationException("This application cannot create a VAD engineering session.");
#endif
        if (!vadEngineeringPreview && vadRuntimeParent is not null)
            throw new ArgumentException("An ordinary session cannot use an engineering runtime directory.", nameof(vadRuntimeParent));
        if (vadEngineeringPreview && string.IsNullOrWhiteSpace(vadRuntimeParent))
            throw new ArgumentException("An engineering session requires its validated runtime directory.", nameof(vadRuntimeParent));
        VadEngineeringPreview = vadEngineeringPreview;
        VadRuntimeParent = vadRuntimeParent;
        // NativeStore creates private directories. App must validate launch arguments first.
        Paths = new AppPaths(dataRoot);
        Store = new NativeStore(Paths);
        var recovery = new RecoveryService(Store, Paths);
        sourceFactory ??= () => new AudioGraphRecorderSource();
#if WHISPERDESK_VAD_ENGINEERING_PREVIEW
        Recorder = vadEngineeringPreview
            ? NativeRecorderComposition.CreateEngineeringPreviewCurrentApplication(
                Paths.Sessions, vadRuntimeParent!, sourceFactory,
                (row, token) => Store.AddTranscriptAsync(row, token), recovery)
            : NativeRecorderComposition.CreateCurrentApplication(
                Paths.Sessions, sourceFactory, (row, token) => Store.AddTranscriptAsync(row, token), recovery);
#else
        Recorder = NativeRecorderComposition.CreateCurrentApplication(
            Paths.Sessions, sourceFactory, (row, token) => Store.AddTranscriptAsync(row, token), recovery);
#endif
    }

    internal Task InitializeAsync()
    {
        lock (_gate)
        {
            if (Lifetime.IsClosing) return Task.FromException(new InvalidOperationException("The application session is closing."));
            return _initialization ??= InitializeCoreAsync();
        }
    }

    private async Task InitializeCoreAsync()
    {
        using var operation = Lifetime.Enter();
        if (operation is null) throw new InvalidOperationException("The application session is closing.");
        await Store.InitializeAsync();
        var settings = await Store.GetSettingsAsync(NativeRecordingState.RuntimeSettingKeys);
        if (!Lifetime.IsClosing) RecordingState.PublishCommittedRuntime(settings);
        var appearance = await Store.GetSettingAsync(NativeAppearance.SettingKey);
        if (!Lifetime.IsClosing)
        {
            Appearance = NativeAppearance.Read(appearance);
            AppearanceLoaded = true;
        }
        if (!Lifetime.IsClosing && VadRuntimeParent is not null) Directory.CreateDirectory(VadRuntimeParent);
    }

    internal void ClaimSettingsSurface()
    {
        lock (_gate)
        {
            if (Lifetime.IsClosing) throw new InvalidOperationException("The application session is closing.");
            // Until shortcuts and UI observers move to resident command services, a second
            // page would register a second set. Reopen the existing surface instead.
            if (_settingsSurfaceClaimed) throw new InvalidOperationException("This session already has a settings surface.");
            _settingsSurfaceClaimed = true;
        }
    }

    internal async Task<bool> SaveAppearanceAsync(AppearanceTheme theme)
    {
        var value = NativeAppearance.Serialize(theme);
        using var operation = Lifetime.Enter();
        if (operation is null || !AppearanceLoaded || !await DataGate.WaitAsync(0)) return false;
        try
        {
            if (Lifetime.IsClosing) return false;
            // A separate key never enters the recorder's draft or changes its admission.
            await Store.SetSettingAsync(NativeAppearance.SettingKey, value);
            if (!Lifetime.IsClosing) Appearance = NativeAppearance.Read(value);
            return true;
        }
        finally { DataGate.Release(); }
    }

    internal ResidentInputHost CreateResidentInput(Func<ResidentInputHost> create)
    {
        ArgumentNullException.ThrowIfNull(create);
        lock (_gate)
        {
            if (Lifetime.IsClosing) throw new InvalidOperationException("The application session is closing.");
            if (InputHost is not null) throw new InvalidOperationException("The session already owns resident input.");
            return InputHost = create();
        }
    }

    internal MicrophoneInventoryObserver CreateMicrophoneInventory(
        Func<Action<MicrophoneInventorySnapshot>, MicrophoneInventoryObserver> create)
    {
        lock (_gate)
        {
            if (Lifetime.IsClosing) throw new InvalidOperationException("The application session is closing.");
            if (MicrophoneInventory is not null) throw new InvalidOperationException("The session already owns microphone notifications.");
            return MicrophoneInventory = create(snapshot =>
            {
                if (Lifetime.IsClosing) return;
                if (snapshot.CheckSucceeded)
                    MicrophoneRecommendation = RecordingState.PublishMicrophones(snapshot.Devices, snapshot.DefaultId);
                else
                {
                    MicrophoneRecommendation = null;
                    RecordingState.ReportMicrophoneCheckFailure();
                }
                MicrophonesChanged?.Invoke();
            });
        }
    }

    internal Task BeginShutdown()
    {
        var drain = Lifetime.CloseAsync();
        lock (_gate)
        {
            if (MicrophoneInventory is { } inventory)
            {
                _microphoneStop = inventory.StopAsync();
                MicrophonesChanged = null;
            }
        }
        return drain;
    }

    internal ResidentTrayMenu CreateTrayMenu(Func<ResidentTrayMenu> create)
    {
        ArgumentNullException.ThrowIfNull(create);
        lock (_gate)
        {
            if (Lifetime.IsClosing || InputHost is not { Handle: not 0 })
                throw new InvalidOperationException("Resident input is unavailable or closing.");
            if (TrayMenu is not null) throw new InvalidOperationException("The session already owns a tray menu.");
            return TrayMenu = create();
        }
    }

    internal Task<NativeRecorderShutdownResult> StopRecorderAsync()
    {
        // Stop the coordinator before awaiting admitted handlers: a handler can be
        // awaiting recorder completion. The composition is the sole recorder disposer.
        BeginShutdown();
        Recorder.RequestShutdown();
        return Recorder.ShutdownCompletion;
    }

    internal Task RetireResourcesAsync()
    {
        lock (_gate) return _retirement ??= RetireResourcesCoreAsync();
    }

    private async Task RetireResourcesCoreAsync()
    {
        var drain = BeginShutdown();
        var recorderStop = StopRecorderAsync();
        try { InputHost?.StopShortcuts(); }
        finally { await recorderStop; }
        await drain;
        try { await _microphoneStop; }
        finally
        {
            await Providers.DisposeAsync();
            try { TrayMenu?.Dispose(); }
            finally { InputHost?.Dispose(); }
        }
        // Shared gates remain valid for final UI reservation release. Their managed
        // lifetime ends with this session; do not dispose while a surface unwinds.
    }
}
