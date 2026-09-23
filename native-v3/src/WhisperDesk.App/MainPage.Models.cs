using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WhisperDesk.Core;
using WhisperDesk.Windows;

namespace WhisperDesk_App;

public sealed partial class MainPage
{
    private readonly ModelDescriptor _previewModel = ModelCatalog.NemotronEnglish06BQ8Preview;
    private CancellationTokenSource? _modelCancellation;
    private ModelLocalStatus? _modelStatus
    {
        get => _appSession.RecordingState.CatalogModelStatus;
        set => _appSession.RecordingState.CatalogModelStatus = value;
    }
    private string? _existingModelCandidate
    {
        get => _appSession.RecordingState.ExistingModelCandidate;
        set => _appSession.RecordingState.ExistingModelCandidate = value;
    }
    private bool _modelBusy => _appSession.RecordingState.ModelActivity.Kind != NativeModelActivityKind.None;
    private long _modelRevision;
    private object? _modelConsentOwner;
    private bool _modelStatusDetailVisible;

    private void SetModelStatus(string message, bool showDetail = true)
    {
        _appSession.RecordingState.ModelActivity = _appSession.RecordingState.ModelActivity with { Message = message };
        _modelStatusDetailVisible = showDetail;
        ModelStatusText.Text = message;
        ModelStatusText.Visibility = showDetail || _modelBusy ? Visibility.Visible : Visibility.Collapsed;
    }

    private string PinnedModelDestination() => Path.Combine(_paths.Models, _previewModel.FileName);

    private ModelSetupActivity CurrentModelActivity()
    {
        var snapshot = _sessions.Snapshot;
        return new(
            snapshot.State,
            _dataBusy,
            HasRetainedAudio: _audioPath is not null,
            _recorderGate.CurrentCount != 0 && !_preStartBusy && !snapshot.Busy &&
                _sessions.Completion.IsCompleted && !_currentRecoveryBusy && _recoveryInbox?.ActionBusy != true,
            _modelBusy);
    }

    private bool ModelOperationModalAdmissionAvailable(object? consentOwner = null) =>
        !_terminal && _diagnosticOwner is null && _ownedDialog is null &&
        (_modelConsentOwner is null || ReferenceEquals(_modelConsentOwner, consentOwner));

    private bool BeginModelOperation(string status, bool allowWhileLoading = false, object? consentOwner = null,
        NativeModelActivityKind kind = NativeModelActivityKind.Checking)
    {
        if (!ModelOperationModalAdmissionAvailable(consentOwner) || _retentionReviewBusy || (_loading && !allowWhileLoading) ||
            _hotkey is { HasActiveGesture: true } || !ModelSetupPolicy.CanChangeModel(CurrentModelActivity()))
        {
            ShowError("Model change unavailable", new InvalidOperationException(
                "Finish or cancel the current recording or recovery work, data transfer, or model operation first."));
            return false;
        }
        _appSession.RecordingState.ModelActivity = new NativeModelActivity(kind, status);
        _modelCancellation = new CancellationTokenSource();
        SetModelStatus(status);
        RefreshReciprocalAdmissionControls();
        SetConfigurationEnabled(false);
        RecordButton.IsEnabled = false;
        return true;
    }

    private async Task EndModelOperationAsync(CancellationTokenSource owner)
    {
        if (ReferenceEquals(_modelCancellation, owner))
        {
            _modelCancellation = null;
            _appSession.RecordingState.ModelActivity = _appSession.RecordingState.ModelActivity with { Kind = NativeModelActivityKind.None };
        }
        owner.Dispose();
        if (_terminal) return;
        RefreshReciprocalAdmissionControls();
        SetConfigurationEnabled(_sessions.Snapshot.State is not (SessionState.Starting or SessionState.Recording or SessionState.Transcribing or SessionState.Cancelling));
        try { await ValidateConfigurationAsync(); }
        catch (Exception error) { ShowError("Configuration could not be refreshed", error); }
    }

