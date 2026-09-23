using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WhisperDesk.Core;
using WhisperDesk.Windows;

namespace WhisperDesk_App;

public sealed partial class MainPage
{
    private enum SettingsSaveOutcome { NoChanges, Saved, Cancelled, Failed }

    private static IReadOnlyList<string> RuntimeSettingKeys => NativeRecordingState.RuntimeSettingKeys;
    private readonly SemaphoreSlim _runtimePresentationGate = new(1, 1);
    private BundledSpeechRuntimeInspection? _runtimeInspection;
    private string? _runtimeInspectionRoot;
    private long _runtimeInspectionRevision;
    private CancellationTokenSource? _preStartCancellation;
    private HotkeyHoldTicket? _preStartHoldTicket;
    private long _preStartRevision;
    private bool _preStartBusy;
    private string _preStartStatus = "Starting…";

    private Task<IReadOnlyDictionary<string, string?>> ReadRuntimeSettingsAsync(CancellationToken token = default) =>
        _store.GetSettingsAsync(RuntimeSettingKeys, token);

    private static IReadOnlyDictionary<string, string?> MergeRuntimeSettings(
        IReadOnlyDictionary<string, string?> raw, IReadOnlyDictionary<string, string> patch)
    {
        var merged = raw.ToDictionary(static pair => pair.Key, static pair => pair.Value, StringComparer.Ordinal);
        foreach (var (key, value) in patch) merged[key] = value;
        return merged;
    }

    private void ShowRuntimeDraft()
    {
        if (_runtimeDraft is null || _terminal) return;
        var raw = _runtimeDraft.Raw;
        _suppressSettingsEvents = true;
        try
        {
            RuntimeBox.Text = raw.GetValueOrDefault("runtime") ?? "";
            ModelBox.Text = raw.GetValueOrDefault("model") ?? "";
            HashBox.Text = raw.GetValueOrDefault("hash") ?? "";
            NativeHostBox.Text = raw.GetValueOrDefault("native_host") ?? "";
            NativeRuntimeBox.Text = raw.GetValueOrDefault("native_runtime") ?? "";
            ExpectedBytesBox.Text = raw.GetValueOrDefault("model_bytes") ?? "";
            RequestedDeviceBox.Text = raw.GetValueOrDefault("requested_device") ?? "";
            var provider = raw.GetValueOrDefault("provider");
            ProviderBox.SelectedItem = ProviderBox.Items.OfType<ComboBoxItem>()
                .FirstOrDefault(item => string.Equals(item.Tag?.ToString(), provider, StringComparison.Ordinal));
        }
        finally { _suppressSettingsEvents = false; }
        ShowMicrophoneSelection();
        RefreshPrivacyStatus();
    }

    private void ShowMicrophoneSelection()
    {
        var wasSuppressed = _suppressSettingsEvents;
        _suppressSettingsEvents = true;
        try
        {
            MicBox.ItemsSource = _appSession.RecordingState.Microphones;
            MicBox.SelectedItem = _appSession.RecordingState.SelectedMicrophone;
        }
        finally { _suppressSettingsEvents = wasSuppressed; }
    }

    private bool TryGetLogicalConfiguration(out RecorderConfiguration? configuration, out string? error)
    {
        return _appSession.RecordingState.TryGetLogicalConfiguration(out configuration, out error);
    }

    private BundledSpeechRuntimeInspection? CachedInspectionForCurrentRoot() =>
        string.Equals(_runtimeInspectionRoot, Path.GetFullPath(AppContext.BaseDirectory), StringComparison.OrdinalIgnoreCase)
            ? _runtimeInspection : null;

    private bool TryGetEffectiveConfiguration(out RecorderConfiguration? configuration, out string? error)
    {
        if (!TryGetLogicalConfiguration(out var logical, out error))
        {
            configuration = null;
            return false;
        }
        var resolution = RuntimeSetupPolicy.ResolveEffective(logical!,
            logical!.RuntimeSelection == RuntimeSetupPolicy.BuiltinSelection ? CachedInspectionForCurrentRoot() : null);
        configuration = resolution.Configuration;
        error = resolution.Error;
        return configuration is not null;
    }

