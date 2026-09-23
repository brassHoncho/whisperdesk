using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using WhisperDesk.Core;

namespace WhisperDesk_App;

public sealed partial class MainPage
{
    private bool _dataBusy;
    private CancellationTokenSource? _dataCancellation;
    private DataOperationSurface _activeDataOperationSurface;
    private bool _dataRecorderReserved;
    private bool _legacyReconciliationBlocked;
    private IReadOnlySet<LegacyPreferenceId> _legacyReloadRequired = new HashSet<LegacyPreferenceId>();
    private bool _retainDataOperationForReconciliation;
    private LegacyImportExecutionResult? _legacyPendingReconciliation;
    private LegacyPreferencesImportController? _legacyPendingController;
    private LegacyImportWorkflow? _legacyPendingWorkflow;
    private NativeDataTransfer? _legacyPendingTransfer;

    private DataTransferCategories SelectedDataCategories(bool includeSettings)
    {
        var categories = DataTransferCategories.None;
        if (TransferHistoryBox.IsChecked == true) categories |= DataTransferCategories.History;
        if (TransferVocabularyBox.IsChecked == true) categories |= DataTransferCategories.Vocabulary;
        if (TransferSnippetsBox.IsChecked == true) categories |= DataTransferCategories.Snippets;
        if (includeSettings && TransferSettingsBox.IsChecked == true) categories |= DataTransferCategories.Settings;
        return categories;
    }

    private bool BeginDataOperation(DataOperationSurface surface = DataOperationSurface.DataTransfer)
    {
        if (_terminal || _dataBusy || _legacyReconciliationBlocked || _modelBusy || _loading || _retentionReviewBusy ||
            !ExistingOperationModalAdmissionAvailable() || _hotkey is { HasActiveGesture: true }) return false;
        if (_sessions.Snapshot.Busy ||
            _recorderGate.CurrentCount == 0 || _audioPath is not null)
        {
            ShowError("Finish the current recording before changing local data", new InvalidOperationException("Complete or cancel retained audio before changing local data."));
            return false;
        }
        if (!_dataReservation.TryBegin(() =>
            !_terminal && !_dataBusy && !_legacyReconciliationBlocked && !_modelBusy && !_loading &&
            !_retentionReviewBusy && ExistingOperationModalAdmissionAvailable() && !_sessions.Snapshot.Busy &&
            _audioPath is null && (_hotkey is null || !_hotkey.HasActiveGesture))) return false;
        _dataRecorderReserved = true;
        _activeDataOperationSurface = surface;
        _dataBusy = true;
        _dataCancellation = new();
        SetDataControlsEnabled(false);
        SetConfigurationEnabled(false);
        RecordButton.IsEnabled = false;
        RefreshReciprocalAdmissionControls();
        return true;
    }

    private void SetDataControlsEnabled(bool enabled)
    {
        if (_terminal) return;
        var activeTag = DataOperationNavigation.ActiveTag(_activeDataOperationSurface);
        // Leave only the active operation surface and its Cancel available.
        foreach (var item in Nav.MenuItems.OfType<NavigationViewItem>())
            item.IsEnabled = enabled || item.Tag?.ToString() == activeTag;
        foreach (var item in Nav.FooterMenuItems.OfType<NavigationViewItem>())
            item.IsEnabled = enabled;
        if (Nav.SettingsItem is Control settingsItem) settingsItem.IsEnabled = enabled;
        foreach (var (tag, panel) in new (string Tag, UIElement Panel)[]
        {
            ("dictate", DictatePanel), ("history", HistoryPanel), ("vocabulary", VocabularyPanel),
            ("snippets", SnippetsPanel), ("models", ModelsPanel), ("settings", SettingsPanel),
            ("privacy", PrivacyPanel), ("data", DataPanel)
        })
        {
            var active = !enabled && tag == activeTag;
            panel.IsHitTestVisible = enabled || active;
            panel.Opacity = enabled || active ? 1 : 0.55;
        }
        var canStartTransfer = enabled && !_legacyReconciliationBlocked && ExistingOperationModalAdmissionAvailable() &&
            !_retentionReviewBusy && !_dataBusy && !_modelBusy;
        ImportDataButton.IsEnabled = RestoreDataButton.IsEnabled = ExportDataButton.IsEnabled = canStartTransfer;
        TransferHistoryBox.IsEnabled = TransferVocabularyBox.IsEnabled =
        TransferSnippetsBox.IsEnabled = TransferSettingsBox.IsEnabled =
            TransferLicenseBox.IsEnabled = enabled;
        CancelDataButton.IsEnabled = !enabled && !_legacyReconciliationBlocked && _activeDataOperationSurface == DataOperationSurface.DataTransfer;
        if (RetryLegacyReconciliationButton is not null)
            RetryLegacyReconciliationButton.IsEnabled = _legacyReconciliationBlocked &&
                _legacyPendingReconciliation is not null && !_terminal;
        SetRetentionDataControlsEnabled(enabled, _activeDataOperationSurface == DataOperationSurface.PrivacyCleanup);
    }

