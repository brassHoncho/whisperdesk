using System.Buffers;
using System.Text.Json;

namespace WhisperDesk.Core;

public enum DiagnosticExportOutcome
{
    Failed, Refused, Cancelled, Succeeded
}

public enum DiagnosticExportFailure
{
    None, InvalidDestination, UnsafeDestination, AlreadyExists,
    EncodingFailed, CreateFailed, IdentityFailed, WriteFailed, CloseFailed
}

public enum DiagnosticExportCleanup
{
    NotRequired, Deleted, Unconfirmed
}

public sealed record DiagnosticExportResult(
    DiagnosticExportOutcome Outcome,
    DiagnosticExportFailure Failure,
    DiagnosticExportCleanup Cleanup);

internal sealed record DiagnosticExportTestHooks(
    NativeExportTestHooks? FileHooks = null,
    Func<ValueTask>? BeforeCreateAsync = null,
    Func<ValueTask>? AfterIdentityAsync = null,
    Func<ValueTask>? BeforeWriteAsync = null,
    Func<ValueTask>? AfterPayloadWriteAsync = null,
    Func<ValueTask>? BeforeFlushAsync = null,
    Func<ValueTask>? AfterCloseAsync = null);

public static class NativeDiagnosticExport
{
    public const int MaximumEncodedBytes = 2048;
    private const int MaximumDestinationCodeUnits = 1024;

    public static string InsertionConfirmationSummary(InsertionDiagnosticSnapshot? diagnostic)
    {
        if (diagnostic is null) return "No recent insertion result will be included.";
        return "Last insertion result to include: " +
            $"outcome {OptionalOutcomeLabel(diagnostic.Outcome)}; " +
            $"reason {OptionalReasonLabel(diagnostic.Reason)}; " +
            $"adapter reason {OptionalRefusalLabel(diagnostic.AdapterReason)}; " +
            $"offer rejection {OptionalOfferRejectionLabel(diagnostic.OfferRejection)}; " +
            $"input attempted {(diagnostic.Attempted ? "yes" : "no")}; " +
            $"faulted {(diagnostic.Faulted ? "yes" : "no")}. " +
            "No transcript, target, app name, or window identity is included.";
    }

    public static Task<DiagnosticExportResult> ExportAsync(
        PrivacyStatusSnapshot snapshot,
        string confirmedDestination,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return ExportOwnedAsync(snapshot, confirmedDestination, null, cancellationToken);
    }

    internal static Task<DiagnosticExportResult> ExportForTestingAsync(
        PrivacyStatusSnapshot snapshot,
        string confirmedDestination,
        DiagnosticExportTestHooks hooks,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(hooks);
        return ExportOwnedAsync(snapshot, confirmedDestination, hooks, cancellationToken);
    }

    internal static byte[] EncodeForTesting(PrivacyStatusSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return Encode(snapshot);
    }

    private static Task<DiagnosticExportResult> ExportOwnedAsync(
        PrivacyStatusSnapshot snapshot,
        string confirmedDestination,
        DiagnosticExportTestHooks? hooks,
        CancellationToken cancellationToken) =>
        Task.Run(() => ExportWorkerAsync(snapshot, confirmedDestination, hooks, cancellationToken));

    private static async Task<DiagnosticExportResult> ExportWorkerAsync(
        PrivacyStatusSnapshot snapshot,
        string confirmedDestination,
        DiagnosticExportTestHooks? hooks,
        CancellationToken cancellationToken)
    {
        byte[] payload;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            payload = Encode(snapshot);
            if (payload.Length > MaximumEncodedBytes)
                return Result(DiagnosticExportOutcome.Failed, DiagnosticExportFailure.EncodingFailed, DiagnosticExportCleanup.NotRequired);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Result(DiagnosticExportOutcome.Cancelled, DiagnosticExportFailure.None, DiagnosticExportCleanup.NotRequired);
        }
        catch
        {
            return Result(DiagnosticExportOutcome.Failed, DiagnosticExportFailure.EncodingFailed, DiagnosticExportCleanup.NotRequired);
        }

        var validation = ValidateDestination(confirmedDestination);
        if (validation.Failure != DiagnosticExportFailure.None)
            return Result(DiagnosticExportOutcome.Refused, validation.Failure, DiagnosticExportCleanup.NotRequired);

