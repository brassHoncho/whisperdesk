using System.Text;

namespace WhisperDesk.Core;

public interface ILocalEditProvider : IAsyncDisposable
{
    Task<LocalEditResult> GenerateAsync(LocalEditRequest request, CancellationToken cancellationToken);
}

public enum LocalEditTemplateProfileId : ushort
{
    Unspecified = 0,
    Qwen35_2B_NoThinking = 1,
    SyntheticFixture = 65535
}

public enum LocalEditStatus : ushort
{
    Unspecified = 0,
    Succeeded = 1,
    InvalidRequest = 2,
    InputTooLarge = 3,
    UnsupportedControlContent = 4,
    Busy = 5,
    Cancelled = 6,
    TimedOut = 7,
    RuntimeUnavailable = 8,
    ModelUnavailable = 9,
    ModelIdentityMismatch = 10,
    UnsupportedModelOrTemplate = 11,
    ContextLimit = 12,
    OutputLimit = 13,
    EmptyCandidate = 14,
    GenerationFailed = 15,
    ProtocolViolation = 16,
    ChildFailed = 17,
    CleanupUnconfirmed = 18,
    Disposed = 19
}

public enum LocalEditFinishReason : byte
{
    Unspecified = 0,
    EndOfGeneration = 1
}

public enum LocalEditDevice : byte
{
    Unspecified = 0,
    Cpu = 1,
    Unverified = 2
}

public sealed class LocalEditRequest
{
    public LocalEditRequest(Guid sessionId, Guid attemptId, string source, string instruction, LocalEditModelSpec model)
    {
        SessionId = sessionId;
        AttemptId = attemptId;
        Source = source;
        Instruction = instruction;
        Model = model;
    }

    public Guid SessionId { get; }
    public Guid AttemptId { get; }
    public string Source { get; }
    public string Instruction { get; }
    public LocalEditModelSpec Model { get; }
    public override string ToString() => "LocalEditRequest([redacted])";
}

public sealed class LocalEditModelSpec
{
    public LocalEditModelSpec(string localAbsolutePath, long expectedBytes, string expectedSha256,
        LocalEditTemplateProfileId templateProfileId)
    {
        LocalAbsolutePath = localAbsolutePath;
        ExpectedBytes = expectedBytes;
        ExpectedSha256 = expectedSha256;
        TemplateProfileId = templateProfileId;
    }

    public string LocalAbsolutePath { get; }
    public long ExpectedBytes { get; }
    public string ExpectedSha256 { get; }
    public LocalEditTemplateProfileId TemplateProfileId { get; }
    public override string ToString() => "LocalEditModelSpec([redacted])";
}

public sealed class LocalEditCandidate
{
    private LocalEditCandidate(string text) => Text = text;
    public string Text { get; }
    internal static LocalEditCandidate Create(string text)
    {
        if (!LocalEditValidation.TryGetUtf8Length(text, out var bytes) ||
            string.IsNullOrWhiteSpace(text) || bytes is 0 or > LocalEditLimits.CandidateBytes)
            throw new ArgumentException("The local edit candidate is invalid.", nameof(text));
        return new LocalEditCandidate(text);
    }
    public override string ToString() => "LocalEditCandidate([redacted])";
}

public sealed class LocalEditEvidence
{
    private LocalEditEvidence(long actualModelBytes, string actualModelSha256, string actualTemplateSha256,
        LocalEditTemplateProfileId templateProfileId, uint promptTokenCount, uint generatedTokenCount,
        LocalEditFinishReason finishReason, LocalEditDevice requestedDevice, LocalEditDevice reportedDevice)
    {
        ActualModelBytes = actualModelBytes;
        ActualModelSha256 = actualModelSha256;
        ActualTemplateSha256 = actualTemplateSha256;
        TemplateProfileId = templateProfileId;
        PromptTokenCount = promptTokenCount;
        GeneratedTokenCount = generatedTokenCount;
        FinishReason = finishReason;
        RequestedDevice = requestedDevice;
        ReportedDevice = reportedDevice;
    }

