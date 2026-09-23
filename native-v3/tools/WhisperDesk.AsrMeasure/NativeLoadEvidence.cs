using System.Globalization;
using System.Numerics;
using System.Text.Json;
using WhisperDesk.Core;

namespace WhisperDesk.AsrMeasure;

internal sealed record NativeLoadEvidence(NativeLoadObservation? Observation, string? RequestToValidatedLoadedMs, string Eligibility)
{
    internal static NativeLoadEvidence Unavailable(string reason) => new(null, null, reason);

    internal static NativeLoadEvidence Capture(NativeLoadObservation? observation, Guid session)
    {
        if (observation is null) return Unavailable("observation_missing");
        if (session == Guid.Empty || observation.SessionId != session) return Unavailable("observation_session_mismatch");
        return Derive(observation);
    }

    private static NativeLoadEvidence Derive(NativeLoadObservation raw)
    {
        if (raw.SessionId == Guid.Empty || raw.ValidatedLoadedTicks.HasValue != raw.ReusedRecognizer.HasValue) throw Invalid();
        if (raw.ValidatedLoadedTicks is null) return new(raw, null, "load_not_completed");
        var difference = (BigInteger)raw.ValidatedLoadedTicks.Value - raw.RequestTicks;
        if (raw.TimestampFrequency <= 0 || difference < 0) return new(raw, null, "clock_order_invalid");
        var exact = ExactTime.RationalMilliseconds(difference, raw.TimestampFrequency, out var reason);
        if (exact is null) return new(raw, null, reason!);
        // TryParse may round an over-precise decimal: inspect its exact coefficient and scale instead.
        var point = exact.IndexOf('.'); var scale = point < 0 ? 0 : exact.Length - point - 1;
        var coefficient = BigInteger.Parse(exact.Replace(".", ""), CultureInfo.InvariantCulture);
        if (scale > 28 || coefficient > (BigInteger.One << 96) - 1) return new(raw, null, "decimal_range_invalid");
        return new(raw, exact, "eligible");
    }

    internal static void Validate(NativeLoadEvidence evidence, Guid? session, bool? rowReuse, string status)
    {
        if (evidence.Observation is null)
        {
            if (evidence.RequestToValidatedLoadedMs is not null || evidence.Eligibility is not ("not_attempted" or "unsupported_provider_signal" or "observation_missing" or "observation_session_mismatch" or "observation_reuse_mismatch")) throw Invalid();
            if (evidence.Eligibility == "observation_reuse_mismatch" && status != "failure") throw Invalid();
            if (session is null && evidence.Eligibility != "not_attempted") throw Invalid();
            return;
        }
        var raw = evidence.Observation;
        if (session is null || session == Guid.Empty || raw.SessionId != session || raw.ReusedRecognizer is { } reuse && rowReuse is { } expected && reuse != expected) throw Invalid();
        if (evidence != Derive(raw)) throw Invalid();
    }

    internal static void ValidateJson(JsonElement value)
    {
        StrictJson.RequireObject(value, "journal_schema_invalid");
        StrictJson.ExactKeys(value, "journal_schema_invalid", "observation", "request_to_validated_loaded_ms", "eligibility");
        var duration = value.GetProperty("request_to_validated_loaded_ms");
        if (duration.ValueKind != JsonValueKind.Null && (duration.ValueKind != JsonValueKind.String || duration.GetString()!.Length > 64)) throw Invalid();
        var reason = value.GetProperty("eligibility");
        if (reason.ValueKind != JsonValueKind.String || reason.GetString()!.Length > 64) throw Invalid();
        var raw = value.GetProperty("observation"); if (raw.ValueKind == JsonValueKind.Null) return;
        StrictJson.RequireObject(raw, "journal_schema_invalid");
        StrictJson.ExactKeys(raw, "journal_schema_invalid", "session_id", "request_ticks", "validated_loaded_ticks", "timestamp_frequency", "reused_recognizer");
        if (raw.GetProperty("session_id").ValueKind != JsonValueKind.String || !raw.GetProperty("session_id").TryGetGuid(out var session) || session == Guid.Empty) throw Invalid();
        RequireInteger(raw.GetProperty("request_ticks")); RequireInteger(raw.GetProperty("timestamp_frequency"));
        var end = raw.GetProperty("validated_loaded_ticks"); if (end.ValueKind != JsonValueKind.Null) RequireInteger(end);
        var reuse = raw.GetProperty("reused_recognizer");
        if (reuse.ValueKind is not (JsonValueKind.Null or JsonValueKind.True or JsonValueKind.False) || (end.ValueKind == JsonValueKind.Null) != (reuse.ValueKind == JsonValueKind.Null)) throw Invalid();
    }

    private static void RequireInteger(JsonElement value)
    { if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out _)) throw Invalid(); }
    private static PlanValidationException Invalid() => new("journal_schema_invalid");
}