    private async Task<SettingsSaveOutcome> FlushPendingSettingsAsync(CancellationToken token)
    {
        Interlocked.Increment(ref _settingsRevision);
        _settingsDebounce?.Cancel();
        var prior = _pendingSettingsSave;
        var priorOutcome = await prior;
        if (priorOutcome == SettingsSaveOutcome.Failed) return SettingsSaveOutcome.Failed;
        try
        {
            token.ThrowIfCancellationRequested();
            await _settingsGate.WaitAsync(token);
            try
            {
                token.ThrowIfCancellationRequested();
                var draft = _runtimeDraft;
                var pending = draft?.CapturePending();
                if (pending is null || pending.Settings.Count == 0) return SettingsSaveOutcome.NoChanges;
                await _store.SetSettingsAsync(pending.Settings, token);
                draft!.Acknowledge(pending);
                return SettingsSaveOutcome.Saved;
            }
            finally { _settingsGate.Release(); }
        }
        catch (OperationCanceledException) { return SettingsSaveOutcome.Cancelled; }
        catch (Exception error)
        {
            if (!_terminal) ShowError("Settings could not be saved", error);
            return SettingsSaveOutcome.Failed;
        }
    }

    private bool ModelOperationIsCurrent(long revision, CancellationTokenSource owner)
    {
        if (_terminal || owner.IsCancellationRequested || !ReferenceEquals(_modelCancellation, owner) ||
            revision != Volatile.Read(ref _modelRevision)) return false;
        return true;
    }

    private async Task<BundledSpeechRuntimeInspection> InspectApplicationRuntimeAsync(CancellationToken token)
    {
        var root = Path.GetFullPath(AppContext.BaseDirectory);
        var inspection = await BundledSpeechRuntime.InspectAsync(root, token);
        token.ThrowIfCancellationRequested();
        _runtimeInspection = inspection;
        _runtimeInspectionRoot = root;
        Interlocked.Increment(ref _runtimeInspectionRevision);
        RefreshPrivacyStatus();
        return inspection;
    }

    private async void RefreshRuntimeStatus_Click(object sender, RoutedEventArgs e)
    {
        using var work = _lifetime.Enter();
        if (work is null) return;
        await RefreshRuntimeStatusAsync();
    }

    private async Task RefreshRuntimeStatusAsync(bool allowWhileLoading = false)
    {
        if (!_runtimePresentationGate.Wait(0)) return;
        CancellationTokenSource? owner = null;
        try
        {
            var previousModelStatus = _appSession.RecordingState.ModelActivity.Message;
            var previousModelDetailVisible = _modelStatusDetailVisible;
            if (!BeginModelOperation("Checking the local engine…", allowWhileLoading)) return;
            owner = _modelCancellation!;
            var revision = Interlocked.Increment(ref _modelRevision);
            try
            {
                await InspectApplicationRuntimeAsync(owner.Token);
                if (!ModelOperationIsCurrent(revision, owner)) return;
                RenderRuntimeStatus();
            }
            catch (OperationCanceledException)
            {
                if (!_terminal && ModelOperationIsCurrent(revision, owner)) RuntimeStatusText.Text = "Component check cancelled.";
            }
            catch (Exception error)
            {
                if (!_terminal && ModelOperationIsCurrent(revision, owner)) ShowError("Local speech components could not be checked", error);
            }
            finally
            {
                // Runtime readiness has its own status. Do not leave the model
                // labelled as checking after this separate operation has ended.
                if (!_terminal && ReferenceEquals(_modelCancellation, owner) && revision == Volatile.Read(ref _modelRevision))
                    SetModelStatus(owner.IsCancellationRequested ? "Speech engine check cancelled." : previousModelStatus,
                        owner.IsCancellationRequested || previousModelDetailVisible);
                await EndModelOperationAsync(owner);
            }
        }
        finally { _runtimePresentationGate.Release(); }
    }

    private async void UseBuiltinRuntime_Click(object sender, RoutedEventArgs e)
        => await ActivateBuiltinRuntimeAsync();

