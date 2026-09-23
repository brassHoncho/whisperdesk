using Microsoft.UI.Xaml;
using WhisperDesk.Core;
using WhisperDesk.Windows;

namespace WhisperDesk_App;

public sealed partial class MainPage
{
    private RightCtrlInputAdapter? _rightCtrlAdapter;
    private readonly List<Task> _rightCtrlSaveOperations = [];
    private readonly List<Task> _rightCtrlCompletionObservers = [];
    private Task? _rightCtrlCleanupRetry;
    private long _rightCtrlOperationRevision;
    private bool _rightCtrlLatestOperationEnabled;
    private bool _committedRightCtrlEnabled;
    private bool _rightCtrlRuntimeActive;
    private bool _rightCtrlSaveBusy;
    private bool _rightCtrlInitializationPending = true;
    private bool _rightCtrlInvalidPreference;
    private bool _rightCtrlSettingsUnavailable;
    private bool _rightCtrlDisabledSaveFailed;
    private int _rightCtrlReconcileQueued;

    private async Task InitializeRightCtrlAsync()
    {
        var revision = Interlocked.Increment(ref _rightCtrlOperationRevision);
        RightCtrlInputAdapter? candidate = null;
        try
        {
            var result = await RightCtrlAppFlow.InitializePreferenceAsync<RightCtrlInputAdapter>(
                async () => RightCtrlHoldSettings.FromSettings(
                    await _store.GetSettingsAsync(RightCtrlHoldSettings.Keys)),
                () => revision == Volatile.Read(ref _rightCtrlOperationRevision) && !_terminal,
                loaded =>
                {
                    _committedRightCtrlEnabled = loaded.Settings.Enabled;
                    _rightCtrlInvalidPreference = !loaded.IsValid;
                    RightCtrlHoldBox.IsChecked = loaded.Settings.Enabled;
                    RenderRightCtrlStatus();
                    RefreshRightCtrlAvailability();
                },
                () =>
                {
                    if (!_shortcutHandlerInstalled || _hotkey is null || _hotkeyDispatcher is null ||
                        _rightCtrlAdapter is { Completion.IsCompleted: false }) return null;
                    candidate = CreateRightCtrlAdapter(_hotkey, _hotkeyDispatcher);
                    _rightCtrlAdapter = candidate;
                    TrackRightCtrlCompletion(candidate);
                    return candidate;
                },
                adapter => ReferenceEquals(_rightCtrlAdapter, adapter),
                adapter =>
                {
                    var preparation = adapter.PrepareAsync();
                    RenderRightCtrlStatus();
                    RefreshRightCtrlAvailability();
                    return preparation;
                },
                adapter => adapter.Activate(),
                StopRightCtrlCandidateAsync);

            if (revision == Volatile.Read(ref _rightCtrlOperationRevision))
            {
                _rightCtrlRuntimeActive = result.RuntimeActive;
                _rightCtrlSettingsUnavailable = result.State == RightCtrlPreferenceInitializationState.Unavailable;
                if (result.CleanupPending) RequestRightCtrlCleanupRetry(candidate);
            }
        }
        catch
        {
            if (revision == Volatile.Read(ref _rightCtrlOperationRevision))
            {
                _rightCtrlSettingsUnavailable = true;
                _rightCtrlRuntimeActive = false;
            }
        }
        finally
        {
            _rightCtrlInitializationPending = false;
            if (!_terminal)
            {
                RenderRightCtrlStatus();
                RefreshRightCtrlAvailability();
                RefreshRecorderActionAdmission();
                ValidateConfiguration();
            }
        }
    }

    private RightCtrlInputAdapter CreateRightCtrlAdapter(HotkeyService service, UiHotkeyDispatcher dispatcher)
    {
        dispatcher.SetAfterDispatch(RequestRightCtrlReconcile);
        var stableService = service;
        var adapter = new RightCtrlInputAdapter(
            dispatcher,
            stableService.CaptureExternalAdmission,
            receipt =>
            {
                using var work = _lifetime.Enter();
                return work is not null && stableService.TryBeginExternalHold(receipt);
            },
            stableService.EndExternalHold,
            _ => ReportRightCtrlUnavailable(), RequestRightCtrlReconcile);
        adapter.SetStartsPaused(ShortcutsPaused);
        return adapter;
    }