        CaptureDirectoryLease lease;
        try { lease = CaptureDirectoryLease.Acquire(validation.Parent!); }
        catch
        {
            return Result(DiagnosticExportOutcome.Refused, DiagnosticExportFailure.UnsafeDestination, DiagnosticExportCleanup.NotRequired);
        }

        using (lease)
        {
            try
            {
                if (hooks?.BeforeCreateAsync is not null)
                    await hooks.BeforeCreateAsync().ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return Result(DiagnosticExportOutcome.Cancelled, DiagnosticExportFailure.None, DiagnosticExportCleanup.NotRequired);
            }
            catch
            {
                return Result(DiagnosticExportOutcome.Failed, DiagnosticExportFailure.CreateFailed, DiagnosticExportCleanup.NotRequired);
            }

            NativeExportFile exportFile;
            try { exportFile = NativeExportFile.Create(confirmedDestination, hooks?.FileHooks); }
            catch (IOException error) when (IsAlreadyExists(error))
            {
                return Result(DiagnosticExportOutcome.Refused, DiagnosticExportFailure.AlreadyExists, DiagnosticExportCleanup.NotRequired);
            }
            catch
            {
                return Result(DiagnosticExportOutcome.Failed, DiagnosticExportFailure.CreateFailed, DiagnosticExportCleanup.Unconfirmed);
            }

            return await SettleCreatedAsync(
                exportFile, payload, lease, validation.FileName!, hooks, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<DiagnosticExportResult> SettleCreatedAsync(
        NativeExportFile exportFile,
        byte[] payload,
        CaptureDirectoryLease lease,
        string fileName,
        DiagnosticExportTestHooks? hooks,
        CancellationToken cancellationToken)
    {
        CaptureArtifact? artifact = null;
        var failure = DiagnosticExportFailure.None;
        var cancelled = false;
        try
        {
            artifact = exportFile.CaptureIdentity();
            var expected = Path.Combine(lease.Directory.FinalPath, fileName);
            var actualParent = Path.GetDirectoryName(artifact.Path);
            if (!string.Equals(artifact.Path, expected, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(actualParent, lease.Directory.FinalPath, StringComparison.OrdinalIgnoreCase))
                throw new IOException();
            CaptureDirectoryLease.DemandLocal(artifact.Path);
            if (hooks?.AfterIdentityAsync is not null)
                await hooks.AfterIdentityAsync().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            cancelled = true;
        }
        catch
        {
            failure = DiagnosticExportFailure.IdentityFailed;
            artifact = null;
        }

        if (failure == DiagnosticExportFailure.None && !cancelled)
        {
            try
            {
                if (hooks?.BeforeWriteAsync is not null)
                    await hooks.BeforeWriteAsync().ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                await exportFile.Stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
                if (hooks?.AfterPayloadWriteAsync is not null)
                    await hooks.AfterPayloadWriteAsync().ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (hooks?.BeforeFlushAsync is not null)
                    await hooks.BeforeFlushAsync().ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                await exportFile.Stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                cancelled = true;
            }
            catch
            {
                failure = DiagnosticExportFailure.WriteFailed;
            }
        }

        try { await exportFile.CloseAsync().ConfigureAwait(false); }
        catch
        {
            if (failure == DiagnosticExportFailure.None)
            {
                failure = DiagnosticExportFailure.CloseFailed;
                cancelled = false;
            }
        }

        try
        {
            if (hooks?.AfterCloseAsync is not null)
                await hooks.AfterCloseAsync().ConfigureAwait(false);
        }
        catch
        {
            if (failure == DiagnosticExportFailure.None)
            {
                failure = DiagnosticExportFailure.CloseFailed;
                cancelled = false;
            }
        }

        if (failure == DiagnosticExportFailure.None && !cancelled)
        {
            if (!cancellationToken.IsCancellationRequested)
                return Result(DiagnosticExportOutcome.Succeeded, DiagnosticExportFailure.None, DiagnosticExportCleanup.NotRequired);
            cancelled = true;
        }

        if (artifact is null)
            return Result(DiagnosticExportOutcome.Failed, failure, DiagnosticExportCleanup.Unconfirmed);

        try
        {
            if (hooks?.FileHooks?.BeforeCleanupAsync is not null)
                await hooks.FileHooks.BeforeCleanupAsync(artifact).ConfigureAwait(false);
        }
        catch { }

        var cleanup = CaptureArtifactCleanup.Delete(artifact) == ArtifactCleanupResult.Deleted
            ? DiagnosticExportCleanup.Deleted
            : DiagnosticExportCleanup.Unconfirmed;
        return failure == DiagnosticExportFailure.None && cancelled
            ? Result(DiagnosticExportOutcome.Cancelled, DiagnosticExportFailure.None, cleanup)
            : Result(DiagnosticExportOutcome.Failed, failure, cleanup);
    }

    private static DestinationValidation ValidateDestination(string destination)
    {
        if (string.IsNullOrEmpty(destination) || destination.Length > MaximumDestinationCodeUnits)
            return Invalid();
        if (destination.StartsWith(@"\\", StringComparison.Ordinal))
            return Unsafe();
        if (destination.Length < 4 || !IsAsciiLetter(destination[0]) || destination[1] != ':' || destination[2] != '\\')
            return Invalid();
        if (destination.Contains('/') || destination.IndexOf(':', 2) >= 0 || destination.EndsWith('\\'))
            return Invalid();

        var components = destination[3..].Split('\\');
        if (components.Length == 0 || components.Any(component => !ValidComponent(component)))
            return Invalid();
        var fileName = components[^1];
        if (fileName.Length <= ".json".Length || !fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            return Invalid();

        try
        {
            if (!Path.IsPathFullyQualified(destination)) return Invalid();
            var slash = destination.LastIndexOf('\\');
            var parent = slash == 2 ? destination[..3] : destination[..slash];
            return new(DiagnosticExportFailure.None, parent, fileName);
        }
        catch { return Invalid(); }
    }

    private static bool ValidComponent(string component)
    {
        if (component.Length == 0 || component is "." or ".." || component.EndsWith('.') || component.EndsWith(' '))
            return false;
        foreach (var character in component)
        {
            if (character < 32 || character is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*')
                return false;
        }

        var stem = component.Split('.')[0];
        if (stem.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("CLOCK$", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase))
            return false;
        return !((stem.Length == 4 && stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) && IsReservedDeviceDigit(stem[3])) ||
            (stem.Length == 4 && stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase) && IsReservedDeviceDigit(stem[3])));
    }

    private static bool IsReservedDeviceDigit(char value) => value is >= '1' and <= '9' or '¹' or '²' or '³';

    private static bool IsAsciiLetter(char value) => value is >= 'A' and <= 'Z' or >= 'a' and <= 'z';

    private static bool IsAlreadyExists(IOException error)
    {
        var code = (int)((uint)error.HResult & 0xffff);
        return code is 80 or 183;
    }

    private static byte[] Encode(PrivacyStatusSnapshot snapshot)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = false });
        writer.WriteStartObject();
        writer.WriteString("schema", "whisperdesk-safe-diagnostic");
        writer.WriteNumber("schema_version", 2);
        writer.WriteString("configuration", ConfigurationLabel(snapshot.Configuration));
        writer.WriteString("configured_provider", ProviderLabel(snapshot.ConfiguredProvider));
        writer.WriteString("configured_runtime", RuntimeLabel(snapshot.ConfiguredRuntime));
        writer.WriteString("configured_model", ModelLabel(snapshot.ConfiguredModel));
        writer.WriteString("requested_device", DeviceLabel(snapshot.RequestedDevice));
        writer.WriteString("last_bundle_inspection", BundleLabel(snapshot.LastBundleInspection));
        writer.WriteString("recorder_lifecycle", LifecycleLabel(snapshot.RecorderLifecycle));
        writer.WriteString("recorder_capture_signal", CaptureLabel(snapshot.RecorderCaptureSignal));
        writer.WriteString("microphone_observation", "unavailable");
        writer.WriteString("active_model", "unavailable");
        writer.WriteString("actual_backend", "unavailable");
        writer.WriteString("network_policy", "local_recording_explicit_model_downloads");
        writer.WriteString("network_activity", "not_measured");
        writer.WriteString("recent_local_usage_scope", "latest_recorder_snapshot");
        writer.WriteString("recent_local_usage", UsageLabel(snapshot.RecentLocalUsage));
        WriteInsertionDiagnostic(writer, snapshot.LastInsertionDiagnostic);
        writer.WriteEndObject();
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    private static void WriteInsertionDiagnostic(Utf8JsonWriter writer, InsertionDiagnosticSnapshot? diagnostic)
    {
        writer.WritePropertyName("last_insertion_diagnostic");
        if (diagnostic is null)
        {
            writer.WriteNullValue();
            return;
        }

        writer.WriteStartObject();
        writer.WriteString("outcome", OptionalOutcomeLabel(diagnostic.Outcome));
        writer.WriteString("reason", OptionalReasonLabel(diagnostic.Reason));
        writer.WriteString("adapter_reason", OptionalRefusalLabel(diagnostic.AdapterReason));
        writer.WriteString("offer_rejection", OptionalOfferRejectionLabel(diagnostic.OfferRejection));
        writer.WriteBoolean("attempted", diagnostic.Attempted);
        writer.WriteBoolean("faulted", diagnostic.Faulted);
        writer.WriteEndObject();
    }

    private static string OptionalOutcomeLabel(InsertionOutcome? value) =>
        value is { } known ? InsertionOutcomeLabel(known) : "unavailable";
    private static string OptionalReasonLabel(InsertionResultReason? value) =>
        value is { } known ? InsertionReasonLabel(known) : "unavailable";
    private static string OptionalRefusalLabel(InsertionRefusalReason? value) =>
        value is { } known ? InsertionRefusalLabel(known) : "unavailable";
    private static string OptionalOfferRejectionLabel(OfferRejectionReason? value) =>
        value is { } known ? OfferRejectionLabel(known) : "unavailable";

    private static string InsertionOutcomeLabel(InsertionOutcome value) => value switch
    {
        InsertionOutcome.RefusedBeforeDelivery => "refused_before_delivery",
        InsertionOutcome.SubmittedUnconfirmed => "submitted_unconfirmed",
        InsertionOutcome.ConfirmedByAdapterObservation => "confirmed_by_adapter_observation",
        _ => "unavailable",
    };

    private static string InsertionReasonLabel(InsertionResultReason value) => value switch
    {
        InsertionResultReason.Confirmed => "confirmed",
        InsertionResultReason.AdapterUnavailable => "adapter_unavailable",
        InsertionResultReason.CaptureRefused => "capture_refused",
        InsertionResultReason.PrepareRefused => "prepare_refused",
        InsertionResultReason.InvalidText => "invalid_text",
        InsertionResultReason.InvalidReply => "invalid_reply",
        InsertionResultReason.AdapterFailure => "adapter_failure",
        InsertionResultReason.CaptureTimedOut => "capture_timed_out",
        InsertionResultReason.TicketExpired => "ticket_expired",
        InsertionResultReason.PreflightTimedOut => "preflight_timed_out",
        InsertionResultReason.DispatchTimedOut => "dispatch_timed_out",
        InsertionResultReason.ObservationTimedOut => "observation_timed_out",
        InsertionResultReason.Cancelled => "cancelled",
        InsertionResultReason.Closed => "closed",
        InsertionResultReason.NoInputSubmitted => "no_input_submitted",
        InsertionResultReason.SubmissionCountMismatch => "submission_count_mismatch",
        InsertionResultReason.ObservationUnconfirmed => "observation_unconfirmed",
        InsertionResultReason.WorkerLost => "worker_lost",
        InsertionResultReason.ContextRefused => "context_refused",
        _ => "unavailable",
    };

    private static string InsertionRefusalLabel(InsertionRefusalReason value) => value switch
    {
        InsertionRefusalReason.AdapterUnavailable => "adapter_unavailable",
        InsertionRefusalReason.UnsupportedAdapter => "unsupported_adapter",
        InsertionRefusalReason.ProtectedTarget => "protected_target",
        InsertionRefusalReason.ElevatedTarget => "elevated_target",
        InsertionRefusalReason.StaleTarget => "stale_target",
        InsertionRefusalReason.NonOriginalFocus => "non_original_focus",
        InsertionRefusalReason.HeldKeys => "held_keys",
        InsertionRefusalReason.UnsupportedComposition => "unsupported_composition",
        InsertionRefusalReason.NonEditableTarget => "non_editable_target",
        InsertionRefusalReason.NonCollapsedSelection => "non_collapsed_selection",
        InsertionRefusalReason.UnknownSafety => "unknown_safety",
        InsertionRefusalReason.ObservationUnavailable => "observation_unavailable",
        InsertionRefusalReason.WorkerLost => "worker_lost",
        _ => "unavailable",
    };

    private static string OfferRejectionLabel(OfferRejectionReason value) => value switch
    {
        OfferRejectionReason.UnknownTicket => "unknown_ticket",
        OfferRejectionReason.RecordingNotBound => "recording_not_bound",
        OfferRejectionReason.RecordingMismatch => "recording_mismatch",
        OfferRejectionReason.ConflictingFinal => "conflicting_final",
        _ => "unavailable",
    };

    private static string ConfigurationLabel(PrivacyConfigurationState value) => value switch
    {
        PrivacyConfigurationState.Unconfigured => "unconfigured",
        PrivacyConfigurationState.Existing => "existing",
        _ => "unavailable",
    };

    private static string ProviderLabel(PrivacyProviderIntent value) => value switch
    {
        PrivacyProviderIntent.Unspecified => "unspecified",
        PrivacyProviderIntent.NemoNative => "nemo_native",
        PrivacyProviderIntent.NemoCli => "nemo_cli",
        PrivacyProviderIntent.WhisperCpp => "whisper_cpp",
        PrivacyProviderIntent.Unsupported => "unsupported",
        _ => "unavailable",
    };

    private static string RuntimeLabel(PrivacyRuntimeIntent value) => value switch
    {
        PrivacyRuntimeIntent.Unspecified => "unspecified",
        PrivacyRuntimeIntent.Custom => "custom",
        PrivacyRuntimeIntent.BuiltinCpu => "builtin_cpu",
        PrivacyRuntimeIntent.Unsupported => "unsupported",
        _ => "unavailable",
    };

    private static string ModelLabel(PrivacyModelIntent value) => value switch
    {
        PrivacyModelIntent.Unspecified => "unspecified",
        PrivacyModelIntent.PinnedNemotronIntent => "pinned_nemotron_intent",
        PrivacyModelIntent.CustomIntent => "custom_intent",
        _ => "unavailable",
    };

    private static string DeviceLabel(PrivacyRequestedDevice value) => value switch
    {
        PrivacyRequestedDevice.Unspecified => "unspecified",
        PrivacyRequestedDevice.Cpu => "cpu",
        PrivacyRequestedDevice.AcceleratorRequested => "accelerator_requested",
        PrivacyRequestedDevice.Unsupported => "unsupported",
        _ => "unavailable",
    };

    private static string BundleLabel(PrivacyBundleObservation value) => value switch
    {
        PrivacyBundleObservation.NotInspected => "not_inspected",
        PrivacyBundleObservation.AvailableCpu => "available_cpu",
        PrivacyBundleObservation.Missing => "missing",
        PrivacyBundleObservation.Invalid => "invalid",
        _ => "unavailable",
    };

    private static string LifecycleLabel(PrivacyRecorderLifecycle value) => value switch
    {
        PrivacyRecorderLifecycle.Idle => "idle",
        PrivacyRecorderLifecycle.Starting => "starting",
        PrivacyRecorderLifecycle.Recording => "recording",
        PrivacyRecorderLifecycle.Transcribing => "transcribing",
        PrivacyRecorderLifecycle.Cancelling => "cancelling",
        PrivacyRecorderLifecycle.Completed => "completed",
        PrivacyRecorderLifecycle.Error => "error",
        _ => "unavailable",
    };

    private static string CaptureLabel(PrivacyRecorderCaptureSignal value) => value switch
    {
        PrivacyRecorderCaptureSignal.CaptureReported => "capture_reported",
        _ => "unavailable",
    };

    private static string UsageLabel(PrivacyRecentLocalUsage value) => value switch
    {
        PrivacyRecentLocalUsage.NoRecordingObserved => "no_recording_observed",
        PrivacyRecentLocalUsage.RecordingObserved => "recording_observed",
        PrivacyRecentLocalUsage.AudioReceived => "audio_received",
        PrivacyRecentLocalUsage.HistorySaved => "history_saved",
        _ => "unavailable",
    };

    private static DiagnosticExportResult Result(
        DiagnosticExportOutcome outcome,
        DiagnosticExportFailure failure,
        DiagnosticExportCleanup cleanup) => new(outcome, failure, cleanup);

    private static DestinationValidation Invalid() => new(DiagnosticExportFailure.InvalidDestination, null, null);
    private static DestinationValidation Unsafe() => new(DiagnosticExportFailure.UnsafeDestination, null, null);
    private sealed record DestinationValidation(DiagnosticExportFailure Failure, string? Parent, string? FileName);
}
