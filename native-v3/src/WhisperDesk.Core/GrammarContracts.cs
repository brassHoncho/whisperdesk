using System.Collections.ObjectModel;

namespace WhisperDesk.Core;

public enum GrammarLevel { Medium = 0, High = 1 }
public enum GrammarOutcome { Applied = 0, Unchanged = 1, Bypassed = 2, FailedOpen = 3, Cancelled = 4 }
public enum GrammarReason
{
    None = 0, Disabled = 1, Excluded = 2, NonEnglish = 3, Empty = 4,
    SettingsInvalid = 5, RuntimeUnavailable = 6, RuntimeBusy = 7,
    DictionaryNotReady = 8, BudgetExpired = 9, ProcessExited = 10,
    ProtocolInvalid = 11, InvalidEdit = 12, ResourceLimit = 13, EngineError = 14,
}

public sealed class GrammarValidationException : ArgumentException
{
    public GrammarValidationException(string message) : base(message) { }
}

public sealed class GrammarSnapshot
{
    public GrammarSnapshot(Guid snapshotId, string configurationRevision, string dictionaryRevision,
        bool enabled, GrammarLevel level, IEnumerable<string> dictionaryWords, string? language,
        bool settingsValid)
    {
        if (snapshotId == Guid.Empty) throw new GrammarValidationException("Snapshot identity is required.");
        if (string.IsNullOrWhiteSpace(configurationRevision) || string.IsNullOrWhiteSpace(dictionaryRevision))
            throw new GrammarValidationException("Opaque revisions are required.");
        if (!Enum.IsDefined(level)) throw new GrammarValidationException("Grammar level is invalid.");
        ArgumentNullException.ThrowIfNull(dictionaryWords);
        var words = dictionaryWords.ToArray();
        if (words.Any(static word => string.IsNullOrEmpty(word)))
            throw new GrammarValidationException("Dictionary words must be nonempty.");
        SnapshotId = snapshotId;
        ConfigurationRevision = configurationRevision;
        DictionaryRevision = dictionaryRevision;
        Enabled = enabled;
        Level = level;
        DictionaryWords = new ReadOnlyCollection<string>(words);
        Language = language;
        SettingsValid = settingsValid;
    }

    public Guid SnapshotId { get; }
    public string ConfigurationRevision { get; }
    public string DictionaryRevision { get; }
    public bool Enabled { get; }
    public GrammarLevel Level { get; }
    public IReadOnlyList<string> DictionaryWords { get; }
    public string? Language { get; }
    public bool SettingsValid { get; }

    public GrammarSnapshot CopyForOperation(Guid snapshotId)
    {
        if (snapshotId == Guid.Empty) throw new GrammarValidationException("Snapshot identity is required.");
        return new GrammarSnapshot(snapshotId, ConfigurationRevision, DictionaryRevision, Enabled,
            Level, DictionaryWords, Language, SettingsValid);
    }

    public override string ToString() =>
        $"GrammarSnapshot(id-redacted, enabled={Enabled}, level={Level}, settings-valid={SettingsValid}, word-count={DictionaryWords.Count}, language-present={Language is not null})";
}

public sealed class GrammarRequest
{
    public GrammarRequest(Guid operationId, long generation, Guid recordingId, Guid snapshotId,
        string originalText, GrammarSnapshot snapshot, InsertionPolicySelection policy,
        long grammarDeadlineTimestamp)
    {
        if (operationId == Guid.Empty || recordingId == Guid.Empty || snapshotId == Guid.Empty)
            throw new GrammarValidationException("Request identities are required.");
        if (generation <= 0 || grammarDeadlineTimestamp <= 0)
            throw new GrammarValidationException("Request sequence and deadline are required.");
        ArgumentNullException.ThrowIfNull(originalText);
        Snapshot = snapshot ?? throw new ArgumentNullException(nameof(snapshot));
        Policy = policy ?? throw new ArgumentNullException(nameof(policy));
        if (snapshot.SnapshotId != snapshotId || policy.SnapshotId != snapshotId)
            throw new GrammarValidationException("Request snapshot binding is invalid.");
        OperationId = operationId;
        Generation = generation;
        RecordingId = recordingId;
        SnapshotId = snapshotId;
        OriginalText = originalText;
        GrammarDeadlineTimestamp = grammarDeadlineTimestamp;
    }

    public Guid OperationId { get; }
    public long Generation { get; }
    public Guid RecordingId { get; }
    public Guid SnapshotId { get; }
    public string OriginalText { get; }
    public GrammarSnapshot Snapshot { get; }
    public InsertionPolicySelection Policy { get; }
    public long GrammarDeadlineTimestamp { get; }

