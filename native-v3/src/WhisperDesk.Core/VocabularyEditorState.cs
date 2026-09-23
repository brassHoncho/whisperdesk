using System.Text;

namespace WhisperDesk.Core;

public enum VocabularyMutationKind
{
    Add,
    Update,
    Delete,
    SelectProfile
}

public enum VocabularyWriteMessage
{
    Saved,
    Deleted,
    ProfileSaved,
    SavedListRefreshFailed,
    DeletedListRefreshFailed,
    CommitFailed
}

public readonly record struct VocabularyNameValidation(bool IsValid, string? Value, string? Error);

public readonly record struct VocabularyStartupResolution(
    string Profile,
    string? RememberedProfile,
    IReadOnlyList<string> Catalog,
    bool UsedFallback,
    string? Notice,
    bool ShouldWritePreference);

public readonly record struct VocabularyEditDraft(long Id, string Profile, string Spoken, string Replacement, long EditorRevision);

public sealed record VocabularyMutationTicket(
    Guid OperationId,
    VocabularyMutationKind Kind,
    long EditorRevision,
    long SelectionRevision,
    long? EntryId,
    string Profile,
    string? PreviousProfile,
    string Spoken,
    string Replacement);

public readonly record struct VocabularyWriteOutcome(
    bool OwnsOperation,
    bool CanPublishOutcome,
    bool Committed,
    bool Refreshed,
    bool ResetEditor,
    VocabularyWriteMessage Message);

public sealed class VocabularyEditorState
{
    public const string ActiveProfileSettingKey = "active_vocabulary_profile";
    private Guid? _pendingOperation;
    private Guid? _transferDrainOperation;
    private string? _editingProfile;
    private long _loadRevision;

    public VocabularyEditorState(string currentProfile, string? rememberedProfile)
    {
        ArgumentNullException.ThrowIfNull(currentProfile);
        CurrentProfile = currentProfile;
        RememberedProfile = rememberedProfile;
    }

    public string CurrentProfile { get; private set; }
    public string? RememberedProfile { get; private set; }
    public long? EditingEntryId { get; private set; }
    public long EditorRevision { get; private set; }
    public long SelectionRevision { get; private set; }
    public bool IsMutationPending => _pendingOperation is not null;
    public bool IsFrozenForTransfer { get; private set; }

    /// <summary>Compares raw visible editor text without trimming away draft evidence.</summary>
    public static bool IsVisibleDraftConflict(VocabularyEditDraft? original, string? spoken, string? replacement)
    {
        var currentSpoken = spoken ?? "";
        var currentReplacement = replacement ?? "";
        return original is { } row
            ? !string.Equals(row.Spoken, currentSpoken, StringComparison.Ordinal) ||
              !string.Equals(row.Replacement, currentReplacement, StringComparison.Ordinal)
            : currentSpoken.Length != 0 || currentReplacement.Length != 0;
    }

    internal void ApplyStartup(VocabularyStartupResolution resolution)
    {
        CurrentProfile = resolution.Profile;
        RememberedProfile = resolution.RememberedProfile;
    }

    /// <summary>Adopts an authoritative post-import snapshot without erasing an unrelated editor draft.</summary>
    public void ApplyCommittedSnapshot(VocabularyStartupResolution resolution)
    {
        ApplyStartup(resolution);
        _loadRevision++;
    }

    public static VocabularyNameValidation ValidateNewProfileName(string? proposed, IEnumerable<string> existingProfiles)
    {
        ArgumentNullException.ThrowIfNull(existingProfiles);
        var value = proposed?.Trim() ?? "";
        var error = ValidateBoundedProfile(value);
        if (error is not null) return new(false, null, error);
        if (existingProfiles.Contains(value, StringComparer.Ordinal))
            return new(false, null, "That profile already exists.");
        return new(true, value, null);
    }

    public static VocabularyStartupResolution ResolveStartup(IEnumerable<VocabularyEntry> entries, string? savedProfile)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var rows = entries.ToArray();
        string profile;
        string? remembered;
        var fallback = false;
        string? notice = null;
        if (savedProfile is null)
        {
            profile = "general";
            remembered = null;
        }
        else if (rows.Any(row => string.Equals(row.Profile, savedProfile, StringComparison.Ordinal)) || ValidateBoundedProfile(savedProfile) is null)
        {
            profile = savedProfile;
            remembered = savedProfile;
        }
        else
        {
            profile = "general";
            remembered = null;
            fallback = true;
            notice = "Saved vocabulary profile could not be used";
        }