    private async void SaveRightCtrl_Click(object sender, RoutedEventArgs e)
    {
        using var work = _lifetime.Enter();
        if (work is null) return;
        var enabled = RightCtrlHoldBox.IsChecked == true;
        if (enabled && _committedRightCtrlEnabled && RightCtrlRuntimeHealthy())
        {
            RenderRightCtrlStatus();
            return;
        }
        await BeginRightCtrlSaveAsync(enabled);
    }

    private async void DisableRightCtrl_Click(object sender, RoutedEventArgs e)
    {
        using var work = _lifetime.Enter();
        if (work is null) return;
        RightCtrlHoldBox.IsChecked = false;
        await BeginRightCtrlSaveAsync(enabled: false);
    }

    private async Task BeginRightCtrlSaveAsync(bool enabled)
    {
        if (_rightCtrlSaveBusy && enabled) return;
        var holdsRecorderGate = false;
        if (enabled)
        {
            if (!RightCtrlEnableAvailable() || !_recorderGate.Wait(0))
            {
                _rightCtrlSettingsUnavailable = true;
                RenderRightCtrlStatus();
                return;
            }
            holdsRecorderGate = true;
        }

        var revision = Interlocked.Increment(ref _rightCtrlOperationRevision);
        _rightCtrlLatestOperationEnabled = enabled;
        _rightCtrlSaveBusy = true;
        _rightCtrlDisabledSaveFailed = false;
        _rightCtrlInvalidPreference = false;
        _rightCtrlSettingsUnavailable = false;
        RightCtrlInputAdapter? adapter = _rightCtrlAdapter;
        if (enabled)
        {
            if (adapter is { Completion.IsCompleted: false })
            {
                _rightCtrlSaveBusy = false;
                ModelSetupPolicy.ReleaseRecorderGateAndRefresh(_recorderGate, SetModelControls);
                RenderRightCtrlStatus();
                RefreshRightCtrlAvailability();
                return;
            }
            try { adapter = CreateRightCtrlAdapter(_hotkey!, _hotkeyDispatcher!); }
            catch
            {
                _rightCtrlSaveBusy = false;
                _rightCtrlSettingsUnavailable = true;
                ModelSetupPolicy.ReleaseRecorderGateAndRefresh(_recorderGate, SetModelControls);
                RenderRightCtrlStatus();
                RefreshRightCtrlAvailability();
                return;
            }
            _rightCtrlAdapter = adapter;
            TrackRightCtrlCompletion(adapter);
        }

        var operation = SaveRightCtrlOperationAsync(enabled, revision, adapter, holdsRecorderGate);
        _rightCtrlSaveOperations.Add(operation);
        RenderRightCtrlStatus();
        RefreshRightCtrlAvailability();
        await operation;
    }