    private NavigationViewItem ActiveDataOperationNavigationItem() =>
        Nav.MenuItems.OfType<NavigationViewItem>().First(item =>
            item.Tag?.ToString() == DataOperationNavigation.ActiveTag(_activeDataOperationSurface));

    private async Task<LegacyImportDrainResult> DrainPendingDataWritesAsync(
        CancellationToken token, bool includePreferenceDraftConflicts = false)
    {
        var preferenceConflicts = new HashSet<LegacyPreferenceId>();
        var pendingContentCategories = DataTransferCategories.None;
        // Preserve visible preferences by letting the latest debounce finish.
        // New settings edits are frozen before this await.
        var settingsOutcome = await FlushPendingSettingsAsync(token);
        if (settingsOutcome == SettingsSaveOutcome.Failed)
            return new(LegacyImportDrainStatus.SettingsSaveFailed, "Pending runtime settings could not be saved.");
        if (settingsOutcome == SettingsSaveOutcome.Cancelled)
            return new(LegacyImportDrainStatus.Cancelled, "Pending runtime settings save was cancelled.");
        if (_runtimeDraft?.HasPendingChanges == true)
            return new(LegacyImportDrainStatus.RuntimeDraftDirty, "Runtime settings still contain an unsaved draft.");
        try
        {
            if (HasPendingShortcutDraft())
            {
                if (!includePreferenceDraftConflicts)
                    return new(LegacyImportDrainStatus.RuntimeDraftDirty, "Recording shortcut settings still contain an unsaved draft.");
                preferenceConflicts.Add(LegacyPreferenceId.RecordingShortcut);
            }
            // A VAD save owns the same settings gate through its persistence
            // callback. Observe the task only while it is in flight; a prior
            // failed save remains visible as an explicit draft and is not
            // silently retried or discarded.
            var vadSave = _pendingVadSave;
            if (!vadSave.IsCompleted || _vadFlow.SavePending)
            {
                var vadOutcome = await vadSave;
                if (vadOutcome.State == RecorderVadPreferenceSaveState.Failed)
                    return new(LegacyImportDrainStatus.PendingWriteFailed, "Pending voice-detection settings could not be saved.");
                if (vadOutcome.State == RecorderVadPreferenceSaveState.Cancelled)
                    return new(LegacyImportDrainStatus.Cancelled, "Pending voice-detection settings save was cancelled.");
            }
            if (_vadFlow.SavePending || _vadDraftDirty)
            {
                if (!includePreferenceDraftConflicts)
                    return new(LegacyImportDrainStatus.RuntimeDraftDirty, "Voice-detection settings still contain an unsaved draft.");
                preferenceConflicts.UnionWith([LegacyPreferenceId.VadEnabled, LegacyPreferenceId.VadTrailingSilence]);
            }
            if (_grammarDraftDirty)
            {
                if (!includePreferenceDraftConflicts)
                    return new(LegacyImportDrainStatus.RuntimeDraftDirty, "Grammar settings still contain an unsaved draft.");
                preferenceConflicts.UnionWith([LegacyPreferenceId.GrammarEnabled, LegacyPreferenceId.GrammarLevel, LegacyPreferenceId.GrammarCustomWords]);
            }
            if (HasUnsavedCleanupChanges() || _cleanupSaving)
            {
                if (!includePreferenceDraftConflicts)
                    return new(LegacyImportDrainStatus.RuntimeDraftDirty, "Cleanup settings still contain an unsaved draft.");
                preferenceConflicts.UnionWith([LegacyPreferenceId.CleanupEnabled, LegacyPreferenceId.CleanupSmartSpacing,
                    LegacyPreferenceId.CleanupDisabledApps, LegacyPreferenceId.CleanupPerAppInstructions]);
            }
            VocabularyEditDraft? editedVocabulary = null;
            if (_vocabularyEditor.EditingEntryId is long entryId &&
                _vocabulary.FirstOrDefault(entry => entry.Id == entryId) is { } row)
            {
                editedVocabulary = new VocabularyEditDraft(
                    row.Id, row.Profile, row.Spoken, row.Replacement,
                    _vocabularyEditor.EditorRevision);
            }
            if (VocabularyEditorState.IsVisibleDraftConflict(editedVocabulary, SpokenBox.Text, ReplacementBox.Text))
            {
                if (!includePreferenceDraftConflicts)
                    return new(LegacyImportDrainStatus.RuntimeDraftDirty, "Vocabulary editor still contains an unsaved draft.");
                preferenceConflicts.Add(LegacyPreferenceId.ActiveVocabularyProfile);
                pendingContentCategories |= DataTransferCategories.Vocabulary;
            }
            await _grammarInsertion.DrainPendingPublicationAsync(token);
        }
        catch (OperationCanceledException) { return new(LegacyImportDrainStatus.Cancelled, "Pending preference publication was cancelled."); }
        catch { return new(LegacyImportDrainStatus.PendingWriteFailed, "Pending preference publication could not settle."); }
        await _settingsGate.WaitAsync(token);
        _settingsGate.Release();
        await _snippetGate.WaitAsync(token);
        _snippetGate.Release();
        try { await VocabularyWrites.DrainPendingAsync(token); }
        catch (OperationCanceledException) { return new(LegacyImportDrainStatus.Cancelled, "Pending vocabulary work was cancelled."); }
        catch { return new(LegacyImportDrainStatus.PendingWriteFailed, "Pending vocabulary work could not settle."); }
        await _uiDataGate.WaitAsync(token);
        _uiDataGate.Release();
        return new(LegacyImportDrainStatus.Clean)
        {
            PendingEditConflicts = preferenceConflicts,
            PendingContentCategories = pendingContentCategories
        };
    }

