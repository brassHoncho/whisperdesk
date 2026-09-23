using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WhisperDesk.Core;
using WhisperDesk.Windows;

namespace WhisperDesk_App;

public sealed partial class MainPage : Page
{
    private readonly NativeAppSession _appSession;
    private AppPaths _paths => _appSession.Paths;
    private NativeStore _store => _appSession.Store;
    private NativeRecorderComposition _recorderComposition => _appSession.Recorder;
    private LiveRecorderCoordinator _sessions => _appSession.Sessions;
    private bool _vadEngineeringPreview => _appSession.VadEngineeringPreview;
    private string? _vadRuntimeParent => _appSession.VadRuntimeParent;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private bool _loading = true;
    private readonly NativeStartupFlow _startup;
    private bool _startupComplete;
    private SemaphoreSlim _recorderGate => _appSession.RecorderGate;
    private readonly DataOperationReservation _dataReservation;
    private SemaphoreSlim _settingsGate => _appSession.SettingsGate;
    private SemaphoreSlim _uiDataGate => _appSession.DataGate;
    private CancellationTokenSource? _settingsDebounce;
    private Task<SettingsSaveOutcome> _pendingSettingsSave = Task.FromResult(SettingsSaveOutcome.NoChanges);
    private long _settingsRevision;
    private bool _suppressSettingsEvents;
    private RuntimeSettingsDraft? _runtimeDraft => _appSession.RecordingState.RuntimeDraft;
    private bool _startupSucceeded;

