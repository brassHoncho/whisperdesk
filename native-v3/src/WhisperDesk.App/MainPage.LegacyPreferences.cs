using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using WhisperDesk.Core;

namespace WhisperDesk_App;

public sealed partial class MainPage
{
    private sealed class LegacyPreferenceControlState
    {
        public required CheckBox ImportBox { get; init; }
        public CheckBox? ConflictBox { get; init; }
        public CheckBox? NativeEnableBox { get; init; }
        public CheckBox? EnableShortcutBox { get; init; }
        public CheckBox? PreserveHoldBox { get; init; }
        public IReadOnlyList<(RadioButton Button, string Source)> ShortcutChoices { get; init; } = [];
    }

    /// <summary>
    /// Builds the Phase2 executor over the same operation reservation and
    /// NativeDataTransfer/NativeLicenseStore instances that prepared the
    /// preview. Phase3 will add the explicit confirmation/reconciliation call
    /// site; the adapter remains private to the owned MainPage flow.
    /// </summary>
    private async Task<LegacyImportExecutionResult> ExecutePreparedLegacyPreferencesAsync(
        NativeDataTransfer transfer, LegacyPreferencesImportPlan plan,
        LegacyImportPreviewSession session,
        LegacyPreferencesImportDecisions decisions,
        RecordingShortcutSettings? proposedShortcut,
        RecordingShortcutSettings? currentShortcut,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transfer);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(decisions);
        var hotkey = _hotkey;
        var coordinator = new LegacyPreferencesImportCoordinator(
            admissionAvailable: () => !_terminal && _dataBusy && !_legacyReconciliationBlocked && _dataRecorderReserved &&
                !_modelBusy && !_loading && !_retentionReviewBusy &&
                ExistingOperationModalAdmissionAvailable() &&
                !_sessions.Snapshot.Busy && _audioPath is null &&
                _recorderGate.CurrentCount == 0 &&
                (hotkey is null || !hotkey.HasActiveGesture),
            drain: token => DrainPendingDataWritesAsync(token, includePreferenceDraftConflicts: true),
            // The plan owns the already-admitted native license preparation;
            // no second license gate or transfer owner is created here.
            commit: token =>
            {
                // Candidate registration may fail before this callback. Mark
                // the preview consumed only at the real Core-attempt boundary.
                session.MarkConsumed();
                return transfer.CommitPreparedLegacyImportAsync(plan, decisions, token);
            },
            saveShortcut: hotkey is null
                ? null
                : (settings, persist, isTerminal) => hotkey.SaveAsync(settings, persist, isTerminal),
            isTerminal: () => _terminal);
        return await coordinator.ExecuteAsync(proposedShortcut, currentShortcut, cancellationToken);
    }

    private static RecordingShortcutSettings? ProposedShortcutFor(
        LegacyPreferencesImportPlan plan, LegacyPreferencesImportDecisions decisions,
        RecordingShortcutSettings? current)
    {
        if (!decisions.ShouldImport(LegacyPreferenceId.RecordingShortcut)) return current;
        var decision = decisions.Decisions[LegacyPreferenceId.RecordingShortcut];
        if (string.IsNullOrWhiteSpace(decision.SelectedShortcutSource)) return null;
        var candidate = plan.Parsed.ShortcutCandidates.FirstOrDefault(item =>
            item.Status == LegacyPreferenceStatus.Ready &&
            string.Equals(item.SourceText, decision.SelectedShortcutSource, StringComparison.Ordinal));
        if (candidate?.Chord is null) return null;
        var raw = candidate.Chord.Display;
        if (!RecordingShortcutChord.TryParse(raw, out var chord, out _)) return null;
        var destination = plan.Destination.GetValueOrDefault(LegacyPreferenceId.RecordingShortcut);
        var enabled = decision.EnableGlobalShortcut || destination?.StartsWith("false\u001f", StringComparison.Ordinal) != true;
        var mode = decision.PreserveNativeHoldMode && destination?.EndsWith("\u001fhold", StringComparison.Ordinal) == true
            ? RecordingShortcutMode.Hold : RecordingShortcutMode.Toggle;
        return new(enabled, chord!, mode);
    }

    private async Task<LegacyImportReconciliationResult> ReconcileCommittedLegacyPreferencesAsync(
        LegacyImportExecutionResult execution, CancellationToken cancellationToken,
        string? onlyConsumer = null, LegacyImportAffectedState? affectedOverride = null)
    {
        if (!execution.IsCommitted || execution.CoreResult is null)
            return LegacyImportReconciliationResult.Failed("transaction", "The durable import outcome was not committed.");
        var affected = affectedOverride ?? LegacyImportAffectedState.FromExecution(execution);
        var imported = affected.PreferenceIds;
        var content = affected.ContentCategories;
        try
        {
            if (_terminal) return LegacyImportReconciliationResult.Failed("shutdown", "WhisperDesk is closing.");
            if ((onlyConsumer is null or "shortcut") && imported.Contains(LegacyPreferenceId.RecordingShortcut))
            {
                var current = _hotkey?.CurrentSettings ?? _committedShortcut;
                var settings = await _store.GetSettingsAsync(RecordingShortcutSettings.Keys, cancellationToken);
                if (_terminal) return LegacyImportReconciliationResult.Failed("shutdown", "WhisperDesk is closing.");
                var loaded = RecordingShortcutSettings.FromSettings(settings);
                if (!loaded.IsValid) return LegacyImportReconciliationResult.Failed("shortcut", "The imported recording shortcut is invalid.");
                var candidateShortcut = current with
                {
                    Enabled = loaded.Settings.Enabled,
                    Chord = loaded.Settings.Chord,
                    Mode = loaded.Settings.Mode
                };
                // Replace only an existing adapter epoch; this never starts a
                // new grammar runtime or reinitializes startup lifetimes.
                if (_terminal) return LegacyImportReconciliationResult.Failed("shutdown", "WhisperDesk is closing.");
                var shortcutResult = await _grammarInsertion.ReplaceInvocationKeyForReconciliationAsync(
                    candidateShortcut.Chord.VirtualKey, cancellationToken);
                if (_terminal) return LegacyImportReconciliationResult.Failed("shutdown", "WhisperDesk is closing.");
                if (!shortcutResult.IsReconciled)
                    return LegacyImportReconciliationResult.Failed("shortcut", shortcutResult.Detail ?? "The recording shortcut could not be rebound.");
                _committedShortcut = candidateShortcut;
                ShowShortcutDraft(_committedShortcut);
                RenderShortcutStatus();
            }

            if ((onlyConsumer is null or "vocabulary") && (imported.Contains(LegacyPreferenceId.ActiveVocabularyProfile) ||
                content.HasFlag(DataTransferCategories.Vocabulary)))
            {
                var entries = await _store.ListVocabularyAsync(null, cancellationToken);
                if (_terminal) return LegacyImportReconciliationResult.Failed("shutdown", "WhisperDesk is closing.");
                var savedProfile = await _store.GetSettingAsync(VocabularyEditorState.ActiveProfileSettingKey, cancellationToken);
                if (_terminal) return LegacyImportReconciliationResult.Failed("shutdown", "WhisperDesk is closing.");
                var resolution = VocabularyEditorState.ResolveStartup(entries, savedProfile);
                _vocabularyEditor.ApplyCommittedSnapshot(resolution);
                _appSession.RecordingState.PublishVocabulary(resolution.Profile, entries);
                RepopulateVocabularyProfiles();
                RefreshVocabularyView();
                if (resolution.Notice is not null) VocabularyStatusText.Text = resolution.Notice;
            }

            if ((onlyConsumer is null or "grammar") && (imported.Contains(LegacyPreferenceId.GrammarEnabled) ||
                imported.Contains(LegacyPreferenceId.GrammarLevel) ||
                imported.Contains(LegacyPreferenceId.GrammarCustomWords) ||
                content.HasFlag(DataTransferCategories.Vocabulary))
            )
            {
                var grammarValues = await _store.GetSettingsAsync(
                    [GrammarSettingsCodec.EnabledKey, GrammarSettingsCodec.LevelKey, GrammarSettingsCodec.CustomWordsKey], cancellationToken);
                if (_terminal) return LegacyImportReconciliationResult.Failed("shutdown", "WhisperDesk is closing.");
                var grammar = _grammarInsertion.LoadSettings(grammarValues, _vocabulary);
                ShowGrammarDraft(grammar);
                RenderGrammarStatus(grammar);
                var grammarResult = await _grammarInsertion.PublishVocabularyForReconciliationAsync(_vocabulary, cancellationToken);
                if (_terminal) return LegacyImportReconciliationResult.Failed("shutdown", "WhisperDesk is closing.");
                if (!grammarResult.IsReconciled)
                    return LegacyImportReconciliationResult.Failed("grammar", grammarResult.Detail ?? "The active grammar dictionary could not be prepared.");
            }

            if ((onlyConsumer is null or "vad") && (imported.Contains(LegacyPreferenceId.VadEnabled) ||
                imported.Contains(LegacyPreferenceId.VadTrailingSilence))
            )
            {
                var vadValues = await _store.GetSettingsAsync(RecorderVadSettings.Keys, cancellationToken);
                if (_terminal) return LegacyImportReconciliationResult.Failed("shutdown", "WhisperDesk is closing.");
                var vad = _vadFlow.Load(vadValues);
                _vadDraftDirty = false;
                ShowVadDraft(vad.Options);
                RenderVadStatus();
            }

            if ((onlyConsumer is null or "cleanup") && imported.Any(id => id is
                LegacyPreferenceId.CleanupEnabled or LegacyPreferenceId.CleanupSmartSpacing or
                LegacyPreferenceId.CleanupDisabledApps or LegacyPreferenceId.CleanupPerAppInstructions))
            {
                var cleanupValues = await _store.GetSettingsAsync(CleanupSettingsCodec.Keys, cancellationToken);
                if (_terminal) return LegacyImportReconciliationResult.Failed("shutdown", "WhisperDesk is closing.");
                var published = await _grammarInsertion.PublishCommittedCleanupSettingsAsync(cleanupValues, cancellationToken);
                if (_terminal) return LegacyImportReconciliationResult.Failed("shutdown", "WhisperDesk is closing.");
                if (published.State != CleanupPublishState.PublishedValid)
                    return LegacyImportReconciliationResult.Failed("cleanup", "Committed cleanup preferences could not be loaded. Reload the imported preferences before recording.");
                ShowCleanupSettings(published.Effective);
            }

            if ((onlyConsumer is null or "history") && content.HasFlag(DataTransferCategories.History))
            {
                await LoadHistoryAsync();
                if (_terminal) return LegacyImportReconciliationResult.Failed("shutdown", "WhisperDesk is closing.");
                await RefreshRecoveryInboxAsync();
            }
            if (_terminal) return LegacyImportReconciliationResult.Failed("shutdown", "WhisperDesk is closing.");
            if ((onlyConsumer is null or "snippets") && content.HasFlag(DataTransferCategories.Snippets)) { await LoadSnippetsAsync(); if (_terminal) return LegacyImportReconciliationResult.Failed("shutdown", "WhisperDesk is closing."); }
            if ((onlyConsumer is null or "license") && imported.Contains(LegacyPreferenceId.SavedLicense))
            {
                var date = DateOnly.FromDateTime(DateTime.Now);
                var license = await _nativeLicenseStore.ReadAsync(date, cancellationToken);
                if (_terminal) return LegacyImportReconciliationResult.Failed("shutdown", "WhisperDesk is closing.");
                RenderLicenseOutcome(new NativeLicenseOperationOutcome(
                    NativeLicenseOperationKind.Completed, license, date));
            }
            if (onlyConsumer is null) RefreshPrivacyStatus();
            if (_terminal) return LegacyImportReconciliationResult.Failed("shutdown", "WhisperDesk is closing.");
            if (onlyConsumer is null) await ValidateConfigurationAsync();
            return _terminal
                ? LegacyImportReconciliationResult.Failed("shutdown", "WhisperDesk is closing.")
                : LegacyImportReconciliationResult.Success(onlyConsumer ?? "all");
        }
        catch (OperationCanceledException) { return LegacyImportReconciliationResult.Failed("reconciliation", "Reconciliation was cancelled before the affected consumer settled."); }
        catch (Exception) { return LegacyImportReconciliationResult.Failed("reconciliation", "An affected consumer could not be reconciled."); }
    }

    private static string StatusText(LegacyPreferenceStatus status) => status switch
    {
        LegacyPreferenceStatus.Ready => "Ready to review",
        LegacyPreferenceStatus.DestinationConflict => "Native value differs — explicit replacement required",
        LegacyPreferenceStatus.RequiresNativeEnable => "Requires native enablement — not selected",
        LegacyPreferenceStatus.PendingEditConflict => "Pending native edit — not selected",
        LegacyPreferenceStatus.AlreadyImported => "Already imported",
        LegacyPreferenceStatus.NotSelected => "Not selected",
        LegacyPreferenceStatus.Missing => "Missing from the legacy database",
        LegacyPreferenceStatus.Invalid => "Invalid legacy value",
        LegacyPreferenceStatus.Unsupported => "Not supported by native WhisperDesk",
        LegacyPreferenceStatus.Unavailable => "Unavailable for this device",
        _ => "Needs review"
    };

    private static string UnsupportedText(LegacyUnsupportedPreferenceSummary summary) =>
        summary.Status switch
        {
            LegacyUnsupportedInspectionStatus.Present =>
                $"{summary.Reason}: not available ({summary.RecognizedSettingCount} setting(s) found)",
            LegacyUnsupportedInspectionStatus.Absent => $"{summary.Reason}: not present",
            _ => $"{summary.Reason}: not inspected"
        };

    private async Task PreviewLegacyPreferencesAsync(
        string sourcePath, string sourceName, DataTransferCategories categories,
        IReadOnlySet<LegacyPreferenceId> pendingEditConflicts,
        DataTransferCategories pendingContentCategories,
        CancellationToken cancellationToken)
    {
        var captureDialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Prepare a private legacy preview",
            Content = new TextBlock
            {
                Text = $"Selected source: {sourceName}\nSelected categories: {DescribeCategories(categories)}\n\nWhisperDesk will create a private read-only snapshot for review. The source and native database remain unchanged. Values are inspected only for the selected compatible fields; the saved license remains a separate unchecked choice.",
                TextWrapping = TextWrapping.Wrap
            },
            PrimaryButtonText = "Create preview",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close
        };
        if (await ShowOwnedDialogAsync(captureDialog) != ContentDialogResult.Primary) return;
        cancellationToken.ThrowIfCancellationRequested();

        var selected = new HashSet<LegacyPreferenceId>();
        if (TransferSettingsBox.IsChecked == true)
            selected.UnionWith(LegacyPreferencesImportAppFlow.SelectablePreferenceIds.Where(static id => id != LegacyPreferenceId.SavedLicense));
        if (TransferLicenseBox.IsChecked == true) selected.Add(LegacyPreferenceId.SavedLicense);
        var options = new LegacyPreferencesImportOptions
        {
            Selected = selected,
            Categories = categories,
            LicenseStore = TransferLicenseBox.IsChecked == true ? _nativeLicenseStore : null
        };
        var transfer = new NativeDataTransfer(_paths);
        _legacyPendingTransfer = transfer;
        DataTransferStatus.Text = "Creating a private legacy preferences snapshot…";
        var plan = await Task.Run(
            () => transfer.PrepareLegacyImportAsync(sourcePath, options, cancellationToken), cancellationToken);
        try
        {
            DataTransferStatus.Text = LegacyPreferencesImportAppFlow.Describe(plan);
            using var session = new LegacyImportPreviewSession(plan, sourceName, categories, pendingEditConflicts,
                pendingContentCategories);
            DataTransferStatus.Text = "Applying the selected preferences and refreshing affected local views…";
            var workflow = new LegacyImportWorkflow(session,
                selected => CreateLegacyPreferencesImportController(session, transfer, plan, selected),
                token => DrainPendingDataWritesAsync(token, includePreferenceDraftConflicts: true));
            _legacyPendingWorkflow = workflow;
            var workflowResult = await workflow.RunPreviewAsync(
                currentSession => ShowLegacyPreferencesPreviewAsync(currentSession, plan, sourceName, categories,
                    currentSession.PendingEditConflicts, currentSession.UnavailableShortcutSources,
                    currentSession.Decisions, cancellationToken),
                (decisions, current) => Task.FromResult(ProposedShortcutFor(plan, decisions, current)),
                () => _hotkey?.CurrentSettings ?? _committedShortcut,
                _ => session.FinalContentCategories,
                cancellationToken);
            if (_terminal || workflowResult.Presentation.IsTerminal) return;
            _legacyPendingController = workflowResult.Controller;
            _legacyReconciliationBlocked = workflowResult.Presentation.RetryAvailable;
            RetryLegacyReconciliationButton.IsEnabled = workflowResult.Presentation.RetryAvailable && !_terminal;
            if (workflowResult.Presentation.State is not LegacyImportWorkflowState.Completed)
            {
                DataTransferStatus.Text = workflowResult.Presentation.Message;
                return;
            }
            var result = workflowResult.ControllerResult;
            if (result is null) return;
            DataTransferStatus.Text = result.Execution.Status == LegacyImportExecutionStatus.RefreshRequired
                ? "Preferences imported. Affected local views were refreshed; verify the current status before recording."
                : "Selected preferences imported and affected local views refreshed.";
        }
        finally
        {
            if (plan.SnapshotCleanupFailure is not null && !_terminal)
                DataTransferStatus.Text += " The private review snapshot could not be removed automatically; it was retained safely for cleanup review.";
        }
    }

    private LegacyPreferencesImportController CreateLegacyPreferencesImportController(
        LegacyImportPreviewSession session, NativeDataTransfer transfer, LegacyPreferencesImportPlan plan,
        LegacyPreferencesImportDecisions decisions)
    {
        return new LegacyPreferencesImportController(
            (proposed, current, token) => ExecutePreparedLegacyPreferencesAsync(
                transfer, plan, session,
                decisions, proposed, current, token),
            (receipt, token) => transfer.ResolveLegacyImportOutcomeAsync(receipt, token),
            async execution =>
            {
                if (_terminal) return;
                _legacyReloadRequired = execution.CoreResult?.OutcomeReceipt is { } receipt
                    ? receipt.AffectedPreferenceIds.ToHashSet()
                    : execution.CoreResult?.Imported.ToHashSet() ?? new HashSet<LegacyPreferenceId>();
                _legacyPendingReconciliation = execution;
                await EndDataOperationAsync(retainForReconciliation: true);
            },
            async () =>
            {
                if (_terminal) return;
                _retainDataOperationForReconciliation = false;
                await EndDataOperationAsync();
                if (_terminal) return;
                _legacyReconciliationBlocked = false;
                _legacyPendingReconciliation = null;
                _legacyPendingController = null;
                _legacyPendingWorkflow = null;
                _legacyPendingTransfer = null;
                _legacyReloadRequired = new HashSet<LegacyPreferenceId>();
            },
            isTerminal: () => _terminal,
            admissionAvailable: () => !_terminal && _dataBusy && !_legacyReconciliationBlocked &&
                _dataRecorderReserved && !_modelBusy && !_loading && !_retentionReviewBusy &&
                ExistingOperationModalAdmissionAvailable() && !_sessions.Snapshot.Busy &&
                _audioPath is null && _recorderGate.CurrentCount == 0 &&
                (_hotkey is null || !_hotkey.HasActiveGesture),
            drain: token => DrainPendingDataWritesAsync(token, includePreferenceDraftConflicts: true),
            reconciler: new LegacyImportConsumerReconciler(),
            consumerAdapters: (execution, affected) => new LegacyImportConsumerAdapters(
                Shortcut: token => ReconcileCommittedLegacyPreferencesAsync(execution, token, "shortcut", affected),
                Vocabulary: token => ReconcileCommittedLegacyPreferencesAsync(execution, token, "vocabulary", affected),
                Grammar: token => ReconcileCommittedLegacyPreferencesAsync(execution, token, "grammar", affected),
                Vad: token => ReconcileCommittedLegacyPreferencesAsync(execution, token, "vad", affected),
                History: token => ReconcileCommittedLegacyPreferencesAsync(execution, token, "history", affected),
                Snippets: token => ReconcileCommittedLegacyPreferencesAsync(execution, token, "snippets", affected),
                License: token => ReconcileCommittedLegacyPreferencesAsync(execution, token, "license", affected),
                Cleanup: token => ReconcileCommittedLegacyPreferencesAsync(execution, token, "cleanup", affected)));
    }

    /// <summary>
    /// Creates the owned, keyboard-operable preview dialog and returns its
    /// controls so the production flow can build typed Core decisions from
    /// the user's actual selections. The dialog itself never commits an import.
    /// </summary>
    private async Task<LegacyPreferencesImportDecisions?> ShowLegacyPreferencesPreviewAsync(
        LegacyImportPreviewSession session, LegacyPreferencesImportPlan plan, string sourceName,
        DataTransferCategories categories, IReadOnlySet<LegacyPreferenceId> pendingEditConflicts,
        IReadOnlySet<string> unavailableShortcutSources,
        LegacyPreferencesImportDecisions? priorDecisions,
        CancellationToken cancellationToken)
    {
        var states = new Dictionary<LegacyPreferenceId, LegacyPreferenceControlState>();
        var issueLabels = new Dictionary<LegacyPreferenceId, TextBlock>();
        var generalIssues = new TextBlock { Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap };
        var body = new StackPanel { Spacing = 14 };
        body.Children.Add(new TextBlock
        {
            Text = $"Captured source: {sourceName}\nSelected categories: {DescribeCategories(categories)}\n\nA private read-only snapshot was captured for this review. The final review refers to that snapshot; no original file is changed.",
            TextWrapping = TextWrapping.Wrap
        });

        if ((categories & DataTransferCategories.AllUserContent) != DataTransferCategories.None)
        {
            var contentChoices = new StackPanel { Spacing = 4 };
            contentChoices.Children.Add(new TextBlock { Text = "Choose content categories from this prepared snapshot:", TextWrapping = TextWrapping.Wrap });
            foreach (var (category, label) in new[]
            {
                (DataTransferCategories.History, "History"),
                (DataTransferCategories.Vocabulary, "Vocabulary"),
                (DataTransferCategories.Snippets, "Snippets")
            })
            {
                if ((categories & category) == DataTransferCategories.None) continue;
                var categoryBox = new CheckBox
                {
                    Content = $"Import {label}", IsChecked = session.FinalContentCategories.HasFlag(category),
                    IsEnabled = !session.PendingContentCategories.HasFlag(category)
                };
                AutomationProperties.SetName(categoryBox, $"Import {label} content");
                categoryBox.Checked += (_, _) => session.SetFinalContentCategories(session.FinalContentCategories | category);
                categoryBox.Unchecked += (_, _) => session.SetFinalContentCategories(session.FinalContentCategories & ~category);
                contentChoices.Children.Add(categoryBox);
                if (session.PendingContentCategories.HasFlag(category))
                {
                    var categoryIssue = session.Issues.FirstOrDefault(issue =>
                        issue.Id == LegacyPreferenceId.Container ||
                        (category == DataTransferCategories.Vocabulary && issue.Id == LegacyPreferenceId.ActiveVocabularyProfile));
                    if (categoryIssue is not null)
                        contentChoices.Children.Add(new TextBlock
                        {
                            Text = categoryIssue.Reason,
                            TextWrapping = TextWrapping.Wrap,
                            Margin = new Thickness(24, 0, 0, 4)
                        });
                }
            }
            body.Children.Add(contentChoices);
        }
        var itemsPanel = new StackPanel { Spacing = 12 };
        foreach (var item in LegacyPreferencesImportAppFlow.BuildPreviewItems(plan))
        {
            var card = new Border
            {
                Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["WdSurfaceCardBrush"],
                BorderBrush = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["WdBorderBrush"],
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(12)
            };
            var content = new StackPanel { Spacing = 7 };
            content.Children.Add(new TextBlock { Text = item.Label, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            var itemStatus = pendingEditConflicts.Contains(item.Id)
                ? LegacyPreferenceStatus.PendingEditConflict : item.Status;
            content.Children.Add(new TextBlock { Text = StatusText(itemStatus), TextWrapping = TextWrapping.Wrap });
            var issueText = string.Join(" ", session.Issues.Where(issue => issue.Id == item.Id)
                .Select(issue => $"Issue: {issue.Reason}"));
            var issueLabel = new TextBlock
            {
                Text = issueText,
                Visibility = string.IsNullOrWhiteSpace(issueText) ? Visibility.Collapsed : Visibility.Visible,
                TextWrapping = TextWrapping.Wrap
            };
            issueLabels[item.Id] = issueLabel;
            content.Children.Add(issueLabel);
            if (item.LegacyValue is not null)
                content.Children.Add(new TextBlock { Text = $"Legacy value: {item.LegacyValue}", TextWrapping = TextWrapping.Wrap });
            if (item.NativeValue is not null)
                content.Children.Add(new TextBlock { Text = $"Current native value: {item.NativeValue}", TextWrapping = TextWrapping.Wrap });
            if (item.IsSensitive)
                content.Children.Add(new TextBlock { Text = "The saved license is checked separately; its code is never displayed.", TextWrapping = TextWrapping.Wrap });
            if (item.Id == LegacyPreferenceId.ActiveVocabularyProfile &&
                LegacyPreferencesImportAppFlow.EmptyProfileNotice(plan, categories) is { } profileNotice)
                content.Children.Add(new TextBlock { Text = profileNotice, TextWrapping = TextWrapping.Wrap });

            var importBox = new CheckBox
            {
                Content = "Import this item",
                IsChecked = priorDecisions?.ShouldImport(item.Id) == true,
                IsEnabled = itemStatus != LegacyPreferenceStatus.PendingEditConflict &&
                    (itemStatus is LegacyPreferenceStatus.Ready or LegacyPreferenceStatus.DestinationConflict || item.RequiresExplicitChoice)
            };
            AutomationProperties.SetName(importBox, $"Import {item.Label}");
            content.Children.Add(importBox);

            CheckBox? conflictBox = null;
            if (itemStatus == LegacyPreferenceStatus.DestinationConflict)
            {
                conflictBox = new CheckBox
                {
                    Content = "Replace the existing native value",
                    IsChecked = priorDecisions?.ConfirmsConflict(item.Id) == true,
                    IsEnabled = priorDecisions?.ShouldImport(item.Id) == true &&
                        priorDecisions.ConfirmsConflict(item.Id)
                };
                AutomationProperties.SetName(conflictBox, $"Confirm replacement for {item.Label}");
                importBox.Checked += (_, _) => conflictBox.IsEnabled = true;
                importBox.Unchecked += (_, _) => { conflictBox.IsChecked = false; conflictBox.IsEnabled = false; };
                content.Children.Add(conflictBox);
            }

            CheckBox? enableBox = null;
            CheckBox? holdBox = null;
            var choices = new List<(RadioButton Button, string Source)>();
            if (item.Id == LegacyPreferenceId.RecordingShortcut)
            {
                if (item.ShortcutCandidates.Any(candidate => candidate.Status == LegacyPreferenceStatus.Ready))
                {
                    content.Children.Add(new TextBlock { Text = "Choose exactly one supported legacy shortcut:", TextWrapping = TextWrapping.Wrap });
                    foreach (var candidate in item.ShortcutCandidates.Where(candidate =>
                        candidate.Status == LegacyPreferenceStatus.Ready &&
                        !unavailableShortcutSources.Contains(candidate.SourceText)))
                    {
                        var radio = new RadioButton
                        {
                            Content = candidate.Chord?.Display ?? "Supported shortcut",
                            GroupName = "LegacyRecordingShortcut",
                            IsChecked = priorDecisions?.SelectedShortcutSource == candidate.SourceText,
                            IsEnabled = priorDecisions?.ShouldImport(item.Id) == true
                        };
                        AutomationProperties.SetName(radio, $"Choose recording shortcut {candidate.Chord?.Display ?? "supported option"}");
                        importBox.Checked += (_, _) => radio.IsEnabled = true;
                        importBox.Unchecked += (_, _) => { radio.IsChecked = false; radio.IsEnabled = false; };
                        content.Children.Add(radio);
                        choices.Add((radio, candidate.SourceText));
                    }
                }
                var nativeBundle = item.NativeValue ?? "";
                if (nativeBundle.StartsWith("Enabled: false;", StringComparison.Ordinal))
                {
                    enableBox = new CheckBox
                    {
                        Content = "Enable global shortcut (separate explicit choice)",
                        IsChecked = priorDecisions?.Decisions.GetValueOrDefault(item.Id)?.EnableGlobalShortcut == true,
                        IsEnabled = priorDecisions?.ShouldImport(item.Id) == true
                    };
                    AutomationProperties.SetName(enableBox, "Enable imported global recording shortcut");
                    importBox.Checked += (_, _) => enableBox.IsEnabled = true;
                    importBox.Unchecked += (_, _) => { enableBox.IsChecked = false; enableBox.IsEnabled = false; };
                    content.Children.Add(enableBox);
                }
                if (nativeBundle.EndsWith("mode: hold", StringComparison.Ordinal))
                {
                    holdBox = new CheckBox
                    {
                        Content = "Preserve the current Hold-to-record mode",
                        IsChecked = priorDecisions?.Decisions.GetValueOrDefault(item.Id)?.PreserveNativeHoldMode == true,
                        IsEnabled = priorDecisions?.ShouldImport(item.Id) == true
                    };
                    AutomationProperties.SetName(holdBox, "Preserve native hold recording mode");
                    importBox.Checked += (_, _) => holdBox.IsEnabled = true;
                    importBox.Unchecked += (_, _) => { holdBox.IsChecked = false; holdBox.IsEnabled = false; };
                    content.Children.Add(holdBox);
                }
            }
            states[item.Id] = new()
            {
                ImportBox = importBox, ConflictBox = conflictBox,
                NativeEnableBox = itemStatus == LegacyPreferenceStatus.RequiresNativeEnable
                    ? new CheckBox { Content = "I will enable this from native grammar controls later (not imported now)", IsChecked = false, IsEnabled = false } : null,
                EnableShortcutBox = enableBox, PreserveHoldBox = holdBox,
                ShortcutChoices = choices
            };
            if (states[item.Id].NativeEnableBox is { } nativeEnable)
            {
                AutomationProperties.SetName(nativeEnable, $"Acknowledge native enablement required for {item.Label}");
                content.Children.Add(nativeEnable);
            }
            card.Child = content;
            itemsPanel.Children.Add(card);
        }
        body.Children.Add(itemsPanel);

        if (plan.Parsed.Unsupported.Count != 0)
        {
            body.Children.Add(new TextBlock { Text = "Legacy settings not available in native WhisperDesk", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            foreach (var summary in plan.Parsed.Unsupported)
                body.Children.Add(new TextBlock { Text = $"• {summary.Category}: {UnsupportedText(summary)}", TextWrapping = TextWrapping.Wrap });
        }

        CheckBox? acknowledgement = null;
        if (plan.RequireHistoryPrivacyAcknowledgement)
        {
            acknowledgement = new CheckBox
            {
                Content = "I understand that successful native recordings are saved locally; legacy privacy/archiving choices are not reproduced.",
                IsChecked = priorDecisions?.HistoryPrivacyAcknowledged == true
            };
            AutomationProperties.SetName(acknowledgement, "Acknowledge native history saving");
            body.Children.Add(acknowledgement);
        }
        body.Children.Add(new TextBlock
        {
            Text = "Import runs once from this private snapshot. Affected local views are reloaded before writes and recording are restored; an uncertain or incomplete reload keeps them blocked.",
            TextWrapping = TextWrapping.Wrap
        });
        body.Children.Add(generalIssues);

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Review compatible legacy preferences",
            Content = new ScrollViewer
            {
                Content = body,
                MaxHeight = 560,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            },
            PrimaryButtonText = "Import selected preferences",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close
        };
        LegacyPreferencesImportDecisions? capturedDecisions = null;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            var selections = states.Select(pair => new LegacyPreferenceSelection(
                pair.Key,
                pair.Value.ImportBox.IsChecked == true,
                pair.Value.ConflictBox?.IsChecked == true,
                pair.Value.NativeEnableBox?.IsChecked == true,
                pair.Value.EnableShortcutBox?.IsChecked == true,
                pair.Value.PreserveHoldBox?.IsChecked == true,
                pair.Value.ShortcutChoices.FirstOrDefault(choice => choice.Button.IsChecked == true).Source));
            var decisionResult = session.Capture(selections, acknowledgement?.IsChecked == true);
            foreach (var pair in issueLabels)
            {
                var text = string.Join(" ", session.Issues.Where(issue => issue.Id == pair.Key)
                    .Select(issue => $"Issue: {issue.Reason}"));
                pair.Value.Text = text;
                pair.Value.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
            }
            var generalText = string.Join(" ", session.Issues
                .Where(issue => issue.Id == LegacyPreferenceId.Container)
                .Select(issue => $"Issue: {issue.Reason}"));
            generalIssues.Text = generalText;
            generalIssues.Visibility = string.IsNullOrWhiteSpace(generalText) ? Visibility.Collapsed : Visibility.Visible;
            if (!decisionResult.IsValid)
            {
                args.Cancel = true;
                DataTransferStatus.Text = "Review the highlighted preview items before importing; no changes were made.";
                return;
            }
            capturedDecisions = decisionResult.Decisions;
        };
        var result = await ShowOwnedDialogAsync(dialog);
        cancellationToken.ThrowIfCancellationRequested();
        if (result != ContentDialogResult.Primary) return null;
        return capturedDecisions;
    }

    private string DescribeCategories(DataTransferCategories categories)
    {
        var values = new List<string>();
        if (categories.HasFlag(DataTransferCategories.History)) values.Add("History");
        if (categories.HasFlag(DataTransferCategories.Vocabulary)) values.Add("Vocabulary");
        if (categories.HasFlag(DataTransferCategories.Snippets)) values.Add("Snippets");
        if (TransferSettingsBox.IsChecked == true) values.Add("Compatible preferences");
        if (TransferLicenseBox.IsChecked == true) values.Add("Saved license");
        return values.Count == 0 ? "None" : string.Join(", ", values);
    }
}
