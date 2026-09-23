using System.Collections.ObjectModel;
using System.Text.Json.Serialization;

namespace WhisperDesk.Core;

public enum ContextSentenceBoundary : byte { Unknown = 0, Start = 1, Continuation = 2 }
public enum ContextSeparatorBoundary : byte { Unknown = 0, Suppress = 1, Permit = 2 }
public enum InsertionCleanupCategory : byte
{
    Unknown = 0, Generic = 1, Email = 2, Chat = 3, Document = 4,
    Terminal = 5, Ide = 6, AiAssistant = 7
}
public enum ExactTextReason : byte
{
    None = 0, GlobalDisabled = 1, AppDisabled = 2, Terminal = 3,
    Ide = 4, MixedEditor = 5, ClassificationUnknown = 6
}

[Flags]
public enum InsertionPolicyEntryFlags : byte
{
    Disabled = 1,
    HasUserInstruction = 2,
}

/// <summary>Opaque, one-use authority returned by the insertion helper.</summary>
public sealed class PreparationEvidenceToken
{
    public PreparationEvidenceToken(Guid helperEpoch, Guid value)
    {
        if (helperEpoch == Guid.Empty) throw new ArgumentException("Helper epoch is required.", nameof(helperEpoch));
        if (value == Guid.Empty) throw new ArgumentException("Evidence token is required.", nameof(value));
        HelperEpoch = helperEpoch;
        Value = value;
    }

    [JsonIgnore]
    public Guid HelperEpoch { get; }
    [JsonIgnore]
    public Guid Value { get; }
    public override string ToString() => "PreparationEvidenceToken(redacted)";
}

/// <summary>Finite linguistic facts; it contains no source text.</summary>
public sealed class InsertionContextFacts
{
    public InsertionContextFacts(
        ContextSentenceBoundary sentence,
        ContextSeparatorBoundary leading,
        ContextSeparatorBoundary trailing)
    {
        if (!Enum.IsDefined(sentence)) throw new ArgumentOutOfRangeException(nameof(sentence));
        if (!Enum.IsDefined(leading)) throw new ArgumentOutOfRangeException(nameof(leading));
        if (!Enum.IsDefined(trailing)) throw new ArgumentOutOfRangeException(nameof(trailing));
        Sentence = sentence;
        Leading = leading;
        Trailing = trailing;
    }

    public ContextSentenceBoundary Sentence { get; }
    public ContextSeparatorBoundary Leading { get; }
    public ContextSeparatorBoundary Trailing { get; }
    public static InsertionContextFacts Unknown { get; } = new(
        ContextSentenceBoundary.Unknown,
        ContextSeparatorBoundary.Unknown,
        ContextSeparatorBoundary.Unknown);
    public bool HasUnknown => Sentence == ContextSentenceBoundary.Unknown ||
        Leading == ContextSeparatorBoundary.Unknown || Trailing == ContextSeparatorBoundary.Unknown;
    public override string ToString() =>
        $"InsertionContextFacts(sentence={Sentence}, leading={Leading}, trailing={Trailing})";
}

/// <summary>A copied managed selector entry. User instructions remain inert and never cross the helper boundary.</summary>
public sealed class InsertionPolicyEntry
{
    public const ushort MaximumSlot = 64;
    public const int MaximumProcessBasenameUnits = 128;

    public InsertionPolicyEntry(
        ushort slot,
        string processBasename,
        InsertionPolicyEntryFlags flags,
        string? userInstruction = null)
    {
        if (slot is 0 or > MaximumSlot) throw new ArgumentOutOfRangeException(nameof(slot));
        ArgumentNullException.ThrowIfNull(processBasename);
        ValidateProcessBasename(processBasename);
        var rawFlags = (byte)flags;
        if (rawFlags is < 1 or > 3) throw new ArgumentOutOfRangeException(nameof(flags));

        var hasInstruction = (flags & InsertionPolicyEntryFlags.HasUserInstruction) != 0;
        var copiedInstruction = userInstruction?.Trim() ?? string.Empty;
        if (hasInstruction && copiedInstruction.Length == 0)
            throw new ArgumentException("The instruction flag requires copied instruction text.", nameof(userInstruction));
        if (!hasInstruction && userInstruction is not null)
            throw new ArgumentException("Instruction text requires the instruction flag.", nameof(userInstruction));

        Slot = slot;
        ProcessBasename = processBasename;
        Flags = flags;
        UserInstruction = copiedInstruction;
    }