    private async Task SaveRightCtrlOperationAsync(
        bool enabled,
        long revision,
        RightCtrlInputAdapter? adapter,
        bool holdsRecorderGate)
    {
        try
        {
            var result = await RightCtrlAppFlow.SavePreferenceAsync(
                enabled,
                revision,
                () => revision == Volatile.Read(ref _rightCtrlOperationRevision) && !_terminal,
                () => adapter?.PrepareAsync() ?? Task.FromResult(RightCtrlPrepareResult.Unavailable),
                () => adapter?.Activate(),
                () =>
                {
                    _rightCtrlRuntimeActive = false;
                    adapter?.Deactivate();
                    ReconcileRightCtrl(renderStatus: false);
                },
                PersistRightCtrlIfCurrentAsync,
                () => adapter?.StopAsync() ?? Task.FromResult(RightCtrlStopResult.Stopped));

            if (revision != Volatile.Read(ref _rightCtrlOperationRevision)) return;
            _rightCtrlRuntimeActive = result.RuntimeActive;
            _rightCtrlDisabledSaveFailed = result.State == RightCtrlPreferenceSaveState.DisabledSessionSaveFailed;
            _rightCtrlSettingsUnavailable = result.State is RightCtrlPreferenceSaveState.Unavailable or
                RightCtrlPreferenceSaveState.EnableSaveFailed or RightCtrlPreferenceSaveState.EnabledSavedButUnavailable;
            if (result.CleanupPending) RequestRightCtrlCleanupRetry(adapter);
            if (!_terminal)
            {
                RightCtrlHoldBox.IsChecked = _committedRightCtrlEnabled;
                RenderRightCtrlStatus();
                RefreshRecorderActionAdmission();
            }
        }
        catch
        {
            if (revision == Volatile.Read(ref _rightCtrlOperationRevision))
            {
                _rightCtrlRuntimeActive = false;
                _rightCtrlSettingsUnavailable = enabled;
                _rightCtrlDisabledSaveFailed = !enabled;
            }
        }
        finally
        {
            if (revision == Volatile.Read(ref _rightCtrlOperationRevision)) _rightCtrlSaveBusy = false;
            if (holdsRecorderGate)
                ModelSetupPolicy.ReleaseRecorderGateAndRefresh(_recorderGate, SetModelControls);
            if (!_terminal)
            {
                RenderRightCtrlStatus();
                RefreshRightCtrlAvailability();
                ValidateConfiguration();
            }
        }
    }

    private async Task<PreferenceWriteResult> PersistRightCtrlIfCurrentAsync(long revision, bool enabled)
    {
        await _settingsGate.WaitAsync();
        try
        {
            if (revision != Volatile.Read(ref _rightCtrlOperationRevision) || (enabled && _terminal))
                return PreferenceWriteResult.SkippedStale;
            await _store.SetSettingsAsync(new RightCtrlHoldSettings(enabled).ToSettings());
            _committedRightCtrlEnabled = enabled;
            return PreferenceWriteResult.Committed;
        }
        finally { _settingsGate.Release(); }
    }

    private bool RightCtrlConfigurationAvailable() =>
        !_terminal && _startupSucceeded && !_loading && !_dataBusy && !_modelBusy && !_preStartBusy &&
        !_sessions.Snapshot.Busy && _recorderGate.CurrentCount != 0 &&
        _hotkey is { HasActiveGesture: false } && _shortcutHandlerInstalled && _hotkeyDispatcher is not null;

    private bool RightCtrlEnableAvailable() => !_rightCtrlInitializationPending && RightCtrlConfigurationAvailable() &&
        (_rightCtrlAdapter is null || _rightCtrlAdapter.Completion.IsCompleted);

    private void RefreshRightCtrlAvailability()
    {
        if (_terminal || RightCtrlHoldBox is null) return;
        var enableAvailable = RightCtrlAppFlow.CanSavePreference(
            _rightCtrlInitializationPending,
            _rightCtrlSaveBusy,
            RightCtrlConfigurationAvailable(),
            RightCtrlRuntimeHealthy(),
            _rightCtrlAdapter is null || _rightCtrlAdapter.Completion.IsCompleted);
        RightCtrlHoldBox.IsEnabled = enableAvailable;
        SaveRightCtrlButton.IsEnabled = enableAvailable;
        DisableRightCtrlButton.IsEnabled = _rightCtrlSaveBusy || _committedRightCtrlEnabled ||
            _rightCtrlRuntimeActive || _rightCtrlAdapter is { Completion.IsCompleted: false };
    }

