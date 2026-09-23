using WhisperDesk.Core;
using WhisperDesk.Windows;

namespace WhisperDesk_App;

internal enum NativeModelActivityKind { None, Checking, Downloading, Importing, Selecting, Cancelling }
internal sealed record NativeModelActivity(NativeModelActivityKind Kind, string Message);
// Sequence identifies a capture request; it is not a configuration revision.
internal sealed record NativeRecordingInputs(long Sequence, RecorderConfiguration Configuration,
    string MicrophoneId, string Profile, IReadOnlyList<VocabularyEntry> Vocabulary,
    IReadOnlyDictionary<string, string?> RawSettings);

/// <summary>
/// Mutable configuration belongs to the resident dispatcher, not XAML controls.
/// Mutations/capture are dispatcher-confined; asynchronous recorder work receives
/// a detached immutable snapshot and must not read the draft after an await.
/// </summary>
internal sealed class NativeRecordingState
{
    internal static IReadOnlyList<string> RuntimeSettingKeys { get; } =
        Array.AsReadOnly(RecorderConfiguration.Keys.Append("microphone").ToArray());
    private IReadOnlyList<MicrophoneChoice> _microphones = Array.Empty<MicrophoneChoice>();
    private IReadOnlyList<VocabularyEntry> _vocabulary = Array.Empty<VocabularyEntry>();
    private long _captureSequence;

    internal RuntimeSettingsDraft? RuntimeDraft { get; private set; }
    internal bool RuntimeNeedsReconciliation { get; private set; }
    internal IReadOnlyList<MicrophoneChoice> Microphones => _microphones;
    internal bool MicrophoneCheckFailed { get; private set; }
    internal bool MicrophonesChecked { get; private set; }
    internal IReadOnlyList<VocabularyEntry> Vocabulary => _vocabulary;
    internal string Profile { get; private set; } = "general";
    internal NativeModelActivity ModelActivity { get; set; } = new(NativeModelActivityKind.None, "Checking your local speech model and setup…");
    internal ModelLocalStatus? CatalogModelStatus { get; set; }
    internal string? ExistingModelCandidate { get; set; }

    internal MicrophoneChoice? SelectedMicrophone
    {
        get
        {
            var id = RuntimeDraft?.Raw.GetValueOrDefault("microphone");
            return string.IsNullOrWhiteSpace(id) ? null : _microphones.FirstOrDefault(device => device.Id == id);
        }
    }

    internal bool TryGetLogicalConfiguration(out RecorderConfiguration? configuration, out string? error)
    {
        configuration = null;
        error = null;
        if (RuntimeDraft is null)
        {
            error = "Local recording settings are unavailable because startup did not complete.";
            return false;
        }
        if (RuntimeNeedsReconciliation)
        {
            error = "Saved recording settings could not be refreshed. Restart WhisperDesk before recording.";
            return false;
        }
        var raw = RuntimeDraft.Raw;
        if (raw.GetValueOrDefault("provider") is not ("Nemo" or "NemoNative" or "WhisperCpp"))
        {
            error = "Choose a supported local provider. The saved provider is unconfigured or unsupported.";
            return false;
        }
        configuration = RecorderConfiguration.FromSettings(raw);
        return true;
    }

    internal void PublishCommittedRuntime(IReadOnlyDictionary<string, string?> settings)
    {
        // Preserve the draft identity and its pending-save ownership. Replacing it
        // after an await would let an old save acknowledge a different draft.
        try
        {
            if (RuntimeDraft is null) RuntimeDraft = new RuntimeSettingsDraft(settings);
            else RuntimeDraft.ResetCommitted(settings);
            RuntimeNeedsReconciliation = false;
        }
        catch
        {
            RuntimeNeedsReconciliation = true;
            throw;
        }
    }

    internal string? PublishMicrophones(IReadOnlyList<MicrophoneChoice> devices, string? systemDefaultId)
    {
        ArgumentNullException.ThrowIfNull(devices);
        _microphones = Array.AsReadOnly(devices.ToArray());
        MicrophoneCheckFailed = false;
        MicrophonesChecked = true;
        // Return the recommendation; callers persist fresh defaults via the same
        // edit/save path as user choices. A missing saved device has no fallback.
        return MicrophoneSelectionPolicy.Choose(RuntimeDraft?.Raw.GetValueOrDefault("microphone"),
            _microphones.Select(device => device.Id).ToArray(), systemDefaultId);
    }

    internal void ReportMicrophoneCheckFailure()
    {
        MicrophoneCheckFailed = true;
        // Keep the previous list for display, but it is not successful admission evidence.
    }

    internal void PublishVocabulary(string profile, IReadOnlyList<VocabularyEntry> entries)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profile);
        ArgumentNullException.ThrowIfNull(entries);
        var copy = Array.AsReadOnly(entries.ToArray());
        Profile = profile;
        _vocabulary = copy;
    }

    internal bool TryCaptureInputs(out NativeRecordingInputs? inputs, out string? error)
    {
        inputs = null;
        if (!TryGetLogicalConfiguration(out var configuration, out error)) return false;
        if (RuntimeDraft!.HasPendingChanges)
        {
            error = "Recording settings are still being saved. Try again when saving finishes.";
            return false;
        }
        if (!MicrophonesChecked || MicrophoneCheckFailed)
        {
            error = "Microphones could not be checked. Check the connection and try again.";
            return false;
        }
        var microphone = SelectedMicrophone;
        if (microphone is null)
        {
            error = "Your selected microphone is unavailable. Choose a microphone in Settings.";
            return false;
        }
        inputs = new(++_captureSequence, configuration!, microphone.Id, Profile,
            Array.AsReadOnly(_vocabulary.ToArray()), RuntimeDraft.Raw);
        return true;
    }
}
