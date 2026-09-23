using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Storage.Pickers;
using Windows.System;
using WhisperDesk.Core;

namespace WhisperDesk_App;

public sealed partial class MainPage
{
    private enum DiagnosticPhase
    {
        ChoosingFolder,
        AwaitingConfirmation,
        Writing,
        Cancelling
    }

    private sealed class DiagnosticOwner(long revision)
    {
        public long Revision { get; } = revision;
        public CancellationTokenSource Cancellation { get; } = new();
        public DiagnosticPhase Phase { get; set; } = DiagnosticPhase.ChoosingFolder;
        public string Status { get; set; } = "Choose a local folder for the safe diagnostic file.";
        public PrivacyStatusSnapshot? FrozenSnapshot { get; set; }
        public IReadOnlyList<PrivacyStatusRow>? FrozenRows { get; set; }
        public string? ConfirmedDestination { get; set; }
        public TaskCompletionSource<bool>? Confirmation { get; set; }
        public bool ConfirmationDecisionMade { get; set; }
        public bool WriterStarted { get; set; }
    }

    private PrivacyStatusSnapshot? _renderedPrivacyStatus;
    private IReadOnlyList<PrivacyStatusRow>? _renderedPrivacyRows;
    private DiagnosticOwner? _diagnosticOwner;
    private long _diagnosticRevision;
    private string? _diagnosticSettledStatus;

    private PrivacyStatusSnapshot CaptureCachedPrivacyStatus() => PrivacyStatusPolicy.Capture(
        _runtimeDraft?.Raw,
        CachedInspectionForCurrentRoot(),
        _sessions.Snapshot) with { LastInsertionDiagnostic = _grammarInsertion.LastInsertionDiagnostic };

    private void RefreshPrivacyStatus()
    {
        if (_terminal || PrivacyStatusList is null) return;
        var snapshot = CaptureCachedPrivacyStatus();
        if (snapshot == _renderedPrivacyStatus) return;
        var rows = PrivacyStatusPolicy.Describe(snapshot);
        _renderedPrivacyStatus = snapshot;
        _renderedPrivacyRows = rows;
        PrivacyStatusList.ItemsSource = _renderedPrivacyRows;
    }

    private bool DiagnosticAdmissionAvailable() =>
        !_terminal && !_exitDecisionPending && !_currentRecoveryBusy && !_loading && _diagnosticOwner is null && !_dataBusy && !_modelBusy &&
        _modelConsentOwner is null && _ownedDialog is null && !_retentionReviewBusy && !_recoveryInbox.ActionBusy;

    private bool ExistingOperationModalAdmissionAvailable() =>
        !_terminal && !_exitDecisionPending && !_currentRecoveryBusy && _diagnosticOwner is null && _ownedDialog is null && _modelConsentOwner is null &&
        !_recoveryInbox.ActionBusy;

    private bool DiagnosticOperationIsCurrent(DiagnosticOwner owner) =>
        !_terminal && ReferenceEquals(_diagnosticOwner, owner) &&
        owner.Revision == Volatile.Read(ref _diagnosticRevision);

    private bool DiagnosticOwnershipMatches(DiagnosticOwner owner) =>
        ReferenceEquals(_diagnosticOwner, owner);

    private void RefreshDiagnosticControls()
    {
        if (_terminal || CreateDiagnosticButton is null) return;
        var owner = _diagnosticOwner;
        CreateDiagnosticButton.IsEnabled = DiagnosticAdmissionAvailable();
        DiagnosticCancelButton.IsEnabled = owner is not null && owner.Phase != DiagnosticPhase.Cancelling &&
            !(owner.Phase == DiagnosticPhase.AwaitingConfirmation && owner.ConfirmationDecisionMade);
        DiagnosticCancelButton.Visibility = DiagnosticCancelButton.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        DiagnosticStatusText.Text = owner?.Status ?? _diagnosticSettledStatus ?? "No safe diagnostic export is active.";

        var confirming = owner is
        {
            Phase: DiagnosticPhase.AwaitingConfirmation,
            ConfirmationDecisionMade: false,
            FrozenSnapshot: not null,
            FrozenRows: not null,
            ConfirmedDestination: not null
        };
        DiagnosticConfirmationPanel.Visibility = confirming ? Visibility.Visible : Visibility.Collapsed;
        DiagnosticConfirmationCreateButton.IsEnabled = confirming;
        DiagnosticConfirmationCancelButton.IsEnabled = confirming;
        if (confirming)
        {
            DiagnosticDestinationText.Text = owner!.ConfirmedDestination;
            DiagnosticFrozenStatusList.ItemsSource = owner.FrozenRows;
            DiagnosticInsertionSummaryText.Text = NativeDiagnosticExport.InsertionConfirmationSummary(
                owner.FrozenSnapshot!.LastInsertionDiagnostic);
        }
        else
        {
            DiagnosticDestinationText.Text = "";
            DiagnosticFrozenStatusList.ItemsSource = null;
            DiagnosticInsertionSummaryText.Text = "";
        }
    }

