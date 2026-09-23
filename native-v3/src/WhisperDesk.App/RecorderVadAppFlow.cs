using WhisperDesk.Core;
using System.Globalization;

namespace WhisperDesk_App;

public enum RecorderVadPreferenceSaveState { Saved, Blocked, Failed, Cancelled }
public enum RecorderVadStartSource { Button, Toggle, Hold }

public sealed record RecorderVadPreferenceSaveResult(
    RecorderVadPreferenceSaveState State,
    RecorderVadOptions Effective,
    string? Error = null);

public sealed record RecorderVadDraftResult(RecorderVadOptions? Options, string? Error);

public sealed record RecorderVadLaunchResult(
    bool Accepted,
    bool EngineeringPreview,
    string? DataRoot,
    string? RuntimeParent,
    string? Error);

public sealed class RecorderVadAppFlow
{
    private readonly object _gate = new();
    private RecorderVadOptions _effective = RecorderVadOptions.Disabled;
    private bool _savePending;

    public RecorderVadOptions Effective
    {
        get { lock (_gate) return Freeze(_effective); }
    }

    public bool SavePending
    {
        get { lock (_gate) return _savePending; }
    }

    public RecorderVadSettingsLoad Load(IReadOnlyDictionary<string, string?> values)
    {
        var loaded = RecorderVadSettings.FromSettings(values);
        lock (_gate)
        {
            if (_savePending) throw new InvalidOperationException("Voice settings cannot load while a save is pending.");
            _effective = Freeze(loaded.Options);
        }
        return loaded;
    }

    public async Task<RecorderVadPreferenceSaveResult> SaveAsync(
        RecorderVadOptions draft,
        bool admissionAvailable,
        Func<IReadOnlyDictionary<string, string>, CancellationToken, Task> persist,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(persist);
        var frozen = Freeze(draft);
        lock (_gate)
        {
            if (!admissionAvailable || _savePending)
                return new(RecorderVadPreferenceSaveState.Blocked, Freeze(_effective));
            _savePending = true;
        }
        try
        {
            await persist(RecorderVadSettings.ToSettings(frozen), cancellationToken).ConfigureAwait(false);
            lock (_gate) _effective = frozen;
            return new(RecorderVadPreferenceSaveState.Saved, Freeze(frozen));
        }
        catch (OperationCanceledException)
        {
            return new(RecorderVadPreferenceSaveState.Cancelled, Effective);
        }
        catch (Exception error)
        {
            _ = error;
            return new(RecorderVadPreferenceSaveState.Failed, Effective, "Voice settings could not be saved.");
        }
        finally
        {
            lock (_gate) _savePending = false;
        }
    }

    public bool TryCreateRequest(
        bool admissionAvailable,
        RecorderVadStartSource source,
        RecorderConfiguration configuration,
        string microphone,
        string profile,
        IReadOnlyList<VocabularyEntry> vocabulary,
        ITranscriptionProvider provider,
        IStreamingTranscriptionProvider? streaming,
        out RecorderRequest? request)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(vocabulary);
        ArgumentNullException.ThrowIfNull(provider);
        RecorderVadOptions effective;
        lock (_gate)
        {
            if (!admissionAvailable || _savePending)
            {
                request = null;
                return false;
            }
            effective = Freeze(_effective);
        }
        request = new RecorderRequest(configuration, microphone, profile, vocabulary, provider, streaming,
            effective, OriginFor(source));
        return true;
    }

    public static RecordingOrigin OriginFor(RecorderVadStartSource source) => source switch
    {
        RecorderVadStartSource.Button => RecordingOrigin.Button,
        RecorderVadStartSource.Toggle => RecordingOrigin.Toggle,
        RecorderVadStartSource.Hold => RecordingOrigin.Hold,
        _ => throw new ArgumentOutOfRangeException(nameof(source))
    };

    public static RecorderVadDraftResult CreateDraft(bool enabled, bool autoStop, string trailingSilenceMs)
    {
        if (!int.TryParse(trailingSilenceMs, NumberStyles.None, CultureInfo.InvariantCulture, out var milliseconds))
            return InvalidDraft();
        try { return new(new RecorderVadOptions(enabled, autoStop, milliseconds), null); }
        catch (ArgumentOutOfRangeException) { return InvalidDraft(); }
    }

    public static RecorderVadLaunchResult ValidateLaunch(
        string[] args,
        bool previewCapableBuild,
        string defaultDataRoot)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentException.ThrowIfNullOrWhiteSpace(defaultDataRoot);
        var previewCount = args.Count(static value => string.Equals(value, "--vad-engineering-preview", StringComparison.Ordinal));
        if (previewCount == 0) return new(true, false, null, null, null);
        if (previewCount != 1) return Rejected("Specify --vad-engineering-preview exactly once.");
        if (args.Any(static value => value is "--smoke-wav" or "--smoke-result"))
            return Rejected("VAD engineering preview cannot be combined with smoke mode.");
        if (!previewCapableBuild) return Rejected("This build does not include the VAD engineering preview.");

        var roots = args.Select((value, index) => (value, index))
            .Where(static item => string.Equals(item.value, "--data-root", StringComparison.Ordinal))
            .Select(static item => item.index)
            .ToArray();
        if (roots.Length != 1) return Rejected("VAD engineering preview requires exactly one --data-root argument.");
        var valueIndex = roots[0] + 1;
        if (valueIndex >= args.Length || string.IsNullOrWhiteSpace(args[valueIndex]) || args[valueIndex].StartsWith("--", StringComparison.Ordinal))
            return Rejected("VAD engineering preview requires an absolute isolated data root.");

        try
        {
            var rawRoot = args[valueIndex];
            if (rawRoot.StartsWith(@"\\", StringComparison.Ordinal) || !Path.IsPathFullyQualified(rawRoot))
                return Rejected("VAD engineering preview requires an absolute isolated data root.");
            var supplied = Path.TrimEndingDirectorySeparator(rawRoot);
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawRoot));
            if (!string.Equals(supplied, root, StringComparison.Ordinal))
                return Rejected("VAD engineering preview requires a canonical isolated data root.");
            var normal = Path.TrimEndingDirectorySeparator(Path.GetFullPath(defaultDataRoot));
            if (string.Equals(root, Path.GetPathRoot(root), StringComparison.OrdinalIgnoreCase) ||
                string.Equals(root, normal, StringComparison.OrdinalIgnoreCase) || IsBelow(root, normal))
                return Rejected("Choose an isolated data root outside the normal WhisperDesk data folder.");
            return new(true, true, root, Path.Combine(root, "VadRuntime"), null);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Rejected("VAD engineering preview requires an absolute isolated data root.");
        }
    }

    private static RecorderVadOptions Freeze(RecorderVadOptions value) =>
        new(value.Enabled, value.AutoStop, value.TrailingSilenceMs);

    private static RecorderVadDraftResult InvalidDraft() =>
        new(null, "Enter whole milliseconds from 200 through 10000.");

    private static RecorderVadLaunchResult Rejected(string error) =>
        new(false, false, null, null, error);

    private static bool IsBelow(string path, string parent) =>
        path.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
}
