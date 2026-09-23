using System.Collections.ObjectModel;
using System.Text;
using WhisperDesk.Core.Windows;

namespace WhisperDesk.Core;

public enum FingerprintAcquisitionStatus : byte
{
    Invalid = 0,
    Ready = 1,
    Unavailable = 2,
    Unsupported = 3,
}

public enum FingerprintBasis : byte
{
    Invalid = 0,
    Registry = 1,
    PartialRegistry = 2,
    LegacyFallback = 3,
}

public enum FingerprintIssue : byte
{
    Invalid = 0,
    MissingKey = 1,
    MissingValue = 2,
    AccessDenied = 3,
    RegistryIoFailure = 4,
    UnsupportedPlatform = 5,
    UnsupportedRegistryType = 6,
    InconsistentRead = 7,
    InvalidUtf16 = 8,
    UnsupportedTextShape = 9,
    FallbackIdentityUnproven = 10,
    SourceFailure = 11,
    TextTooLong = 12,
}

public enum FingerprintField : byte
{
    Invalid = 0,
    MachineGuid = 1,
    CpuIdentifier = 2,
    CpuVendor = 3,
    BiosProduct = 4,
    BiosManufacturer = 5,
    FallbackHostname = 6,
    FallbackUsername = 7,
    Acquisition = 8,
}

public sealed class FingerprintDiagnostic
{
    internal FingerprintDiagnostic(FingerprintField field, FingerprintIssue issue)
    {
        EnumContract.RequireDefinedNonZero(field, nameof(field));
        EnumContract.RequireDefinedNonZero(issue, nameof(issue));
        if ((issue is FingerprintIssue.UnsupportedPlatform or FingerprintIssue.FallbackIdentityUnproven or FingerprintIssue.SourceFailure) !=
            (field == FingerprintField.Acquisition))
        {
            throw new ArgumentException("Source-wide issues use only the acquisition field.");
        }

        if (field == FingerprintField.Acquisition && issue is FingerprintIssue.MissingKey or FingerprintIssue.MissingValue)
        {
            throw new ArgumentException("The acquisition field is not a registry field.");
        }

        if (field is FingerprintField.FallbackHostname or FingerprintField.FallbackUsername &&
            issue is not (FingerprintIssue.InvalidUtf16 or FingerprintIssue.UnsupportedTextShape or FingerprintIssue.TextTooLong))
        {
            throw new ArgumentException("Fallback fields only carry bounded text diagnostics.");
        }

        Field = field;
        Issue = issue;
    }

    public FingerprintField Field { get; }
    public FingerprintIssue Issue { get; }

    public override string ToString() => $"FingerprintDiagnostic {{ Field = {Field}, Issue = {Issue} }}";
}

