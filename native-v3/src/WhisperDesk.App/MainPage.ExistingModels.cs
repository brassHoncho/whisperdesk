using Microsoft.UI.Xaml;
using Windows.Storage.Pickers;
using WhisperDesk.Core;

namespace WhisperDesk_App;

public sealed partial class MainPage
{
    private bool _modelPickerOpen;
    private async void ChooseExistingModel_Click(object sender, RoutedEventArgs e)
        => await ImportExistingModelAsync(null);

    private async Task ImportExistingModelAsync(string? source)
    {
        using var work = _lifetime.Enter();
        if (work is null || !_startupSucceeded || !BeginModelOperation("Choose an existing speech model file.", kind: NativeModelActivityKind.Importing)) return;
        var owner = _modelCancellation!;
        var token = owner.Token;
        var revision = Interlocked.Increment(ref _modelRevision);
        var finishSetup = false;
        try
        {
            if (source is null)
            {
                _modelPickerOpen = true;
                try
                {
                    var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
                    picker.FileTypeFilter.Add(".gguf");
                    WinRT.Interop.InitializeWithWindow.Initialize(picker, PickerOwnerHandle());
                    var file = await picker.PickSingleFileAsync();
                    if (!ModelOperationIsCurrent(revision, owner)) return;
                    if (file is null) { SetModelStatus("No model file was selected. Your setup is unchanged."); return; }
                    source = file.Path;
                }
                finally { _modelPickerOpen = false; }
            }
            if (!ModelOperationIsCurrent(revision, owner)) return;
            ModelProgress.Minimum = 0;
            ModelProgress.Maximum = 100;
            ModelProgress.Value = 0;
            ModelProgress.IsIndeterminate = true;
            ModelProgress.Visibility = Visibility.Visible;
            var progress = new Progress<ModelImportProgress>(update =>
            {
                if (!ModelOperationIsCurrent(revision, owner)) return;
                ModelProgress.IsIndeterminate = update.Stage is ModelImportStage.CheckingSource or ModelImportStage.CheckingCopy;
                ModelProgress.Value = update.Bytes * 100d / update.TotalBytes;
                SetModelStatus(update.Stage switch
                {
                    ModelImportStage.CheckingSource => "Checking the existing model. No download is needed.",
                    ModelImportStage.Copying => $"Copying the model locally: {update.Bytes / 1_000_000d:F1} of {update.TotalBytes / 1_000_000d:F1} MB.",
                    ModelImportStage.CheckingCopy => "Checking the local copy before using it.",
                    _ => "Existing model copied and checked."
                });
            });
            var path = await Task.Run(async () =>
            {
                using var service = new ModelDownloadService(_paths);
                return await service.ImportAsync(_previewModel, source, progress, token);
            }, token);
            // Publication is committed even if Cancel arrived immediately after the move.
            if (_terminal || !ReferenceEquals(owner, _modelCancellation) || revision != Volatile.Read(ref _modelRevision)) return;
            _modelStatus = new(ModelLocalState.Ready, path);
            _existingModelCandidate = null;
            SetModelStatus("Model copied and checked. Your original file was kept unchanged.");
            finishSetup = !owner.IsCancellationRequested && _runtimeDraft is not null && RuntimeSetupPolicy.IsUnconfigured(_runtimeDraft.Raw);
        }
        catch (OperationCanceledException)
        {
            if (!_terminal && revision == Volatile.Read(ref _modelRevision))
                SetModelStatus("Model copy cancelled. Your original file and recording settings are unchanged.");
        }
        catch (Exception error)
        {
            if (!_terminal && revision == Volatile.Read(ref _modelRevision))
            {
                _existingModelCandidate = null;
                if (error is ModelDownloadException { Code: ModelDownloadError.ExistingArtifactConflict or ModelDownloadError.PublishConflict })
                    _modelStatus = new(ModelLocalState.Conflict, PinnedModelDestination());
                SetModelStatus("The existing model could not be used. Choose the supported Nemotron English model, or download it.");
                ShowError("Existing model could not be used", error);
            }
        }
        finally
        {
            if (!_terminal && revision == Volatile.Read(ref _modelRevision))
            { ModelProgress.IsIndeterminate = false; ModelProgress.Visibility = Visibility.Collapsed; }
            await EndModelOperationAsync(owner);
        }
        // Activation owns a separate operation and rechecks committed settings before changing them.
        if (finishSetup && !_terminal) await ActivateBuiltinRuntimeAsync();
    }
}
