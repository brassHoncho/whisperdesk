using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class VocabularyEditorStateTests
{
    [Fact]
    public void NewProfileNamesTrimOncePreserveUnicodeAndRejectUnsafeBoundaries()
    {
        var existing = new[] { "general", "General", "team" };

        Assert.Equal("Project 🚀", VocabularyEditorState.ValidateNewProfileName("  Project 🚀  ", existing).Value);
        Assert.True(VocabularyEditorState.ValidateNewProfileName(new string('a', 256), existing).IsValid);
        Assert.False(VocabularyEditorState.ValidateNewProfileName(new string('a', 257), existing).IsValid);
        Assert.True(VocabularyEditorState.ValidateNewProfileName(string.Concat(Enumerable.Repeat("😀", 128)), existing).IsValid);
        Assert.False(VocabularyEditorState.ValidateNewProfileName("bad\ud800name", existing).IsValid);
        Assert.False(VocabularyEditorState.ValidateNewProfileName("bad\udc00name", existing).IsValid);
        Assert.False(VocabularyEditorState.ValidateNewProfileName("tab\tname", existing).IsValid);
        Assert.False(VocabularyEditorState.ValidateNewProfileName("line\u2028name", existing).IsValid);
        Assert.Equal("That profile already exists.", VocabularyEditorState.ValidateNewProfileName(" team ", existing).Error);
        Assert.True(VocabularyEditorState.ValidateNewProfileName("TEAM", existing).IsValid);
    }

    [Fact]
    public void CatalogAndRestorePreserveOrdinalHistoricalNamesAndRememberEmptyProfile()
    {
        var longHistorical = new string('h', 300);
        VocabularyEntry[] rows =
        [
            new(1, " General ", "one", "1"),
            new(2, "general", "two", "2"),
            new(3, longHistorical, "three", "3"),
            new(4, "General", "four", "4")
        ];

        var restoredHistorical = VocabularyEditorState.ResolveStartup(rows, longHistorical);
        Assert.Equal(longHistorical, restoredHistorical.Profile);
        Assert.False(restoredHistorical.UsedFallback);
        Assert.Equal(new[] { " General ", "General", "general", longHistorical }, restoredHistorical.Catalog);

        var rememberedEmpty = VocabularyEditorState.ResolveStartup(rows, "Empty 🚀");
        Assert.Equal("Empty 🚀", rememberedEmpty.Profile);
        Assert.Contains("Empty 🚀", rememberedEmpty.Catalog);

        var noSetting = VocabularyEditorState.ResolveStartup(rows, null);
        Assert.Equal("general", noSetting.Profile);
        Assert.False(noSetting.ShouldWritePreference);

        var malformed = VocabularyEditorState.ResolveStartup(rows, "bad\nprofile");
        Assert.Equal("general", malformed.Profile);
        Assert.True(malformed.UsedFallback);
        Assert.Equal("Saved vocabulary profile could not be used", malformed.Notice);
        Assert.False(malformed.ShouldWritePreference);
    }

    [Fact]
    public void EditSaveCapturesExactRowAndLaterDraftRevisionCannotBeCleared()
    {
        var state = new VocabularyEditorState("general", "general");
        VocabularyEntry[] rows = [new(41, "general", " old spoken ", " old replacement ")];

        var edit = state.BeginEdit(41, rows);
        Assert.NotNull(edit);
        Assert.Equal(" old spoken ", edit.Value.Spoken);
        Assert.Equal(" old replacement ", edit.Value.Replacement);
        Assert.True(state.TryBeginEntryWrite("  new spoken  ", "  new replacement  ", out var ticket, out _));
        Assert.Equal(41, ticket.EntryId);
        Assert.Equal("general", ticket.Profile);
        Assert.Equal("new spoken", ticket.Spoken);
        Assert.Equal("new replacement", ticket.Replacement);

        state.BeginNewEntry();
        var outcome = state.CompleteEntryWrite(ticket, committed: true, refreshed: true);

        Assert.True(outcome.Committed);
        Assert.True(outcome.OwnsOperation);
        Assert.False(outcome.CanPublishOutcome);
        Assert.False(outcome.ResetEditor);
        Assert.Equal(VocabularyWriteMessage.Saved, outcome.Message);
        Assert.Null(state.EditingEntryId);
    }

    [Fact]
    public void NewCancelAndProfileSwitchAdvanceEditorRevisionAndRejectCrossProfileRowEvents()
    {
        var state = new VocabularyEditorState("general", "general");
        VocabularyEntry[] rows = [new(1, "general", "one", "1"), new(2, "work", "two", "2")];
        var initial = state.EditorRevision;

        state.BeginNewEntry();
        var afterNew = state.EditorRevision;
        state.CancelEdit();
        var afterCancel = state.EditorRevision;
        Assert.True(state.TryBeginProfileSelection("work", out var profileTicket));

        Assert.True(afterNew > initial);
        Assert.True(afterCancel > afterNew);
        Assert.True(state.EditorRevision > afterCancel);
        Assert.Null(state.BeginEdit(1, rows));
        Assert.False(state.TryBeginDelete(1, rows, out _));
        Assert.Equal("work", profileTicket.Profile);
    }

    [Fact]
    public void PendingWriteRejectsDuplicateAndTransferMarksOnlyTheAlreadyAdmittedTicket()
    {
        var state = new VocabularyEditorState("general", "general");
        Assert.True(state.TryBeginEntryWrite("one", "1", out var first, out _));
        Assert.False(state.TryBeginEntryWrite("two", "2", out _, out _));

        var marked = state.FreezeForTransfer();

        Assert.Equal(first.OperationId, marked);
        Assert.True(state.CanStartStoreCall(first, terminal: false, dataBusy: true));
        state.ReleaseMutation(first);
        Assert.False(state.TryBeginEntryWrite("later", "3", out _, out _));
        state.UnfreezeAfterTransfer();
        Assert.True(state.TryBeginEntryWrite("later", "3", out var later, out _));
        Assert.False(state.CanStartStoreCall(later, terminal: true, dataBusy: false));
    }

    [Fact]
    public void CommittedRefreshFailureIsDistinctAndDoesNotReadmitTheSameSave()
    {
        var state = new VocabularyEditorState("general", "general");
        Assert.True(state.TryBeginEntryWrite("one", "1", out var ticket, out _));

        var outcome = state.CompleteEntryWrite(ticket, committed: true, refreshed: false);

        Assert.True(outcome.Committed);
        Assert.False(outcome.Refreshed);
        Assert.Equal(VocabularyWriteMessage.SavedListRefreshFailed, outcome.Message);
        Assert.False(state.TryBeginEntryWrite("one", "1", out _, out _));
    }

    [Fact]
    public void ProfileCompletionUsesSelectionRevisionSoStaleFailureCannotRollbackNewerChoice()
    {
        var state = new VocabularyEditorState("general", "general");
        Assert.True(state.TryBeginProfileSelection("first", out var first));
        state.ReleaseMutation(first);
        Assert.True(state.TryBeginProfileSelection("second", out var second));

        Assert.False(state.CompleteProfileFailure(first));
        Assert.Equal("second", state.CurrentProfile);
        Assert.True(state.CompleteProfileSuccess(second));
        Assert.Equal("second", state.RememberedProfile);
    }

    [Fact]
    public void StaleEntryCompletionWithSameEditorRevisionCannotClearCurrentDraft()
    {
        var state = new VocabularyEditorState("general", "general");
        Assert.True(state.TryBeginEntryWrite("first", "1", out var first, out _));
        state.ReleaseMutation(first);
        Assert.True(state.TryBeginEntryWrite("second", "2", out _, out _));

        var stale = state.CompleteEntryWrite(first, committed: true, refreshed: true);

        Assert.False(stale.OwnsOperation);
        Assert.False(stale.CanPublishOutcome);
        Assert.False(stale.ResetEditor);
        Assert.Equal(first.EditorRevision, state.EditorRevision);
    }

    [Fact]
    public void StaleDeleteCompletionCannotClearAReplacementDraft()
    {
        var state = new VocabularyEditorState("general", "general");
        VocabularyEntry[] rows = [new(9, "general", "old", "old")];
        Assert.NotNull(state.BeginEdit(9, rows));
        Assert.True(state.TryBeginDelete(9, rows, out var deletion));
        state.BeginNewEntry();

        var outcome = state.CompleteEntryWrite(deletion, committed: true, refreshed: true);

        Assert.True(outcome.OwnsOperation);
        Assert.False(outcome.CanPublishOutcome);
        Assert.False(outcome.ResetEditor);
        Assert.Null(state.EditingEntryId);
    }

    [Fact]
    public void LoadRevisionsAndSelectorSuppressionPreventStalePublicationAndWrites()
    {
        var state = new VocabularyEditorState("general", null);
        var oldLoad = state.BeginLoad();
        var newLoad = state.BeginLoad();

        Assert.False(state.CanPublishLoad(oldLoad));
        Assert.True(state.CanPublishLoad(newLoad));
        Assert.False(VocabularyEditorState.ShouldHandleProfileEvent(loading: false, suppressed: true, otherwiseAdmissible: true));
        Assert.False(VocabularyEditorState.ShouldHandleProfileEvent(loading: true, suppressed: false, otherwiseAdmissible: true));
        Assert.True(VocabularyEditorState.ShouldHandleProfileEvent(loading: false, suppressed: false, otherwiseAdmissible: true));
    }

    [Fact]
    public void UpdateConfirmationRequiresTheCapturedIdProfileAndSubmittedValues()
    {
        var state = new VocabularyEditorState("general", "general");
        VocabularyEntry[] original = [new(7, "general", "old", "old")];
        Assert.NotNull(state.BeginEdit(7, original));
        Assert.True(state.TryBeginEntryWrite("new spoken", "new replacement", out var ticket, out _));

        Assert.True(VocabularyEditorState.IsCommittedWriteVisible(ticket,
            [new(7, "general", "new spoken", "new replacement")]));
        Assert.False(VocabularyEditorState.IsCommittedWriteVisible(ticket, []));
        Assert.False(VocabularyEditorState.IsCommittedWriteVisible(ticket,
            [new(7, "other", "new spoken", "new replacement")]));
        Assert.False(VocabularyEditorState.IsCommittedWriteVisible(ticket,
            [new(7, "general", "external change", "new replacement")]));
    }
}