    private async Task ActivateBuiltinRuntimeAsync()
    {
        using var work = _lifetime.Enter();
        if (work is null || _runtimeDraft is null || !BeginModelOperation("Checking the engine and model before setup…")) return;
        var owner = _modelCancellation!;
        var revision = Interlocked.Increment(ref _modelRevision);
        var committed = false;
        var terminalStatus = "Dictation setup cancelled. Your saved settings are kept.";
        try
        {
            var flush = await FlushPendingSettingsAsync(owner.Token);
            if (!ModelOperationIsCurrent(revision, owner) || flush is SettingsSaveOutcome.Cancelled) return;
            if (flush == SettingsSaveOutcome.Failed)
            {
                terminalStatus = "Dictation setup stopped. Recording settings could not be saved.";
                return;
            }

            var inspection = await InspectApplicationRuntimeAsync(owner.Token);
            if (!ModelOperationIsCurrent(revision, owner)) return;
            if (inspection is not { Status: BundledSpeechRuntimeStatus.Available, Runtime: not null })
            {
                terminalStatus = "Dictation setup stopped. The local speech engine needs attention.";
                RenderRuntimeStatus();
                ShowError("On-device dictation unavailable", new InvalidOperationException("Install a complete preview package that includes the local speech components, then choose Check components."));
                return;
            }

            var model = await Task.Run(async () =>
            {
                using var service = new ModelDownloadService(_paths);
                return await service.GetLocalStatusAsync(_previewModel, owner.Token);
            }, owner.Token);
            if (!ModelOperationIsCurrent(revision, owner)) return;
            if (model.State != ModelLocalState.Ready)
            {
                terminalStatus = "Dictation setup stopped. The local model needs attention.";
                _modelStatus = model;
                ShowError("Dictation setup unavailable", new InvalidOperationException("Download the preview model and wait for its verification, then choose Set up dictation."));
                return;
            }

            await _settingsGate.WaitAsync(owner.Token);
            IReadOnlyDictionary<string, string?> resultingRaw;
            try
            {
                var currentRaw = await ReadRuntimeSettingsAsync(owner.Token);
                if (!ModelOperationIsCurrent(revision, owner)) return;
                if (!RuntimeSetupPolicy.IsUnconfigured(currentRaw))
                {
                    terminalStatus = "Your existing setup was kept. Review it in Advanced.";
                    ShowError("Your existing setup was kept", new InvalidOperationException("First-time setup is available only before recording settings are saved. Your existing choices were not changed. Review them in Settings."));
                    return;
                }
                var patch = RuntimeSetupPolicy.BuildBuiltinActivationSettings(inspection.Runtime, model.Path, _previewModel);
                owner.Token.ThrowIfCancellationRequested();
                if (!ModelOperationIsCurrent(revision, owner)) return;
                await _store.SetSettingsAsync(patch, owner.Token);
                committed = true;
                terminalStatus = "Dictation setup saved.";
                resultingRaw = MergeRuntimeSettings(currentRaw, patch);
            }
            finally { _settingsGate.Release(); }

            _appSession.RecordingState.PublishCommittedRuntime(resultingRaw);
            if (!_terminal) ShowRuntimeDraft(); // A committed change remains real after late cancellation.
            if (!committed || !ModelOperationIsCurrent(revision, owner)) return;
            _modelStatus = model;
            RenderRuntimeStatus();
            terminalStatus = "Model selected. Focus a text field and use your recording shortcut to dictate. You can change your microphone in Audio.";
            ValidateConfiguration();
        }
        catch (OperationCanceledException)
        {
            terminalStatus = committed ? "Dictation setup saved." : "Dictation setup cancelled. Your saved settings are kept.";
        }
        catch (Exception error)
        {
            if (!_terminal && ReferenceEquals(_modelCancellation, owner) && revision == Volatile.Read(ref _modelRevision))
            {
                terminalStatus = committed ? "Dictation setup saved; settings need review." : "Dictation setup could not be saved.";
                ShowError(committed ? "Setup saved, but settings could not be refreshed" : "Dictation setup could not be saved", error);
            }
        }
        finally
        {
            if (!_terminal && ReferenceEquals(_modelCancellation, owner) && revision == Volatile.Read(ref _modelRevision))
                SetModelStatus(terminalStatus);
            await EndModelOperationAsync(owner);
        }
    }