    public MainPage()
    {
        _startup = new NativeStartupFlow(InitializeCoreAsync);
        _appSession = (Application.Current as App)?.Session
            ?? throw new InvalidOperationException("An application-owned session is required before opening Settings.");
        _appSession.ClaimSettingsSurface();
        InitializeComponent();
#if WHISPERDESK_VOICE_EDIT_ENGINEERING_PREVIEW
        InitializeVoiceEditPreview();
#endif
        _clipboard = new(_lifetime);
        var insertionLaunch = (Application.Current as App)?.InsertionLaunch;
        InitializeHistoryBrowser();
        _insertionEngineeringPreview = insertionLaunch?.Enabled == true;
        _grammarInsertion = _insertionEngineeringPreview
            ? GrammarInsertionAppFlow.CreateEngineeringPreview(_paths,
                key => _previewTarget is { HasExited: false } target && _previewArtifacts is { } artifacts
                    ? new WindowsInsertionSettings(artifacts.HelperPath, [key], target.Binding) : null,
                () => _previewTarget is { HasExited: false },
#if WHISPERDESK_GRAMMAR_ENGINEERING_PREVIEW
                grammarActivationEnabled: true)
#else
                grammarActivationEnabled: false)
#endif
            : GrammarInsertionAppFlow.CreateProduction(_paths);
#if WHISPERDESK_GRAMMAR_ENGINEERING_PREVIEW
        ControlledInsertionInstructions.Text = "Save grammar On to test local corrections, or Off for original text. Start the controlled target, focus its text field, and use the recording shortcut. History and Copy keep the original transcript.";
        ControlledInsertionStatus.Text = "Save grammar On or Off before starting the controlled target.";
#endif
        ControlledInsertionPanel.Visibility = _insertionEngineeringPreview ? Visibility.Visible : Visibility.Collapsed;
        (_nativeLicenseAcquisition, _nativeLicenseStore, _nativeLicenseOperations) = CreateNativeLicenseComposition(_store, _lifetime, _uiDataGate, NativeLicenseAdmissionAvailable);
        _recoveryUiDispatcher = CreateRecoveryUiDispatcher();
        _recoveryInbox = CreateRecoveryInboxFlow();
        _vocabularyWrites = new(_uiDataGate, _vocabularyEditor, () => _terminal, () => _dataBusy);
        _dataReservation = new(_recorderGate, () => _ = FreezeVocabularyForTransfer(), UnfreezeVocabularyAfterTransfer);
        RefreshPrivacyStatus();
        RefreshDiagnosticControls();
        ((App)Application.Current).RegisterSettingsShutdown(ShutdownAsync);
        _timer.Tick += RecorderTimer_Tick;
        InitializeRecorderPresentation();
        _appSession.MicrophonesChanged += MicrophoneInventoryChanged;
        _appSession.CreateMicrophoneInventory(publish => MicrophoneInventoryObserver.Create(
            _appSession.InputHost!.Dispatcher, publish));
    }

    internal Task<NativeStartupResult> InitializeAsync() => _startup.RunAsync();

    private async Task<NativeStartupResult> InitializeCoreAsync()
    {
        using var work = _lifetime.Enter();
        if (work is null) return new(false, false);
        try
        {
            _loading = true; await _appSession.InitializeAsync(); if (_terminal) return new(false, false);
            InitializeAppearanceControls();
            ShowRuntimeDraft();
            if (_runtimeDraft is not null && RuntimeSetupPolicy.IsUnconfigured(_runtimeDraft.Raw))
                ((App)Application.Current).EnsureSettingsVisible();
            await InitializeVadAsync(); if (_terminal) return new(false, false);
            await InitializeShortcutsAsync(); if (_terminal) return new(false, false);
            await InitializePaletteShortcutAsync(); if (_terminal) return new(false, false);
            await LoadMicrophonesAsync(); if (_terminal) return new(false, false);
            await LoadHistoryAsync(); if (_terminal) return new(false, false);
            await RefreshRecoveryInboxAsync(); if (_terminal) return new(false, false);
            await InitializeVocabularyAsync(); if (_terminal) return new(false, false);
            await InitializeGrammarInsertionAsync(); if (_terminal) return new(false, false);
            await LoadSnippetsAsync(); if (_terminal) return new(false, false);
            await RefreshModelStatusAsync(); if (_terminal) return new(false, false);
            await RefreshRuntimeStatusAsync(allowWhileLoading: true); if (_terminal) return new(false, false);
            await TryFirstRunBuiltinSetupAsync(); if (_terminal) return new(false, false);
            await InitializeRightCtrlAsync(); if (_terminal) return new(false, false);
            // A first microphone choice may have queued a settings save. Observe it
            // before declaring this startup usable, without launching capture.
            await _pendingSettingsSave; if (_terminal) return new(false, false);
            _startupSucceeded = true;
        }
        catch (Exception ex) { ShowError("Startup failed", ex); }
        finally
        {
            _loading = false;
            if (!_terminal)
            {
                RefreshPrivacyStatus();
                RefreshReciprocalAdmissionControls();
            }
            if (!_terminal && _startupSucceeded)
            {
                // Shortcut status is suppressed while controls are loading so
                // draft-change events cannot observe half-built XAML. Render the
                // effective binding once initialization has settled.
                RenderShortcutStatus();
                RefreshSetupControls();
                SetConfigurationEnabled(true);
                ValidateConfiguration();
            }
        }
        if (_terminal) return new(false, false);
        _startupComplete = true;
        RefreshRecorderActionAdmission();
        RequestRecorderPresentation();
        return DescribeStartup();
    }

    private void Nav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        var tag = (args.SelectedItem as NavigationViewItem)?.Tag?.ToString();
        if (DataOperationNavigation.ShouldRedirect(
                _dataBusy,
                _activeDataOperationSurface,
                tag,
                args.IsSettingsSelected,
                Nav.MenuItems.Contains(args.SelectedItem)))
        {
            var active = ActiveDataOperationNavigationItem();
            if (!ReferenceEquals(Nav.SelectedItem, active)) Nav.SelectedItem = active;
            return;
        }
#if WHISPERDESK_VOICE_EDIT_ENGINEERING_PREVIEW
        CloseVoiceEditPreviewForNavigation(tag);
