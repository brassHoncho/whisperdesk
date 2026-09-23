using System.Text.RegularExpressions;

namespace WhisperDesk.Core;

public delegate void CaptureSamples(ReadOnlySpan<float> samples);
public interface IRecorderSource : IAsyncDisposable
{
    Task StartAsync(string selectedDevice, CaptureSamples samples, Action fault, CancellationToken cancellationToken);
    /// <summary>Stops callback admission and waits for callbacks that already borrowed frame memory.</summary>
    Task StopAsync();
}

public sealed class RecorderRequest
{
    public RecorderConfiguration Configuration { get; }
    public string Microphone { get; }
    public string Profile { get; }
    public IReadOnlyList<VocabularyEntry> Vocabulary { get; }
    public ITranscriptionProvider Provider { get; }
    public IStreamingTranscriptionProvider? Streaming { get; }
    public RecorderVadOptions VadOptions { get; }
    public RecordingOrigin Origin { get; }
    public RecorderRequest(RecorderConfiguration configuration, string microphone, string profile,
        IReadOnlyList<VocabularyEntry> vocabulary, ITranscriptionProvider provider,
        IStreamingTranscriptionProvider? streaming = null, RecorderVadOptions? vadOptions = null,
        RecordingOrigin origin = RecordingOrigin.Manual)
    {
        Configuration = configuration; Microphone = microphone; Profile = profile;
        Vocabulary = Array.AsReadOnly(vocabulary.Where(x => x.Profile == profile).ToArray());
        Provider = provider; Streaming = streaming; VadOptions = vadOptions ?? RecorderVadOptions.Disabled; Origin = origin;
    }
    public string Interpret(string text)
    {
        foreach (var entry in Vocabulary.Where(x => x.Spoken.Length > 0).OrderByDescending(x => x.Spoken.Length))
            text = Regex.Replace(text, $@"(?<![\p{{L}}\p{{N}}_]){Regex.Escape(entry.Spoken)}(?![\p{{L}}\p{{N}}_])",
                _ => entry.Replacement, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return text;
    }
}

public enum RecorderCompletionReason
{
    None,
    NoSpeech
}

public enum RecorderVadStatus
{
    Disabled,
    Initializing,
    Active,
    Unavailable,
    Degraded,
    Complete
}

public enum RecorderRecoveryAction
{
    None,
    Registering,
    Retry,
    Discard,
    Cleanup
}

public sealed record RecorderRecoveryStatus(
    RecorderRecoveryAction Action,
    bool IsReserved,
    RecoveryResultCode? ResultCode = null,
    RecoveryState? State = null,
    Guid? Revision = null,
    RecoveryRegistrationKnowledge RegistrationKnowledge = RecoveryRegistrationKnowledge.NotAttempted,
    bool AudioRetained = false,
    bool RestartAvailable = false,
    bool CleanupCompleted = false);

public sealed record ResolvedRecoveryProvider(
    RecorderConfiguration Configuration,
    ITranscriptionProvider Provider);

public sealed record RecoveryListingResult(
    RecoveryResultCode Code,
    string Message,
    RecoveryPage? Page);

public sealed record RecorderSnapshot(Guid? RecordingId, Guid? AttemptId, SessionState State, long Revision,
    string Partial = "", string? FinalText = null, string? Message = null, CaptureResult? Capture = null,
    bool CanRetry = false, bool HistorySaved = false, double Amplitude = 0, TimeSpan Elapsed = default, long AcceptedSamples = 0,
    string? ShutdownPreservation = null, RecorderCompletionReason CompletionReason = RecorderCompletionReason.None,
    RecorderVadStatus VadStatus = RecorderVadStatus.Disabled,
    RecorderRecoveryStatus? Recovery = null)
{
    /// <summary>Observed on the last source-start attempt; reset by a new recording attempt.</summary>
    public bool MicrophoneAccessDenied { get; init; }
    public bool Busy => State is SessionState.Starting or SessionState.Recording or SessionState.Transcribing or SessionState.Cancelling ||
        Recovery is { IsReserved: true };
}