    private async Task EndDataOperationAsync(bool retainForReconciliation = false)
    {
        if (_terminal) return;
        if (retainForReconciliation) _retainDataOperationForReconciliation = true;
        if (_retainDataOperationForReconciliation)
        {
            _legacyReconciliationBlocked = true;
            SetDataControlsEnabled(false);
            return;
        }
        // Terminal shutdown owns disposal; normal completion keeps the real
        // reservation held through async validation and only then publishes.
        if (_terminal || !_dataRecorderReserved) return;
        var completion = new DataOperationCompletion(_dataReservation, () => _terminal);
        var released = await completion.CompleteAsync(
            ValidateConfigurationAsync,
            () =>
            {
                _dataRecorderReserved = false;
                _dataBusy = false;
                _activeDataOperationSurface = DataOperationSurface.None;
                SetDataControlsEnabled(true);
                SetConfigurationEnabled(true);
                RefreshReciprocalAdmissionControls();
                _dataCancellation?.Dispose();
                _dataCancellation = null;
                return Task.CompletedTask;
            });
        if (!released && !_terminal)
        {
            _dataRecorderReserved = _dataReservation.IsHeld;
            ShowError("Configuration could not be refreshed", new InvalidOperationException("The data operation could not complete safely."));
        }
    }

    private nint PickerOwnerHandle() => WinRT.Interop.WindowNative.GetWindowHandle(
        (Application.Current as App)?.MainWindow ?? throw new InvalidOperationException("The application window is not ready."));