    private void RefreshReciprocalAdmissionControls()
    {
        RefreshPresentationAdmission();
        ((App)Application.Current).RefreshPaletteAdmission();
        if (_terminal) return;
        RefreshAppearanceControls();
        RefreshPaletteShortcutControls();
        RefreshPaletteShortcutAdmission();
        RefreshDiagnosticControls();
        SetModelControls();
        UpdateRetentionControls();
        RefreshLicenseControls();
        RefreshRecoveryInboxControls();
        RenderCurrentRecovery();
        RenderHistoryBrowser();
    }

    private async void CreateDiagnostic_Click(object sender, RoutedEventArgs e)
    {
        using var work = _lifetime.Enter();
        if (work is null || !DiagnosticAdmissionAvailable()) return;

        var owner = new DiagnosticOwner(Interlocked.Increment(ref _diagnosticRevision));
        _diagnosticOwner = owner;
        _diagnosticSettledStatus = null;
        try
        {
            RefreshReciprocalAdmissionControls();
            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, PickerOwnerHandle());
            var folder = await picker.PickSingleFolderAsync();

            if (!DiagnosticOwnershipMatches(owner)) return;
            if (_terminal) return;
            if (owner.Cancellation.IsCancellationRequested)
            {
                SettleDiagnostic(owner, "Safe diagnostic export cancelled; no file was created.");
                return;
            }
            if (folder is null)
            {
                SettleDiagnostic(owner, "Safe diagnostic export cancelled; no file was created.");
                return;
            }

            var destination = Path.Combine(
                folder.Path,
                $"whisperdesk-safe-diagnostic-{Guid.NewGuid():N}.json");
            var frozenSnapshot = CaptureCachedPrivacyStatus();
            owner.FrozenSnapshot = frozenSnapshot;
            owner.FrozenRows = PrivacyStatusPolicy.Describe(frozenSnapshot);
            owner.ConfirmedDestination = destination;
            owner.Confirmation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            owner.Phase = DiagnosticPhase.AwaitingConfirmation;
            owner.Status = "Review the frozen status and exact destination, then explicitly create or cancel the safe diagnostic file.";
            RefreshDiagnosticControls();
            if (!DiagnosticConfirmationCancelButton.Focus(FocusState.Programmatic))
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (DiagnosticOperationIsCurrent(owner) && PrivacyPanel.Visibility == Visibility.Visible &&
                        owner.Phase == DiagnosticPhase.AwaitingConfirmation && !owner.ConfirmationDecisionMade)
                        DiagnosticConfirmationCancelButton.Focus(FocusState.Programmatic);
                });
            }

            var confirmed = await owner.Confirmation.Task;
            if (!DiagnosticOperationIsCurrent(owner)) return;
            if (!confirmed || owner.Cancellation.IsCancellationRequested)
            {
                SettleDiagnostic(owner, "Safe diagnostic export cancelled; no file was created.");
                return;
            }
            if (!ReferenceEquals(owner.FrozenSnapshot, frozenSnapshot) ||
                !string.Equals(owner.ConfirmedDestination, destination, StringComparison.Ordinal) ||
                owner.WriterStarted)
            {
                SettleDiagnostic(owner, "Safe diagnostic file was not created because the frozen export selection changed.");
                return;
            }

            owner.WriterStarted = true;
            owner.Phase = DiagnosticPhase.Writing;
            owner.Status = "Creating the safe diagnostic file locally…";
            RefreshDiagnosticControls();
            var result = await NativeDiagnosticExport.ExportAsync(frozenSnapshot, destination, owner.Cancellation.Token);
            if (!DiagnosticOperationIsCurrent(owner)) return;
            SettleDiagnostic(owner, DiagnosticResultText(result, destination));
        }
        catch
        {
            if (DiagnosticOperationIsCurrent(owner))
            {
                SettleDiagnostic(owner, owner.Cancellation.IsCancellationRequested
                    ? "Safe diagnostic export cancelled; no completed file was confirmed."
                    : "Safe diagnostic file could not be created. The export did not send any data.");
            }
        }
        finally
        {
            owner.Confirmation?.TrySetResult(false);
            if (DiagnosticOwnershipMatches(owner))
            {
                _diagnosticOwner = null;
                if (!_terminal && _diagnosticSettledStatus is null)
                    _diagnosticSettledStatus = owner.Cancellation.IsCancellationRequested
                        ? "Safe diagnostic export cancelled; no completed file was confirmed."
                        : "Safe diagnostic export ended without creating a confirmed file.";
            }
            owner.Cancellation.Dispose();
            if (!_terminal) RefreshReciprocalAdmissionControls();
        }
    }

    private void DiagnosticConfirmationCreate_Click(object sender, RoutedEventArgs e)
    {
        var owner = _diagnosticOwner;
        if (owner is null || !DiagnosticOperationIsCurrent(owner) ||
            owner.Phase != DiagnosticPhase.AwaitingConfirmation || owner.ConfirmationDecisionMade ||
            owner.Confirmation is null)
            return;
        owner.ConfirmationDecisionMade = true;
        owner.Confirmation.TrySetResult(true);
        RefreshDiagnosticControls();
    }

    private void DiagnosticCancel_Click(object sender, RoutedEventArgs e)
    {
        RequestDiagnosticCancellation();
    }

    private void RequestDiagnosticCancellation()
    {
        var owner = _diagnosticOwner;
        if (owner is null || !DiagnosticOperationIsCurrent(owner) || owner.Phase == DiagnosticPhase.Cancelling ||
            (owner.Phase == DiagnosticPhase.AwaitingConfirmation && owner.ConfirmationDecisionMade)) return;
        var priorPhase = owner.Phase;
        owner.ConfirmationDecisionMade = true;
        owner.Cancellation.Cancel();
        owner.Confirmation?.TrySetResult(false);
        owner.Phase = DiagnosticPhase.Cancelling;
        owner.Status = priorPhase switch
        {
            DiagnosticPhase.ChoosingFolder => "Cancel requested. Close the Windows folder picker to finish.",
            DiagnosticPhase.Writing => "Cancellation requested; waiting for the safe diagnostic writer to finish.",
            _ => "Cancelling the safe diagnostic export…"
        };
        RefreshDiagnosticControls();
    }

    private void DiagnosticConfirmation_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Escape) return;
        RequestDiagnosticCancellation();
        e.Handled = true;
    }

    private void InvalidateDiagnosticForShutdown()
    {
        Interlocked.Increment(ref _diagnosticRevision);
        var owner = _diagnosticOwner;
        if (owner is null) return;
        owner.Cancellation.Cancel();
        owner.ConfirmationDecisionMade = true;
        owner.Confirmation?.TrySetResult(false);
    }

    private void SettleDiagnostic(DiagnosticOwner owner, string status)
    {
        if (!DiagnosticOperationIsCurrent(owner)) return;
        owner.Status = status;
        _diagnosticSettledStatus = status;
        RefreshDiagnosticControls();
    }

    private static string DiagnosticResultText(DiagnosticExportResult result, string destination)
    {
        if (result.Outcome == DiagnosticExportOutcome.Succeeded)
            return $"Safe diagnostic file created\n{destination}";

        var text = result.Outcome == DiagnosticExportOutcome.Cancelled
            ? result.Cleanup == DiagnosticExportCleanup.Deleted
                ? "Safe diagnostic export cancelled; the incomplete file was removed."
                : result.Cleanup == DiagnosticExportCleanup.NotRequired
                    ? "Safe diagnostic export cancelled; no file was created."
                    : "Safe diagnostic export cancelled."
            : result.Failure switch
            {
                DiagnosticExportFailure.InvalidDestination => "Safe diagnostic file was not created because the selected destination was invalid.",
                DiagnosticExportFailure.UnsafeDestination => "Safe diagnostic file was not created because the destination could not be confirmed as a safe local folder.",
                DiagnosticExportFailure.AlreadyExists => "Safe diagnostic file was not created because a file already exists at the selected destination. No file was overwritten. Start a new export to generate a new random filename.",
                DiagnosticExportFailure.EncodingFailed => "Safe diagnostic file was not created because the bounded diagnostic content could not be encoded.",
                DiagnosticExportFailure.CreateFailed => "Safe diagnostic file was not created because a new file could not be created.",
                DiagnosticExportFailure.IdentityFailed => "Safe diagnostic file was not created because the new file identity could not be verified.",
                DiagnosticExportFailure.WriteFailed => "Safe diagnostic file was not created because writing did not complete.",
                DiagnosticExportFailure.CloseFailed => "Safe diagnostic file was not created because the file could not be closed safely.",
                _ => "Safe diagnostic file was not created."
            };
        if (result.Cleanup == DiagnosticExportCleanup.Unconfirmed)
            text += " A file may remain at the selected destination; removal could not be confirmed.";
        return text;
    }
}