    [JsonIgnore]
    public ushort Slot { get; }
    [JsonIgnore]
    public string ProcessBasename { get; }
    public InsertionPolicyEntryFlags Flags { get; }
    [JsonIgnore]
    public string UserInstruction { get; }
    public bool Disabled => (Flags & InsertionPolicyEntryFlags.Disabled) != 0;
    public bool HasUserInstruction => (Flags & InsertionPolicyEntryFlags.HasUserInstruction) != 0;

    internal static void ValidateProcessBasename(string value)
    {
        if (value.Length is 0 or > MaximumProcessBasenameUnits)
            throw new ArgumentException("A revision-1 selector must contain 1..128 UTF-16 units.", nameof(value));
        foreach (var character in value)
        {
            if (character is < '!' or > '~' or '/' or '\\' || character is >= 'A' and <= 'Z')
                throw new ArgumentException("A revision-1 selector must be a normalized lowercase ASCII basename.", nameof(value));
        }
    }

    public override string ToString() =>
        $"InsertionPolicyEntry(slot-redacted, flags={Flags}, instruction-present={HasUserInstruction})";
}

/// <summary>Immutable settings copy pinned to one operation-local identity.</summary>
public sealed class InsertionPolicySnapshot
{
    public const ushort CurrentRulesRevision = 1;
    public const int MaximumEntries = 64;

    public InsertionPolicySnapshot(
        Guid snapshotId,
        ushort rulesRevision,
        bool enabled,
        IEnumerable<InsertionPolicyEntry>? entries,
        bool smartSpacingEnabled = true)
    {
        if (snapshotId == Guid.Empty) throw new ArgumentException("Snapshot ID is required.", nameof(snapshotId));
        if (rulesRevision != CurrentRulesRevision) throw new ArgumentOutOfRangeException(nameof(rulesRevision));
        var copy = (entries ?? Array.Empty<InsertionPolicyEntry>()).ToArray();
        if (copy.Length > MaximumEntries) throw new ArgumentException("At most 64 selectors are supported.", nameof(entries));

        string? previous = null;
        for (var index = 0; index < copy.Length; index++)
        {
            var entry = copy[index] ?? throw new ArgumentException("Selector entries cannot be null.", nameof(entries));
            if (entry.Slot != index + 1)
                throw new ArgumentException("Selector slots must be unique and sequential.", nameof(entries));
            if (previous is not null && string.CompareOrdinal(previous, entry.ProcessBasename) >= 0)
                throw new ArgumentException("Selectors must be unique and ordinally sorted.", nameof(entries));
            previous = entry.ProcessBasename;
        }

        SnapshotId = snapshotId;
        RulesRevision = rulesRevision;
        Enabled = enabled;
        SmartSpacingEnabled = smartSpacingEnabled;
        Entries = new ReadOnlyCollection<InsertionPolicyEntry>(copy);
    }

    [JsonIgnore]
    public Guid SnapshotId { get; }
    public ushort RulesRevision { get; }
    public bool Enabled { get; }
    [JsonIgnore]
    public bool SmartSpacingEnabled { get; }
    [JsonIgnore]
    public IReadOnlyList<InsertionPolicyEntry> Entries { get; }