public sealed class FingerprintAcquisitionResult
{
    internal FingerprintAcquisitionResult(
        FingerprintAcquisitionStatus status,
        string? fingerprint,
        FingerprintBasis? basis,
        IEnumerable<FingerprintDiagnostic> diagnostics)
    {
        EnumContract.RequireDefinedNonZero(status, nameof(status));
        ArgumentNullException.ThrowIfNull(diagnostics);

        if (status == FingerprintAcquisitionStatus.Ready)
        {
            if (!IsFingerprint(fingerprint) || basis is null || basis == FingerprintBasis.Invalid || !Enum.IsDefined(basis.Value))
            {
                throw new ArgumentException("A ready result requires a valid fingerprint and basis.");
            }
        }
        else
        {
            if (fingerprint is not null || basis is not null)
            {
                throw new ArgumentException("A non-ready result cannot carry a fingerprint or basis.");
            }
        }

        var suppliedDiagnostics = diagnostics.ToArray();
        if (suppliedDiagnostics.Any(value => value is null))
        {
            throw new ArgumentException("Diagnostics cannot contain null entries.", nameof(diagnostics));
        }

        if (suppliedDiagnostics.GroupBy(value => value.Field).Any(group => group.Select(value => value.Issue).Distinct().Count() > 1))
        {
            throw new ArgumentException("Only one primary issue is allowed per field.", nameof(diagnostics));
        }

        var normalized = suppliedDiagnostics
            .OrderBy(value => (byte)value.Field)
            .ThenBy(value => (byte)value.Issue)
            .DistinctBy(value => (value.Field, value.Issue))
            .Take(8)
            .ToArray();
        if (status != FingerprintAcquisitionStatus.Ready && normalized.Length == 0)
        {
            throw new ArgumentException("A finite acquisition failure requires a diagnostic.", nameof(diagnostics));
        }


        var hasUnsupported = normalized.Any(value => value.Issue is FingerprintIssue.UnsupportedPlatform or FingerprintIssue.UnsupportedRegistryType or FingerprintIssue.InvalidUtf16 or FingerprintIssue.UnsupportedTextShape or FingerprintIssue.FallbackIdentityUnproven or FingerprintIssue.TextTooLong);
        var hasUnavailable = normalized.Any(value => value.Issue is FingerprintIssue.AccessDenied or FingerprintIssue.RegistryIoFailure or FingerprintIssue.InconsistentRead or FingerprintIssue.SourceFailure);
        if ((status == FingerprintAcquisitionStatus.Ready && (hasUnsupported || hasUnavailable)) ||
            (status == FingerprintAcquisitionStatus.Unsupported && !hasUnsupported) ||
            (status == FingerprintAcquisitionStatus.Unavailable && (hasUnsupported || !hasUnavailable)))
        {
            throw new ArgumentException("Result status does not match its finite diagnostics.", nameof(diagnostics));
        }

        Status = status;
        Fingerprint = fingerprint;
        Basis = basis;
        Diagnostics = Array.AsReadOnly(normalized);
    }

    public FingerprintAcquisitionStatus Status { get; }
    public string? Fingerprint { get; }
    public FingerprintBasis? Basis { get; }
    public IReadOnlyList<FingerprintDiagnostic> Diagnostics { get; }

    public override string ToString() =>
        $"FingerprintAcquisitionResult {{ Status = {Status}, Basis = {Basis?.ToString() ?? "none"}, DiagnosticCount = {Diagnostics.Count} }}";

    private static bool IsFingerprint(string? value) =>
        value is { Length: 64 } && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');
}

internal enum FingerprintSourceStatus : byte
{
    Invalid = 0,
    Available = 1,
    Unavailable = 2,
    Unsupported = 3,
}

internal enum FingerprintReadStatus : byte
{
    Invalid = 0,
    Succeeded = 1,
    MissingKey = 2,
    MissingValue = 3,
    AccessDenied = 4,
    IoFailure = 5,
    UnsupportedType = 6,
    InconsistentRead = 7,
    NotAttempted = 8,
    TextTooLong = 9,
}

internal sealed class FingerprintFieldRead
{
    internal FingerprintFieldRead(FingerprintField field, FingerprintReadStatus status, string? text)
    {
        if (!Enum.IsDefined(field) || field is < FingerprintField.MachineGuid or > FingerprintField.BiosManufacturer)
        {
            throw new ArgumentOutOfRangeException(nameof(field));
        }

        EnumContract.RequireDefinedNonZero(status, nameof(status));
        if ((status == FingerprintReadStatus.Succeeded) != (text is not null))
        {
            throw new ArgumentException("Only a successful read carries text.", nameof(text));
        }

        if (status == FingerprintReadStatus.NotAttempted && field is not (FingerprintField.CpuVendor or FingerprintField.BiosManufacturer))
        {
            throw new ArgumentException("Only the second read in a paired block can be not-attempted.", nameof(status));
        }

        if (status == FingerprintReadStatus.MissingKey && field is FingerprintField.CpuVendor or FingerprintField.BiosManufacturer)
        {
            throw new ArgumentException("A missing subkey is represented on the first queried field.", nameof(status));
        }

        Field = field;
        Status = status;
        Text = text;
    }

    internal FingerprintField Field { get; }
    internal FingerprintReadStatus Status { get; }
    internal string? Text { get; }

    public override string ToString() => $"FingerprintFieldRead {{ Field = {Field}, Status = {Status} }}";
}