    public void ValidateResult(GrammarResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.OperationId != OperationId || result.Generation != Generation ||
            result.RecordingId != RecordingId || result.SnapshotId != SnapshotId)
            throw new GrammarValidationException("Grammar result identity does not match the request.");
        if (result.Outcome == GrammarOutcome.Applied)
        {
            if (result.CandidateText is null || string.Equals(result.CandidateText, OriginalText, StringComparison.Ordinal))
                throw new GrammarValidationException("Applied results require a changed candidate.");
        }
        else if (result.Outcome == GrammarOutcome.Cancelled)
        {
            if (result.CandidateText is not null) throw new GrammarValidationException("Cancelled results cannot carry text.");
        }
        else if (!ReferenceEquals(result.CandidateText, OriginalText) &&
                 !string.Equals(result.CandidateText, OriginalText, StringComparison.Ordinal))
            throw new GrammarValidationException("Non-applied results must preserve original text.");
    }

    public override string ToString() =>
        $"GrammarRequest(operation-redacted, generation={Generation}, recording-redacted, snapshot-redacted, text-length={OriginalText.Length}, deadline-redacted)";
}

public sealed class GrammarResult
{
    public GrammarResult(Guid operationId, long generation, Guid recordingId, Guid snapshotId,
        GrammarOutcome outcome, GrammarReason reason, string? candidateText, long completedTimestamp)
    {
        if (operationId == Guid.Empty || recordingId == Guid.Empty || snapshotId == Guid.Empty)
            throw new GrammarValidationException("Result identities are required.");
        if (generation <= 0 || completedTimestamp < 0 || !Enum.IsDefined(outcome) || !Enum.IsDefined(reason))
            throw new GrammarValidationException("Grammar result metadata is invalid.");
        if (outcome == GrammarOutcome.Cancelled && candidateText is not null)
            throw new GrammarValidationException("Cancelled results cannot carry text.");
        OperationId = operationId; Generation = generation; RecordingId = recordingId;
        SnapshotId = snapshotId; Outcome = outcome; Reason = reason;
        CandidateText = candidateText; CompletedTimestamp = completedTimestamp;
    }

    public Guid OperationId { get; }
    public long Generation { get; }
    public Guid RecordingId { get; }
    public Guid SnapshotId { get; }
    public GrammarOutcome Outcome { get; }
    public GrammarReason Reason { get; }
    public string? CandidateText { get; }
    public long CompletedTimestamp { get; }

    public static GrammarResult Unchanged(GrammarRequest request, long completedTimestamp,
        GrammarOutcome outcome = GrammarOutcome.Unchanged, GrammarReason reason = GrammarReason.None) =>
        new(request.OperationId, request.Generation, request.RecordingId, request.SnapshotId,
            outcome, reason, request.OriginalText, completedTimestamp);

    public static GrammarResult Cancelled(GrammarRequest request, long completedTimestamp) =>
        new(request.OperationId, request.Generation, request.RecordingId, request.SnapshotId,
            GrammarOutcome.Cancelled, GrammarReason.None, null, completedTimestamp);

    public override string ToString() =>
        $"GrammarResult(operation-redacted, generation={Generation}, recording-redacted, snapshot-redacted, outcome={Outcome}, reason={Reason}, text-length={CandidateText?.Length ?? 0}, completed-redacted)";
}

public interface ILocalGrammarPolisher
{
    Task<GrammarResult> PolishAsync(GrammarRequest request, CancellationToken cancellationToken);
}

public static class GrammarPolicy
{
    public static GrammarReason? GetBypassReason(GrammarSnapshot snapshot,
        InsertionPolicySelection selection, string text)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(text);
        if (snapshot.SnapshotId != selection.SnapshotId)
            throw new GrammarValidationException("Policy and grammar snapshots do not match.");
        if (!snapshot.SettingsValid) return GrammarReason.SettingsInvalid;
        if (!snapshot.Enabled) return GrammarReason.Disabled;
        if (selection.ExactText != ExactTextReason.None || selection.Category is
            InsertionCleanupCategory.Terminal or InsertionCleanupCategory.Ide or
            InsertionCleanupCategory.AiAssistant or InsertionCleanupCategory.Unknown)
            return GrammarReason.Excluded;
        var language = snapshot.Language;
        if (language is not null && (language.Length == 0 ||
            language.Equals("auto", StringComparison.OrdinalIgnoreCase) ||
            !language.StartsWith("en", StringComparison.OrdinalIgnoreCase)))
            return GrammarReason.NonEnglish;
        if (IsPythonWhitespaceOnly(text)) return GrammarReason.Empty;
        return null;
    }

    public static bool ShouldApplyRule(GrammarLevel level, string ruleCode)
    {
        if (!Enum.IsDefined(level) || string.IsNullOrEmpty(ruleCode))
            throw new GrammarValidationException("A valid grammar level and rule code are required.");
        return level == GrammarLevel.High || !string.Equals(ruleCode, "SpellCheck", StringComparison.Ordinal);
    }

    private static bool IsPythonWhitespaceOnly(string value)
    {
        if (value.Length == 0) return true;
        foreach (var character in value)
        {
            if (character is not ('\u0009' or '\u000A' or '\u000B' or '\u000C' or '\u000D' or
                '\u001C' or '\u001D' or '\u001E' or '\u001F' or '\u0020' or '\u0085' or '\u00A0' or
                '\u1680' or '\u2000' or '\u2001' or '\u2002' or '\u2003' or '\u2004' or '\u2005' or
                '\u2006' or '\u2007' or '\u2008' or '\u2009' or '\u200A' or '\u2028' or '\u2029' or
                '\u202F' or '\u205F' or '\u3000')) return false;
        }
        return true;
    }
}
