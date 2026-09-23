using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using WhisperDesk.Core;

namespace WhisperDesk.AsrMeasure;

internal sealed record ResourceRational(string Numerator, string Denominator)
{
    internal static ResourceRational Create(BigInteger numerator, BigInteger denominator)
    {
        var gcd = BigInteger.GreatestCommonDivisor(numerator, denominator);
        return new((numerator / gcd).ToString(CultureInfo.InvariantCulture), (denominator / gcd).ToString(CultureInfo.InvariantCulture));
    }
}
internal sealed record ResourceCpuInterval(string Eligibility, [property: JsonPropertyName("cpu_100ns")] string? Cpu100ns,
    ResourceRational? WallSeconds, ResourceRational? OneCorePercent)
{
    internal static ResourceCpuInterval Unavailable(string reason) => new(reason, null, null, null);
}
internal sealed record ResourceDerived(ResourceCpuInterval Startup, ResourceCpuInterval Load, ResourceCpuInterval Request, ResourceCpuInterval CliLifetime,
    ulong? BoundaryMaxWorkingSetBytes, ulong? BoundaryMaxPrivateCommitBytes, ulong? LifetimePeakWorkingSetBytes,
    string? LoadWorkingSetDeltaBytes, string? LoadPrivateCommitDeltaBytes);

/// <summary>The single live/recovery derivation and validation boundary for private v3.</summary>
internal sealed record OwnedProcessResourceEvidence(OwnedProcessResourceObservation? Observation, string Availability, ResourceDerived? Derived)
{
    internal static OwnedProcessResourceEvidence Unavailable(string reason) => new(null, reason, null);
    internal static OwnedProcessResourceEvidence Capture(OwnedProcessResourceObservation? observation, Guid session, bool native, NativeLoadEvidence load)
    {
        if (observation is null) return Unavailable("observation_missing");
        if (session == Guid.Empty || observation.SessionId != session) return Unavailable("observation_session_mismatch");
        if (observation.AcquisitionStatus == "process_identity_mismatch") return Unavailable("process_identity_mismatch");
        if (native && LoadUnavailable(observation, session, load)) return Unavailable("load_evidence_unavailable");
        if (observation.AcquisitionStatus is "platform_unsupported" or "observation_missing") return Unavailable(observation.AcquisitionStatus);
        if (observation.ProcessGeneration is null) return new(observation, "process_not_created", null);
        return new(observation, "captured", Derive(observation));
    }

    private static bool CompletedLoad(Guid? session, NativeLoadEvidence? load) => load?.Observation is { ValidatedLoadedTicks: not null } raw && raw.SessionId == session;
    private static bool LoadUnavailable(OwnedProcessResourceObservation raw, Guid session, NativeLoadEvidence load) =>
        load.Eligibility is "observation_session_mismatch" or "observation_reuse_mismatch" ||
        (raw.AfterLoad is not null || raw.BeforeStart is not null) && !CompletedLoad(session, load);

    internal static ResourceDerived Derive(OwnedProcessResourceObservation raw)
    {
        var native = raw.ProcessKind == "native_host";
        var memory = Samples(raw).Where(s => s?.Memory.Status == "ok").Select(s => s!.Memory).ToArray();
        return new(Interval(raw.CreatedSuspended, raw.BeforeLoad, raw.TimestampFrequency, native),
            Interval(raw.BeforeLoad, raw.AfterLoad, raw.TimestampFrequency, native),
            Interval(raw.BeforeStart, raw.Settled, raw.TimestampFrequency, native),
            Interval(raw.CreatedSuspended, raw.ExitObserved, raw.TimestampFrequency, !native),
            memory.Select(m => m.WorkingSetBytes).Max(), memory.Select(m => m.PrivateCommitBytes).Max(), memory.Select(m => m.PeakWorkingSetBytes).Max(),
            Delta(raw.BeforeLoad?.Memory, raw.AfterLoad?.Memory, false), Delta(raw.BeforeLoad?.Memory, raw.AfterLoad?.Memory, true));
    }

