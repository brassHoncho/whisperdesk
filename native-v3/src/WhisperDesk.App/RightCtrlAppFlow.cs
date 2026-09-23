using System.Runtime.ExceptionServices;
using WhisperDesk.Core;
using WhisperDesk.Windows;

namespace WhisperDesk_App;

public enum PreferenceWriteResult { Committed, SkippedStale }

public enum RightCtrlPreferenceInitializationState { Enabled, Disabled, SkippedStale, Unavailable }

public sealed record RightCtrlPreferenceInitializationResult(
    RightCtrlPreferenceInitializationState State,
    bool RuntimeActive,
    bool CleanupPending,
    Exception? Error = null);

public enum RightCtrlPreferenceSaveState
{
    Enabled,
    Disabled,
    SkippedStale,
    Unavailable,
    EnableSaveFailed,
    EnabledSavedButUnavailable,
    DisabledSessionSaveFailed
}

public sealed record RightCtrlPreferenceSaveResult(
    RightCtrlPreferenceSaveState State,
    bool? CommittedPreference,
    bool RuntimeActive,
    bool CleanupPending,
    Exception? Error = null);

public static class RightCtrlAppFlow
{
    public static bool CanSavePreference(
        bool initializationPending,
        bool saveBusy,
        bool configurationAvailable,
        bool runtimeHealthy,
        bool ownerAvailable) =>
        !initializationPending && !saveBusy && configurationAvailable && (runtimeHealthy || ownerAvailable);

    public static async Task<RightCtrlPreferenceInitializationResult> InitializePreferenceAsync<TOwner>(
        Func<Task<RightCtrlHoldSettingsLoad>> read,
        Func<bool> isCurrent,
        Action<RightCtrlHoldSettingsLoad> apply,
        Func<TOwner?> claimOwner,
        Func<TOwner, bool> isOwner,
        Func<TOwner, Task<RightCtrlPrepareResult>> prepare,
        Action<TOwner> activate,
        Func<TOwner, Task<RightCtrlStopResult>> stop)
        where TOwner : class
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(isCurrent);
        ArgumentNullException.ThrowIfNull(apply);
        ArgumentNullException.ThrowIfNull(claimOwner);
        ArgumentNullException.ThrowIfNull(isOwner);
        ArgumentNullException.ThrowIfNull(prepare);
        ArgumentNullException.ThrowIfNull(activate);
        ArgumentNullException.ThrowIfNull(stop);

        RightCtrlHoldSettingsLoad loaded;
        try { loaded = await read(); }
        catch (Exception error)
        {
            return new(RightCtrlPreferenceInitializationState.Unavailable, false, false, error);
        }

        try
        {
            if (!isCurrent())
                return new(RightCtrlPreferenceInitializationState.SkippedStale, false, false);
            apply(loaded);
        }
        catch (Exception error)
        {
            return new(RightCtrlPreferenceInitializationState.Unavailable, false, false, error);
        }
        if (!loaded.Settings.Enabled)
            return new(RightCtrlPreferenceInitializationState.Disabled, false, false);

        TOwner? owner;
        try
        {
            if (!isCurrent())
                return new(RightCtrlPreferenceInitializationState.SkippedStale, false, false);
            owner = claimOwner();
        }
        catch (Exception error)
        {
            return new(RightCtrlPreferenceInitializationState.Unavailable, false, false, error);
        }
        if (owner is null)
            return new(RightCtrlPreferenceInitializationState.Unavailable, false, false);

        RightCtrlPrepareResult prepared;
        try { prepared = await prepare(owner); }
        catch (Exception error)
        {
            return await StopInitializationAsync(
                RightCtrlPreferenceInitializationState.Unavailable, error, owner, stop);
        }
        if (prepared != RightCtrlPrepareResult.Prepared)
            return await StopInitializationAsync(
                RightCtrlPreferenceInitializationState.Unavailable, null, owner, stop);