    private void RenderRightCtrlStatus()
    {
        if (_terminal || RightCtrlStatusText is null) return;
        var adapter = _rightCtrlAdapter;
        var status = adapter?.Status;
        if (!ShortcutsPaused && _rightCtrlRuntimeActive && _recordingReadiness is { CanRecord: false } readiness &&
            _sessions.Snapshot.State != SessionState.Recording)
        {
            RightCtrlStatusText.Text = $"Not ready: {readiness.Heading}.";
            return;
        }
        if (!ShortcutsPaused && _rightCtrlRuntimeActive && !_grammarInsertion.AutomaticOutputReadyForShortcut)
        {
            RightCtrlStatusText.Text = "Not ready: automatic paste is unavailable. Open Output settings and save to retry.";
            return;
        }
        RightCtrlStatusText.Text = ShortcutsPaused && RightCtrlRuntimeHealthy()
            ? "Right Ctrl starts paused. Release an active hold to finish recording. Resume from the tray menu."
            : _rightCtrlDisabledSaveFailed
            ? "Disabled for this session; preference could not be saved."
            : status is RightCtrlInputStatus.CleanupPending or RightCtrlInputStatus.Stopping
                ? "Right Ctrl input cleanup is pending."
            : _rightCtrlInvalidPreference
                ? "The saved Right Ctrl hold preference is invalid. Right Ctrl hold is off."
            : (_rightCtrlSaveBusy && _rightCtrlLatestOperationEnabled) || status == RightCtrlInputStatus.Preparing
                ? "Preparing Right Ctrl hold…"
            : _rightCtrlRuntimeActive && status is RightCtrlInputStatus.ObservationOnly or RightCtrlInputStatus.Arming
                ? "Enabled. Release Right Ctrl once to arm it."
            : _rightCtrlRuntimeActive && status is RightCtrlInputStatus.Ready or RightCtrlInputStatus.PendingEvidence or RightCtrlInputStatus.Active
                ? "Ready. Hold Right Ctrl alone to dictate."
            : _committedRightCtrlEnabled
                ? "Enabled in settings; unavailable this session."
            : _rightCtrlSettingsUnavailable
                ? "Right Ctrl hold is unavailable this session."
            : adapter?.Status == RightCtrlInputStatus.Preparing
                ? "Preparing Right Ctrl hold…"
            : "Right Ctrl hold is off.";
    }

    private void ReportRightCtrlUnavailable()
    {
        _rightCtrlSettingsUnavailable = true;
        _rightCtrlRuntimeActive = false;
        var adapter = _rightCtrlAdapter;
        try { adapter?.Deactivate(); }
        catch { }
        RequestRightCtrlCleanupRetry(adapter);
        if (!_terminal) RenderRightCtrlStatus();
    }

    private void RequestRightCtrlReconcile()
    {
        if (_terminal || Interlocked.CompareExchange(ref _rightCtrlReconcileQueued, 1, 0) != 0) return;
        if (DispatcherQueue.TryEnqueue(() =>
            {
                Interlocked.Exchange(ref _rightCtrlReconcileQueued, 0);
                ReconcileRightCtrl();
            })) return;
        Interlocked.Exchange(ref _rightCtrlReconcileQueued, 0);
        ReportRightCtrlUnavailable();
    }

    private void ReconcileRightCtrl(bool renderStatus = true)
    {
        var adapter = _rightCtrlAdapter;
        if (adapter is null) return;
        try { adapter.DrainOnUiThread(); }
        catch { _rightCtrlSettingsUnavailable = true; }
        if (_rightCtrlRuntimeActive && adapter.Status == RightCtrlInputStatus.Unavailable)
        {
            _rightCtrlSettingsUnavailable = true;
            _rightCtrlRuntimeActive = false;
            try { adapter.Deactivate(); }
            catch { }
            RequestRightCtrlCleanupRetry(adapter);
        }
        if (adapter.Status == RightCtrlInputStatus.CleanupPending) RequestRightCtrlCleanupRetry(adapter);
        if (!_terminal && renderStatus)
        {
            RenderRightCtrlStatus();
            RefreshRightCtrlAvailability();
        }
    }

    private void RequestRightCtrlCleanupRetry(RightCtrlInputAdapter? adapter)
    {
        if (adapter is null || adapter.Completion.IsCompleted ||
            _rightCtrlCleanupRetry is { IsCompleted: false }) return;
        _rightCtrlCleanupRetry = RetryRightCtrlCleanupAsync(adapter);
    }