    private static string? Delta(OwnedProcessMemoryQuery? start, OwnedProcessMemoryQuery? end, bool commit)
    {
        if (start?.Status != "ok" || end?.Status != "ok") return null;
        return ((BigInteger)(commit ? end.PrivateCommitBytes!.Value : end.WorkingSetBytes!.Value) -
            (commit ? start.PrivateCommitBytes!.Value : start.WorkingSetBytes!.Value)).ToString(CultureInfo.InvariantCulture);
    }

    private static ResourceCpuInterval Interval(OwnedProcessResourceSample? first, OwnedProcessResourceSample? last, long frequency, bool supported)
    {
        if (!supported) return ResourceCpuInterval.Unavailable("unsupported_boundary");
        if (first is null || last is null) return ResourceCpuInterval.Unavailable("endpoint_missing");
        var start = first.Cpu; var end = last.Cpu;
        if (start.Status != "ok" || end.Status != "ok") return ResourceCpuInterval.Unavailable("query_failed");
        var dt = (BigInteger)end.BeginTicks!.Value - start.BeginTicks!.Value;
        if (frequency <= 0 || start.EndTicks < start.BeginTicks || end.EndTicks < end.BeginTicks || start.EndTicks > end.BeginTicks || dt <= 0)
            return ResourceCpuInterval.Unavailable("clock_order_invalid");
        if (end.Kernel100ns < start.Kernel100ns || end.User100ns < start.User100ns) return ResourceCpuInterval.Unavailable("counter_rollback");
        var cpu = (BigInteger)end.Kernel100ns!.Value - start.Kernel100ns!.Value + (BigInteger)end.User100ns!.Value - start.User100ns!.Value;
        return new("eligible", cpu.ToString(CultureInfo.InvariantCulture), ResourceRational.Create(dt, frequency), ResourceRational.Create(cpu * frequency * 100, 10_000_000 * dt));
    }

    internal static void Validate(OwnedProcessResourceEvidence evidence, ItemMeasurement row)
    {
        var raw = evidence.Observation;
        var native = row.LifecycleDetail is "fresh-provider" or "reused-recognizer" || row.ProviderId == "nemo-streaming";
        var cli = row.LifecycleDetail == "fresh-process" || row.ProviderId is "whisper.cpp" or "nemo-cli";
        if (evidence.Availability == "load_evidence_unavailable")
        {
            if (raw is not null || evidence.Derived is not null || !native || CompletedLoad(row.SessionId, row.NativeLoad)) throw Invalid();
            return;
        }
        if (raw is null)
        {
            if (evidence.Derived is not null || evidence.Availability is not ("not_attempted" or "observation_missing" or "observation_session_mismatch" or "process_identity_mismatch" or "platform_unsupported" or "process_not_created")) throw Invalid();
            if (row.SessionId is null && evidence.Availability != "not_attempted") throw Invalid();
            if (row.SessionId is not null && evidence.Availability == "not_attempted") throw Invalid();
            return;
        }
        if (row.SessionId is null || row.SessionId == Guid.Empty || raw.SessionId != row.SessionId ||
            raw.ProcessKind is not ("native_host" or "cli_child") || (raw.ProcessKind == "native_host" ? !native || cli : !cli || native)) throw Invalid();
        if (raw.ProcessKind == "cli_child" && (raw.BeforeLoad is not null || raw.AfterLoad is not null || raw.BeforeStart is not null || raw.Settled is not null)) throw Invalid();
        if (raw.ProcessKind == "native_host" ? row.LifecycleDetail is not ("fresh-provider" or "reused-recognizer") : row.LifecycleDetail != "fresh-process") throw Invalid();
        if (raw.ProcessKind == "native_host" && LoadUnavailable(raw, row.SessionId.Value, row.NativeLoad ?? NativeLoadEvidence.Unavailable("observation_missing"))) throw Invalid();
        if (raw.BeforeStart is not null && raw.AfterLoad is null) throw Invalid();
        if (raw.ProcessGeneration is null)
        {
            if (evidence.Availability != "process_not_created" || evidence.Derived is not null || Samples(raw).Any(s => s is not null)) throw Invalid();
            return;
        }
        if (raw.ProcessGeneration == Guid.Empty || evidence.Availability != "captured" || evidence.Derived is null) throw Invalid();
        foreach (var sample in Samples(raw)) if (sample is not null) ValidateSample(sample);
        if (evidence.Derived != Derive(raw)) throw Invalid();
    }

