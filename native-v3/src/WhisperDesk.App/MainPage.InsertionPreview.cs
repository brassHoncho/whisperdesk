using Microsoft.UI.Xaml;
using WhisperDesk.Core;

namespace WhisperDesk_App;

public sealed partial class MainPage
{
    private readonly bool _insertionEngineeringPreview;
    private readonly CancellationTokenSource _insertionPreviewCancellation = new();
    private InsertionPreviewArtifacts? _previewArtifacts;
    private InsertionPreviewTarget? _previewTarget;
    private Task _previewTargetWatch = Task.CompletedTask;
    private bool _previewStarting;

    private async void StartControlledInsertionTarget_Click(object sender, RoutedEventArgs e)
    {
        using var work = _lifetime.Enter();
        if (work is null || !_insertionEngineeringPreview || _previewStarting ||
            _previewTarget is { HasExited: false } || !CleanupConfigurationAvailable() ||
            !_grammarInsertion.EngineeringTargetStartReady || !await _recorderGate.WaitAsync(0)) return;
        _previewStarting = true;
        try
        {
            SetConfigurationEnabled(false);
            ValidateConfiguration();
            RefreshReciprocalAdmissionControls();
            ControlledInsertionStatus.Text = "Checking the controlled target and helper…";
            if (_previewTarget is not null) await _previewTarget.DisposeAsync();
            await _previewTargetWatch;
            _previewTarget = null;
            _previewArtifacts?.Dispose();
            _previewArtifacts = await InsertionPreviewArtifacts.OpenAsync(
                Path.Combine(AppContext.BaseDirectory, "Runtime", "insertion-preview"), _insertionPreviewCancellation.Token);
            _previewTarget = await InsertionPreviewTarget.StartAsync(_previewArtifacts, _insertionPreviewCancellation.Token);
            _previewTargetWatch = ObserveControlledTargetExitAsync(_previewTarget);
            var ready = await _grammarInsertion.ActivateEngineeringTargetAsync(
                _committedShortcut.Chord.VirtualKey, _insertionPreviewCancellation.Token);
            if (!_terminal) ControlledInsertionStatus.Text = ready
                ? "Controlled target ready. Focus its text field, then use the recording shortcut. No other application is supported by this preview."
                : "The controlled target opened, but insertion is unavailable. Recording, History and Copy remain available.";
        }
        catch
        {
            if (_previewTarget is not null) await _previewTarget.DisposeAsync();
            await _previewTargetWatch;
            _previewTarget = null;
            _previewArtifacts?.Dispose(); _previewArtifacts = null;
            if (!_terminal) ControlledInsertionStatus.Text = _grammarInsertion.EngineeringGrammarActivationEnabled
                ? "The controlled insertion preview could not start. Check the engineering artifacts and save grammar Off, or save On with the local grammar runtime ready, before trying again."
                : "The controlled insertion preview could not start. Check the engineering artifacts and save grammar Off before trying again.";
        }
        finally
        {
            _previewStarting = false;
            _recorderGate.Release();
            if (!_terminal)
            {
                SetConfigurationEnabled(true);
                ValidateConfiguration();
                RefreshReciprocalAdmissionControls();
            }
        }
    }

    private async Task ObserveControlledTargetExitAsync(InsertionPreviewTarget target)
    {
        try { await target.Exited.ConfigureAwait(false); }
        catch { }
        _grammarInsertion.CancelActiveCapture("The controlled target closed; insertion was cancelled.");
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_terminal || !ReferenceEquals(_previewTarget, target)) return;
            RequestRecorderPresentation();
            ControlledInsertionStatus.Text = "The controlled target closed. Pending insertion was cancelled. Start a new target explicitly to try again.";
            RefreshControlledInsertionControls();
        });
    }

    private void RefreshControlledInsertionControls()
    {
        if (!_insertionEngineeringPreview) return;
        StartControlledInsertionTargetButton.IsEnabled = !_previewStarting &&
            _previewTarget is not { HasExited: false } && CleanupConfigurationAvailable() &&
            _grammarInsertion.EngineeringTargetStartReady;
        ControlledInsertionResult.Text = _grammarInsertion.Status.Detail;
    }

    private async Task FinishControlledInsertionShutdownAsync()
    {
        if (_previewTarget is not null) await _previewTarget.DisposeAsync();
        await _previewTargetWatch;
        _previewArtifacts?.Dispose();
        _insertionPreviewCancellation.Dispose();
    }
}