    public static InsertionPolicySnapshot CreateForOperation(CleanupSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var keys = new HashSet<string>(settings.DisabledApps, StringComparer.OrdinalIgnoreCase);
        keys.UnionWith(settings.PerAppInstructions.Keys);
        if (keys.Count > MaximumEntries)
            throw new ArgumentException("At most 64 selectors are supported.", nameof(settings));

        var ordered = keys.Order(StringComparer.Ordinal).ToArray();
        var entries = new InsertionPolicyEntry[ordered.Length];
        for (var index = 0; index < ordered.Length; index++)
        {
            var process = ordered[index];
            var disabled = settings.DisabledApps.Contains(process);
            var hasInstruction = settings.PerAppInstructions.TryGetValue(process, out var instruction);
            var flags = (disabled ? InsertionPolicyEntryFlags.Disabled : 0) |
                (hasInstruction ? InsertionPolicyEntryFlags.HasUserInstruction : 0);
            entries[index] = new InsertionPolicyEntry(
                checked((ushort)(index + 1)), process, flags, hasInstruction ? instruction : null);
        }

        return new InsertionPolicySnapshot(Guid.NewGuid(), CurrentRulesRevision, settings.Enabled, entries,
            settings.SmartSpacingEnabled);
    }

    /// <summary>Checks a helper selection against this exact pinned slot map without exposing the map.</summary>
    public void ValidateSelection(InsertionPolicySelection selection)
    {
        ArgumentNullException.ThrowIfNull(selection);
        if (selection.SnapshotId != SnapshotId) throw new ArgumentException("Selection snapshot does not match.", nameof(selection));
        if (selection.RulesRevision != RulesRevision) throw new ArgumentException("Selection rules revision does not match.", nameof(selection));
        var matched = selection.MatchedSlot == 0 ? null :
            Entries.FirstOrDefault(entry => entry.Slot == selection.MatchedSlot)
            ?? throw new ArgumentException("Selection slot does not exist.", nameof(selection));

        if (!Enabled)
        {
            if (selection.ExactText != ExactTextReason.GlobalDisabled || selection.MatchedSlot != 0)
                throw new ArgumentException("A disabled snapshot requires the global-disabled selection.", nameof(selection));
            return;
        }
        if (selection.ExactText == ExactTextReason.GlobalDisabled)
            throw new ArgumentException("An enabled snapshot cannot yield global-disabled.", nameof(selection));
        if (matched?.Disabled == true && selection.ExactText != ExactTextReason.AppDisabled)
            throw new ArgumentException("A disabled matched selector requires app-disabled.", nameof(selection));
        if (selection.ExactText == ExactTextReason.AppDisabled && matched?.Disabled != true)
            throw new ArgumentException("App-disabled requires a matched disabled selector.", nameof(selection));
    }

    public override string ToString() =>
        $"InsertionPolicySnapshot(id-redacted, rules-revision={RulesRevision}, enabled={Enabled}, entry-count={Entries.Count})";
}

/// <summary>Finite helper-selected policy bound to one snapshot.</summary>
public sealed class InsertionPolicySelection
{
    public InsertionPolicySelection(
        Guid snapshotId,
        ushort rulesRevision,
        ushort matchedSlot,
        InsertionCleanupCategory category,
        CleanupMode mode,
        ExactTextReason exactText)
    {
        if (snapshotId == Guid.Empty) throw new ArgumentException("Snapshot ID is required.", nameof(snapshotId));
        if (rulesRevision != InsertionPolicySnapshot.CurrentRulesRevision) throw new ArgumentOutOfRangeException(nameof(rulesRevision));
        if (matchedSlot > InsertionPolicyEntry.MaximumSlot) throw new ArgumentOutOfRangeException(nameof(matchedSlot));
        if (!Enum.IsDefined(category)) throw new ArgumentOutOfRangeException(nameof(category));
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        if (!Enum.IsDefined(exactText)) throw new ArgumentOutOfRangeException(nameof(exactText));
        ValidateConsistency(matchedSlot, category, mode, exactText);

        SnapshotId = snapshotId;
        RulesRevision = rulesRevision;
        MatchedSlot = matchedSlot;
        Category = category;
        Mode = mode;
        ExactText = exactText;
    }