    internal static void ValidateLifecycle(IEnumerable<ItemMeasurement> rows)
    {
        Guid? reusedGeneration = null; var fresh = new HashSet<Guid>();
        foreach (var row in rows)
        {
            if (row.OwnedProcessResources?.Observation?.ProcessGeneration is not { } generation) continue;
            if (row.LifecycleDetail == "reused-recognizer")
            {
                if (fresh.Contains(generation) || reusedGeneration is { } prior && prior != generation) throw Invalid();
                reusedGeneration = generation;
            }
            else if (reusedGeneration == generation || !fresh.Add(generation)) throw Invalid();
        }
    }

    private static IEnumerable<OwnedProcessResourceSample?> Samples(OwnedProcessResourceObservation raw) =>
        new[] { raw.CreatedSuspended, raw.BeforeLoad, raw.AfterLoad, raw.BeforeStart, raw.Settled, raw.ExitObserved };

    private static void ValidateSample(OwnedProcessResourceSample sample)
    {
        if (sample.Cpu is null || sample.Memory is null) throw Invalid();
        var cpu = sample.Cpu; var memory = sample.Memory;
        ValidateQuery(cpu.Status, cpu.BeginTicks, cpu.EndTicks, cpu.Kernel100ns, cpu.User100ns);
        ValidateQuery(memory.Status, memory.BeginTicks, memory.EndTicks, memory.WorkingSetBytes, memory.PeakWorkingSetBytes, memory.PrivateCommitBytes);
    }
    private static void ValidateQuery(string status, long? begin, long? end, params ulong?[] counters)
    {
        if (status is not ("ok" or "query_failed" or "handle_unavailable")) throw Invalid();
        if (status == "handle_unavailable") { if (begin is not null || end is not null || counters.Any(x => x is not null)) throw Invalid(); }
        else if (begin is null || end is null || (status == "ok" ? counters.Any(x => x is null) : counters.Any(x => x is not null))) throw Invalid();
    }