    private async void ImportData_Click(object sender, RoutedEventArgs e)
    {
        using var work = _lifetime.Enter(); if (work is null) return;
        var preferencesPreviewRequested = TransferSettingsBox.IsChecked == true || TransferLicenseBox.IsChecked == true;
        var categories = SelectedDataCategories(includeSettings: false);
        if (categories == DataTransferCategories.None && !preferencesPreviewRequested)
        {
            ShowError("Choose something to import", new ArgumentException("Select at least one category."));
            return;
        }
        if (!BeginDataOperation()) return;
        var token = _dataCancellation!.Token;
        try
        {
            var drain = await DrainPendingDataWritesAsync(token,
                includePreferenceDraftConflicts: preferencesPreviewRequested);
            if (!drain.IsClean) { DataTransferStatus.Text = "Import is waiting for pending local changes to settle."; return; }
            if (_terminal) return;
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            picker.FileTypeFilter.Add(".db"); picker.FileTypeFilter.Add(".sqlite"); picker.FileTypeFilter.Add(".sqlite3");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, PickerOwnerHandle());
            var file = await picker.PickSingleFileAsync();
            if (_terminal) return;
            if (file is null) { DataTransferStatus.Text = "Import cancelled; no data changed."; return; }
            token.ThrowIfCancellationRequested();
            if (preferencesPreviewRequested)
            {
                // Preference import owns its one-shot transaction and
                // reconciliation. Content-only import remains on the legacy
                // content path below and cannot be partially mixed into it.
                await PreviewLegacyPreferencesAsync(file.Path, file.Name, categories,
                    drain.PendingEditConflicts, drain.PendingContentCategories, token);
                return;
            }
            var transfer = new NativeDataTransfer(_paths);
            DataTransferStatus.Text = "Checking the selected legacy database…";
            var source = file.Path;
            var preview = await Task.Run(() => transfer.PreviewLegacyAsync(source, token), token);
            token.ThrowIfCancellationRequested();
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "Import from the old WhisperDesk?",
                Content = new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    Text = $"Selected source: {file.Name}\nSelected categories: {string.Join(", ", new[] { categories.HasFlag(DataTransferCategories.History) ? "History" : null, categories.HasFlag(DataTransferCategories.Vocabulary) ? "Vocabulary" : null, categories.HasFlag(DataTransferCategories.Snippets) ? "Snippets" : null }.Where(static name => name is not null))}\n\nFound {preview.HistoryRows} history rows, {preview.VocabularyRows} vocabulary entries, and {preview.SnippetRows} snippets. Only your checked categories will be imported.\n\nBackups of both databases will be saved in the new app's Backups folder. The original stays unchanged. Incomplete or file-backed transcripts are skipped; previews are not full transcripts.\n\nSettings, licenses, cloud consent, audio, and other legacy features are not imported. Old timestamps without a timezone use this PC's local timezone."
                },
                PrimaryButtonText = "Import selected data",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close
            };
            if (await ShowOwnedDialogAsync(dialog) != ContentDialogResult.Primary)
            {
                if (!_terminal) DataTransferStatus.Text = "Import cancelled; no data changed.";
                return;
            }
            token.ThrowIfCancellationRequested();
            DataTransferStatus.Text = "Backing up and importing local data…";
            var report = await Task.Run(() => transfer.ImportLegacyAsync(source, categories, token), token);
            if (_terminal) return;
            DataTransferStatus.Text = $"Imported {report.ImportedHistory} transcripts, {report.ImportedVocabulary} vocabulary entries, and {report.ImportedSnippets} snippets. Already imported: {report.AlreadyImportedTotal}. Skipped: {report.SkippedFileBacked + report.SkippedMissingContent + report.SkippedInvalid + report.SkippedUnknownType}.\nBackups: {report.LegacyBackupFileName}, {report.NativeBackupFileName}.";
            // The import is already committed: a failed refresh must not imply rollback.
            try { await LoadHistoryAsync(); await LoadVocabularyAsync(); await LoadSnippetsAsync(); await RefreshRecoveryInboxAsync(); }
            catch (Exception error) { ShowError("Import completed; a list could not refresh", error); }
        }
        catch (LegacyPreferencesPreparationException failure)
        {
            if (!_terminal) DataTransferStatus.Text = LegacyPreferencesImportAppFlow.DescribePreparationFailure(failure);
        }
        catch (OperationCanceledException) { if (!_terminal) DataTransferStatus.Text = "Import cancelled. No incomplete import was committed; any completed backups remain local."; }
        catch (Exception error) { if (!_terminal) DataTransferStatus.Text = "Import failed. The original database is unchanged; no incomplete import was committed."; ShowError("Data could not be imported", error); }
        finally { await EndDataOperationAsync(); }
    }

    private async void RestoreData_Click(object sender, RoutedEventArgs e)
    {
        using var work = _lifetime.Enter(); if (work is null) return;
        var categories = SelectedDataCategories(includeSettings: true);
        if (categories == DataTransferCategories.None)
        {
            ShowError("Choose something to restore", new ArgumentException("Select at least one category."));
            return;
        }
        if (!BeginDataOperation()) return;
        var token = _dataCancellation!.Token;
        var restartRequired = false;
        try
        {
            var drain = await DrainPendingDataWritesAsync(token);
            if (!drain.IsClean) { DataTransferStatus.Text = "Restore is waiting for pending local changes to settle."; return; }
            if (_terminal) return;
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            picker.FileTypeFilter.Add(".json");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, PickerOwnerHandle());
            var file = await picker.PickSingleFileAsync();
            if (_terminal) return;
            if (file is null) { DataTransferStatus.Text = "Restore cancelled; no data changed."; return; }
            token.ThrowIfCancellationRequested();
            DataTransferStatus.Text = "Checking the selected export…";
            var transfer = new NativeDataTransfer(_paths);
            await using var plan = await Task.Run(() => transfer.PrepareNativeRestoreAsync(file.Path, token), token);
            var preview = plan.Preview;
            if ((categories & ~preview.AvailableCategories) != 0)
            {
                DataTransferStatus.Text = "The selected export does not contain every checked category. Change the selection and try again.";
                return;
            }
            token.ThrowIfCancellationRequested();
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "Restore this WhisperDesk export?",
                Content = new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    Text = $"File: {file.Name}\nContains {preview.HistoryRows} transcripts, {preview.VocabularyRows} vocabulary entries, {preview.SnippetRows} snippets, and {preview.SettingValues} compatible preferences. Only checked categories will be restored.\n\nYour existing data is kept. If an existing transcript conflicts, the restore stops without applying changes. Repeating this same file will not add the same entries twice. Private copies of this file and your current data are saved first." +
                        (categories.HasFlag(DataTransferCategories.Settings)
                            ? "\n\nChecked preferences replace current choices. Recording will pause until you exit WhisperDesk from the tray and reopen it."
                            : "")
                },
                PrimaryButtonText = "Restore selected data",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close
            };
            if (await ShowOwnedDialogAsync(dialog) != ContentDialogResult.Primary)
            {
                if (!_terminal) DataTransferStatus.Text = "Restore cancelled; no data changed.";
                return;
            }
            token.ThrowIfCancellationRequested();
            DataTransferStatus.Text = "Backing up and restoring your data…";
            var report = await Task.Run(() => transfer.RestoreNativeAsync(plan, categories, token), token);
            if (_terminal) return;
            restartRequired = categories.HasFlag(DataTransferCategories.Settings);
            DataTransferStatus.Text = $"Restored {report.ImportedHistory} transcripts, {report.ImportedVocabulary} vocabulary entries, {report.ImportedSnippets} snippets, and {report.AppliedSettings} preferences. Already present from this file: {report.AlreadyPresentHistory + report.AlreadyImportedVocabulary + report.AlreadyImportedSnippets}.\nPrivate backups: {report.SourceBackupFileName}, {report.NativeBackupFileName}." +
                (restartRequired ? "\nRecording is paused. Exit WhisperDesk from the tray and reopen it to apply restored preferences." : "");
            // A refresh failure cannot undo a committed restore. Report that distinction.
            try
            {
                if (categories.HasFlag(DataTransferCategories.History)) { await LoadHistoryAsync(); await RefreshRecoveryInboxAsync(); }
                if (categories.HasFlag(DataTransferCategories.Vocabulary)) await LoadVocabularyAsync();
                if (categories.HasFlag(DataTransferCategories.Snippets)) await LoadSnippetsAsync();
            }
            catch (Exception error) { ShowError("Restore completed; a list could not refresh", error); }
        }
        catch (OperationCanceledException) { if (!_terminal) DataTransferStatus.Text = "Restore cancelled. No incomplete restore was committed; any completed private backups remain local."; }
        catch (NativeRestoreOutcomeUncertainException error)
        {
            restartRequired = true;
            if (!_terminal) DataTransferStatus.Text = "The restore outcome could not be confirmed. Recording is paused; exit WhisperDesk from the tray, reopen it, and inspect your data before trying again.";
            ShowError("Restore needs a restart", error);
        }
        catch (Exception error)
        {
            if (!_terminal) DataTransferStatus.Text = "Restore did not complete. The selected export remains unchanged; check the error before trying again.";
            ShowError("Data could not be restored", error);
        }
        finally { await EndDataOperationAsync(retainForReconciliation: restartRequired); }
    }

    private async void ExportData_Click(object sender, RoutedEventArgs e)
    {
        using var work = _lifetime.Enter(); if (work is null) return;
        var categories = SelectedDataCategories(includeSettings: true);
        if (categories == DataTransferCategories.None)
        {
            ShowError("Choose something to export", new ArgumentException("Select at least one category."));
            return;
        }
        if (!BeginDataOperation()) return;
        var token = _dataCancellation!.Token;
        try
        {
            var drain = await DrainPendingDataWritesAsync(token);
            if (!drain.IsClean) { DataTransferStatus.Text = "Export is waiting for pending local changes to settle."; return; }
            if (_terminal) return;
            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, PickerOwnerHandle());
            var folder = await picker.PickSingleFolderAsync();
            if (_terminal) return;
            if (folder is null) { DataTransferStatus.Text = "Export cancelled; no file created."; return; }
            token.ThrowIfCancellationRequested();
            var name = $"WhisperDesk-export-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.json";
            var target = Path.Combine(folder.Path, name);
            DataTransferStatus.Text = "Exporting selected local data…";
            var transfer = new NativeDataTransfer(_paths);
            var report = await Task.Run(() => transfer.ExportAsync(target, categories, token), token);
            if (_terminal) return;
            DataTransferStatus.Text = $"Exported {report.ExportedHistory} transcripts, {report.ExportedVocabulary} vocabulary entries, {report.ExportedSnippets} snippets, and {report.ExportedSettings} safe preferences.\nCreated {name} in your selected folder. Keep it private: selected text is included.";
        }
        catch (NativeExportIncompleteException incomplete)
        {
            if (!_terminal)
                DataTransferStatus.Text = incomplete.WasCancelled
                    ? "Export cancelled. A partial file may remain in the selected folder; review it before sharing."
                    : "Export failed. A partial file may remain in the selected folder; review it before sharing.";
            if (!incomplete.WasCancelled) ShowError("Data could not be exported", incomplete);
        }
        catch (OperationCanceledException) { if (!_terminal) DataTransferStatus.Text = "Export cancelled; no completed export was published."; }
        catch (Exception error) { if (!_terminal) DataTransferStatus.Text = "Export failed. Existing files were not overwritten."; ShowError("Data could not be exported", error); }
        finally { await EndDataOperationAsync(); }
    }

    private void CancelData_Click(object sender, RoutedEventArgs e)
    {
        RequestDataOperationCancellation();
    }

    private async void RetryLegacyReconciliation_Click(object sender, RoutedEventArgs e)
    {
        using var work = _lifetime.Enter();
        if (work is null || _terminal || !_legacyReconciliationBlocked || _legacyPendingReconciliation is null || _legacyPendingWorkflow is null) return;
        using var operationCancellation = new CancellationTokenSource();
        _dataCancellation = operationCancellation;
        RetryLegacyReconciliationButton.IsEnabled = false;
        DataTransferStatus.Text = "Reloading affected local state; the import transaction will not be replayed…";
        try
        {
            var workflowResult = await _legacyPendingWorkflow.RetryAsync(_dataCancellation.Token);
            if (_terminal || workflowResult.Presentation.IsTerminal) return;
            DataTransferStatus.Text = workflowResult.Presentation.Message;
            _legacyReconciliationBlocked = workflowResult.Presentation.RetryAvailable;
            RetryLegacyReconciliationButton.IsEnabled = workflowResult.Presentation.RetryAvailable && !_terminal;
        }
        finally
        {
            if (ReferenceEquals(_dataCancellation, operationCancellation))
                _dataCancellation = null;
        }
    }

    private void RequestDataOperationCancellation()
    {
        if (_terminal || _dataCancellation is null) return;
        _dataCancellation.Cancel();
        if (_activeDataOperationSurface == DataOperationSurface.PrivacyCleanup)
        {
            HideRetentionCleanupDialog();
            RetentionCleanupStatus.Text = "Cancellation requested; waiting for cleanup to finish. A completed deletion cannot be undone.";
        }
        else
        {
            DataTransferStatus.Text = "Cancelling… If a Windows picker is open, close it to return.";
        }
    }
}