    private void RefreshSetupControls()
    {
        if (_terminal) return;
        RenderRuntimeStatus();
        SetModelControls();
    }

    private void RenderRuntimeStatus()
    {
        if (_terminal) return;
        var inspection = CachedInspectionForCurrentRoot();
        var status = inspection?.Status switch
        {
            BundledSpeechRuntimeStatus.Available => "Local speech engine files are verified.",
            BundledSpeechRuntimeStatus.Invalid => "Local speech components need repair. Their files are incomplete or did not pass the local check. Reinstall the complete preview package, then check again.",
            BundledSpeechRuntimeStatus.Missing => "Local speech components are missing. Install a complete preview package, then choose Check components.",
            _ => "Local speech components have not been checked. Choose Check components."
        };
        RuntimeStatusText.Text = status;
        var host = inspection is { Status: BundledSpeechRuntimeStatus.Available, Runtime: not null } ? inspection.Runtime.HostPath : "";
        var runtime = inspection is { Status: BundledSpeechRuntimeStatus.Available, Runtime: not null } ? inspection.Runtime.RuntimeDirectory : "";
        EffectiveHostText.Text = host;
        EffectiveRuntimeText.Text = runtime;

        var fresh = _runtimeDraft is not null && RuntimeSetupPolicy.IsUnconfigured(_runtimeDraft.Raw);
        BuiltinSetupExplanationText.Text = fresh
            ? "Set up dictation selects the verified model and this local engine. It does not start recording."
            : "Your saved engine settings are kept. Review custom settings in Advanced.";
        UseBuiltinRuntimeButton.IsEnabled = _startupSucceeded && !_loading && fresh &&
            inspection?.Status == BundledSpeechRuntimeStatus.Available && _modelStatus?.State == ModelLocalState.Ready &&
            !_retentionReviewBusy && ExistingOperationModalAdmissionAvailable() && ModelSetupPolicy.CanChangeModel(CurrentModelActivity());
        RefreshRuntimeButton.IsEnabled = _startupSucceeded && !_loading && !_modelBusy &&
            !_retentionReviewBusy && ExistingOperationModalAdmissionAvailable() && ModelSetupPolicy.CanChangeModel(CurrentModelActivity());
    }

    private bool _preStartFromShortcut, _preStartCaptureStarted;
    private void BeginPreStart(HotkeyHoldTicket? holdTicket, string status, bool fromShortcut)
    {
        _preStartFromShortcut = fromShortcut;
        _preStartCaptureStarted = false;
        _preStartCancellation = new CancellationTokenSource();
        _preStartHoldTicket = holdTicket;
        Interlocked.Increment(ref _preStartRevision);
        _preStartBusy = true;
        ((App)Application.Current).RefreshPaletteAdmission();
        _preStartStatus = status;
        RequestRecorderPresentation();
        CancelButton.Content = "Cancel";
        CancelButton.IsEnabled = true;
        SetConfigurationEnabled(false);
        SetModelControls();
        RefreshRecordingReadiness();
        RenderIndicator(_sessions.Snapshot);
    }