        return new(profile, remembered, BuildCatalog(rows, profile, remembered), fallback, notice, ShouldWritePreference: false);
    }

    public static IReadOnlyList<string> BuildCatalog(IEnumerable<VocabularyEntry> entries, string currentProfile, string? rememberedProfile)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(currentProfile);
        var names = new HashSet<string>(StringComparer.Ordinal) { "general", currentProfile };
        if (rememberedProfile is not null) names.Add(rememberedProfile);
        foreach (var entry in entries) names.Add(entry.Profile);
        return names.OrderBy(static value => value, StringComparer.Ordinal).ToArray();
    }

    public VocabularyEditDraft? BeginEdit(long id, IReadOnlyList<VocabularyEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (IsMutationPending || IsFrozenForTransfer) return null;
        var row = entries.FirstOrDefault(item => item.Id == id);
        if (row is null || !string.Equals(row.Profile, CurrentProfile, StringComparison.Ordinal)) return null;
        EditorRevision++;
        EditingEntryId = row.Id;
        _editingProfile = row.Profile;
        return new(row.Id, row.Profile, row.Spoken, row.Replacement, EditorRevision);
    }

    public void BeginNewEntry()
    {
        EditorRevision++;
        EditingEntryId = null;
        _editingProfile = null;
    }

    public void CancelEdit() => BeginNewEntry();

    public bool TryBeginEntryWrite(string? spoken, string? replacement, out VocabularyMutationTicket ticket, out string? error)
    {
        ticket = null!;
        error = null;
        if (!CanReserveMutation()) return false;
        var submittedSpoken = spoken?.Trim() ?? "";
        var submittedReplacement = replacement?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(submittedSpoken) || string.IsNullOrWhiteSpace(submittedReplacement))
        {
            error = "Both vocabulary fields are required.";
            return false;
        }

        ticket = NewTicket(
            EditingEntryId is null ? VocabularyMutationKind.Add : VocabularyMutationKind.Update,
            EditingEntryId,
            _editingProfile ?? CurrentProfile,
            previousProfile: null,
            submittedSpoken,
            submittedReplacement);
        _pendingOperation = ticket.OperationId;
        return true;
    }

    public bool TryBeginDelete(long id, IReadOnlyList<VocabularyEntry> entries, out VocabularyMutationTicket ticket)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ticket = null!;
        if (!CanReserveMutation()) return false;
        var row = entries.FirstOrDefault(item => item.Id == id);
        if (row is null || !string.Equals(row.Profile, CurrentProfile, StringComparison.Ordinal)) return false;
        ticket = NewTicket(VocabularyMutationKind.Delete, row.Id, row.Profile, previousProfile: null, row.Spoken, row.Replacement);
        _pendingOperation = ticket.OperationId;
        return true;
    }

    public bool TryBeginProfileSelection(string profile, out VocabularyMutationTicket ticket)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ticket = null!;
        if (!CanReserveMutation() || string.Equals(profile, CurrentProfile, StringComparison.Ordinal)) return false;
        var previous = CurrentProfile;
        SelectionRevision++;
        CurrentProfile = profile;
        BeginNewEntry();
        ticket = NewTicket(VocabularyMutationKind.SelectProfile, null, profile, previous, "", "");
        _pendingOperation = ticket.OperationId;
        return true;
    }

    public Guid? FreezeForTransfer()
    {
        IsFrozenForTransfer = true;
        _transferDrainOperation = _pendingOperation;
        return _transferDrainOperation;
    }

    public void UnfreezeAfterTransfer()
    {
        IsFrozenForTransfer = false;
        _transferDrainOperation = null;
    }

    public bool CanStartStoreCall(VocabularyMutationTicket ticket, bool terminal, bool dataBusy) =>
        !terminal && _pendingOperation == ticket.OperationId && (!dataBusy || _transferDrainOperation == ticket.OperationId);

    public VocabularyWriteOutcome CompleteEntryWrite(VocabularyMutationTicket ticket, bool committed, bool refreshed)
    {
        var ownsOperation = _pendingOperation == ticket.OperationId;
        var canPublishOutcome = ownsOperation && EditorRevision == ticket.EditorRevision;
        var reset = false;
        if (canPublishOutcome && committed)
        {
            if (ticket.Kind is VocabularyMutationKind.Add or VocabularyMutationKind.Update ||
                ticket.Kind == VocabularyMutationKind.Delete && EditingEntryId == ticket.EntryId)
            {
                BeginNewEntry();
                reset = true;
            }
        }

        var message = !committed ? VocabularyWriteMessage.CommitFailed
            : ticket.Kind == VocabularyMutationKind.Delete
                ? refreshed ? VocabularyWriteMessage.Deleted : VocabularyWriteMessage.DeletedListRefreshFailed
                : refreshed ? VocabularyWriteMessage.Saved : VocabularyWriteMessage.SavedListRefreshFailed;
        return new(ownsOperation, canPublishOutcome, committed, refreshed, reset, message);
    }

    public bool CompleteProfileSuccess(VocabularyMutationTicket ticket)
    {
        if (_pendingOperation != ticket.OperationId || ticket.Kind != VocabularyMutationKind.SelectProfile || ticket.SelectionRevision != SelectionRevision ||
            !string.Equals(CurrentProfile, ticket.Profile, StringComparison.Ordinal)) return false;
        RememberedProfile = ticket.Profile;
        return true;
    }

    public bool CompleteProfileFailure(VocabularyMutationTicket ticket)
    {
        if (_pendingOperation != ticket.OperationId || ticket.Kind != VocabularyMutationKind.SelectProfile || ticket.SelectionRevision != SelectionRevision ||
            !string.Equals(CurrentProfile, ticket.Profile, StringComparison.Ordinal)) return false;
        CurrentProfile = ticket.PreviousProfile ?? "general";
        BeginNewEntry();
        return true;
    }

    public void ReleaseMutation(VocabularyMutationTicket ticket)
    {
        if (_pendingOperation == ticket.OperationId) _pendingOperation = null;
    }

    public long BeginLoad() => ++_loadRevision;
    public bool CanPublishLoad(long revision) => revision == _loadRevision;

    public static bool ShouldHandleProfileEvent(bool loading, bool suppressed, bool otherwiseAdmissible) =>
        !loading && !suppressed && otherwiseAdmissible;

    public static bool IsCommittedWriteVisible(VocabularyMutationTicket ticket, IReadOnlyList<VocabularyEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        ArgumentNullException.ThrowIfNull(entries);
        if (ticket.Kind != VocabularyMutationKind.Update) return true;
        return ticket.EntryId is long id && entries.Any(item =>
            item.Id == id &&
            string.Equals(item.Profile, ticket.Profile, StringComparison.Ordinal) &&
            string.Equals(item.Spoken, ticket.Spoken, StringComparison.Ordinal) &&
            string.Equals(item.Replacement, ticket.Replacement, StringComparison.Ordinal));
    }

    private bool CanReserveMutation() => _pendingOperation is null && !IsFrozenForTransfer;

    private VocabularyMutationTicket NewTicket(
        VocabularyMutationKind kind,
        long? entryId,
        string profile,
        string? previousProfile,
        string spoken,
        string replacement) =>
        new(Guid.NewGuid(), kind, EditorRevision, SelectionRevision, entryId, profile, previousProfile, spoken, replacement);

    public static string? ValidateBoundedProfile(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "Enter a profile name.";
        if (value.Length > 256) return "Profile names can use at most 256 UTF-16 code units.";
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            if (char.IsHighSurrogate(character))
            {
                if (index + 1 >= value.Length || !char.IsLowSurrogate(value[index + 1])) return "The profile name contains invalid text.";
                index++;
                continue;
            }
            if (char.IsLowSurrogate(character)) return "The profile name contains invalid text.";
            if (character <= '\u001f' || character is >= '\u007f' and <= '\u009f' || character is '\u2028' or '\u2029')
                return "Profile names cannot contain control or line-separator characters.";
        }
        if (Encoding.UTF8.GetByteCount(value) > 1_024) return "The profile name is too large to save.";
        return null;
    }
}
