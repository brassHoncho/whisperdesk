using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WhisperDesk.Core;
using WhisperDesk.Windows;

namespace WhisperDesk_App;

public sealed partial class MainPage
{
    private bool _currentRecoveryBusy;
    private RecorderRetainedTarget? _currentRetryTarget;
    private CurrentRecoveryPresentation? _currentRecoveryView;

    private bool CurrentRecoveryAdmission => !_terminal && !_loading && _startupSucceeded &&
        !_exitDecisionPending && !_currentRecoveryBusy && !_dataBusy && !_modelBusy && !_preStartBusy &&
        !_retentionReviewBusy && !_modelPickerOpen && _recorderGate.CurrentCount != 0 &&
        _hotkey?.HasActiveGesture != true && ExistingOperationModalAdmissionAvailable();

    private void RenderCurrentRecovery()
    {
        if (_terminal || CurrentRecoverySection is null) return;
        var snapshot = _sessions.Snapshot;
        var view = CurrentRecoveryPresentation.Build(snapshot, _sessions.Completion.IsCompleted,
            CurrentRecoveryAdmission, _currentRetryTarget is not null);
        CurrentRecoveryCopyButton.IsEnabled = CurrentRecoveryAdmission && view.Visible && view.Target is not null;
        if (view == _currentRecoveryView) return;
        if (view.Target != _currentRecoveryView?.Target || view.Text != _currentRecoveryView?.Text)
            CurrentRecoveryCopyStatus.Visibility = Visibility.Collapsed;
        _currentRecoveryView = view;
        CurrentRecoverySection.Visibility = view.Visible ? Visibility.Visible : Visibility.Collapsed;
        CurrentRecoveryHeading.Text = view.Heading;
        CurrentRecoveryDetail.Text = view.Detail;
        CurrentRecoveryStorage.Text = view.StorageDetail;
        CurrentRecoveryText.Text = view.Text ?? "";
        CurrentRecoveryText.Visibility = CurrentRecoveryCopyButton.Visibility =
            string.IsNullOrWhiteSpace(view.Text) ? Visibility.Collapsed : Visibility.Visible;
        RetryButton.Content = view.RetryLabel;
        RetryButton.Visibility = snapshot.CanRetry && !snapshot.HistorySaved &&
            snapshot.Recovery is not { State: RecoveryState.SavedCleanupPending } ? Visibility.Visible : Visibility.Collapsed;
        RetryButton.IsEnabled = view.CanRetry;
        CurrentRecoveryDiscardButton.Content = view.DiscardLabel;
        CurrentRecoveryDiscardButton.Visibility = snapshot.Capture is not null ? Visibility.Visible : Visibility.Collapsed;
        CurrentRecoveryDiscardButton.IsEnabled = view.CanDiscard;
        CurrentRecoveryStopButton.Visibility = _currentRetryTarget is not null ? Visibility.Visible : Visibility.Collapsed;
        CurrentRecoveryStopButton.IsEnabled = _currentRetryTarget is not null && snapshot.Busy;
    }

    private void RevealCurrentRecovery()
    {
        if (SettingsNavigationBlocked) return;
        SelectExistingNavigationItem("history");
        if (SelectedNavigationTag() != "history") return;
        RenderCurrentRecovery();
        var target = _currentRecoveryView?.Visible == true ? (FrameworkElement)CurrentRecoverySection : RecoveryList;
        target.UpdateLayout();
        target.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
        if (_currentRecoveryView?.Visible == true)
        {
            var action = RetryButton.IsEnabled ? RetryButton : CurrentRecoveryDiscardButton.IsEnabled
                ? CurrentRecoveryDiscardButton : CurrentRecoveryCopyButton.IsEnabled ? CurrentRecoveryCopyButton : null;
            action?.Focus(FocusState.Programmatic);
        }
        else RecoveryRefreshButton.Focus(FocusState.Programmatic);
    }

