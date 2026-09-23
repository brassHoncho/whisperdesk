using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WhisperDesk.Core;

namespace WhisperDesk_App;

public sealed partial class MainPage
{
    private bool _retentionOutcomeUnknown;
    private bool _retentionUnknownReviewed;
    private bool _retentionReviewBusy;
    private ContentDialog? _retentionConfirmationDialog;

    private void PrivacyPanel_Loaded(object sender, RoutedEventArgs e)
    {
        RefreshPrivacyStatus();
        RefreshDiagnosticControls();
        UpdateRetentionControls();
    }

    private void RetentionChoice_Changed(object sender, RoutedEventArgs e) => UpdateRetentionControls();

    private void RetentionDays_TextChanged(object sender, TextChangedEventArgs args) =>
        UpdateRetentionControls();

    private bool NormalRetentionAdmissionAvailable()
    {
        if (_terminal || _dataBusy || _modelBusy || _loading || _retentionReviewBusy ||
            !ExistingOperationModalAdmissionAvailable() ||
            _hotkey is { HasActiveGesture: true }) return false;
        return !_sessions.Snapshot.Busy &&
               _recorderGate.CurrentCount != 0 &&
               _audioPath is null;
    }

    private void UpdateRetentionControls()
    {
        if (_terminal || RetentionDaysBox is null || PreviewRetentionButton is null) return;
        var available = NormalRetentionAdmissionAvailable();
        var explicitAge = ReviewOlderHistoryRadio.IsChecked == true;
        var reviewedUnknown = !_retentionOutcomeUnknown || _retentionUnknownReviewed;
        var decision = RetentionCleanupInput.Decide(
            explicitAge,
            RetentionDaysBox.Text,
            available,
            reviewedUnknown);

        KeepAllHistoryRadio.IsEnabled = available;
        ReviewOlderHistoryRadio.IsEnabled = available;
        RetentionDaysBox.IsEnabled = available && explicitAge;
        PreviewRetentionButton.IsEnabled = decision.CanPreview;
        CancelRetentionButton.IsEnabled =
            _dataBusy && _activeDataOperationSurface == DataOperationSurface.PrivacyCleanup;
        CancelRetentionButton.Visibility = CancelRetentionButton.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        UpdateRetentionStatusFooter(CancelRetentionButton.IsEnabled);
        ReviewUnknownHistoryButton.Visibility = _retentionOutcomeUnknown ? Visibility.Visible : Visibility.Collapsed;
        RetentionReviewDisclosure.Visibility = _retentionOutcomeUnknown ? Visibility.Visible : Visibility.Collapsed;
        ReviewUnknownHistoryButton.IsEnabled =
            _retentionOutcomeUnknown && !_retentionUnknownReviewed && !_retentionReviewBusy &&
            !_dataBusy && !_modelBusy && !_loading && ExistingOperationModalAdmissionAvailable();
    }

    private void SetRetentionDataControlsEnabled(bool enabled, bool cleanupActive)
    {
        if (_terminal || RetentionDaysBox is null) return;
        if (enabled)
        {
            UpdateRetentionControls();
            return;
        }

        KeepAllHistoryRadio.IsEnabled = false;
        ReviewOlderHistoryRadio.IsEnabled = false;
        RetentionDaysBox.IsEnabled = false;
        PreviewRetentionButton.IsEnabled = false;
        ReviewUnknownHistoryButton.IsEnabled = false;
        CancelRetentionButton.IsEnabled = cleanupActive;
        CancelRetentionButton.Visibility = cleanupActive ? Visibility.Visible : Visibility.Collapsed;
        UpdateRetentionStatusFooter(cleanupActive);
    }

    private async void PreviewRetention_Click(object sender, RoutedEventArgs e)
    {
        var reviewedUnknown = !_retentionOutcomeUnknown || _retentionUnknownReviewed;
        var decision = RetentionCleanupInput.Decide(
            ReviewOlderHistoryRadio.IsChecked == true,
            RetentionDaysBox.Text,
            NormalRetentionAdmissionAvailable(),
            reviewedUnknown);
        if (!decision.CanPreview || decision.Days is not { } days)
        {
            if (!_terminal)
            {
                RetentionCleanupStatus.Text = _retentionOutcomeUnknown && !_retentionUnknownReviewed
                    ? "Refresh and review History before starting a new cleanup."
                    : "Choose Review history older than… and enter a whole number from 1 through 36,500.";
                UpdateRetentionStatusFooter(false);
            }
            return;
        }

        RetentionRefreshErrorText.Text = "";
        var flow = CreateRetentionCleanupFlow();
        var result = await flow.RunAsync(days);
        if (_terminal) return;

        if (result.Kind == RetentionCleanupStatusKind.AdmissionRefused)
            RetentionCleanupStatus.Text = "Cleanup is unavailable while another local operation is active.";
        else if (result.Kind is RetentionCleanupStatusKind.Committed or
                 RetentionCleanupStatusKind.Refused or
                 RetentionCleanupStatusKind.OutcomeUnknown)
            RetentionCleanupStatus.Text = RetentionCleanupText.Status(new(
                result.Kind,
                result.Preview,
                result.ApplyResult,
                result.OperationError));
        else if (result.Kind != RetentionCleanupStatusKind.Terminal)
            RetentionCleanupStatus.Text = RetentionCleanupText.Status(new(
                result.Kind,
                result.Preview,
                result.ApplyResult,
                result.OperationError));
        _retentionOutcomeUnknown = result.Kind == RetentionCleanupStatusKind.OutcomeUnknown;
        _retentionUnknownReviewed = false;
        ResetRetentionChoice();
        UpdateRetentionControls();
    }