        try
        {
            var current = isCurrent();
            if (!current || !isOwner(owner))
                return await StopInitializationAsync(
                    current ? RightCtrlPreferenceInitializationState.Unavailable
                        : RightCtrlPreferenceInitializationState.SkippedStale,
                    null, owner, stop);
            activate(owner);
            return new(RightCtrlPreferenceInitializationState.Enabled, true, false);
        }
        catch (Exception error)
        {
            return await StopInitializationAsync(
                RightCtrlPreferenceInitializationState.Unavailable, error, owner, stop);
        }
    }

    public static Task StartAndBindAsync(
        Func<bool> isCurrent,
        Func<Task> start,
        Func<RecorderSnapshot> snapshot,
        Func<RecorderSnapshot, bool> bind,
        Func<Task> cancel,
        Action accepted)
    {
        ArgumentNullException.ThrowIfNull(isCurrent);
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(bind);
        ArgumentNullException.ThrowIfNull(cancel);
        ArgumentNullException.ThrowIfNull(accepted);

        if (!isCurrent()) return Task.CompletedTask;

        var started = start() ?? throw new InvalidOperationException("The recorder returned no start operation.");
        RecorderSnapshot? captured = null;
        Task? cancellation = null;
        List<Exception>? failures = null;
        var cancelRequired = false;

        try
        {
            captured = snapshot() ?? throw new InvalidOperationException("The recorder returned no ownership snapshot.");
            if (captured.RecordingId is null || captured.AttemptId is null)
                throw new InvalidOperationException("The recorder did not publish complete start ownership.");

            if (!isCurrent()) cancelRequired = true;
            else if (!bind(captured))
                throw new InvalidOperationException("The recorder start could not be bound to its initiating action.");
            else if (!isCurrent()) cancelRequired = true;
            else accepted();
        }
        catch (Exception error)
        {
            AddFailure(ref failures, error);
            cancelRequired = captured is { RecordingId: not null, AttemptId: not null };
        }

        if (cancelRequired && captured is not null)
        {
            try
            {
                var current = snapshot();
                if (current.RecordingId == captured.RecordingId && current.AttemptId == captured.AttemptId)
                    cancellation = cancel() ?? throw new InvalidOperationException("The recorder returned no cancellation operation.");
            }
            catch (Exception error) { AddFailure(ref failures, error); }
        }

        var startedObservation = ObserveFailureAsync(started);
        var cancellationObservation = cancellation is null ? null : ObserveFailureAsync(cancellation);
        return SettleStartAsync(startedObservation, cancellationObservation, failures);
    }

    public static async Task<RightCtrlPreferenceSaveResult> SavePreferenceAsync(
        bool enabled,
        long revision,
        Func<bool> isCurrent,
        Func<Task<RightCtrlPrepareResult>> prepare,
        Action activate,
        Action deactivate,
        Func<long, bool, Task<PreferenceWriteResult>> persistIfCurrent,
        Func<Task<RightCtrlStopResult>> stop)
    {
        ArgumentNullException.ThrowIfNull(isCurrent);
        ArgumentNullException.ThrowIfNull(prepare);
        ArgumentNullException.ThrowIfNull(activate);
        ArgumentNullException.ThrowIfNull(deactivate);
        ArgumentNullException.ThrowIfNull(persistIfCurrent);
        ArgumentNullException.ThrowIfNull(stop);

        if (!enabled)
        {
            List<Exception>? failures = null;
            try { deactivate(); }
            catch (Exception error) { AddFailure(ref failures, error); }

            Task<RightCtrlStopResult>? stopping = null;
            try { stopping = stop() ?? throw new InvalidOperationException("The input source returned no stop operation."); }
            catch (Exception error) { AddFailure(ref failures, error); }
            var stopObservation = stopping is null ? null : ObserveStopAsync(stopping);

            bool? committed = null;
            var writeFailed = false;
            try
            {
                var writeResult = await persistIfCurrent(revision, false);
                if (writeResult == PreferenceWriteResult.Committed) committed = false;
            }
            catch (Exception error)
            {
                writeFailed = true;
                AddFailure(ref failures, error);
            }

            var settledStop = stopObservation is null ? new StopObservation(null, null) : await stopObservation;
            if (settledStop.Error is not null) AddFailure(ref failures, settledStop.Error);
            var cleanupPending = settledStop.Result is null or RightCtrlStopResult.CleanupPending;
            return new(
                writeFailed ? RightCtrlPreferenceSaveState.DisabledSessionSaveFailed
                    : committed is false ? RightCtrlPreferenceSaveState.Disabled : RightCtrlPreferenceSaveState.SkippedStale,
                committed, false, cleanupPending, Combine(failures));
        }

        try
        {
            if (!isCurrent()) return await StopEnableAsync(
                RightCtrlPreferenceSaveState.SkippedStale, null, null, stop);
        }
        catch (Exception error)
        {
            return await StopEnableAsync(RightCtrlPreferenceSaveState.Unavailable, null, error, stop);
        }

        RightCtrlPrepareResult prepared;
        try { prepared = await prepare(); }
        catch (Exception error)
        {
            return await StopEnableAsync(RightCtrlPreferenceSaveState.Unavailable, null, error, stop);
        }
        if (prepared != RightCtrlPrepareResult.Prepared)
            return await StopEnableAsync(RightCtrlPreferenceSaveState.Unavailable, null, null, stop);

        PreferenceWriteResult write;
        try { write = await persistIfCurrent(revision, true); }
        catch (Exception error)
        {
            return await StopEnableAsync(RightCtrlPreferenceSaveState.EnableSaveFailed, null, error, stop);
        }
        if (write == PreferenceWriteResult.SkippedStale)
            return await StopEnableAsync(RightCtrlPreferenceSaveState.SkippedStale, null, null, stop);

        try
        {
            if (!isCurrent())
                return await StopEnableAsync(RightCtrlPreferenceSaveState.EnabledSavedButUnavailable, true, null, stop);
            activate();
            return new(RightCtrlPreferenceSaveState.Enabled, true, true, false);
        }
        catch (Exception error)
        {
            return await StopEnableAsync(RightCtrlPreferenceSaveState.EnabledSavedButUnavailable, true, error, stop);
        }
    }

    private static async Task<RightCtrlPreferenceSaveResult> StopEnableAsync(
        RightCtrlPreferenceSaveState state,
        bool? committed,
        Exception? failure,
        Func<Task<RightCtrlStopResult>> stop)
    {
        List<Exception>? failures = failure is null ? null : [failure];
        Task<RightCtrlStopResult>? stopping = null;
        try { stopping = stop() ?? throw new InvalidOperationException("The input source returned no stop operation."); }
        catch (Exception error) { AddFailure(ref failures, error); }
        var settledStop = stopping is null ? new StopObservation(null, null) : await ObserveStopAsync(stopping);
        if (settledStop.Error is not null) AddFailure(ref failures, settledStop.Error);
        var cleanupPending = settledStop.Result is null or RightCtrlStopResult.CleanupPending;
        return new(state, committed, false, cleanupPending, Combine(failures));
    }

    private static async Task<RightCtrlPreferenceInitializationResult> StopInitializationAsync<TOwner>(
        RightCtrlPreferenceInitializationState state,
        Exception? failure,
        TOwner owner,
        Func<TOwner, Task<RightCtrlStopResult>> stop)
        where TOwner : class
    {
        List<Exception>? failures = failure is null ? null : [failure];
        Task<RightCtrlStopResult>? stopping = null;
        try { stopping = stop(owner) ?? throw new InvalidOperationException("The input source returned no stop operation."); }
        catch (Exception error) { AddFailure(ref failures, error); }
        var settledStop = stopping is null ? new StopObservation(null, null) : await ObserveStopAsync(stopping);
        if (settledStop.Error is not null) AddFailure(ref failures, settledStop.Error);
        return new(state, false, settledStop.Result is null or RightCtrlStopResult.CleanupPending, Combine(failures));
    }

    private static async Task<StopObservation> ObserveStopAsync(Task<RightCtrlStopResult> stopping)
    {
        try { return new(await stopping, null); }
        catch (Exception error) { return new(null, error); }
    }

    private static async Task<Exception?> ObserveFailureAsync(Task operation)
    {
        try { await operation; return null; }
        catch (Exception error) { return error; }
    }

    private static async Task SettleStartAsync(
        Task<Exception?> started,
        Task<Exception?>? cancellation,
        List<Exception>? failures)
    {
        var startFailure = await started;
        if (startFailure is not null) AddFailure(ref failures, startFailure);
        if (cancellation is not null && await cancellation is { } cancellationFailure)
            AddFailure(ref failures, cancellationFailure);
        ThrowFailures(failures);
    }

    private static void AddFailure(ref List<Exception>? failures, Exception error) =>
        (failures ??= []).Add(error);

    private static Exception? Combine(List<Exception>? failures) => failures?.Count switch
    {
        null or 0 => null,
        1 => failures[0],
        _ => new AggregateException(failures)
    };

    private static void ThrowFailures(List<Exception>? failures)
    {
        var failure = Combine(failures);
        if (failure is null) return;
        ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private sealed record StopObservation(RightCtrlStopResult? Result, Exception? Error);
}