    public long ActualModelBytes { get; }
    public string ActualModelSha256 { get; }
    public string ActualTemplateSha256 { get; }
    public LocalEditTemplateProfileId TemplateProfileId { get; }
    public uint PromptTokenCount { get; }
    public uint GeneratedTokenCount { get; }
    public LocalEditFinishReason FinishReason { get; }
    public LocalEditDevice RequestedDevice { get; }
    public LocalEditDevice ReportedDevice { get; }

    internal static LocalEditEvidence Create(long actualModelBytes, ReadOnlySpan<byte> actualModelSha256,
        ReadOnlySpan<byte> actualTemplateSha256, LocalEditTemplateProfileId templateProfileId,
        uint promptTokenCount, uint generatedTokenCount, LocalEditFinishReason finishReason,
        LocalEditDevice requestedDevice, LocalEditDevice reportedDevice)
    {
        if (actualModelBytes <= 0 || actualModelSha256.Length != 32 || actualTemplateSha256.Length != 32 ||
            !LocalEditValidation.IsKnownTemplate(templateProfileId) || promptTokenCount == 0 ||
            generatedTokenCount is 0 or > LocalEditLimits.GeneratedTokens ||
            promptTokenCount > LocalEditLimits.ContextTokens ||
            (ulong)promptTokenCount + LocalEditLimits.GeneratedTokens + 1 > LocalEditLimits.ContextTokens ||
            finishReason != LocalEditFinishReason.EndOfGeneration || requestedDevice != LocalEditDevice.Cpu ||
            reportedDevice is not (LocalEditDevice.Cpu or LocalEditDevice.Unverified))
            throw new ArgumentException("The local edit evidence is invalid.");
        return new LocalEditEvidence(actualModelBytes,
            Convert.ToHexString(actualModelSha256).ToLowerInvariant(),
            Convert.ToHexString(actualTemplateSha256).ToLowerInvariant(), templateProfileId,
            promptTokenCount, generatedTokenCount, finishReason, requestedDevice, reportedDevice);
    }

    public override string ToString() => "LocalEditEvidence([redacted])";
}

public sealed class LocalEditResult
{
    private LocalEditResult(Guid sessionId, Guid attemptId, LocalEditStatus status,
        LocalEditCandidate? candidate, LocalEditEvidence? evidence)
    {
        SessionId = sessionId;
        AttemptId = attemptId;
        Status = status;
        Candidate = candidate;
        Evidence = evidence;
    }

    public Guid SessionId { get; }
    public Guid AttemptId { get; }
    public LocalEditStatus Status { get; }
    public LocalEditCandidate? Candidate { get; }
    public LocalEditEvidence? Evidence { get; }
    public bool IsSuccess => Status == LocalEditStatus.Succeeded && Candidate is not null && Evidence is not null;

    internal static LocalEditResult Failure(Guid sessionId, Guid attemptId, LocalEditStatus status)
    {
        if (!Enum.IsDefined(status) || status is LocalEditStatus.Unspecified or LocalEditStatus.Succeeded)
            throw new ArgumentOutOfRangeException(nameof(status));
        return new LocalEditResult(sessionId, attemptId, status, null, null);
    }

    internal static LocalEditResult Completed(Guid sessionId, Guid attemptId, LocalEditCandidate candidate,
        LocalEditEvidence evidence, LocalEditProfile profile)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(evidence);
        ArgumentNullException.ThrowIfNull(profile);
        if (sessionId == Guid.Empty || attemptId == Guid.Empty ||
            profile.ContainsForbiddenControl(candidate.Text) ||
            evidence.ActualModelBytes != profile.ExpectedModelBytes ||
            !string.Equals(evidence.ActualModelSha256, profile.ModelSha256, StringComparison.Ordinal) ||
            !string.Equals(evidence.ActualTemplateSha256, profile.TemplateSha256, StringComparison.Ordinal) ||
            evidence.TemplateProfileId != profile.TemplateProfileId)
            throw new ArgumentException("The completed local edit is invalid.");
        return new LocalEditResult(sessionId, attemptId, LocalEditStatus.Succeeded, candidate, evidence);
    }

    public override string ToString() => $"LocalEditResult(Status={Status})";
}

