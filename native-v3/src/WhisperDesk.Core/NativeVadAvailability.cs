namespace WhisperDesk.Core;

public enum NativeVadAvailabilityState
{
    NotPrepared,
    Preparing,
    Ready,
    Unavailable,
    Closing,
    RetirementPending,
    Closed,
    StorageAttention
}

public sealed record NativeVadAvailability(NativeVadAvailabilityState State);

public enum NativeRecorderShutdownState
{
    Closed,
    StorageAttention
}

public sealed record NativeRecorderShutdownResult(NativeRecorderShutdownState State);
