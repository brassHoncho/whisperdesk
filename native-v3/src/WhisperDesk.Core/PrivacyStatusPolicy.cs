using System.Globalization;

namespace WhisperDesk.Core;

public static class PrivacyStatusPolicy
{
    public static PrivacyStatusSnapshot Capture(
        IReadOnlyDictionary<string, string?>? cachedRawSettings,
        BundledSpeechRuntimeInspection? lastCompletedBundleInspection,
        RecorderSnapshot? latestRecorderSnapshot)
    {
        var configuration = cachedRawSettings is null
            ? PrivacyConfigurationState.Unavailable
            : RuntimeSetupPolicy.IsUnconfigured(cachedRawSettings)
                ? PrivacyConfigurationState.Unconfigured
                : PrivacyConfigurationState.Existing;

        var provider = cachedRawSettings is null
            ? PrivacyProviderIntent.Unavailable
            : ProviderIntent(Value(cachedRawSettings, "provider"));
        var runtime = cachedRawSettings is null
            ? PrivacyRuntimeIntent.Unavailable
            : RuntimeIntent(cachedRawSettings);
        var model = cachedRawSettings is null
            ? PrivacyModelIntent.Unavailable
            : ModelIntent(cachedRawSettings);
        var device = cachedRawSettings is null
            ? PrivacyRequestedDevice.Unavailable
            : DeviceIntent(Value(cachedRawSettings, "requested_device"));

        var bundle = BundleObservation(lastCompletedBundleInspection);
        var lifecycle = latestRecorderSnapshot is null
            ? PrivacyRecorderLifecycle.Unavailable
            : RecorderLifecycle(latestRecorderSnapshot.State);
        var capture = latestRecorderSnapshot?.State == SessionState.Recording
            ? PrivacyRecorderCaptureSignal.CaptureReported
            : PrivacyRecorderCaptureSignal.Unavailable;
        var usage = RecentUsage(latestRecorderSnapshot);

        return new(configuration, provider, runtime, model, device, bundle, lifecycle, capture, usage);
    }

    public static IReadOnlyList<PrivacyStatusRow> Describe(PrivacyStatusSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return Array.AsReadOnly(new[]
        {
            new PrivacyStatusRow(PrivacyStatusField.Configuration, ConfigurationText(snapshot.Configuration)),
            new PrivacyStatusRow(PrivacyStatusField.ConfiguredProvider, ProviderText(snapshot.ConfiguredProvider)),
            new PrivacyStatusRow(PrivacyStatusField.ConfiguredRuntime, RuntimeText(snapshot.ConfiguredRuntime)),
            new PrivacyStatusRow(PrivacyStatusField.ConfiguredModel, ModelText(snapshot.ConfiguredModel)),
            new PrivacyStatusRow(PrivacyStatusField.RequestedDevice, DeviceText(snapshot.RequestedDevice)),
            new PrivacyStatusRow(PrivacyStatusField.LastBundleInspection, BundleText(snapshot.LastBundleInspection)),
            new PrivacyStatusRow(PrivacyStatusField.RecorderLifecycle, LifecycleText(snapshot.RecorderLifecycle)),
            new PrivacyStatusRow(PrivacyStatusField.RecorderCaptureSignal, CaptureText(snapshot.RecorderCaptureSignal)),
            new PrivacyStatusRow(PrivacyStatusField.MicrophoneObservation, MicrophoneText(snapshot.RecorderCaptureSignal)),
            new PrivacyStatusRow(PrivacyStatusField.ActiveModel, "Active model: unavailable. A model choice does not prove which model is running."),
            new PrivacyStatusRow(PrivacyStatusField.ActualBackend, "Actual backend: unavailable."),
            new PrivacyStatusRow(PrivacyStatusField.NetworkPolicy, "Recording policy: local processing only. Explicit model downloads contact Hugging Face/CDN. Network activity is not measured."),
            new PrivacyStatusRow(PrivacyStatusField.RecentLocalUsage, UsageText(snapshot.RecentLocalUsage)),
        });
    }

    private static string? Value(IReadOnlyDictionary<string, string?> raw, string key) =>
        raw.TryGetValue(key, out var value) ? value : null;

    private static PrivacyProviderIntent ProviderIntent(string? value) => value switch
    {
        null => PrivacyProviderIntent.Unspecified,
        "NemoNative" => PrivacyProviderIntent.NemoNative,
        "Nemo" => PrivacyProviderIntent.NemoCli,
        "WhisperCpp" => PrivacyProviderIntent.WhisperCpp,
        _ => PrivacyProviderIntent.Unsupported,
    };