internal static class LocalEditLimits
{
    internal const int MaximumBodyBytes = 32_768;
    internal const int SourceBytes = 16_384;
    internal const int InstructionBytes = 4_096;
    internal const int PathBytes = 4_096;
    internal const int CandidateBytes = 8_192;
    internal const uint ContextTokens = 8_192;
    internal const uint GeneratedTokens = 512;
    internal static readonly TimeSpan TotalDeadline = TimeSpan.FromSeconds(120);
    internal static readonly TimeSpan CleanupObservation = TimeSpan.FromSeconds(2);
}

internal sealed class LocalEditProfile
{
    private readonly string[] _forbiddenControls;

    internal LocalEditProfile(ReadOnlySpan<byte> enginePin, ReadOnlySpan<byte> helperBuildIdentity,
        long expectedModelBytes, ReadOnlySpan<byte> modelSha256, ReadOnlySpan<byte> templateSha256,
        LocalEditTemplateProfileId templateProfileId, IEnumerable<string> forbiddenControls,
        bool syntheticFixture = false)
    {
        if (enginePin.Length != 20 || helperBuildIdentity.Length != 32 || modelSha256.Length != 32 ||
            templateSha256.Length != 32 || enginePin.IndexOfAnyExcept((byte)0) < 0 ||
            helperBuildIdentity.IndexOfAnyExcept((byte)0) < 0 || modelSha256.IndexOfAnyExcept((byte)0) < 0 ||
            templateSha256.IndexOfAnyExcept((byte)0) < 0 || expectedModelBytes <= 0 ||
            !LocalEditValidation.IsKnownTemplate(templateProfileId) ||
            (templateProfileId == LocalEditTemplateProfileId.SyntheticFixture) != syntheticFixture)
            throw new ArgumentException("The local edit profile is invalid.");
        ArgumentNullException.ThrowIfNull(forbiddenControls);
        var controls = new List<string>(320);
        var uniqueControls = new HashSet<string>(StringComparer.Ordinal);
        var totalControlBytes = 0;
        foreach (var value in forbiddenControls)
        {
            if (controls.Count == 320 || string.IsNullOrEmpty(value) || value.Contains('\0') ||
                !LocalEditValidation.TryGetUtf8Length(value, out var length) || length > 128 ||
                totalControlBytes > 8_192 - length || !uniqueControls.Add(value))
                throw new ArgumentException("The local edit profile is invalid.");
            totalControlBytes = checked(totalControlBytes + length);
            controls.Add(value);
        }
        if (controls.Count == 0)
            throw new ArgumentException("The local edit profile is invalid.");

        EnginePin = Convert.ToHexString(enginePin).ToLowerInvariant();
        HelperBuildIdentity = Convert.ToHexString(helperBuildIdentity).ToLowerInvariant();
        ExpectedModelBytes = expectedModelBytes;
        ModelSha256 = Convert.ToHexString(modelSha256).ToLowerInvariant();
        TemplateSha256 = Convert.ToHexString(templateSha256).ToLowerInvariant();
        TemplateProfileId = templateProfileId;
        _forbiddenControls = controls.ToArray();
    }

    internal string EnginePin { get; }
    internal string HelperBuildIdentity { get; }
    internal long ExpectedModelBytes { get; }
    internal string ModelSha256 { get; }
    internal string TemplateSha256 { get; }
    internal LocalEditTemplateProfileId TemplateProfileId { get; }
    internal byte[] EnginePinBytes => Convert.FromHexString(EnginePin);
    internal byte[] HelperBuildIdentityBytes => Convert.FromHexString(HelperBuildIdentity);
    internal byte[] ModelSha256Bytes => Convert.FromHexString(ModelSha256);
    internal byte[] TemplateSha256Bytes => Convert.FromHexString(TemplateSha256);
    internal bool ContainsForbiddenControl(string value) =>
        _forbiddenControls.Any(control => value.Contains(control, StringComparison.Ordinal));
}

