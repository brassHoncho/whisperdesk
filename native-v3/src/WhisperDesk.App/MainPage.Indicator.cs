using Microsoft.UI.Xaml;
using WhisperDesk.Core;
using WhisperDesk.Windows;

namespace WhisperDesk_App;

public sealed partial class MainPage
{
    private bool _indicatorUnavailable;
    private DictationDeliverySnapshot? _indicatorOutcome;
    private bool _indicatorOutcomeDismissed;
    private CancellationTokenSource? _indicatorDismissal;
    private CancellationTokenSource? _settledOutcomeDismissal;
    private string? _settledOutcomeKey;
    private bool _settledOutcomeDismissed;
    private CancellationTokenSource? _paletteResultDismissal;
    private long _paletteResultGeneration;
    private string? _paletteResultText;
    private long? IndicatorPreparation => _preStartBusy ? Volatile.Read(ref _preStartRevision) : null;
    private bool IndicatorPreparationCancelled => _preStartCancellation?.IsCancellationRequested == true;

    private void RenderIndicator(RecorderSnapshot snapshot)
    {
        if (_terminal || _indicatorUnavailable) return;
        var delivery = _grammarInsertion.Delivery;
        var state = RecorderIndicatorState.Build(snapshot, IndicatorPreparation, IndicatorPreparationCancelled, delivery);
        var settledOutcomeKey = IndicatorPreparation is null
            ? RecorderIndicatorState.SettledOutcomeKey(snapshot) : null;
        if (settledOutcomeKey is null)
        {
            _settledOutcomeDismissal?.Cancel();
            _settledOutcomeDismissal?.Dispose();
            _settledOutcomeDismissal = null;
            _settledOutcomeKey = null;
            _settledOutcomeDismissed = false;
        }
        else if (!string.Equals(_settledOutcomeKey, settledOutcomeKey, StringComparison.Ordinal))
        {
            _settledOutcomeDismissal?.Cancel();
            _settledOutcomeDismissal?.Dispose();
            _settledOutcomeKey = settledOutcomeKey;
            _settledOutcomeDismissed = false;
            _settledOutcomeDismissal = CancellationTokenSource.CreateLinkedTokenSource(_presentationCancellation.Token);
            _ = DismissSettledOutcomeAsync(settledOutcomeKey!, _settledOutcomeDismissal.Token);
        }
        if (_settledOutcomeDismissed) state = state with { Visible = false };
        // Palette feedback is an idle-only HUD message. Any recorder, pre-start,
        // recovery, or attention state owns the HUD and invalidates stale feedback.
        var recorderOwnsHud = snapshot.Busy || IndicatorPreparation is not null || state.Attention;
        if (recorderOwnsHud)
            ClearPaletteApplyResult();
        var terminalDelivery = delivery is not null && delivery.RecordingId == snapshot.RecordingId &&
            delivery.AttemptId == snapshot.AttemptId && delivery.State != DictationDeliveryState.Pending &&
            !snapshot.Busy && snapshot.HistorySaved && !string.IsNullOrWhiteSpace(snapshot.FinalText) &&
            IndicatorPreparation is null && !state.Attention;
        if (!terminalDelivery)
        {
            _indicatorDismissal?.Cancel(); _indicatorDismissal?.Dispose(); _indicatorDismissal = null;
            _indicatorOutcome = null; _indicatorOutcomeDismissed = false;
        }
        else
        {
            if (_indicatorOutcome != delivery)
            {
                _indicatorDismissal?.Cancel(); _indicatorDismissal?.Dispose();
                _indicatorOutcome = delivery; _indicatorOutcomeDismissed = false;
                _indicatorDismissal = CancellationTokenSource.CreateLinkedTokenSource(_presentationCancellation.Token);
                _ = DismissDeliveryIndicatorAsync(delivery!, _indicatorDismissal.Token);
            }
            if (_indicatorOutcomeDismissed) state = state with { Visible = false };
        }
        if (!recorderOwnsHud && _paletteResultText is { Length: > 0 } paletteResult)
            state = state with { Visible = true, Label = paletteResult };
        if ((_currentRetryTarget is not null || _recoveryInbox.RetryBusy) &&
            state.Primary?.Action == RecorderIndicatorAction.Cancel)
            state = state with { Label = "Retrying", PrimaryLabel = "Stop retry" };
        if (_hud is null && !state.Visible) return;
        try
        {
            _hud ??= new RecorderHud(ExecuteIndicatorCommand);
            _hud.Render(snapshot, state);
        }
        catch (Exception error)
        {
            _indicatorUnavailable = true;
            try { _hud?.Close(); _hud = null; }
            catch { /* Keep the owned window for final shutdown cleanup. */ }
            ShowError("Recording indicator unavailable; use Settings or the tray controls", error);
            if (!snapshot.Busy && HasRecoveryReview(snapshot)) RevealCurrentRecovery();
            else RevealDictationTest();
        }
    }

    internal void PublishPaletteApplyResult(string message, TimeSpan duration)
    {
        if (_terminal || _presentationCancellation.IsCancellationRequested || string.IsNullOrWhiteSpace(message)) return;
        _paletteResultDismissal?.Cancel();
        _paletteResultDismissal?.Dispose();
        _paletteResultDismissal = CancellationTokenSource.CreateLinkedTokenSource(_presentationCancellation.Token);
        var generation = ++_paletteResultGeneration;
        _paletteResultText = message;
        RequestRecorderPresentation();
        _ = DismissPaletteApplyResultAsync(generation, duration, _paletteResultDismissal);
    }

