using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WhisperDesk.Core;

namespace WhisperDesk_App;

public sealed partial class MainPage
{
    private RecoveryInboxFlow _recoveryInbox = null!;
    private RecoveryUiDispatcher _recoveryUiDispatcher = null!;
    private ContentDialog? _recoveryConfirmationDialog;

    private RecoveryUiDispatcher CreateRecoveryUiDispatcher() => new(
        () => DispatcherQueue.HasThreadAccess,
        action => DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal, () => action()));

    private RecoveryInboxFlow CreateRecoveryInboxFlow() => new(
        _lifetime,
        _recorderGate,
        RecoveryActionAdmissionAvailable,
        (cursor, token) => _sessions.ListRecoveryAsync(cursor, token),
        QueueRecoveryOwnershipRefresh);

    private bool RecoveryActionAdmissionAvailable()
    {
        var snapshot = _sessions.Snapshot;
        return _startupSucceeded && !_terminal && !_exitDecisionPending && !_currentRecoveryBusy && !_loading && !_dataBusy && !_modelBusy &&
            !_retentionReviewBusy && !_preStartBusy && _diagnosticOwner is null && _ownedDialog is null &&
            _modelConsentOwner is null && _hotkey is not { HasActiveGesture: true } &&
            !snapshot.Busy && snapshot.Capture is null;
    }

    private void QueueRecoveryOwnershipRefresh()
    {
        if (_terminal) return;
        RequestRecorderPresentation();
        if (DispatcherQueue.HasThreadAccess)
        {
            RefreshRecoveryInboxControls();
            RefreshReciprocalAdmissionControls();
            SetConfigurationEnabled(true);
            return;
        }
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal, () =>
        {
            if (_terminal) return;
            RefreshRecoveryInboxControls();
            RefreshReciprocalAdmissionControls();
            SetConfigurationEnabled(true);
        });
    }

    private async Task RefreshRecoveryInboxAsync()
    {
        var pending = _recoveryInbox.RefreshAsync();
        if (!_terminal) RefreshRecoveryInboxControls();
        await pending;
        if (!_terminal) RefreshRecoveryInboxControls();
    }

    private void RefreshRecoveryInboxControls()
    {
        if (_terminal || RecoveryList is null) return;
        _recoveryInbox.RefreshActionAdmission();
        var view = _recoveryInbox.Snapshot;
        var current = _sessions.Snapshot;
        RecoveryList.ItemsSource = current.Capture is not null && !_recoveryInbox.ActionBusy
            ? view.Items.Where(item => item.Summary.Selection?.RecordingId != current.RecordingId).ToArray()
            : view.Items;
        RecoveryStopRetryButton.Visibility = _recoveryInbox.RetryBusy ? Visibility.Visible : Visibility.Collapsed;
        RecoveryLoadingRing.IsActive = view.LoadState == RecoveryInboxLoadState.Loading;
        RecoveryLoadingRing.Visibility = RecoveryLoadingRing.IsActive ? Visibility.Visible : Visibility.Collapsed;
        RecoveryStatusText.Text = current.Capture is not null
            ? $"Earlier-session recordings: {view.ListStatus}"
            : view.ListStatus;
        RecoveryActionStatusText.Text = view.ActionStatus ?? "";
        RecoveryActionStatusText.Visibility = string.IsNullOrWhiteSpace(view.ActionStatus)
            ? Visibility.Collapsed
            : Visibility.Visible;
        RecoveryRefreshButton.IsEnabled = !view.ActionBusy;
        RecoveryPreviousButton.IsEnabled = !view.ActionBusy && view.CanGoBack &&
            view.LoadState != RecoveryInboxLoadState.Loading;
        RecoveryNextButton.IsEnabled = !view.ActionBusy && view.CanGoForward &&
            view.LoadState != RecoveryInboxLoadState.Loading;
        RecoveryPageText.Text = view.CanGoBack ? "An earlier page is available." : "First page";
        ReviewRecoveryButton.IsEnabled = _startupSucceeded && !view.ActionBusy;
        ReviewRecoveryButton.Visibility = view.Items.Count > 0 || view.ActionBusy || view.CanGoBack || view.CanGoForward
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void ReviewRecovery_Click(object sender, RoutedEventArgs e)
    {
        using var work = _lifetime.Enter();
        if (work is null || _terminal) return;
        if (SettingsNavigationBlocked) return;
        RevealCurrentRecovery();
        await RefreshRecoveryInboxAsync();
        if (!_terminal) RevealCurrentRecovery();
    }

    private async void RecoveryRefresh_Click(object sender, RoutedEventArgs e)
    {
        using var work = _lifetime.Enter();
        if (work is null || _terminal) return;
        await RefreshRecoveryInboxAsync();
    }

    private void RecoveryStopRetry_Click(object sender, RoutedEventArgs e)
    {
        if (_terminal || !_recoveryInbox.RetryBusy) return;
        _recoveryInbox.StopRetry();
        RefreshRecoveryInboxControls();
    }

    private async void RecoveryPrevious_Click(object sender, RoutedEventArgs e)
    {
        using var work = _lifetime.Enter();
        if (work is null || _terminal) return;
        var pending = _recoveryInbox.PreviousAsync();
        if (!_terminal) RefreshRecoveryInboxControls();
        await pending;
        if (!_terminal) RefreshRecoveryInboxControls();
    }

    private async void RecoveryNext_Click(object sender, RoutedEventArgs e)
    {
        using var work = _lifetime.Enter();
        if (work is null || _terminal) return;
        var pending = _recoveryInbox.NextAsync();
        if (!_terminal) RefreshRecoveryInboxControls();
        await pending;
        if (!_terminal) RefreshRecoveryInboxControls();
    }

    private void RecoveryPrimaryButton_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: RecoveryInboxItem item } button)
        {
            button.Visibility = item.HasPrimaryAction ? Visibility.Visible : Visibility.Collapsed;
            button.IsEnabled = item.ActionControlsEnabled;
        }
    }

    private void RecoveryDiscardButton_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: RecoveryInboxItem item } button)
        {
            button.Visibility = item.CanDiscard ? Visibility.Visible : Visibility.Collapsed;
            button.IsEnabled = item.ActionControlsEnabled;
        }
    }

    private void RecoveryCpuButton_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: RecoveryInboxItem item } button)
        {
            button.Visibility = item.CanRetryOnCpu ? Visibility.Visible : Visibility.Collapsed;
            button.IsEnabled = item.ActionControlsEnabled;
        }
    }

    private async void RecoveryCpu_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.DataContext is RecoveryInboxItem item)
            await RunRecoveryInboxActionAsync(item, RecoveryInboxAction.RetryCpu);
    }

    private async void RecoveryPrimary_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.DataContext is not RecoveryInboxItem item) return;
        var action = item.AllowedActions.HasFlag(RecoveryInboxAllowedActions.Retry)
            ? RecoveryInboxAction.Retry
            : RecoveryInboxAction.Cleanup;
        await RunRecoveryInboxActionAsync(item, action);
    }

    private async void RecoveryDiscard_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.DataContext is RecoveryInboxItem item)
            await RunRecoveryInboxActionAsync(item, RecoveryInboxAction.Discard);
    }

    private async Task RunRecoveryInboxActionAsync(RecoveryInboxItem item, RecoveryInboxAction action)
    {
        using var work = _lifetime.Enter();
        if (work is null || _terminal) return;
        _ = await _recoveryInbox.RunActionAsync(
            item,
            action,
            execution => action is RecoveryInboxAction.Retry or RecoveryInboxAction.RetryCpu
                ? Task.FromResult(true)
                : ConfirmRecoveryActionAsync(execution),
            ExecuteRecoveryActionAsync);
        if (_terminal) return;
        RefreshRecoveryInboxControls();
        RenderRecorder();
    }

    private async Task<bool> ConfirmRecoveryActionAsync(RecoveryInboxActionExecution execution)
    {
        if (_terminal || !execution.IsCurrent) return false;
        var discard = execution.Action == RecoveryInboxAction.Discard;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = discard ? "Discard this unfinished recording?" : "Finish local audio cleanup?",
            Content = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Text = discard
                    ? "This permanently deletes the selected unfinished recording from this PC. It will not be transcribed."
                    : "The transcript is already saved or discard was already requested. This removes only the remaining local recovery audio."
            },
            PrimaryButtonText = discard ? "Discard recording" : "Finish cleanup",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close
        };
        _recoveryConfirmationDialog = dialog;
        try
        {
            return await ShowOwnedDialogAsync(dialog) == ContentDialogResult.Primary && execution.IsCurrent;
        }
        finally
        {
            if (ReferenceEquals(_recoveryConfirmationDialog, dialog)) _recoveryConfirmationDialog = null;
        }
    }

    private async Task<RecoveryInboxActionResult> ExecuteRecoveryActionAsync(
        RecoveryInboxActionExecution execution)
    {
        switch (execution.Action)
        {
            case RecoveryInboxAction.Retry:
            case RecoveryInboxAction.RetryCpu:
                await _sessions.RecoverAsync(
                    execution.Selection,
                    (expected, token) => ResolveRecoveryProviderAsync(execution, expected, token),
                    execution.Action == RecoveryInboxAction.RetryCpu ? RecoveryRetryChoice.Cpu : RecoveryRetryChoice.Original,
                    execution.Token);
                break;
            case RecoveryInboxAction.Discard:
                await _sessions.DiscardRecoveryAsync(execution.Selection, execution.Token);
                break;
            case RecoveryInboxAction.Cleanup:
                await _sessions.CleanupRecoveryAsync(execution.Selection, execution.Token);
                break;
            default:
                throw new InvalidOperationException("Unsupported recovery action.");
        }
        return RecoveryInboxSettlement.Describe(
            _sessions.Snapshot,
            execution.Action,
            execution.Token.IsCancellationRequested);
    }

    private async Task<ResolvedRecoveryProvider> ResolveRecoveryProviderAsync(
        RecoveryInboxActionExecution execution,
        RecoveryProviderIdentity expected,
        CancellationToken token)
    {
        EnsureRecoveryActionCurrent(execution, token);
        var configuration = await _recoveryUiDispatcher.RunAsync(
            token,
            () => execution.IsCurrent,
            uiToken => ResolveRecoveryConfigurationOnUiAsync(execution, uiToken));
        EnsureRecoveryActionCurrent(execution, token);

        var choice = execution.Action == RecoveryInboxAction.RetryCpu ? RecoveryRetryChoice.Cpu : RecoveryRetryChoice.Original;
        if (!RecoveryRetryPolicy.TryPinConfiguration(expected, configuration, choice, out var pinned))
            throw new InvalidOperationException("Select the same local model and runtime used by this recording before retrying.");
        var provider = await _providers.GetAsync(pinned!, idle: true);
        EnsureRecoveryActionCurrent(execution, token);
        return new(pinned!, provider);
    }

    private async Task<RecorderConfiguration> ResolveRecoveryConfigurationOnUiAsync(
        RecoveryInboxActionExecution execution,
        CancellationToken token)
    {
        EnsureRecoveryActionCurrent(execution, token);
        var flush = await FlushPendingSettingsAsync(token);
        EnsureRecoveryActionCurrent(execution, token);
        if (flush == SettingsSaveOutcome.Failed)
            throw new InvalidOperationException("Current local settings could not be saved.");
        if (flush == SettingsSaveOutcome.Cancelled)
            throw new OperationCanceledException(token);
        if (!TryGetLogicalConfiguration(out var logical, out var error))
            throw new InvalidOperationException(error ?? "Current local configuration is unavailable.");

        RecorderConfiguration? configuration;
        if (logical!.RuntimeSelection == RuntimeSetupPolicy.BuiltinSelection)
        {
            var inspection = await InspectApplicationRuntimeAsync(token);
            EnsureRecoveryActionCurrent(execution, token);
            var resolution = RuntimeSetupPolicy.ResolveEffective(logical, inspection);
            configuration = resolution.Configuration;
            error = resolution.Error;
        }
        else
        {
            var resolution = RuntimeSetupPolicy.ResolveEffective(logical, null);
            configuration = resolution.Configuration;
            error = resolution.Error;
        }
        if (configuration is null || error is not null)
            throw new InvalidOperationException(error ?? "The current local runtime is unavailable.");
        error = configuration.Validate();
        if (error is not null) throw new InvalidOperationException(error);
        return configuration;
    }

    private static void EnsureRecoveryActionCurrent(
        RecoveryInboxActionExecution execution,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!execution.IsCurrent) throw new OperationCanceledException(token);
    }

    private void HideRecoveryDialogForShutdown()
    {
        try { _recoveryConfirmationDialog?.Hide(); }
        catch (InvalidOperationException) { }
    }
}