    private async Task TryFirstRunBuiltinSetupAsync()
    {
        // Startup has already checked the bundled engine and searched only the
        // fixed, verified model locations. This path never downloads or opens a picker.
        if (_runtimeDraft is null || !RuntimeSetupPolicy.IsUnconfigured(_runtimeDraft.Raw) ||
            CachedInspectionForCurrentRoot() is not { Status: BundledSpeechRuntimeStatus.Available, Runtime: not null } inspection ||
            (_modelStatus?.State != ModelLocalState.Ready && _existingModelCandidate is null)) return;
        if (!BeginModelOperation("Preparing local dictation…", allowWhileLoading: true,
                kind: NativeModelActivityKind.Importing)) return;

        var owner = _modelCancellation!;
        var revision = Interlocked.Increment(ref _modelRevision);
        var committed = false;
        var terminalStatus = "Local dictation setup is available in Settings.";
        try
        {
            var flush = await FlushPendingSettingsAsync(owner.Token);
            if (!ModelOperationIsCurrent(revision, owner) || flush is SettingsSaveOutcome.Cancelled) return;
            if (flush == SettingsSaveOutcome.Failed)
            {
                terminalStatus = "Local dictation setup could not be saved.";
                return;
            }

            string modelPath;
            ModelLocalStatus model;
            if (_modelStatus is { State: ModelLocalState.Ready } ready)
            {
                modelPath = ready.Path;
                model = ready;
            }
            else
            {
                var candidate = _existingModelCandidate!;
                ModelProgress.Minimum = 0;
                ModelProgress.Maximum = 100;
                ModelProgress.Value = 0;
                ModelProgress.IsIndeterminate = true;
                ModelProgress.Visibility = Visibility.Visible;
                SetModelStatus("Checking the discovered speech model before copying it.");
                RefreshRecordingReadiness();
                var progress = new Progress<ModelImportProgress>(update =>
                {
                    if (!ModelOperationIsCurrent(revision, owner)) return;
                    ModelProgress.IsIndeterminate = update.Stage is ModelImportStage.CheckingSource or ModelImportStage.CheckingCopy;
                    ModelProgress.Value = update.Bytes * 100d / update.TotalBytes;
                    var status = update.Stage switch
                    {
                        ModelImportStage.CheckingSource => "Checking the discovered speech model before copying it.",
                        ModelImportStage.Copying => $"Copying the verified model: {update.Bytes / 1_000_000d:F0} of {update.TotalBytes / 1_000_000d:F0} MB.",
                        ModelImportStage.CheckingCopy => "Checking the local copy before activating dictation.",
                        _ => "Speech model copied and verified. Saving first-run setup."
                    };
                    SetModelStatus(status);
                    RefreshRecordingReadiness();
                });
                modelPath = await Task.Run(async () =>
                {
                    using var service = new ModelDownloadService(_paths);
                    return await service.ImportAsync(_previewModel, candidate, progress, owner.Token);
                }, owner.Token);
                if (!ModelOperationIsCurrent(revision, owner)) return;
                model = new(ModelLocalState.Ready, modelPath);
            }
            if (_modelStatus is { State: ModelLocalState.Ready })
            {
                var checkedModel = await Task.Run(async () =>
                {
                    using var service = new ModelDownloadService(_paths);
                    return await service.GetLocalStatusAsync(_previewModel, owner.Token);
                }, owner.Token);
                if (!ModelOperationIsCurrent(revision, owner)) return;
                if (checkedModel.State != ModelLocalState.Ready)
                {
                    _modelStatus = checkedModel;
                    terminalStatus = "The local speech model needs attention. Review Models in Settings.";
                    ShowFirstRunSetupNotice("Local model needs attention",
                        "The local speech model is no longer available or did not pass verification. Your settings were not changed; review Settings → Models.", InfoBarSeverity.Warning);
                    return;
                }
                model = checkedModel;
                modelPath = checkedModel.Path;
            }

            await _settingsGate.WaitAsync(owner.Token);
            IReadOnlyDictionary<string, string?> resultingRaw;
            try
            {
                var currentRaw = await ReadRuntimeSettingsAsync(owner.Token);
                if (!ModelOperationIsCurrent(revision, owner)) return;
                if (!RuntimeSetupPolicy.IsUnconfigured(currentRaw))
                {
                    terminalStatus = "Your saved dictation settings were kept.";
                    return;
                }
                var patch = RuntimeSetupPolicy.BuildBuiltinActivationSettings(inspection.Runtime, modelPath, _previewModel)
                    .ToDictionary(static pair => pair.Key, static pair => pair.Value, StringComparer.Ordinal);
                owner.Token.ThrowIfCancellationRequested();
                if (!ModelOperationIsCurrent(revision, owner)) return;
                await _store.SetSettingsAsync(patch, owner.Token);
                committed = true;
                resultingRaw = MergeRuntimeSettings(currentRaw, patch);
            }
            finally { _settingsGate.Release(); }

            _appSession.RecordingState.PublishCommittedRuntime(resultingRaw);
            if (!_terminal) ShowRuntimeDraft();
            _modelStatus = model;
            _existingModelCandidate = null;
            terminalStatus = "Local dictation is ready. Use your recording shortcut to dictate.";
            ValidateConfiguration();
        }
        catch (OperationCanceledException)
        {
            terminalStatus = committed ? "Local dictation is ready." : "Local dictation setup was cancelled.";
            if (!committed) ShowFirstRunSetupNotice("Setup cancelled",
                "First-run setup was cancelled. Your saved settings are unchanged.", InfoBarSeverity.Warning);
        }
        catch (ModelDownloadException)
        {
            terminalStatus = committed ? "Local dictation is ready. Review Settings if needed." : "The discovered speech model could not be copied or verified. Check free space and file access, then retry in Models.";
            if (!committed) ShowFirstRunSetupNotice("Local model could not be prepared",
                "WhisperDesk could not prepare the local speech model. Check free space and file access, then retry in Settings → Models. Your saved settings are unchanged.", InfoBarSeverity.Error);
        }
        catch (Exception)
        {
            terminalStatus = committed ? "Local dictation is ready. Review Settings if needed." : "First-run dictation setup could not be saved. Your existing settings were kept; retry setup in Settings.";
            if (!committed) ShowFirstRunSetupNotice("Dictation setup needs attention",
                "WhisperDesk could not save first-run dictation setup. Your saved settings were kept; retry setup in Settings.", InfoBarSeverity.Error);
        }
        finally
        {
            ModelProgress.IsIndeterminate = false;
            ModelProgress.Visibility = Visibility.Collapsed;
            if (!_terminal && ReferenceEquals(_modelCancellation, owner) && revision == Volatile.Read(ref _modelRevision))
            {
                SetModelStatus(terminalStatus, showDetail: false);
                RefreshRecordingReadiness();
            }
            await EndModelOperationAsync(owner);
        }
    }