internal sealed class LegacyRegistryFingerprintSnapshot
{
    internal LegacyRegistryFingerprintSnapshot(
        FingerprintSourceStatus status,
        IEnumerable<FingerprintFieldRead> fields,
        FingerprintIssue? sourceIssue)
    {
        EnumContract.RequireDefinedNonZero(status, nameof(status));
        ArgumentNullException.ThrowIfNull(fields);
        var materialized = fields.ToArray();
        if (materialized.Any(value => value is null))
        {
            throw new ArgumentException("Registry fields cannot contain null entries.", nameof(fields));
        }

        if (status == FingerprintSourceStatus.Available)
        {
            if (sourceIssue is not null || materialized.Length != 5 || materialized.Select(value => value.Field).Distinct().Count() != 5 ||
                !materialized.Select(value => value.Field).Order().SequenceEqual(new[]
                {
                    FingerprintField.MachineGuid,
                    FingerprintField.CpuIdentifier,
                    FingerprintField.CpuVendor,
                    FingerprintField.BiosProduct,
                    FingerprintField.BiosManufacturer,
                }))
            {
                throw new ArgumentException("An available registry snapshot requires exactly five distinct fields and no source issue.");
            }

            var byField = materialized.ToDictionary(value => value.Field);
            if (byField[FingerprintField.MachineGuid].Status == FingerprintReadStatus.NotAttempted)
            {
                throw new ArgumentException("The independent machine field cannot be not-attempted.");
            }

            ValidatePair(byField[FingerprintField.CpuIdentifier], byField[FingerprintField.CpuVendor]);
            ValidatePair(byField[FingerprintField.BiosProduct], byField[FingerprintField.BiosManufacturer]);
        }
        else
        {
            if (materialized.Length != 0 || sourceIssue is null || !SourceIssueMatches(status, sourceIssue.Value))
            {
                throw new ArgumentException("A source-wide registry outcome requires no fields and one compatible issue.");
            }
        }

        Status = status;
        Fields = Array.AsReadOnly(materialized);
        SourceIssue = sourceIssue;
    }

    internal FingerprintSourceStatus Status { get; }
    internal IReadOnlyList<FingerprintFieldRead> Fields { get; }
    internal FingerprintIssue? SourceIssue { get; }

    public override string ToString() =>
        $"LegacyRegistryFingerprintSnapshot {{ Status = {Status}, FieldCount = {Fields.Count}, SourceIssue = {SourceIssue?.ToString() ?? "none"} }}";

    private static void ValidatePair(FingerprintFieldRead first, FingerprintFieldRead second)
    {
        if (first.Status == FingerprintReadStatus.Succeeded)
        {
            if (second.Status == FingerprintReadStatus.NotAttempted)
            {
                throw new ArgumentException("A second paired read cannot be not-attempted after a successful first read.");
            }
        }
        else if (second.Status != FingerprintReadStatus.NotAttempted)
        {
            throw new ArgumentException("A second paired read must be not-attempted after a failed first read.");
        }
    }

    private static bool SourceIssueMatches(FingerprintSourceStatus status, FingerprintIssue issue) => status switch
    {
        FingerprintSourceStatus.Unavailable => issue is FingerprintIssue.AccessDenied or FingerprintIssue.RegistryIoFailure or FingerprintIssue.InconsistentRead or FingerprintIssue.SourceFailure,
        FingerprintSourceStatus.Unsupported => issue is FingerprintIssue.UnsupportedPlatform or FingerprintIssue.UnsupportedRegistryType or FingerprintIssue.InvalidUtf16 or FingerprintIssue.UnsupportedTextShape or FingerprintIssue.FallbackIdentityUnproven or FingerprintIssue.TextTooLong,
        _ => false,
    };
}

internal sealed class LegacyFallbackIdentitySnapshot
{
    internal LegacyFallbackIdentitySnapshot(
        FingerprintSourceStatus status,
        string? hostname,
        string? username,
        FingerprintIssue? sourceIssue)
    {
        EnumContract.RequireDefinedNonZero(status, nameof(status));
        if (status == FingerprintSourceStatus.Available)
        {
            if (hostname is null || username is null || sourceIssue is not null)
            {
                throw new ArgumentException("An available fallback requires both exact strings and no issue.");
            }
        }
        else if (hostname is not null || username is not null || sourceIssue is null || !FallbackIssueMatches(status, sourceIssue.Value))
        {
            throw new ArgumentException("A fallback failure requires no text and one compatible issue.");
        }

        Status = status;
        Hostname = hostname;
        Username = username;
        SourceIssue = sourceIssue;
    }