    [JsonIgnore]
    public Guid SnapshotId { get; }
    public ushort RulesRevision { get; }
    [JsonIgnore]
    public ushort MatchedSlot { get; }
    public InsertionCleanupCategory Category { get; }
    public CleanupMode Mode { get; }
    public ExactTextReason ExactText { get; }

    private static void ValidateConsistency(
        ushort matchedSlot,
        InsertionCleanupCategory category,
        CleanupMode mode,
        ExactTextReason exactText)
    {
        var valid = exactText switch
        {
            ExactTextReason.None => category is not InsertionCleanupCategory.Unknown and not InsertionCleanupCategory.Terminal and not InsertionCleanupCategory.Ide &&
                mode == (category == InsertionCleanupCategory.AiAssistant ? CleanupMode.PromptWriting : CleanupMode.Dictation),
            ExactTextReason.GlobalDisabled => matchedSlot == 0 &&
                category == InsertionCleanupCategory.Unknown && mode == CleanupMode.Dictation,
            ExactTextReason.AppDisabled => matchedSlot != 0 &&
                category == InsertionCleanupCategory.Unknown && mode == CleanupMode.Dictation,
            ExactTextReason.ClassificationUnknown =>
                category == InsertionCleanupCategory.Unknown && mode == CleanupMode.Dictation,
            ExactTextReason.Terminal => category == InsertionCleanupCategory.Terminal && mode == CleanupMode.Dictation,
            ExactTextReason.Ide => category == InsertionCleanupCategory.Ide && mode == CleanupMode.Dictation,
            ExactTextReason.MixedEditor => category == InsertionCleanupCategory.AiAssistant && mode == CleanupMode.PromptWriting,
            _ => false,
        };
        if (!valid) throw new ArgumentException("Policy fields are inconsistent.");
    }

    public override string ToString() =>
        $"InsertionPolicySelection(snapshot-redacted, slot-redacted, category={Category}, mode={Mode}, exact-text={ExactText})";
}

public abstract class ContextReply
{
    private protected ContextReply(InsertionReplyIdentity identity) =>
        Identity = identity ?? throw new ArgumentNullException(nameof(identity));
    [JsonIgnore]
    public InsertionReplyIdentity Identity { get; }
}

public sealed class ContextReady : ContextReply
{
    public ContextReady(
        InsertionReplyIdentity identity,
        PreparationEvidenceToken evidence,
        InsertionContextFacts facts,
        InsertionPolicySelection policy) : base(identity)
    {
        Evidence = evidence ?? throw new ArgumentNullException(nameof(evidence));
        Facts = facts ?? throw new ArgumentNullException(nameof(facts));
        Policy = policy ?? throw new ArgumentNullException(nameof(policy));
        if (Evidence.HelperEpoch != identity.HelperEpoch)
            throw new ArgumentException("Evidence epoch does not match the reply identity.", nameof(evidence));
        if (Policy.ExactText != ExactTextReason.None &&
            (Facts.Sentence != ContextSentenceBoundary.Unknown ||
             Facts.Leading != ContextSeparatorBoundary.Unknown ||
             Facts.Trailing != ContextSeparatorBoundary.Unknown))
            throw new ArgumentException("Exact-text selections require all three facts to be Unknown.", nameof(facts));
    }

    [JsonIgnore]
    public PreparationEvidenceToken Evidence { get; }
    public InsertionContextFacts Facts { get; }
    public InsertionPolicySelection Policy { get; }
    public override string ToString() => $"ContextReady(facts={Facts}, policy={Policy})";
}

public sealed class ContextRefused : ContextReply
{
    public ContextRefused(InsertionReplyIdentity identity, InsertionRefusalReason reason) : base(identity)
    {
        if (!Enum.IsDefined(reason)) throw new ArgumentOutOfRangeException(nameof(reason));
        Reason = reason;
    }

    public InsertionRefusalReason Reason { get; }
    public override string ToString() => $"ContextRefused(reason={Reason})";
}