    private void ShowFirstRunSetupNotice(string title, string message, InfoBarSeverity severity)
    {
        if (_terminal) return;
        AppMessage.Title = title;
        AppMessage.Message = message;
        AppMessage.Severity = severity;
        AppMessage.IsOpen = true;
    }

    private bool PreStartIsCurrent(long revision, CancellationTokenSource owner, HotkeyHoldTicket? ticket)
    {
        if (_terminal || owner.IsCancellationRequested || !_preStartBusy || !ReferenceEquals(_preStartCancellation, owner) ||
            revision != Volatile.Read(ref _preStartRevision)) return false;
        return ticket is null || (ReferenceEquals(ticket, _preStartHoldTicket) && _hotkey?.IsGestureActive(ticket) == true);
    }

    private void UpdatePreStartStatus(string status)
    {
        _preStartStatus = status;
        if (!_terminal) { RefreshRecordingReadiness(); RenderIndicator(_sessions.Snapshot); }
    }

    private void CancelPendingPreStart()
    {
        _preStartCancellation?.Cancel();
    }

    private void CancelPendingPreStart(HotkeyHoldTicket? exactTicket)
    {
        if (exactTicket is not null && ReferenceEquals(exactTicket, _preStartHoldTicket)) _preStartCancellation?.Cancel();
    }

    private void EndPreStart(long revision, CancellationTokenSource owner)
    {
        if (ReferenceEquals(_preStartCancellation, owner) && revision == Volatile.Read(ref _preStartRevision))
        {
            _preStartCancellation = null;
            _preStartHoldTicket = null;
            _preStartBusy = false;
            _preStartFromShortcut = _preStartCaptureStarted = false;
        }
        owner.Dispose();
        RequestRecorderPresentation();
        if (!_terminal) RenderIndicator(_sessions.Snapshot);
    }
}