internal static class LocalEditValidation
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly char[] InvalidFileNameCharacters = ['<', '>', '"', '/', '|', '?', '*', ':'];
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    internal static LocalEditStatus? ValidateRequest(LocalEditRequest? request, LocalEditProfile profile)
    {
        if (request is null || request.SessionId == Guid.Empty || request.AttemptId == Guid.Empty ||
            request.Model is null || request.Source is null || request.Instruction is null ||
            !TryGetUtf8Length(request.Source, out var sourceBytes) ||
            !TryGetUtf8Length(request.Instruction, out var instructionBytes) ||
            request.Source.Length == 0 || string.IsNullOrWhiteSpace(request.Instruction) ||
            request.Source.Contains('\0') || request.Instruction.Contains('\0'))
            return LocalEditStatus.InvalidRequest;
        if (sourceBytes > LocalEditLimits.SourceBytes || instructionBytes > LocalEditLimits.InstructionBytes)
            return LocalEditStatus.InputTooLarge;
        if (profile.ContainsForbiddenControl(request.Source) || profile.ContainsForbiddenControl(request.Instruction))
            return LocalEditStatus.UnsupportedControlContent;

        var model = request.Model;
        if (model.LocalAbsolutePath is null || model.ExpectedSha256 is null || model.ExpectedBytes <= 0 ||
            !IsKnownTemplate(model.TemplateProfileId) || !IsLowerSha256(model.ExpectedSha256) ||
            !IsValidLocalPath(model.LocalAbsolutePath))
            return LocalEditStatus.InvalidRequest;
        if (model.TemplateProfileId != profile.TemplateProfileId)
            return LocalEditStatus.UnsupportedModelOrTemplate;
        if (model.ExpectedBytes != profile.ExpectedModelBytes ||
            !string.Equals(model.ExpectedSha256, profile.ModelSha256, StringComparison.Ordinal))
            return LocalEditStatus.ModelIdentityMismatch;
        return null;
    }

    internal static bool TryGetUtf8Length(string? value, out int bytes)
    {
        try { bytes = value is null ? 0 : StrictUtf8.GetByteCount(value); return value is not null; }
        catch (EncoderFallbackException) { bytes = 0; return false; }
    }

    internal static byte[] EncodeUtf8(string value)
    {
        try { return StrictUtf8.GetBytes(value); }
        catch (EncoderFallbackException) { throw new ArgumentException("The local edit text is invalid."); }
    }

    internal static string DecodeUtf8(ReadOnlySpan<byte> bytes)
    {
        try { return StrictUtf8.GetString(bytes); }
        catch (DecoderFallbackException) { throw new LocalEditProtocolException(); }
    }

    internal static bool IsKnownTemplate(LocalEditTemplateProfileId value) =>
        value is LocalEditTemplateProfileId.Qwen35_2B_NoThinking or LocalEditTemplateProfileId.SyntheticFixture;

    private static bool IsLowerSha256(string value) => value.Length == 64 &&
        value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool IsValidLocalPath(string value)
    {
        if (!TryGetUtf8Length(value, out var bytes) || bytes is 0 or > LocalEditLimits.PathBytes || value.Contains('\0') ||
            value.Length < 4 || !char.IsAsciiLetter(value[0]) || value[1] != ':' || value[2] != '\\' ||
            value.StartsWith("\\\\", StringComparison.Ordinal) || value.Contains('/')) return false;
        var components = value[3..].Split('\\');
        if (components.Length == 0 || components.Any(component => string.IsNullOrEmpty(component))) return false;
        foreach (var component in components)
        {
            if (component is "." or ".." || component[^1] is '.' or ' ' ||
                component.Any(character => character < 32 || InvalidFileNameCharacters.Contains(character))) return false;
            var stem = component.Split('.')[0].TrimEnd(' ', '.');
            if (ReservedNames.Contains(stem)) return false;
        }
        return components[^1].Length > 0;
    }
}