    private async Task RunCurrentRecoveryAsync(bool discard)
    {
        using var work = _lifetime.Enter();
        var shown = _currentRecoveryView;
        if (work is null || !CurrentRecoveryAdmission || shown?.Target is not { } target ||
            !(discard ? shown.CanDiscard : shown.CanRetry) || !_recorderGate.Wait(0)) return;
        _currentRecoveryBusy = true;
        CurrentRecoveryActionStatus.Visibility = Visibility.Collapsed;
        try
        {
            RefreshReciprocalAdmissionControls();
            if (!target.Matches(_sessions.Snapshot)) return;
            if (discard)
            {
                var cleanup = _sessions.Snapshot.HistorySaved || _sessions.Snapshot.Recovery is { State: RecoveryState.SavedCleanupPending };
                var dialog = new ContentDialog
                {
                    XamlRoot = XamlRoot,
                    Title = cleanup ? "Finish audio cleanup?" : "Discard this recording?",
                    Content = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = cleanup
                        ? "This removes the remaining audio. Your saved transcript stays in History."
                        : "This permanently removes the retained audio. Copy any unsaved transcript you want to keep before discarding." },
                    PrimaryButtonText = cleanup ? "Finish cleanup" : "Discard recording",
                    CloseButtonText = "Keep audio",
                    DefaultButton = ContentDialogButton.Close
                };
                if (await ShowOwnedDialogAsync(dialog) != ContentDialogResult.Primary || _terminal) return;
                if (!target.Matches(_sessions.Snapshot)) return;
                CurrentRecoveryActionStatus.Text = cleanup ? "Finishing audio cleanup…" : "Discarding recording…";
                CurrentRecoveryActionStatus.Visibility = Visibility.Visible;
                _grammarInsertion.CancelActiveCapture("Retained audio was discarded.");
                if (!await _sessions.DiscardRetainedAsync(target))
                {
                    CurrentRecoveryActionStatus.Text = "Audio cleanup could not be confirmed. The recording may still be retained; review recovery before trying again.";
                    CurrentRecoveryActionStatus.Visibility = Visibility.Visible;
                    return;
                }
            }
            else
            {
                var retry = _sessions.RetryRetainedAsync(target);
                var started = _sessions.Snapshot;
                if (started.Busy && started.RecordingId == target.RecordingId && started.AttemptId != target.AttemptId)
                    _currentRetryTarget = RecorderRetainedTarget.From(started);
                RenderCurrentRecovery();
                if (!await retry) return;
            }
            if (_terminal) return;
            var result = _sessions.Snapshot;
            CurrentRecoveryActionStatus.Text = result.Capture is not null || result.Recovery is { AudioRetained: true }
                ? "Audio is still kept on this PC. Review the recording below."
                : result.HistorySaved ? "Transcript saved. Audio cleanup is complete."
                : discard && result.State == SessionState.Idle ? "Recording discarded."
                : "Retry finished without a saved transcript. Review recovery.";
            CurrentRecoveryActionStatus.Visibility = Visibility.Visible;
        }
        catch (Exception error)
        {
            if (!_terminal)
            {
                CurrentRecoveryActionStatus.Text = discard
                    ? "Recovery could not confirm the requested cleanup. The recording may still be retained; review recovery before trying again."
                    : "Retry did not complete. The recording may still be retained; review recovery before trying again.";
                CurrentRecoveryActionStatus.Visibility = Visibility.Visible;
                ShowError("Recovery needs attention", error);
            }
        }
        finally
        {
            _currentRetryTarget = null;
            _currentRecoveryBusy = false;
            ModelSetupPolicy.ReleaseRecorderGateAndRefresh(_recorderGate, SetModelControls);
            if (!_terminal)
            {
                RefreshReciprocalAdmissionControls();
                RenderRecorder();
                try { await RefreshRecoveryInboxAsync(); }
                catch (Exception error) { if (!_terminal) ShowError("Recovery list could not refresh", error); }
            }
        }
    }

    private async void CurrentRecoveryDiscard_Click(object sender, RoutedEventArgs e) => await RunCurrentRecoveryAsync(discard: true);

    private async void CurrentRecoveryStop_Click(object sender, RoutedEventArgs e)
    {
        using var work = _lifetime.Enter();
        if (work is null || _currentRetryTarget is not { } target) return;
        await StopCurrentRecoveryRetryAsync(target);
    }

    private async Task StopCurrentRecoveryRetryAsync(RecorderRetainedTarget target)
    {
        try { await _sessions.StopRetainedRetryAsync(target.RecordingId, target.AttemptId); }
        catch (Exception error) { if (!_terminal) ShowError("Retry could not stop", error); }
    }

    private void CurrentRecoveryCopy_Click(object sender, RoutedEventArgs e)
    {
        using var work = _lifetime.Enter();
        var shown = _currentRecoveryView;
        if (work is null || !CurrentRecoveryAdmission || shown is not { Visible: true, Target: { } target } ||
            string.IsNullOrWhiteSpace(shown.Text) || !_appSession.DataGate.Wait(0)) return;
        try
        {
            var current = _sessions.Snapshot;
            if (!target.Matches(current) || current.FinalText != shown.Text) return;
            CurrentRecoveryCopyStatus.Text = Copy(shown.Text) switch
            {
                LocalClipboardWriteStatus.Copied => "Copied to clipboard.",
                LocalClipboardWriteStatus.CopiedPersistenceUnconfirmed => "Copied. Paste before closing WhisperDesk; clipboard persistence could not be confirmed.",
                LocalClipboardWriteStatus.Busy => "Clipboard busy. Try again.",
                _ => "Copy unavailable. Try again."
            };
            CurrentRecoveryCopyStatus.Visibility = Visibility.Visible;
        }
        finally { _appSession.DataGate.Release(); }
    }

    private void CurrentRecoveryAudio_Click(object sender, RoutedEventArgs e)
    {
        if (SettingsNavigationBlocked) return;
        SelectExistingNavigationItem("dictate");
        if (SelectedNavigationTag() == "dictate") { MicBox.StartBringIntoView(); MicBox.Focus(FocusState.Programmatic); }
    }
}
