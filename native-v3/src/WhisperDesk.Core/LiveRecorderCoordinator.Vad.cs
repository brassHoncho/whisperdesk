namespace WhisperDesk.Core;

public sealed partial class LiveRecorderCoordinator
{
    private static bool IsNoSpeech(
        Operation operation,
        CaptureResult capture,
        RecordingVadEvidence? evidence,
        bool normalRequestedStop)
    {
        if (!normalRequestedStop || !operation.Request.VadOptions.Enabled ||
            capture.Outcome != CaptureOutcome.Complete || !capture.IsReadableWav || capture.CommittedSamples < 8000 ||
            capture.AcceptedSamples != capture.CommittedSamples || evidence is null ||
            evidence.RecordingId != operation.RecordingId || evidence.TerminalOutcome != RecordingVadTerminalOutcome.Completed ||
            !evidence.ModelCoverageComplete || !evidence.EnergyCoverageComplete ||
            evidence.Degradation != RecordingVadDegradation.None || evidence.HasPartialTail ||
            evidence.AdmittedSamples != capture.CommittedSamples || evidence.AnalyzedSamples != capture.CommittedSamples ||
            evidence.AdmittedSamples % 512 != 0 || evidence.CompleteWindowsAnalyzed != evidence.AdmittedSamples / 512 ||
            evidence.MinimumProbability is not { } minimum || evidence.MaximumProbability is not { } maximum ||
            evidence.LatestProbability is not { } latest || evidence.Rms is not { } rms ||
            !float.IsFinite(minimum) || !float.IsFinite(maximum) || !float.IsFinite(latest) || !double.IsFinite(rms))
            return false;

        return maximum < 0.1f && rms < 0.001d;
    }

    private static RecorderVadStatus StatusFor(RecordingVadReadiness readiness) => readiness switch
    {
        RecordingVadReadiness.Healthy => RecorderVadStatus.Active,
        RecordingVadReadiness.Disabled => RecorderVadStatus.Disabled,
        RecordingVadReadiness.Unavailable => RecorderVadStatus.Unavailable,
        _ => RecorderVadStatus.Degraded
    };

    private static RecorderVadStatus StatusFor(RecordingVadEvidence evidence)
    {
        if (evidence.TerminalOutcome == RecordingVadTerminalOutcome.Disabled) return RecorderVadStatus.Disabled;
        if (evidence.TerminalOutcome == RecordingVadTerminalOutcome.Completed && evidence.Degradation == RecordingVadDegradation.None)
            return RecorderVadStatus.Complete;
        if (evidence.Degradation == RecordingVadDegradation.BackendUnavailable) return RecorderVadStatus.Unavailable;
        return RecorderVadStatus.Degraded;
    }

    private static RecorderSnapshot CurrentVadSnapshotLocked(Operation? operation, RecorderSnapshot snapshot)
    {
        if (operation?.Vad is not { } vad || !operation.Request.VadOptions.Enabled) return snapshot;
        var evidence = vad.Snapshot();
        var status = evidence.TerminalOutcome == RecordingVadTerminalOutcome.Running
            ? evidence.Degradation == RecordingVadDegradation.None
                ? snapshot.VadStatus
                : evidence.Degradation == RecordingVadDegradation.BackendUnavailable
                    ? RecorderVadStatus.Unavailable
                    : RecorderVadStatus.Degraded
            : StatusFor(evidence);
        return snapshot with { VadStatus = status };
    }

    private void OnVadEndpoint(Operation operation, RecordingVadEndpointCandidate candidate)
    {
        lock (_gate)
        {
            if (!Owns(operation) || candidate.RecordingId != operation.RecordingId || !operation.Accepting ||
                operation.HasFailure || operation.Fault.Task.IsCompleted || operation.Stop.Task.IsCompleted ||
                operation.Request.VadOptions is not { Enabled: true, AutoStop: true } ||
                operation.Request.Origin is not (RecordingOrigin.Button or RecordingOrigin.Toggle) ||
                operation.Vad is not { } vad || _snapshot.State is SessionState.Cancelling or SessionState.Error or SessionState.Completed)
                return;

            // This is the only coordinator/worker nested lock and preserves coordinator -> worker.
            // The candidate identifies the worker-published analyzed prefix. New contiguous appends
            // may advance AdmissionVersion before this callback enters, so current equality would
            // incorrectly lose the worker's once-only endpoint candidate.
            var evidence = vad.Snapshot();
            if (evidence.TerminalOutcome != RecordingVadTerminalOutcome.Running ||
                evidence.Degradation != RecordingVadDegradation.None ||
                !evidence.EnergyCoverageComplete || evidence.HasPartialTail ||
                evidence.AnalyzedSamples != (long)evidence.CompleteWindowsAnalyzed * 512 ||
                evidence.AnalyzedSamples > evidence.AdmittedSamples ||
                evidence.AdmittedSamples - evidence.AnalyzedSamples > 8000 ||
                evidence.EndpointCandidateSamplePosition != candidate.SamplePosition ||
                evidence.EndpointCandidateAdmissionVersion != candidate.AdmissionVersion ||
                candidate.SamplePosition != evidence.AnalyzedSamples ||
                candidate.AdmissionVersion > evidence.AdmissionVersion)
                return;

            operation.Stop.TrySetResult();
        }
    }
}