    private static PrivacyRuntimeIntent RuntimeIntent(IReadOnlyDictionary<string, string?> raw)
    {
        var marker = Value(raw, RuntimeSetupPolicy.SelectionKey);
        if (marker == RuntimeSetupPolicy.BuiltinSelection) return PrivacyRuntimeIntent.BuiltinCpu;
        if (!string.IsNullOrEmpty(marker)) return PrivacyRuntimeIntent.Unsupported;
        return HasNonEmpty(raw, "runtime") || HasNonEmpty(raw, "native_host") || HasNonEmpty(raw, "native_runtime")
            ? PrivacyRuntimeIntent.Custom
            : PrivacyRuntimeIntent.Unspecified;
    }

    private static bool HasNonEmpty(IReadOnlyDictionary<string, string?> raw, string key) =>
        raw.TryGetValue(key, out var value) && value is { Length: > 0 };

    private static PrivacyModelIntent ModelIntent(IReadOnlyDictionary<string, string?> raw)
    {
        var model = Value(raw, "model");
        if (string.IsNullOrWhiteSpace(model)) return PrivacyModelIntent.Unspecified;
        var descriptor = ModelCatalog.NemotronEnglish06BQ8Preview;
        var hash = Value(raw, "hash");
        var byteText = Value(raw, "model_bytes");
        var matchesHash = hash is not null && hash.Length == descriptor.Sha256.Length &&
            string.Equals(hash, descriptor.Sha256, StringComparison.OrdinalIgnoreCase);
        var matchesBytes = long.TryParse(byteText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var bytes) &&
            bytes == descriptor.ExpectedSize;
        return matchesHash && matchesBytes
            ? PrivacyModelIntent.PinnedNemotronIntent
            : PrivacyModelIntent.CustomIntent;
    }