    private async Task RefreshModelStatusAsync()
    {
        if (!_terminal) PinnedModelDestinationText.Text = PinnedModelDestination();
        if (!BeginModelOperation("Checking the downloaded model…", allowWhileLoading: true)) return;
        var revision = Interlocked.Increment(ref _modelRevision);
        var owner = _modelCancellation!;
        var token = owner.Token;
        ModelProgress.IsIndeterminate = true;
        ModelProgress.Visibility = Visibility.Visible;
        try
        {
            var status = await Task.Run(async () =>
            {
                using var service = new ModelDownloadService(_paths);
                return await service.GetLocalStatusAsync(_previewModel, token);
            }, token);
            if (!ModelOperationIsCurrent(revision, owner)) return;
            _modelStatus = status;
            _existingModelCandidate = null;
            if (status.State == ModelLocalState.Missing && _runtimeDraft is not null && RuntimeSetupPolicy.IsUnconfigured(_runtimeDraft.Raw))
            {
                SetModelStatus("Checking known locations for an existing speech model.");
                var candidates = ModelDiscovery.CandidatePaths(_paths.Models, new AppPaths().Models,
                    AppContext.BaseDirectory, _previewModel.FileName, _runtimeDraft.Raw.GetValueOrDefault("model"));
                var found = await Task.Run(() => ModelDiscovery.FindVerifiedAsync(_previewModel, candidates, token), token);
                if (!ModelOperationIsCurrent(revision, owner)) return;
                _existingModelCandidate = found;
            }
            SetModelStatus(status.State switch
            {
                ModelLocalState.Ready => "Downloaded and checked. Ready to select.",
                ModelLocalState.Conflict => $"A different or damaged file blocks this model at {PinnedModelDestination()}. Move that file to another folder or delete it outside WhisperDesk, then restart WhisperDesk; this location is checked during startup.",
                _ => _existingModelCandidate is not null ? "An existing model was found on this PC. Use it from Audio, or choose a file below."
                    : "Not found in the checked model locations. Choose an existing model file, or Download or resume."
            }, showDetail: status.State == ModelLocalState.Conflict);
        }
        catch (OperationCanceledException)
        {
            if (!_terminal && revision == Volatile.Read(ref _modelRevision)) SetModelStatus("Model check cancelled.");
        }
        catch (Exception error)
        {
            if (!_terminal && revision == Volatile.Read(ref _modelRevision))
            {
                SetModelStatus("Model availability could not be checked. Restart WhisperDesk to try again.");
                ShowError("Local model status could not be checked", error);
            }
        }
        finally
        {
            if (!_terminal && revision == Volatile.Read(ref _modelRevision))
            { ModelProgress.IsIndeterminate = false; ModelProgress.Visibility = Visibility.Collapsed; }
            await EndModelOperationAsync(owner);
        }
    }

    private async void DownloadModel_Click(object sender, RoutedEventArgs e)
        => await DownloadPreviewModelAsync();