    internal FingerprintSourceStatus Status { get; }
    internal string? Hostname { get; }
    internal string? Username { get; }
    internal FingerprintIssue? SourceIssue { get; }

    public override string ToString() =>
        $"LegacyFallbackIdentitySnapshot {{ Status = {Status}, SourceIssue = {SourceIssue?.ToString() ?? "none"} }}";

    private static bool FallbackIssueMatches(FingerprintSourceStatus status, FingerprintIssue issue) => status switch
    {
        FingerprintSourceStatus.Unavailable => issue is FingerprintIssue.SourceFailure,
        FingerprintSourceStatus.Unsupported => issue is FingerprintIssue.FallbackIdentityUnproven or FingerprintIssue.UnsupportedPlatform,
        _ => false,
    };
}

internal interface ILegacyFingerprintSource
{
    LegacyRegistryFingerprintSnapshot ReadRegistry64Snapshot();
    LegacyFallbackIdentitySnapshot ReadLegacyFallbackIdentity();
}

public sealed class LegacyFingerprintAcquisition
{
    internal const int MaxFieldUtf16CodeUnits = 4096;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly ILegacyFingerprintSource _source;
    private readonly Action? _onAcquisitionBoundaryForTesting;
    private readonly object _lock = new();
    private FingerprintAcquisitionResult? _cached;

    internal LegacyFingerprintAcquisition(ILegacyFingerprintSource source)
        : this(source, null)
    {
    }