    internal static void ValidateJson(JsonElement value)
    {
        Keys(value, "observation", "availability", "derived"); String(value.GetProperty("availability"), 64);
        var raw = value.GetProperty("observation");
        if (raw.ValueKind != JsonValueKind.Null)
        {
            Keys(raw, "session_id", "process_generation", "process_kind", "timestamp_frequency", "created_suspended", "before_load", "after_load", "before_start", "settled", "exit_observed");
            GuidValue(raw.GetProperty("session_id"), false); GuidValue(raw.GetProperty("process_generation"), true);
            String(raw.GetProperty("process_kind"), 32); Integer(raw.GetProperty("timestamp_frequency"), false, false);
            foreach (var boundary in new[] { "created_suspended", "before_load", "after_load", "before_start", "settled", "exit_observed" })
            {
                var sample = raw.GetProperty(boundary); if (sample.ValueKind == JsonValueKind.Null) continue;
                Keys(sample, "cpu", "memory");
                var cpu = sample.GetProperty("cpu"); Keys(cpu, "status", "begin_ticks", "end_ticks", "kernel_100ns", "user_100ns");
                QueryJson(cpu, "kernel_100ns", "user_100ns");
                var memory = sample.GetProperty("memory"); Keys(memory, "status", "begin_ticks", "end_ticks", "working_set_bytes", "peak_working_set_bytes", "private_commit_bytes");
                QueryJson(memory, "working_set_bytes", "peak_working_set_bytes", "private_commit_bytes");
            }
        }
        var derived = value.GetProperty("derived"); if (derived.ValueKind == JsonValueKind.Null) return;
        Keys(derived, "startup", "load", "request", "cli_lifetime", "boundary_max_working_set_bytes", "boundary_max_private_commit_bytes", "lifetime_peak_working_set_bytes", "load_working_set_delta_bytes", "load_private_commit_delta_bytes");
        foreach (var interval in new[] { "startup", "load", "request", "cli_lifetime" })
        {
            var part = derived.GetProperty(interval); Keys(part, "eligibility", "cpu_100ns", "wall_seconds", "one_core_percent");
            String(part.GetProperty("eligibility"), 64); CanonicalInteger(part.GetProperty("cpu_100ns"), false, true);
            foreach (var ratioName in new[] { "wall_seconds", "one_core_percent" })
            {
                var ratio = part.GetProperty(ratioName); if (ratio.ValueKind == JsonValueKind.Null) continue;
                Keys(ratio, "numerator", "denominator"); CanonicalInteger(ratio.GetProperty("numerator"), false, false); CanonicalInteger(ratio.GetProperty("denominator"), false, false);
                if (ratio.GetProperty("denominator").GetString() == "0") throw Invalid();
            }
        }
        foreach (var maximum in new[] { "boundary_max_working_set_bytes", "boundary_max_private_commit_bytes", "lifetime_peak_working_set_bytes" }) Integer(derived.GetProperty(maximum), true, true);
        CanonicalInteger(derived.GetProperty("load_working_set_delta_bytes"), true, true); CanonicalInteger(derived.GetProperty("load_private_commit_delta_bytes"), true, true);
    }
    private static void QueryJson(JsonElement query, params string[] counters)
    {
        String(query.GetProperty("status"), 32); Integer(query.GetProperty("begin_ticks"), false, true); Integer(query.GetProperty("end_ticks"), false, true);
        foreach (var counter in counters) Integer(query.GetProperty(counter), true, true);
    }
    private static void Integer(JsonElement value, bool unsigned, bool nullable)
    {
        if (nullable && value.ValueKind == JsonValueKind.Null) return;
        if (value.ValueKind != JsonValueKind.Number || value.GetRawText().Any(c => c is '.' or 'e' or 'E') ||
            (unsigned ? !value.TryGetUInt64(out _) : !value.TryGetInt64(out _))) throw Invalid();
    }
    private static void CanonicalInteger(JsonElement value, bool signed, bool nullable)
    {
        if (nullable && value.ValueKind == JsonValueKind.Null) return;
        String(value, 128); var text = value.GetString()!;
        if (!System.Text.RegularExpressions.Regex.IsMatch(text, signed ? "^(0|-?[1-9][0-9]*)$" : "^(0|[1-9][0-9]*)$")) throw Invalid();
    }
    private static void GuidValue(JsonElement value, bool nullable)
    {
        if (nullable && value.ValueKind == JsonValueKind.Null) return;
        String(value, 36); if (value.GetString()!.Length != 36 || !value.TryGetGuid(out var id) || id == Guid.Empty) throw Invalid();
    }
    private static void String(JsonElement value, int maximum) { if (value.ValueKind != JsonValueKind.String || value.GetString()!.Length > maximum) throw Invalid(); }
    private static void Keys(JsonElement value, params string[] keys) { StrictJson.RequireObject(value, "journal_schema_invalid"); StrictJson.ExactKeys(value, "journal_schema_invalid", keys); }
    private static PlanValidationException Invalid() => new("journal_schema_invalid");
}
