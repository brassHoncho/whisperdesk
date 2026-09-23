namespace WhisperDesk.Core;

public enum PrivacyConfigurationState
{
    Unavailable, Unconfigured, Existing
}

public enum PrivacyProviderIntent
{
    Unavailable, Unspecified, NemoNative, NemoCli, WhisperCpp, Unsupported
}

public enum PrivacyRuntimeIntent
{
    Unavailable, Unspecified, Custom, BuiltinCpu, Unsupported
}

public enum PrivacyModelIntent
{
    Unavailable, Unspecified, PinnedNemotronIntent, CustomIntent
}

public enum PrivacyRequestedDevice
{
    Unavailable, Unspecified, Cpu, AcceleratorRequested, Unsupported
}

public enum PrivacyBundleObservation
{
    Unavailable, NotInspected, AvailableCpu, Missing, Invalid
}

public enum PrivacyRecorderLifecycle
{
    Unavailable, Idle, Starting, Recording, Transcribing,
    Cancelling, Completed, Error
}

public enum PrivacyRecorderCaptureSignal
{
    Unavailable, CaptureReported
}

public enum PrivacyRecentLocalUsage
{
    Unavailable, NoRecordingObserved, RecordingObserved,
    AudioReceived, HistorySaved
}

public sealed record PrivacyStatusSnapshot(
    PrivacyConfigurationState Configuration,
    PrivacyProviderIntent ConfiguredProvider,
    PrivacyRuntimeIntent ConfiguredRuntime,
    PrivacyModelIntent ConfiguredModel,
    PrivacyRequestedDevice RequestedDevice,
    PrivacyBundleObservation LastBundleInspection,
    PrivacyRecorderLifecycle RecorderLifecycle,
    PrivacyRecorderCaptureSignal RecorderCaptureSignal,
    PrivacyRecentLocalUsage RecentLocalUsage,
    InsertionDiagnosticSnapshot? LastInsertionDiagnostic = null);

public enum PrivacyStatusField
{
    Configuration, ConfiguredProvider, ConfiguredRuntime, ConfiguredModel,
    RequestedDevice, LastBundleInspection, RecorderLifecycle,
    RecorderCaptureSignal, MicrophoneObservation, ActiveModel,
    ActualBackend, NetworkPolicy, RecentLocalUsage
}

public sealed record PrivacyStatusRow(
    PrivacyStatusField Field,
    string Text);
