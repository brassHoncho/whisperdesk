namespace WhisperDesk.Core;

public sealed class HistoryRetentionPolicy
{
    private HistoryRetentionPolicy(int? days) => Days = days;

    public static HistoryRetentionPolicy PreserveForever { get; } = new(null);

    public static HistoryRetentionPolicy KeepDays(int days)
    {
        if (days is < 1 or > 36_500) throw new ArgumentOutOfRangeException(nameof(days));
        return new(days);
    }

    public int? Days { get; }
}

public sealed class HistoryRetentionRequest
{
    private HistoryRetentionRequest(
        HistoryRetentionPolicy policy,
        DateTimeOffset evaluatedAtUtc,
        DateTimeOffset? cutoffUtc)
    {
        Policy = policy;
        EvaluatedAtUtc = evaluatedAtUtc;
        CutoffUtc = cutoffUtc;
    }

    public static HistoryRetentionRequest Create(HistoryRetentionPolicy policy, DateTimeOffset evaluatedAt)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var evaluatedAtUtc = evaluatedAt.ToUniversalTime();
        DateTimeOffset? cutoffUtc = null;
        if (policy.Days is int days)
        {
            var elapsedTicks = checked((long)days * TimeSpan.TicksPerDay);
            if (evaluatedAtUtc.UtcTicks < DateTimeOffset.MinValue.UtcTicks + elapsedTicks)
                throw new ArgumentOutOfRangeException(nameof(evaluatedAt));
            cutoffUtc = new DateTimeOffset(evaluatedAtUtc.UtcTicks - elapsedTicks, TimeSpan.Zero);
        }
        return new(policy, evaluatedAtUtc, cutoffUtc);
    }

    public HistoryRetentionPolicy Policy { get; }
    public DateTimeOffset EvaluatedAtUtc { get; }
    public DateTimeOffset? CutoffUtc { get; }
}

public enum HistoryRetentionPreviewStatus { PreserveForever, Ready, LimitExceeded }

public sealed class HistoryRetentionPreview
{
    internal HistoryRetentionPreview(
        HistoryRetentionRequest request,
        HistoryRetentionPreviewStatus status,
        int scannedRows,
        int? candidateCount,
        int preservedUnusableMetadataRows,
        bool countsComplete,
        NativeStore? issuingStore = null,
        CaptureHandleIdentity? fileIdentity = null,
        HistoryRetentionCandidate[]? candidates = null)
    {
        Request = request;
        Status = status;
        ScannedRows = scannedRows;
        CandidateCount = candidateCount;
        PreservedUnusableMetadataRows = preservedUnusableMetadataRows;
        CountsComplete = countsComplete;
        IssuingStore = issuingStore;
        FileIdentity = fileIdentity;
        _candidates = candidates;
    }

    public HistoryRetentionRequest Request { get; }
    public HistoryRetentionPreviewStatus Status { get; }
    public int ScannedRows { get; }
    public int? CandidateCount { get; }
    public int PreservedUnusableMetadataRows { get; }
    public bool CountsComplete { get; }

    internal NativeStore? IssuingStore { get; }
    internal CaptureHandleIdentity? FileIdentity { get; }
    internal HistoryRetentionCandidate[]? CopyCandidatesForApply() =>
        _candidates is null ? null : (HistoryRetentionCandidate[])_candidates.Clone();
    internal bool TryConsume() => Interlocked.CompareExchange(ref _consumed, 1, 0) == 0;

    private readonly HistoryRetentionCandidate[]? _candidates;
    private int _consumed;
}

public enum HistoryRetentionApplyStatus { Committed, Refused, OutcomeUnknown }

public enum HistoryRetentionRefusal
{
    None, PreviewNotReady, WrongStore, AlreadyConsumed,
    DatabaseChanged, UnsupportedDatabase
}

public sealed record HistoryRetentionApplyResult(
    HistoryRetentionApplyStatus Status,
    HistoryRetentionRefusal Refusal,
    int? DeletedRows, int? MissingRows, int? ChangedRows);

internal readonly record struct HistoryRetentionCandidate(
    string Id,
    string RawCreatedUtc,
    long ParsedUtcTicks);

internal static class HistoryRetentionTimestamp
{
    internal static bool TryParseUtcTicks(string? raw, out long utcTicks)
    {
        utcTicks = default;
        if (raw is null || raw.Length < 20 || raw.Length > 40 ||
            raw[4] != '-' || raw[7] != '-' || raw[10] != 'T' ||
            raw[13] != ':' || raw[16] != ':')
            return false;

        if (!TryDigits(raw, 0, 4, out var year) ||
            !TryDigits(raw, 5, 2, out var month) ||
            !TryDigits(raw, 8, 2, out var day) ||
            !TryDigits(raw, 11, 2, out var hour) ||
            !TryDigits(raw, 14, 2, out var minute) ||
            !TryDigits(raw, 17, 2, out var second))
            return false;

        var index = 19;
        var fractionalTicks = 0;
        if (index < raw.Length && raw[index] == '.')
        {
            var fractionStart = ++index;
            while (index < raw.Length && IsDigit(raw[index])) index++;
            var fractionLength = index - fractionStart;
            if (fractionLength is < 1 or > 7 || !TryDigits(raw, fractionStart, fractionLength, out fractionalTicks))
                return false;
            for (var padding = fractionLength; padding < 7; padding++) fractionalTicks *= 10;
        }

        TimeSpan offset;
        if (index == raw.Length - 1 && raw[index] == 'Z')
        {
            offset = TimeSpan.Zero;
        }
        else
        {
            if (index + 6 != raw.Length || (raw[index] != '+' && raw[index] != '-') || raw[index + 3] != ':' ||
                !TryDigits(raw, index + 1, 2, out var offsetHours) ||
                !TryDigits(raw, index + 4, 2, out var offsetMinutes) ||
                offsetHours > 14 || offsetMinutes > 59 || (offsetHours == 14 && offsetMinutes != 0))
                return false;
            offset = new TimeSpan(offsetHours, offsetMinutes, 0);
            if (raw[index] == '-') offset = -offset;
        }

        try
        {
            var parsed = new DateTimeOffset(year, month, day, hour, minute, second, offset).AddTicks(fractionalTicks);
            utcTicks = parsed.UtcTicks;
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    private static bool TryDigits(string value, int start, int length, out int result)
    {
        result = 0;
        for (var index = start; index < start + length; index++)
        {
            if (index >= value.Length || !IsDigit(value[index])) return false;
            result = checked((result * 10) + value[index] - '0');
        }
        return true;
    }

    private static bool IsDigit(char value) => value is >= '0' and <= '9';
}