    internal LegacyFingerprintAcquisition(ILegacyFingerprintSource source, Action? onAcquisitionBoundaryForTesting)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _onAcquisitionBoundaryForTesting = onAcquisitionBoundaryForTesting;
    }

    public static LegacyFingerprintAcquisition CreateWindows() => new(new WindowsLegacyFingerprintSource());

    public FingerprintAcquisitionResult GetSnapshot()
    {
        _onAcquisitionBoundaryForTesting?.Invoke();
        lock (_lock)
        {
            return _cached ??= AcquireOnce();
        }
    }

    public FingerprintAcquisitionResult RetryIfUnavailable()
    {
        _onAcquisitionBoundaryForTesting?.Invoke();
        lock (_lock)
        {
            if (_cached is null || _cached.Status == FingerprintAcquisitionStatus.Unavailable)
            {
                _cached = AcquireOnce();
            }

            return _cached;
        }
    }

    internal static bool IsRecoverableException(Exception exception) =>
        exception is not (OutOfMemoryException or StackOverflowException or AccessViolationException);

    private FingerprintAcquisitionResult AcquireOnce()
    {
        LegacyRegistryFingerprintSnapshot snapshot;
        try
        {
            snapshot = _source.ReadRegistry64Snapshot();
        }
        catch (Exception exception) when (IsRecoverableException(exception))
        {
            return SourceFailure();
        }

        if (snapshot is null)
        {
            return SourceFailure();
        }

        if (snapshot.Status != FingerprintSourceStatus.Available)
        {
            return Failure(
                snapshot.Status == FingerprintSourceStatus.Unsupported ? FingerprintAcquisitionStatus.Unsupported : FingerprintAcquisitionStatus.Unavailable,
                [new FingerprintDiagnostic(FingerprintField.Acquisition, snapshot.SourceIssue!.Value)]);
        }

        return ReduceRegistry(snapshot);
    }

    private FingerprintAcquisitionResult ReduceRegistry(LegacyRegistryFingerprintSnapshot snapshot)
    {
        var reads = snapshot.Fields.ToDictionary(value => value.Field);
        var diagnostics = snapshot.Fields
            .Select(MapReadDiagnostic)
            .Where(value => value is not null)
            .Cast<FingerprintDiagnostic>()
            .ToList();

        foreach (var read in snapshot.Fields.Where(value => value.Status == FingerprintReadStatus.Succeeded))
        {
            if (read.Text!.Length > MaxFieldUtf16CodeUnits)
            {
                diagnostics.Add(new FingerprintDiagnostic(read.Field, FingerprintIssue.TextTooLong));
            }
        }

        var machineEligible = reads[FingerprintField.MachineGuid].Status == FingerprintReadStatus.Succeeded;
        var cpuEligible = reads[FingerprintField.CpuIdentifier].Status == FingerprintReadStatus.Succeeded && reads[FingerprintField.CpuVendor].Status == FingerprintReadStatus.Succeeded;
        var biosEligible = reads[FingerprintField.BiosProduct].Status == FingerprintReadStatus.Succeeded && reads[FingerprintField.BiosManufacturer].Status == FingerprintReadStatus.Succeeded;

        if (machineEligible)
        {
            ValidateContributingText(reads[FingerprintField.MachineGuid], diagnostics);
        }

        if (cpuEligible)
        {
            ValidateContributingText(reads[FingerprintField.CpuIdentifier], diagnostics);
            ValidateContributingText(reads[FingerprintField.CpuVendor], diagnostics);
        }

        if (biosEligible)
        {
            ValidateContributingText(reads[FingerprintField.BiosProduct], diagnostics);
            ValidateContributingText(reads[FingerprintField.BiosManufacturer], diagnostics);
        }

        var failure = ReduceFailure(diagnostics);
        if (failure is not null)
        {
            return failure;
        }

        var componentCount = Convert.ToInt32(machineEligible) + Convert.ToInt32(cpuEligible) + Convert.ToInt32(biosEligible);
        if (componentCount == 0)
        {
            return AcquireFallback(diagnostics);
        }

        var fingerprint = LegacyDeviceFingerprint.Format(new LegacyFingerprintInputs(
            machineEligible,
            machineEligible ? reads[FingerprintField.MachineGuid].Text! : string.Empty,
            cpuEligible,
            cpuEligible ? reads[FingerprintField.CpuVendor].Text! : string.Empty,
            cpuEligible ? reads[FingerprintField.CpuIdentifier].Text! : string.Empty,
            biosEligible,
            biosEligible ? reads[FingerprintField.BiosManufacturer].Text! : string.Empty,
            biosEligible ? reads[FingerprintField.BiosProduct].Text! : string.Empty,
            string.Empty,
            string.Empty));
        return new FingerprintAcquisitionResult(
            FingerprintAcquisitionStatus.Ready,
            fingerprint,
            componentCount == 3 ? FingerprintBasis.Registry : FingerprintBasis.PartialRegistry,
            diagnostics);
    }

    private FingerprintAcquisitionResult AcquireFallback(List<FingerprintDiagnostic> registryDiagnostics)
    {
        LegacyFallbackIdentitySnapshot fallback;
        try
        {
            fallback = _source.ReadLegacyFallbackIdentity();
        }
        catch (Exception exception) when (IsRecoverableException(exception))
        {
            return SourceFailure();
        }

        if (fallback is null)
        {
            return SourceFailure();
        }

        if (fallback.Status != FingerprintSourceStatus.Available)
        {
            registryDiagnostics.Add(new FingerprintDiagnostic(FingerprintField.Acquisition, fallback.SourceIssue!.Value));
            return Failure(
                fallback.Status == FingerprintSourceStatus.Unsupported ? FingerprintAcquisitionStatus.Unsupported : FingerprintAcquisitionStatus.Unavailable,
                registryDiagnostics);
        }

        var hostname = fallback.Hostname!;
        var username = fallback.Username!;
        if (hostname.Length > MaxFieldUtf16CodeUnits)
        {
            registryDiagnostics.Add(new FingerprintDiagnostic(FingerprintField.FallbackHostname, FingerprintIssue.TextTooLong));
        }
        else
        {
            ValidateContributingText(FingerprintField.FallbackHostname, hostname, registryDiagnostics);
        }

        if (username.Length > MaxFieldUtf16CodeUnits)
        {
            registryDiagnostics.Add(new FingerprintDiagnostic(FingerprintField.FallbackUsername, FingerprintIssue.TextTooLong));
        }
        else
        {
            ValidateContributingText(FingerprintField.FallbackUsername, username, registryDiagnostics);
        }

        var failure = ReduceFailure(registryDiagnostics);
        if (failure is not null)
        {
            return failure;
        }

        var fingerprint = LegacyDeviceFingerprint.Format(new LegacyFingerprintInputs(
            false, string.Empty, false, string.Empty, string.Empty, false, string.Empty, string.Empty, hostname, username));
        return new FingerprintAcquisitionResult(FingerprintAcquisitionStatus.Ready, fingerprint, FingerprintBasis.LegacyFallback, registryDiagnostics);
    }

    private static FingerprintDiagnostic? MapReadDiagnostic(FingerprintFieldRead read)
    {
        var issue = read.Status switch
        {
            FingerprintReadStatus.MissingKey => FingerprintIssue.MissingKey,
            FingerprintReadStatus.MissingValue => FingerprintIssue.MissingValue,
            FingerprintReadStatus.AccessDenied => FingerprintIssue.AccessDenied,
            FingerprintReadStatus.IoFailure => FingerprintIssue.RegistryIoFailure,
            FingerprintReadStatus.UnsupportedType => FingerprintIssue.UnsupportedRegistryType,
            FingerprintReadStatus.InconsistentRead => FingerprintIssue.InconsistentRead,
            FingerprintReadStatus.TextTooLong => FingerprintIssue.TextTooLong,
            FingerprintReadStatus.Succeeded or FingerprintReadStatus.NotAttempted => FingerprintIssue.Invalid,
            _ => throw new InvalidOperationException("Invalid field read status."),
        };
        return issue == FingerprintIssue.Invalid ? null : new FingerprintDiagnostic(read.Field, issue);
    }

    private static void ValidateContributingText(FingerprintFieldRead read, List<FingerprintDiagnostic> diagnostics)
    {
        if (read.Text!.Length <= MaxFieldUtf16CodeUnits)
        {
            ValidateContributingText(read.Field, read.Text, diagnostics);
        }
    }

    private static void ValidateContributingText(FingerprintField field, string text, List<FingerprintDiagnostic> diagnostics)
    {
        if (text.Contains('\0'))
        {
            diagnostics.Add(new FingerprintDiagnostic(field, FingerprintIssue.UnsupportedTextShape));
            return;
        }

        try
        {
            _ = StrictUtf8.GetByteCount(text);
        }
        catch (EncoderFallbackException)
        {
            diagnostics.Add(new FingerprintDiagnostic(field, FingerprintIssue.InvalidUtf16));
        }
    }

    private static FingerprintAcquisitionResult? ReduceFailure(IReadOnlyCollection<FingerprintDiagnostic> diagnostics)
    {
        if (diagnostics.Any(value => value.Issue is FingerprintIssue.UnsupportedRegistryType or FingerprintIssue.TextTooLong or FingerprintIssue.UnsupportedTextShape or FingerprintIssue.InvalidUtf16))
        {
            return Failure(FingerprintAcquisitionStatus.Unsupported, diagnostics);
        }

        if (diagnostics.Any(value => value.Issue is FingerprintIssue.AccessDenied or FingerprintIssue.RegistryIoFailure or FingerprintIssue.InconsistentRead))
        {
            return Failure(FingerprintAcquisitionStatus.Unavailable, diagnostics);
        }

        return null;
    }

    private static FingerprintAcquisitionResult Failure(FingerprintAcquisitionStatus status, IEnumerable<FingerprintDiagnostic> diagnostics) =>
        new(status, null, null, diagnostics);

    private static FingerprintAcquisitionResult SourceFailure() => Failure(
        FingerprintAcquisitionStatus.Unavailable,
        [new FingerprintDiagnostic(FingerprintField.Acquisition, FingerprintIssue.SourceFailure)]);
}

internal static class EnumContract
{
    internal static void RequireDefinedNonZero<T>(T value, string parameterName) where T : struct, Enum
    {
        if (!Enum.IsDefined(value) || Convert.ToByte(value) == 0)
        {
            throw new ArgumentOutOfRangeException(parameterName);
        }
    }
}