    private static PrivacyRequestedDevice DeviceIntent(string? value)
    {
        if (value is null) return PrivacyRequestedDevice.Unspecified;
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var device))
            return PrivacyRequestedDevice.Unsupported;
        return device switch
        {
            -1 => PrivacyRequestedDevice.Cpu,
            >= 0 and <= 32 => PrivacyRequestedDevice.AcceleratorRequested,
            _ => PrivacyRequestedDevice.Unsupported,
        };
    }

    private static PrivacyBundleObservation BundleObservation(BundledSpeechRuntimeInspection? inspection) => inspection switch
    {
        null => PrivacyBundleObservation.NotInspected,
        { Status: BundledSpeechRuntimeStatus.Available, Runtime: not null, Error: null } value
            when value.Runtime.Profile == "speech-cpu-v1" => PrivacyBundleObservation.AvailableCpu,
        { Status: BundledSpeechRuntimeStatus.Missing, Runtime: null, Error: null } => PrivacyBundleObservation.Missing,
        { Status: BundledSpeechRuntimeStatus.Invalid, Runtime: null } => PrivacyBundleObservation.Invalid,
        _ => PrivacyBundleObservation.Unavailable,
    };

    private static PrivacyRecorderLifecycle RecorderLifecycle(SessionState state) => state switch
    {
        SessionState.Idle => PrivacyRecorderLifecycle.Idle,
        SessionState.Starting => PrivacyRecorderLifecycle.Starting,
        SessionState.Recording => PrivacyRecorderLifecycle.Recording,
        SessionState.Transcribing => PrivacyRecorderLifecycle.Transcribing,
        SessionState.Cancelling => PrivacyRecorderLifecycle.Cancelling,
        SessionState.Completed => PrivacyRecorderLifecycle.Completed,
        SessionState.Error => PrivacyRecorderLifecycle.Error,
        _ => PrivacyRecorderLifecycle.Unavailable,
    };

    private static PrivacyRecentLocalUsage RecentUsage(RecorderSnapshot? snapshot)
    {
        if (snapshot is null || snapshot.AcceptedSamples < 0) return PrivacyRecentLocalUsage.Unavailable;
        if (snapshot.HistorySaved) return PrivacyRecentLocalUsage.HistorySaved;
        if (snapshot.AcceptedSamples > 0) return PrivacyRecentLocalUsage.AudioReceived;
        if (snapshot.RecordingId is Guid recordingId && recordingId != Guid.Empty)
            return PrivacyRecentLocalUsage.RecordingObserved;
        return PrivacyRecentLocalUsage.NoRecordingObserved;
    }

    private static string ConfigurationText(PrivacyConfigurationState value) => value switch
    {
        PrivacyConfigurationState.Unconfigured => "Configuration snapshot reports no configured runtime values.",
        PrivacyConfigurationState.Existing => "Configuration snapshot contains an existing or pending configuration. Persistence and active use are not established.",
        _ => "Configuration snapshot: unavailable.",
    };

    private static string ProviderText(PrivacyProviderIntent value) => value switch
    {
        PrivacyProviderIntent.Unspecified => "Configured provider intent: unspecified.",
        PrivacyProviderIntent.NemoNative => "Configured provider intent: NeMo native.",
        PrivacyProviderIntent.NemoCli => "Configured provider intent: NeMo CLI.",
        PrivacyProviderIntent.WhisperCpp => "Configured provider intent: whisper.cpp.",
        PrivacyProviderIntent.Unsupported => "Configured provider intent: unsupported value.",
        _ => "Configured provider intent: unavailable.",
    };

    private static string RuntimeText(PrivacyRuntimeIntent value) => value switch
    {
        PrivacyRuntimeIntent.Unspecified => "Configured runtime intent: unspecified.",
        PrivacyRuntimeIntent.Custom => "Configured runtime intent: custom local runtime.",
        PrivacyRuntimeIntent.BuiltinCpu => "Configured runtime intent: built-in CPU package.",
        PrivacyRuntimeIntent.Unsupported => "Configured runtime intent: unsupported selection.",
        _ => "Configured runtime intent: unavailable.",
    };

    private static string ModelText(PrivacyModelIntent value) => value switch
    {
        PrivacyModelIntent.Unspecified => "Configured model intent: unspecified.",
        PrivacyModelIntent.PinnedNemotronIntent => "Configured model intent: pinned Nemotron selection.",
        PrivacyModelIntent.CustomIntent => "Configured model intent: custom selection.",
        _ => "Configured model intent: unavailable.",
    };

    private static string DeviceText(PrivacyRequestedDevice value) => value switch
    {
        PrivacyRequestedDevice.Unspecified => "Requested processing: unspecified. Actual backend: unavailable.",
        PrivacyRequestedDevice.Cpu => "Requested processing: CPU. Actual backend: unavailable.",
        PrivacyRequestedDevice.AcceleratorRequested => "Requested processing: accelerator requested. Actual backend: unavailable.",
        PrivacyRequestedDevice.Unsupported => "Requested processing: unsupported value. Actual backend: unavailable.",
        _ => "Requested processing: unavailable. Actual backend: unavailable.",
    };

    private static string BundleText(PrivacyBundleObservation value) => value switch
    {
        PrivacyBundleObservation.NotInspected => "Last completed bundle inspection: not inspected.",
        PrivacyBundleObservation.AvailableCpu => "Last completed bundle inspection: built-in CPU package available.",
        PrivacyBundleObservation.Missing => "Last completed bundle inspection: package missing.",
        PrivacyBundleObservation.Invalid => "Last completed bundle inspection: package invalid.",
        _ => "Last completed bundle inspection: unavailable.",
    };

    private static string LifecycleText(PrivacyRecorderLifecycle value) => value switch
    {
        PrivacyRecorderLifecycle.Idle => "Latest recorder lifecycle: idle.",
        PrivacyRecorderLifecycle.Starting => "Latest recorder lifecycle: starting.",
        PrivacyRecorderLifecycle.Recording => "Latest recorder lifecycle: recording.",
        PrivacyRecorderLifecycle.Transcribing => "Latest recorder lifecycle: transcribing.",
        PrivacyRecorderLifecycle.Cancelling => "Latest recorder lifecycle: cancelling.",
        PrivacyRecorderLifecycle.Completed => "Latest recorder lifecycle: completed.",
        PrivacyRecorderLifecycle.Error => "Latest recorder lifecycle: error.",
        _ => "Latest recorder lifecycle: unavailable.",
    };

    private static string CaptureText(PrivacyRecorderCaptureSignal value) => value switch
    {
        PrivacyRecorderCaptureSignal.CaptureReported => "Recorder capture signal: capture reported.",
        _ => "Recorder capture signal: unavailable.",
    };

    private static string MicrophoneText(PrivacyRecorderCaptureSignal value) => value switch
    {
        PrivacyRecorderCaptureSignal.CaptureReported => "Recorder reports capture active. Independent microphone observation: unavailable.",
        _ => "Independent microphone observation: unavailable. Recorder state does not prove the microphone is off.",
    };

    private static string UsageText(PrivacyRecentLocalUsage value) => value switch
    {
        PrivacyRecentLocalUsage.NoRecordingObserved => "Latest recorder snapshot reports no recording activity. This is not a local data inventory.",
        PrivacyRecentLocalUsage.RecordingObserved => "Latest recorder snapshot reports a recording identity. This is not a retained-audio inventory.",
        PrivacyRecentLocalUsage.AudioReceived => "Latest recorder snapshot reports accepted local audio samples. This is not an audio-retention inventory.",
        PrivacyRecentLocalUsage.HistorySaved => "Latest recorder snapshot reports a local history save. This is not a history inventory.",
        _ => "Recent local usage from the latest recorder snapshot: unavailable.",
    };
}
