using System.Text.Json.Serialization;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("WhisperDesk.AsrMeasure.Tests")]

namespace WhisperDesk.Core;

public sealed record OwnedProcessCpuQuery(string Status, long? BeginTicks, long? EndTicks,
    [property: JsonPropertyName("kernel_100ns")] ulong? Kernel100ns, [property: JsonPropertyName("user_100ns")] ulong? User100ns);
public sealed record OwnedProcessMemoryQuery(string Status, long? BeginTicks, long? EndTicks, ulong? WorkingSetBytes, ulong? PeakWorkingSetBytes, ulong? PrivateCommitBytes);
public sealed record OwnedProcessResourceSample(OwnedProcessCpuQuery Cpu, OwnedProcessMemoryQuery Memory);
public sealed record OwnedProcessResourceObservation(Guid SessionId, Guid? ProcessGeneration, string ProcessKind, long TimestampFrequency,
    OwnedProcessResourceSample? CreatedSuspended, OwnedProcessResourceSample? BeforeLoad, OwnedProcessResourceSample? AfterLoad,
    OwnedProcessResourceSample? BeforeStart, OwnedProcessResourceSample? Settled, OwnedProcessResourceSample? ExitObserved)
{
    [JsonIgnore] public string AcquisitionStatus { get; init; } = "captured";
}

internal enum ResourceBoundary { CreatedSuspended, BeforeLoad, AfterLoad, BeforeStart, Settled, ExitObserved }
internal interface IOwnedProcessResourceQuery
{
    bool TryGetCpu(nint ownedHandle, out ulong kernel100ns, out ulong user100ns);
    bool TryGetMemory(nint ownedHandle, out ulong workingSetBytes, out ulong peakWorkingSetBytes, out ulong privateCommitBytes);
}

/// <summary>Six event slots; queries and freeze share this monitor. No background sampler.</summary>
internal sealed class ResourceSessionCapture(Guid sessionId, string processKind, TimeProvider time)
{
    private readonly object _gate = new();
    private readonly long _frequency = time.TimestampFrequency;
    private Guid? _generation;
    private string _status = "observation_missing";
    private readonly OwnedProcessResourceSample?[] _slots = new OwnedProcessResourceSample?[6];
    private OwnedProcessResourceObservation? _frozen;

    internal bool BindGeneration(Guid generation)
    {
        lock (_gate)
        {
            if (_frozen is not null || _status == "process_identity_mismatch") return false;
            if (generation == Guid.Empty || _generation is { } prior && prior != generation)
            { _status = "process_identity_mismatch"; Array.Clear(_slots); _generation = null; return false; }
            _generation = generation; _status = "captured"; return true;
        }
    }

    internal void MarkUnavailable(string reason)
    {
        lock (_gate) if (_frozen is null && _generation is null && _status != "process_identity_mismatch") _status = reason;
    }

    internal void Capture(ResourceBoundary boundary, WindowsOwnedProcess? ownedProcess)
    {
        if (ownedProcess is not null) { ownedProcess.SampleResources(this, boundary); return; }
        lock (_gate)
            if (_frozen is null && _generation is not null && _slots[(int)boundary] is null)
                _slots[(int)boundary] = Unavailable();
    }

    // Called only under the owner's resource/handle-close lock. Never enters lifecycle locks.
    internal void CaptureOwned(ResourceBoundary boundary, Guid generation, nint? handle, IOwnedProcessResourceQuery query)
    {
        lock (_gate)
        {
            if (_frozen is not null || !BindGeneration(generation) || _slots[(int)boundary] is not null) return;
            if (handle is null) { _slots[(int)boundary] = Unavailable(); return; }
            var begin = time.GetTimestamp(); ulong kernel = 0, user = 0; bool cpuOk;
            try { cpuOk = query.TryGetCpu(handle.Value, out kernel, out user); } catch { cpuOk = false; }
            var cpu = new OwnedProcessCpuQuery(cpuOk ? "ok" : "query_failed", begin, time.GetTimestamp(), cpuOk ? kernel : null, cpuOk ? user : null);
            begin = time.GetTimestamp(); ulong working = 0, peak = 0, commit = 0; bool memoryOk;
            try { memoryOk = query.TryGetMemory(handle.Value, out working, out peak, out commit); } catch { memoryOk = false; }
            var memory = new OwnedProcessMemoryQuery(memoryOk ? "ok" : "query_failed", begin, time.GetTimestamp(), memoryOk ? working : null, memoryOk ? peak : null, memoryOk ? commit : null);
            _slots[(int)boundary] = new(cpu, memory);
        }
    }

    internal OwnedProcessResourceObservation Freeze()
    {
        lock (_gate) return _frozen ??= new(sessionId, _generation, processKind, _frequency,
            _slots[0], _slots[1], _slots[2], _slots[3], _slots[4], _slots[5]) { AcquisitionStatus = _status };
    }

    private static OwnedProcessResourceSample Unavailable() => new(new("handle_unavailable", null, null, null, null), new("handle_unavailable", null, null, null, null, null));
}