    private async Task DownloadPreviewModelAsync()
    {
        using var work = _lifetime.Enter(); if (work is null) return;
        if (_modelStatus?.State == ModelLocalState.Ready) return;
        if (_terminal || _loading || _retentionReviewBusy || !ExistingOperationModalAdmissionAvailable() ||
            !ModelSetupPolicy.CanChangeModel(CurrentModelActivity()))
        {
            ShowError("Model download unavailable", new InvalidOperationException(
                "Finish or cancel the current recording or recovery work, data transfer, or model operation first."));
            return;
        }
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Download the pinned preview model?",
            Content = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Text = "WhisperDesk will contact Hugging Face and its CDN to download about 699.9 MB of model bytes. No recordings or transcripts are sent. The downloaded bytes are not usable until their size and SHA-256 are verified."
            },
            PrimaryButtonText = "Download or resume",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close
        };
        var consentOwner = new object();
        _modelConsentOwner = consentOwner;
        try
        {
            RefreshReciprocalAdmissionControls();
            if (await ShowOwnedDialogAsync(dialog) != ContentDialogResult.Primary) return;
            if (_terminal || !BeginModelOperation("Starting download…", consentOwner: consentOwner, kind: NativeModelActivityKind.Downloading)) return;
        }
        finally
        {
            if (ReferenceEquals(_modelConsentOwner, consentOwner)) _modelConsentOwner = null;
            if (!_terminal) RefreshReciprocalAdmissionControls();
        }

        var revision = Interlocked.Increment(ref _modelRevision);
        var owner = _modelCancellation!;
        var token = owner.Token;
        ModelProgress.Minimum = 0;
        ModelProgress.Maximum = 100;
        ModelProgress.Value = 0;
        ModelProgress.Visibility = Visibility.Visible;
        var progress = new Progress<ModelDownloadProgress>(update =>
        {
            if (!ModelOperationIsCurrent(revision, owner)) return;
            ModelProgress.IsIndeterminate = update.Stage == ModelDownloadStage.Verifying;
            ModelProgress.Value = update.TotalBytes <= 0 ? 0 : update.Bytes * 100d / update.TotalBytes;
            SetModelStatus(update.Stage switch
            {
                ModelDownloadStage.Verifying => "Download complete. Checking the file…",
                ModelDownloadStage.Ready => "Downloaded and checked. Ready to select.",
                _ => $"Downloading locally… {update.Bytes / 1_000_000d:F1} of {update.TotalBytes / 1_000_000d:F1} MB"
            });
        });
        try
        {
            var path = await Task.Run(async () =>
            {
                using var service = new ModelDownloadService(_paths);
                return await service.DownloadAsync(_previewModel, progress, token);
            }, token);
            if (_terminal || revision != Volatile.Read(ref _modelRevision)) return;
            _modelStatus = new(ModelLocalState.Ready, path);
            SetModelStatus("Download verified.", showDetail: false);
        }
        catch (OperationCanceledException)
        {
            if (!_terminal && revision == Volatile.Read(ref _modelRevision))
            {
                _modelStatus = new(ModelLocalState.Missing, Path.Combine(_paths.Models, _previewModel.FileName));
                SetModelStatus("Download cancelled. You can resume when ready.");
            }
        }
        catch (ModelDownloadException error)
        {
            if (!_terminal && revision == Volatile.Read(ref _modelRevision))
            {
                if (error.Code is ModelDownloadError.ExistingArtifactConflict or ModelDownloadError.PublishConflict)
                {
                    _modelStatus = new(ModelLocalState.Conflict, Path.Combine(_paths.Models, _previewModel.FileName));
                    SetModelStatus($"A different file blocks this model at {PinnedModelDestination()}. Move that file to another folder or delete it outside WhisperDesk, then restart WhisperDesk; this location is checked during startup.");
                }
                else SetModelStatus("Download did not complete. You can retry or resume after reviewing the error.");
                ShowError("Model download failed", error);
            }
        }
        catch (Exception error)
        {
            if (!_terminal && revision == Volatile.Read(ref _modelRevision))
            {
                SetModelStatus("Download did not complete. You can retry or resume after reviewing the error.");
                ShowError("Model download failed", error);
            }
        }
        finally
        {
            if (!_terminal && revision == Volatile.Read(ref _modelRevision))
            { ModelProgress.IsIndeterminate = false; ModelProgress.Visibility = Visibility.Collapsed; }
            await EndModelOperationAsync(owner);
        }
    }

    private async void UseModel_Click(object sender, RoutedEventArgs e)
    {
        using var work = _lifetime.Enter(); if (work is null) return;
        if (_modelStatus is not { State: ModelLocalState.Ready } ready)
        {
            ShowError("Model is not ready", new InvalidOperationException("Download and verify the pinned model before selecting it."));
            return;
        }
        if (!BeginModelOperation("Selecting this model…", kind: NativeModelActivityKind.Selecting)) return;
        var revision = Interlocked.Increment(ref _modelRevision);
        var owner = _modelCancellation!;
        var token = owner.Token;
        var committed = false;
        var terminalStatus = "Model selection cancelled. Your saved settings are kept.";
        try
        {
            var flush = await FlushPendingSettingsAsync(token);
            if (!ModelOperationIsCurrent(revision, owner) || flush is SettingsSaveOutcome.Cancelled) return;
            if (flush == SettingsSaveOutcome.Failed)
            {
                terminalStatus = "Model not selected. Recording settings could not be saved.";
                return;
            }

            var verified = await Task.Run(async () =>
            {
                using var service = new ModelDownloadService(_paths);
                return await service.GetLocalStatusAsync(_previewModel, token);
            }, token);
            if (!ModelOperationIsCurrent(revision, owner)) return;
            if (verified.State != ModelLocalState.Ready)
            {
                _modelStatus = verified;
                terminalStatus = "Model not selected. The local model no longer passes verification.";
                ShowError("Model is not ready", new InvalidOperationException("The pinned model no longer passes local size and SHA-256 verification."));
                return;
            }

            await _settingsGate.WaitAsync(token);
            IReadOnlyDictionary<string, string?> resultingRaw;
            try
            {
                var currentRaw = await ReadRuntimeSettingsAsync(token);
                if (!ModelOperationIsCurrent(revision, owner)) return;
                var patch = ModelSetupPolicy.BuildModelSelectionPatch(verified.Path, _previewModel, currentRaw);
                if (patch.Settings is null)
                {
                    terminalStatus = "Model not selected. Review the speech engine in Advanced.";
                    return;
                }
                token.ThrowIfCancellationRequested();
                if (!ModelOperationIsCurrent(revision, owner)) return;
                await _store.SetSettingsAsync(patch.Settings, token);
                committed = true;
                terminalStatus = "Model selection saved.";
                resultingRaw = MergeRuntimeSettings(currentRaw, patch.Settings);
            }
            finally { _settingsGate.Release(); }
            _appSession.RecordingState.PublishCommittedRuntime(resultingRaw);
            if (!_terminal) ShowRuntimeDraft(); // Render the commit even when Cancel arrived after persistence.
            if (!committed || !ModelOperationIsCurrent(revision, owner)) return;
            _modelStatus = verified;
            terminalStatus = "Model selected. Your engine and microphone settings are unchanged.";
            ValidateConfiguration();
        }
        catch (OperationCanceledException)
        {
            terminalStatus = committed ? "Model selection saved." : "Model selection cancelled. Your saved settings are kept.";
        }
        catch (Exception error)
        {
            if (!_terminal && ReferenceEquals(_modelCancellation, owner) && revision == Volatile.Read(ref _modelRevision))
            {
                terminalStatus = committed ? "Model selection saved; settings need review." : "Model selection could not be saved.";
                ShowError(committed ? "Model selected, but settings could not be refreshed" : "Model selection could not be saved", error);
            }
        }
        finally
        {
            // Cancellation can arrive after persistence or take a normal early-return path.
            // Publish the terminal result for this owner even when its token is cancelled.
            if (!_terminal && ReferenceEquals(_modelCancellation, owner) && revision == Volatile.Read(ref _modelRevision))
                SetModelStatus(terminalStatus);
            await EndModelOperationAsync(owner);
        }
    }

    private void CancelModel_Click(object sender, RoutedEventArgs e)
    {
        if (_terminal || _modelCancellation is null) return;
        var owner = _modelCancellation;
        _appSession.RecordingState.ModelActivity = _appSession.RecordingState.ModelActivity with { Kind = NativeModelActivityKind.Cancelling };
        SetModelStatus("Cancelling…");
        CancelModelButton.IsEnabled = false;
        owner.Cancel();
    }

    private void SetModelControls()
    {
        if (_terminal) return;
        RefreshPresentationAdmission();
        var ready = _modelStatus?.State == ModelLocalState.Ready;
        var canChange = _startupSucceeded && !_loading && !_retentionReviewBusy && ExistingOperationModalAdmissionAvailable() &&
            ModelSetupPolicy.CanChangeModel(CurrentModelActivity());
        DownloadModelButton.IsEnabled = canChange && !ready && _modelStatus?.State != ModelLocalState.Conflict;
        UseModelButton.IsEnabled = canChange && ready;
        ChooseExistingModelButton.IsEnabled = canChange && !ready && _modelStatus?.State != ModelLocalState.Conflict;
        CancelModelButton.IsEnabled = _modelBusy && _appSession.RecordingState.ModelActivity.Kind != NativeModelActivityKind.Cancelling;
        ImportDataButton.IsEnabled = RestoreDataButton.IsEnabled = ExportDataButton.IsEnabled = canChange && !_modelBusy && !_dataBusy &&
            !_legacyReconciliationBlocked &&
            !_sessions.Snapshot.Busy && _audioPath is null;
        RenderRuntimeStatus();
        RenderModelPage(canChange);
    }

    private void RenderModelPage(bool canChange)
    {
        var presentation = ModelPagePresentation.Build(_modelStatus, _runtimeDraft?.Raw,
            _existingModelCandidate is not null, CachedInspectionForCurrentRoot()?.Status == BundledSpeechRuntimeStatus.Available,
            _modelBusy, _runtimeDraft?.HasPendingChanges == true);
        if (!_modelBusy && _appSession.RecordingState.RuntimeNeedsReconciliation)
            presentation = new("Saved recording settings need review", ModelPageAction.ReviewSettings, false);
        static Visibility Visible(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
        ModelAvailabilityText.Text = presentation.Availability;
        ModelAvailabilityText.Visibility = Visible(!_modelBusy);
        ModelStatusText.Visibility = Visible(_modelBusy || _modelStatusDetailVisible);
        DownloadModelButton.Visibility = Visible(presentation.Action == ModelPageAction.Download);
        UseBuiltinRuntimeButton.Visibility = Visible(presentation.Action == ModelPageAction.Setup);
        UseModelButton.Visibility = Visible(presentation.Action == ModelPageAction.Select);
        UseModelButton.IsEnabled &= presentation.Action == ModelPageAction.Select;
        ReuseExistingModelButton.Visibility = Visible(presentation.Action == ModelPageAction.Reuse);
        ReuseExistingModelButton.IsEnabled = canChange && presentation.Action == ModelPageAction.Reuse;
        ReviewModelSettingsButton.Visibility = Visible(presentation.Action == ModelPageAction.ReviewSettings);
        ReviewModelSettingsButton.IsEnabled = canChange && !SettingsNavigationBlocked;
        CheckModelEngineButton.Visibility = Visible(presentation.Action == ModelPageAction.CheckComponents);
        CheckModelEngineButton.IsEnabled = RefreshRuntimeButton.IsEnabled;
        ModelEngineAttentionText.Visibility = Visible(presentation.Action == ModelPageAction.CheckComponents);
        ModelSetupHintText.Visibility = Visible(presentation.Action == ModelPageAction.Setup);
        ChooseExistingModelButton.Visibility = Visible(presentation.OfferExistingFile);
        CancelModelButton.Visibility = Visible(_modelBusy && _modelCancellation is not null);
    }

    private async void ReuseExistingModel_Click(object sender, RoutedEventArgs e)
    {
        if (!ReuseExistingModelButton.IsEnabled || _existingModelCandidate is null) return;
        await ImportExistingModelAsync(_existingModelCandidate);
    }

    private void ReviewModelSettings_Click(object sender, RoutedEventArgs e)
    {
        if (!ReviewModelSettingsButton.IsEnabled || SettingsNavigationBlocked) return;
        NavigateSettingsTarget("advanced", SettingsPanel, AdvancedSettingsSection, RuntimeBox);
    }
}