    private RetentionCleanupFlow CreateRetentionCleanupFlow() => new(
        _lifetime,
        TimeProvider.System,
        () => BeginDataOperation(DataOperationSurface.PrivacyCleanup) ? _dataCancellation!.Token : null,
            token => DrainPendingDataWritesAsync(token),
        (request, token) => RunRetentionStorageWorkerAsync(
            innerToken => _store.PreviewHistoryRetentionAsync(request, innerToken),
            token),
        ConfirmRetentionCleanupAsync,
        (preview, token) => RunRetentionStorageWorkerAsync(
            innerToken => _store.ApplyHistoryRetentionAsync(preview, innerToken),
            token),
        LoadHistoryAsync,
        () => EndDataOperationAsync(),
        PublishRetentionStatus);

    private Task<T> RunRetentionStorageWorkerAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        CancellationToken token) =>
        Task.Run(() => RunRetentionStorageGatedAsync(operation, token), CancellationToken.None);

    private async Task<T> RunRetentionStorageGatedAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        CancellationToken token)
    {
        await _uiDataGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_terminal) throw new OperationCanceledException(token);
            token.ThrowIfCancellationRequested();
            return await operation(token).ConfigureAwait(false);
        }
        finally
        {
            _uiDataGate.Release();
        }
    }

    private async Task<bool> ConfirmRetentionCleanupAsync(HistoryRetentionPreview preview)
    {
        if (_terminal || preview is not
            {
                Status: HistoryRetentionPreviewStatus.Ready,
                CountsComplete: true,
                CandidateCount: > 0
            })
            return false;

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Delete older transcript history?",
            Content = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Text = RetentionCleanupText.Confirmation(preview)
            },
            PrimaryButtonText = RetentionCleanupText.PrimaryButton(preview),
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close
        };
        _retentionConfirmationDialog = dialog;
        try
        {
            return await ShowOwnedDialogAsync(dialog) == ContentDialogResult.Primary;
        }
        finally
        {
            if (ReferenceEquals(_retentionConfirmationDialog, dialog))
                _retentionConfirmationDialog = null;
        }
    }

    private void PublishRetentionStatus(RetentionCleanupStatus status)
    {
        if (_terminal) return;
        if (status.Kind == RetentionCleanupStatusKind.RefreshFailed)
        {
            RetentionRefreshErrorText.Text =
                "Cleanup was committed, but History could not refresh. The committed result above is unchanged.";
            UpdateRetentionStatusFooter(false);
            return;
        }
        if (status.Kind == RetentionCleanupStatusKind.EndFailed)
        {
            RetentionRefreshErrorText.Text = RetentionCleanupText.Status(status);
            UpdateRetentionStatusFooter(false);
            return;
        }
        RetentionCleanupStatus.Text = RetentionCleanupText.Status(status);
        UpdateRetentionStatusFooter(false);
    }

    private void UpdateRetentionStatusFooter(bool cleanupActive)
    {
        if (RetentionStatusFooter is null) return;
        var hasOutcome = _retentionOutcomeUnknown ||
            !string.IsNullOrWhiteSpace(RetentionCleanupStatus.Text) ||
            !string.IsNullOrWhiteSpace(RetentionRefreshErrorText.Text) ||
            RetentionReviewDisclosure.Visibility == Visibility.Visible ||
            ReviewUnknownHistoryButton.Visibility == Visibility.Visible;
        RetentionStatusFooter.Visibility = cleanupActive || hasOutcome ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ResetRetentionChoice()
    {
        KeepAllHistoryRadio.IsChecked = true;
        ReviewOlderHistoryRadio.IsChecked = false;
        RetentionDaysBox.Text = "";
    }

    private void CancelRetention_Click(object sender, RoutedEventArgs e) =>
        RequestDataOperationCancellation();

    private void HideRetentionCleanupDialog()
    {
        try { _retentionConfirmationDialog?.Hide(); }
        catch (InvalidOperationException) { }
    }

    private async void ReviewUnknownHistory_Click(object sender, RoutedEventArgs e)
    {
        RetentionRefreshErrorText.Text = "";
        await RetentionUnknownReviewFlow.RunAsync(
            _lifetime,
            () => _retentionOutcomeUnknown && !_retentionUnknownReviewed &&
                  !_retentionReviewBusy && !_dataBusy && !_modelBusy && !_loading &&
                  ExistingOperationModalAdmissionAvailable(),
            busy =>
            {
                _retentionReviewBusy = busy;
                RefreshReciprocalAdmissionControls();
            },
            LoadHistoryAsync,
            () => !_terminal && !_dataBusy && !_modelBusy && !_loading &&
                  ExistingOperationModalAdmissionAvailable(),
            () =>
            {
                _retentionUnknownReviewed = true;
                Nav.SelectedItem = Nav.MenuItems.OfType<NavigationViewItem>()
                    .First(item => item.Tag?.ToString() == "history");
            },
            _ =>
            {
                RetentionRefreshErrorText.Text =
                    "History could not refresh. Cleanup outcome remains unknown; stay here and try the refresh again.";
                UpdateRetentionStatusFooter(false);
            });
    }
}