#endif
        if (tag != "advanced") ClearNativeLicenseEntry();
        DictatePanel.Visibility = tag == "dictate" ? Visibility.Visible : Visibility.Collapsed; HistoryPanel.Visibility = tag == "history" ? Visibility.Visible : Visibility.Collapsed;
        VocabularyPanel.Visibility = tag == "vocabulary" ? Visibility.Visible : Visibility.Collapsed;
        RenderSettingsDestination(tag);
        PrivacyPanel.Visibility = tag == "privacy" ? Visibility.Visible : Visibility.Collapsed;
        SnippetsPanel.Visibility = tag == "snippets" ? Visibility.Visible : Visibility.Collapsed;
        ModelsPanel.Visibility = tag == "models" ? Visibility.Visible : Visibility.Collapsed;
        DataPanel.Visibility = tag == "data" ? Visibility.Visible : Visibility.Collapsed;
        GetStartedPanel.Visibility = tag == "get-started" ? Visibility.Visible : Visibility.Collapsed;
        if (tag == "get-started") RefreshFirstDictationGuide();
        RequestRecorderPresentation();
        if (tag == "history") RefreshRecoveryInboxControls();
        if (tag == "privacy")
        {
            RefreshPrivacyStatus();
            RefreshDiagnosticControls();
            RenderVadStatus();
        }
    }

    private void Setting_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_terminal || _loading || _suppressSettingsEvents) return;
        var key = ReferenceEquals(sender, RuntimeBox) ? "runtime" : ReferenceEquals(sender, ModelBox) ? "model"
            : ReferenceEquals(sender, HashBox) ? "hash" : ReferenceEquals(sender, NativeHostBox) ? "native_host"
            : ReferenceEquals(sender, NativeRuntimeBox) ? "native_runtime" : ReferenceEquals(sender, ExpectedBytesBox) ? "model_bytes"
            : ReferenceEquals(sender, RequestedDeviceBox) ? "requested_device" : null;
        if (key is not null && sender is TextBox box) EditRuntimeSetting(key, box.Text);
    }
    private void ProviderBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_terminal || _loading || _suppressSettingsEvents || ProviderBox.SelectedItem is not ComboBoxItem item) return;
        if (item.Tag?.ToString() is string provider) EditRuntimeSetting("provider", provider);
    }
    private void MicBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_terminal || _loading || _suppressSettingsEvents || MicBox.SelectedItem is not MicrophoneChoice microphone) return;
        EditRuntimeSetting("microphone", microphone.Id);
    }
    private void EditRuntimeSetting(string key, string value)
    {
        if (_runtimeDraft is null || _dataBusy || _modelBusy || _sessions.Snapshot.Busy) return;
        _runtimeDraft.Edit(new Dictionary<string, string>(StringComparer.Ordinal) { [key] = value });
        RefreshPrivacyStatus();
        var revision = Interlocked.Increment(ref _settingsRevision);
        _settingsDebounce?.Cancel();
        _settingsDebounce?.Dispose();
        var cts = _settingsDebounce = new();
        ValidateConfiguration();
        RefreshSetupControls();
        _pendingSettingsSave = SaveSettingsAfterDebounceAsync(revision, cts.Token);
    }
    private async Task<SettingsSaveOutcome> SaveSettingsAfterDebounceAsync(long revision, CancellationToken token)
    {
        using var work = _lifetime.Enter(); if (work is null) return SettingsSaveOutcome.Cancelled;
        try
        {
            await Task.Delay(250, token);
            await _settingsGate.WaitAsync(token);
            try
            {
                if (_terminal) return SettingsSaveOutcome.Cancelled;
                token.ThrowIfCancellationRequested();
                var draft = _runtimeDraft;
                var pending = draft?.CapturePending();
                if (pending is null || pending.Settings.Count == 0) return SettingsSaveOutcome.NoChanges;
                await _store.SetSettingsAsync(pending.Settings, token);
                draft!.Acknowledge(pending);
            }
            finally { _settingsGate.Release(); }
            if (!_terminal && revision == Volatile.Read(ref _settingsRevision))
            {
                await ValidateConfigurationAsync();
                RefreshSetupControls();
            }
            return SettingsSaveOutcome.Saved;
        }
        catch (OperationCanceledException) { return SettingsSaveOutcome.Cancelled; }
        catch (Exception ex)
        {
            if (!_terminal && revision == Volatile.Read(ref _settingsRevision)) ShowError("Settings could not be saved", ex);
            return SettingsSaveOutcome.Failed;
        }
    }
    private async void RefreshMicrophones_Click(object sender, RoutedEventArgs e) { using var work = _lifetime.Enter(); if (work is null) return; if (_terminal || _dataBusy || _modelBusy || _sessions.Snapshot.Busy) return; await LoadMicrophonesAsync(); }
    private async Task LoadMicrophonesAsync()
    {
        if (_terminal || _modelBusy || !_recorderGate.Wait(0)) return;
        SetConfigurationEnabled(false);
        try
        {
            await _appSession.MicrophoneInventory!.RefreshAsync();
            if (_terminal || _modelBusy || _sessions.Snapshot.Busy) return;
            var selected = _runtimeDraft?.Raw.GetValueOrDefault("microphone");
            var nextMicrophone = _appSession.MicrophoneRecommendation;
            if (string.IsNullOrWhiteSpace(selected) && nextMicrophone is not null)
                EditRuntimeSetting("microphone", nextMicrophone);
            ShowMicrophoneSelection();
            if (_appSession.RecordingState.MicrophoneCheckFailed)
                ConfigWarning.Text = "Microphones could not be checked. Check the connection and try again.";
            else if (_appSession.RecordingState.Microphones.Count == 0)
                ConfigWarning.Text = "No audio capture devices are available.";
        }
        catch { if (!_terminal) { _appSession.RecordingState.ReportMicrophoneCheckFailure(); ConfigWarning.Text = "Microphones could not be checked. Check the connection and try again."; } }
        finally
        {
            ModelSetupPolicy.ReleaseRecorderGateAndRefresh(_recorderGate, SetModelControls);
            if (!_terminal) SetConfigurationEnabled(true);
            if (!_terminal) ValidateConfiguration();
        }
    }

    private void MicrophoneInventoryChanged()
    {
        if (_terminal) return;
        // Device notifications change readiness, never settings or active capture.
        ShowMicrophoneSelection();
        RefreshRecordingReadiness();
        RefreshRecorderActionAdmission();
        RefreshSetupControls();
        RequestRecorderPresentation();
    }

    private void CopyTranscript_Click(object sender, RoutedEventArgs e)
    {
        if (_terminal || _dataBusy || string.IsNullOrWhiteSpace(TranscriptBox.Text)) return;
        TranscriptCopyStatusText.Text = Copy(TranscriptBox.Text) switch
        {
            LocalClipboardWriteStatus.Copied => "Copied to clipboard.",
            LocalClipboardWriteStatus.Busy => "Clipboard busy. Try Copy again.",
            LocalClipboardWriteStatus.CopiedPersistenceUnconfirmed => "Copied. Paste before closing WhisperDesk; clipboard persistence could not be confirmed.",
            _ => "Copy unavailable. Try Copy again.",
        };
        TranscriptCopyStatusText.Visibility = Visibility.Visible;
        AnnounceDictationChange(TranscriptCopyStatusText);
    }

    private void Transcript_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (TranscriptCopyStatusText is null) return;
        TranscriptCopyStatusText.Text = "";
        TranscriptCopyStatusText.Visibility = Visibility.Collapsed;
    }
    private void ShowError(string title, Exception ex)
    {
        if (_terminal) return;
        // Reveal first so the error is announced on a visible surface.
        if (Application.Current is App { SettingsVisible: false } app) app.EnsureSettingsVisible();
        ConfigWarning.Text = ex is TranscriptionException tx ? tx.Message : "The operation could not complete. Review your local configuration and try again.";
        SetRecordingStatus(title, ConfigWarning.Text);
        AppMessage.Title = title;
        AppMessage.Message = ConfigWarning.Text;
        AppMessage.Severity = InfoBarSeverity.Error;
        AppMessage.IsOpen = true;
    }
}