    internal void ClearPaletteApplyResult(bool refresh = false)
    {
        var hadResult = _paletteResultText is not null;
        _paletteResultGeneration++;
        _paletteResultDismissal?.Cancel();
        _paletteResultDismissal?.Dispose();
        _paletteResultDismissal = null;
        _paletteResultText = null;
        if (refresh && hadResult) RequestRecorderPresentation();
    }

    private async Task DismissPaletteApplyResultAsync(long generation, TimeSpan duration, CancellationTokenSource dismissal)
    {
        using var work = _lifetime.Enter();
        if (work is null)
        {
            if (generation == _paletteResultGeneration && ReferenceEquals(_paletteResultDismissal, dismissal))
            {
                _paletteResultText = null;
                _paletteResultDismissal = null;
                dismissal.Dispose();
            }
            return;
        }
        var token = dismissal.Token;
        try
        {
            await Task.Delay(duration, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (generation == _paletteResultGeneration && ReferenceEquals(_paletteResultDismissal, dismissal))
            {
                _paletteResultText = null;
                _paletteResultDismissal = null;
                dismissal.Dispose();
                if (!_terminal && !token.IsCancellationRequested) RequestRecorderPresentation();
            }
        }
    }

    private async Task DismissDeliveryIndicatorAsync(DictationDeliverySnapshot outcome, CancellationToken token)
    {
        using var work = _lifetime.Enter();
        if (work is null) return;
        try
        {
            await Task.Delay(outcome.State == DictationDeliveryState.Unconfirmed ? TimeSpan.FromSeconds(10) : TimeSpan.FromSeconds(3), token);
            if (_terminal || token.IsCancellationRequested || _indicatorOutcome != outcome) return;
            _indicatorOutcomeDismissed = true;
            RequestRecorderPresentation();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task DismissSettledOutcomeAsync(string outcomeKey, CancellationToken token)
    {
        using var work = _lifetime.Enter();
        if (work is null) return;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(3), token);
            if (_terminal || token.IsCancellationRequested || !string.Equals(_settledOutcomeKey, outcomeKey, StringComparison.Ordinal)) return;
            _settledOutcomeDismissed = true;
            RequestRecorderPresentation();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async void ExecuteIndicatorCommand(RecorderIndicatorCommand command)
    {
        using var work = _lifetime.Enter();
        if (work is null || !RecorderIndicatorState.Allows(command, _sessions.Snapshot,
                IndicatorPreparation, IndicatorPreparationCancelled)) return;
        try
        {
            if (command.Action == RecorderIndicatorAction.Review)
            {
                ((App)Application.Current).EnsureSettingsVisible();
                if (!SettingsNavigationBlocked)
                {
                    var snapshot = _sessions.Snapshot;
                    var destination = HasRecoveryReview(snapshot) ? "history" : "dictate";
                    if (destination == "history")
                        RevealCurrentRecovery();
                    else SelectExistingNavigationItem(destination);
                    AppMessage.Title = "Recording needs attention";
                    AppMessage.Message = snapshot.Message ?? "Review the selected microphone, speech model and recovery options.";
                    AppMessage.Severity = Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning;
                    AppMessage.IsOpen = true;
                    _hud?.DismissAttention(command);
                    if (destination == "history") await RefreshRecoveryInboxAsync();
                }
                return;
            }
            if (command.PreparationRevision is not null)
            {
                CancelPendingPreStart();
                UpdatePreStartStatus("Cancelling recording start…");
                RenderIndicator(_sessions.Snapshot);
                return;
            }
            if (command.Action == RecorderIndicatorAction.Stop)
            {
                if (!_recorderGate.Wait(0)) return;
                try
                {
                    if (RecorderIndicatorState.Allows(command, _sessions.Snapshot))
                    {
                        InvalidatePendingHold();
                        await _sessions.StopAsync();
                    }
                }
                finally { ModelSetupPolicy.ReleaseRecorderGateAndRefresh(_recorderGate, SetModelControls); }
            }
            else if (command.Action == RecorderIndicatorAction.Cancel)
            {
                if (_recoveryInbox.RetryBusy) _recoveryInbox.StopRetry();
                else if (_currentRetryTarget is { } retryTarget)
                {
                    if (command.RecordingId == retryTarget.RecordingId && command.AttemptId == retryTarget.AttemptId)
                        await StopCurrentRecoveryRetryAsync(retryTarget);
                }
                else if (!_recoveryInbox.ActionBusy && !_dataBusy)
                {
                    InvalidatePendingHold();
                    if (_preStartBusy) CancelPendingPreStart();
                    _hotkey?.SetRecorderActionAdmission(HotkeyRecorderActionAdmission.Unavailable);
                    _grammarInsertion.CancelActiveCapture("Recording was cancelled from the indicator.");
                    if (RecorderIndicatorState.Allows(command, _sessions.Snapshot)) await _sessions.CancelAsync();
                }
            }
        }
        catch (Exception error) { ShowError("Recording action needs attention", error); }
        finally { if (!_terminal) RenderRecorder(); }
    }

    private static bool HasRecoveryReview(RecorderSnapshot snapshot) => snapshot.Capture is not null ||
        snapshot.Recovery is { AudioRetained: true } ||
        !string.IsNullOrWhiteSpace(snapshot.FinalText) && !snapshot.HistorySaved;
}