    private bool RightCtrlRuntimeHealthy() => _rightCtrlRuntimeActive && _rightCtrlAdapter?.Status is
        RightCtrlInputStatus.ObservationOnly or RightCtrlInputStatus.Arming or RightCtrlInputStatus.Ready or
        RightCtrlInputStatus.PendingEvidence or RightCtrlInputStatus.Active;

    private async Task RetryRightCtrlCleanupAsync(RightCtrlInputAdapter adapter)
    {
        try
        {
            var report = await adapter.StopAsync();
            if (report == RightCtrlStopResult.CleanupPending && !_terminal) RenderRightCtrlStatus();
        }
        catch { if (!_terminal) ReportRightCtrlUnavailable(); }
    }

    private async Task<RightCtrlStopResult> StopRightCtrlCandidateAsync(RightCtrlInputAdapter adapter)
    {
        try { adapter.Deactivate(); }
        catch { _rightCtrlSettingsUnavailable = true; }
        try { ReconcileRightCtrl(renderStatus: false); }
        catch { _rightCtrlSettingsUnavailable = true; }
        try
        {
            var report = await adapter.StopAsync();
            if (report == RightCtrlStopResult.CleanupPending) RequestRightCtrlCleanupRetry(adapter);
            return report;
        }
        catch
        {
            _rightCtrlSettingsUnavailable = true;
            return RightCtrlStopResult.CleanupPending;
        }
    }

    private void TrackRightCtrlCompletion(RightCtrlInputAdapter adapter)
    {
        var observer = ObserveRightCtrlCompletionAsync(adapter);
        _rightCtrlCompletionObservers.Add(observer);
    }

    private async Task ObserveRightCtrlCompletionAsync(RightCtrlInputAdapter adapter)
    {
        try { await adapter.Completion; }
        catch { _rightCtrlSettingsUnavailable = true; }
        if (!ReferenceEquals(_rightCtrlAdapter, adapter)) return;
        _rightCtrlRuntimeActive = false;
        _rightCtrlAdapter = null;
        if (!_terminal)
        {
            RenderRightCtrlStatus();
            RefreshRightCtrlAvailability();
            RefreshRecorderActionAdmission();
        }
    }

    private (RightCtrlInputAdapter? Adapter, Task<RightCtrlStopResult> StopReport) BeginRightCtrlShutdown()
    {
        if (_rightCtrlLatestOperationEnabled) Interlocked.Increment(ref _rightCtrlOperationRevision);
        var adapter = _rightCtrlAdapter;
        _rightCtrlRuntimeActive = false;
        if (adapter is null) return (null, Task.FromResult(RightCtrlStopResult.Stopped));
        try { adapter.Deactivate(); }
        catch { }
        try { adapter.DrainOnUiThread(); }
        catch { }
        try { return (adapter, adapter.StopAsync()); }
        catch { return (adapter, Task.FromResult(RightCtrlStopResult.CleanupPending)); }
    }

    private async Task FinishRightCtrlShutdownAsync(
        RightCtrlInputAdapter? adapter,
        Task<RightCtrlStopResult> initialStop)
    {
        RightCtrlStopResult report;
        try { report = await initialStop; }
        catch { report = RightCtrlStopResult.CleanupPending; }
        while (adapter is not null && !adapter.Completion.IsCompleted)
        {
            if (report == RightCtrlStopResult.CleanupPending)
                RightCtrlStatusText.Text = "Closing—input cleanup pending.";
            try { adapter.DrainOnUiThread(); }
            catch { }
            if (adapter.Completion.IsCompleted) break;
            try { report = await adapter.StopAsync(); }
            catch { report = RightCtrlStopResult.CleanupPending; }
            if (!adapter.Completion.IsCompleted) await Task.Delay(100);
        }
        if (adapter is not null) await adapter.Completion;
    }
}
