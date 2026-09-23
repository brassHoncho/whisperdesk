using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WhisperDesk.Core;

namespace WhisperDesk_App;

public sealed partial class MainPage
{
    private VocabularyEditorState _vocabularyEditor = new("general", null);
    private readonly VocabularyWriteCoordinator _vocabularyWrites;
    private bool _suppressVocabularyProfileEvents;
    private bool _vocabularyProfileConfigurationEnabled;

    private VocabularyWriteCoordinator VocabularyWrites => _vocabularyWrites;

    private async Task InitializeVocabularyAsync()
    {
        var startup = await VocabularyWrites.InitializeStartupAsync(
            () => _store.ListVocabularyAsync(),
            () => _store.GetSettingAsync(VocabularyEditorState.ActiveProfileSettingKey));
        if (startup is not { } initialized) return;
        _appSession.RecordingState.PublishVocabulary(initialized.Resolution.Profile, initialized.Entries);
        RepopulateVocabularyProfiles();
        RefreshVocabularyView();
        ResetVocabularyEditorVisuals();
        if (initialized.Resolution.Notice is not null) VocabularyStatusText.Text = initialized.Resolution.Notice;
    }

    private async Task LoadVocabularyAsync()
    {
        if (_terminal) return;
        var revision = _vocabularyEditor.BeginLoad();
        await _uiDataGate.WaitAsync();
        try
        {
            var entries = await _store.ListVocabularyAsync();
            if (!_terminal) PublishVocabularyRows(entries, revision);
        }
        finally { _uiDataGate.Release(); }
    }

    private void PublishVocabularyRows(IReadOnlyList<VocabularyEntry> entries, long revision)
    {
        if (!_vocabularyEditor.CanPublishLoad(revision)) return;
        _appSession.RecordingState.PublishVocabulary(_profile, entries);
        _ = ObserveGrammarVocabularyAsync(_vocabulary);
        RepopulateVocabularyProfiles();
        RefreshVocabularyView();
    }

    private void RepopulateVocabularyProfiles()
    {
        if (_terminal) return;
        var catalog = VocabularyEditorState.BuildCatalog(_vocabulary, _vocabularyEditor.CurrentProfile, _vocabularyEditor.RememberedProfile);
        _suppressVocabularyProfileEvents = true;
        try
        {
            ProfileBox.ItemsSource = catalog;
            VocabularyProfileBox.ItemsSource = catalog;
            ProfileBox.SelectedItem = _vocabularyEditor.CurrentProfile;
            VocabularyProfileBox.SelectedItem = _vocabularyEditor.CurrentProfile;
        }
        finally { _suppressVocabularyProfileEvents = false; }
    }

    private void RefreshVocabularyView()
    {
        if (_terminal) return;
        VocabularyList.ItemsSource = _vocabulary
            .Where(item => string.Equals(item.Profile, _profile, StringComparison.Ordinal))
            .Select(item => new VocabularyView(item.Id, $"{item.Spoken}  →  {item.Replacement}"))
            .ToArray();
    }

    private void ResetVocabularyEditorVisuals()
    {
        SpokenBox.Text = "";
        ReplacementBox.Text = "";
        VocabularyEditorModeText.Text = "Add entry";
        SaveVocabularyButton.Content = "Add entry";
        CancelVocabularyEditButton.Visibility = Visibility.Collapsed;
    }

    private void ApplyAuthoritativeProfile(bool clearEditor)
    {
        _appSession.RecordingState.PublishVocabulary(_vocabularyEditor.CurrentProfile, _vocabulary);
        if (clearEditor) ResetVocabularyEditorVisuals();
        RepopulateVocabularyProfiles();
        RefreshVocabularyView();
    }

    private bool CanMutateVocabularyEntry() =>
        !_terminal && _startupSucceeded && !_loading && !_dataBusy && !_modelBusy && !_preStartBusy &&
        !_sessions.Snapshot.Busy && _audioPath is null && _recorderGate.CurrentCount != 0 &&
        _hotkey is not { HasActiveGesture: true } && _vocabularyProfileConfigurationEnabled &&
        !_vocabularyEditor.IsMutationPending && !_vocabularyEditor.IsFrozenForTransfer;

    private bool CanChangeVocabularyProfile() =>
        CanMutateVocabularyEntry() && !_modelBusy && !_sessions.Snapshot.Busy && _audioPath is null &&
        _recorderGate.CurrentCount != 0 && _hotkey is not { HasActiveGesture: true };

    private void RefreshVocabularyConfigurationControls(bool configurationEnabled)
    {
        _vocabularyProfileConfigurationEnabled = configurationEnabled;
        RefreshVocabularyControls();
    }

    private void RefreshVocabularyControls()
    {
        if (_terminal) return;
        var editorEnabled = CanMutateVocabularyEntry();
        var profileEnabled = editorEnabled && _vocabularyProfileConfigurationEnabled && CanChangeVocabularyProfile();
        var vocabularyNavigation = Nav.MenuItems.OfType<NavigationViewItem>()
            .FirstOrDefault(item => string.Equals(item.Tag?.ToString(), "vocabulary", StringComparison.Ordinal));
        if (vocabularyNavigation is not null) vocabularyNavigation.IsEnabled = editorEnabled;
        ProfileBox.IsEnabled = VocabularyProfileBox.IsEnabled = NewProfileButton.IsEnabled = profileEnabled;
        NewProfileNameBox.IsEnabled = CreateProfileButton.IsEnabled = CancelNewProfileButton.IsEnabled = profileEnabled;
        SpokenBox.IsEnabled = ReplacementBox.IsEnabled = SaveVocabularyButton.IsEnabled = NewVocabularyButton.IsEnabled =
            CancelVocabularyEditButton.IsEnabled = VocabularyList.IsEnabled = editorEnabled;
    }

    private async void ProfileBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        using var work = _lifetime.Enter();
        if (work is null) return;
        await HandleVocabularyProfileEventAsync(sender as ComboBox);
    }

    private async void VocabularyProfileBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        using var work = _lifetime.Enter();
        if (work is null) return;
        await HandleVocabularyProfileEventAsync(sender as ComboBox);
    }

    private async Task HandleVocabularyProfileEventAsync(ComboBox? selector)
    {
        if (selector?.SelectedItem is not string selected) return;
        var admissible = CanChangeVocabularyProfile();
        if (!VocabularyEditorState.ShouldHandleProfileEvent(_loading, _suppressVocabularyProfileEvents, admissible))
        {
            if (!_terminal && !_loading && !_suppressVocabularyProfileEvents) RepopulateVocabularyProfiles();
            return;
        }
        var pending = BeginProfilePersistence(selected, createdInline: false);
        if (pending is not null) await pending;
    }

    private void NewProfile_Click(object sender, RoutedEventArgs e)
    {
        using var work = _lifetime.Enter();
        if (work is null || !CanChangeVocabularyProfile()) return;
        NewProfilePanel.Visibility = Visibility.Visible;
        VocabularyStatusText.Text = "Enter a name for the new profile.";
    }

    private void CancelNewProfile_Click(object sender, RoutedEventArgs e)
    {
        using var work = _lifetime.Enter();
        if (work is null || !CanChangeVocabularyProfile()) return;
        NewProfileNameBox.Text = "";
        NewProfilePanel.Visibility = Visibility.Collapsed;
        VocabularyStatusText.Text = "New profile cancelled.";
    }

    private async void CreateProfile_Click(object sender, RoutedEventArgs e)
    {
        using var work = _lifetime.Enter();
        if (work is null || !CanChangeVocabularyProfile()) return;
        var existing = VocabularyEditorState.BuildCatalog(_vocabulary, _vocabularyEditor.CurrentProfile, _vocabularyEditor.RememberedProfile);
        var validation = VocabularyEditorState.ValidateNewProfileName(NewProfileNameBox.Text, existing);
        if (!validation.IsValid)
        {
            VocabularyStatusText.Text = validation.Error;
            return;
        }
        var pending = BeginProfilePersistence(validation.Value!, createdInline: true);
        if (pending is not null) await pending;
    }

    private Task? BeginProfilePersistence(string selected, bool createdInline)
    {
        if (!CanChangeVocabularyProfile() || !_vocabularyEditor.TryBeginProfileSelection(selected, out var ticket))
        {
            RepopulateVocabularyProfiles();
            return null;
        }
        ApplyAuthoritativeProfile(clearEditor: true);
        VocabularyStatusText.Text = "Saving vocabulary profile…";
        RefreshVocabularyControls();
        return VocabularyWrites.StartAsync<object?>(
            ticket,
            () => _store.SetSettingAsync(VocabularyEditorState.ActiveProfileSettingKey, ticket.Profile),
            () => Task.FromResult<object?>(null),
            _ => PublishVocabularyProfileCommitted(ticket, createdInline),
            error => PublishVocabularyProfileFailure(ticket, error),
            () => PublishVocabularyProfileAborted(ticket),
            () => { if (!_terminal) RefreshVocabularyControls(); });
    }

    private void PublishVocabularyProfileCommitted(VocabularyMutationTicket ticket, bool createdInline)
    {
        if (!_vocabularyEditor.CompleteProfileSuccess(ticket)) return;
        _appSession.RecordingState.PublishVocabulary(ticket.Profile, _vocabulary);
        RepopulateVocabularyProfiles();
        RefreshVocabularyView();
        if (createdInline)
        {
            NewProfileNameBox.Text = "";
            NewProfilePanel.Visibility = Visibility.Collapsed;
        }
        VocabularyStatusText.Text = "Vocabulary profile saved.";
    }

    private void PublishVocabularyProfileFailure(VocabularyMutationTicket ticket, Exception error)
    {
        if (_vocabularyEditor.CompleteProfileFailure(ticket))
        {
            ApplyAuthoritativeProfile(clearEditor: true);
            VocabularyStatusText.Text = "Vocabulary profile could not be saved.";
            ShowError("Vocabulary profile could not be saved", error);
        }
    }

    private void PublishVocabularyProfileAborted(VocabularyMutationTicket ticket)
    {
        if (_vocabularyEditor.CompleteProfileFailure(ticket))
        {
            ApplyAuthoritativeProfile(clearEditor: true);
            VocabularyStatusText.Text = "Vocabulary profile could not be saved.";
        }
    }

    private void EditVocabulary_Click(object sender, RoutedEventArgs e)
    {
        using var work = _lifetime.Enter();
        if (work is null || !CanMutateVocabularyEntry() || !TryVocabularyRowId(sender, out var id)) return;
        var edit = _vocabularyEditor.BeginEdit(id, _vocabulary);
        if (edit is null)
        {
            VocabularyStatusText.Text = "That entry is no longer in the selected profile.";
            return;
        }
        SpokenBox.Text = edit.Value.Spoken;
        ReplacementBox.Text = edit.Value.Replacement;
        VocabularyEditorModeText.Text = "Edit entry";
        SaveVocabularyButton.Content = "Save entry";
        CancelVocabularyEditButton.Visibility = Visibility.Visible;
        VocabularyStatusText.Text = "Editing the selected entry.";
    }

    private void NewVocabulary_Click(object sender, RoutedEventArgs e)
    {
        using var work = _lifetime.Enter();
        if (work is null || !CanMutateVocabularyEntry()) return;
        _vocabularyEditor.BeginNewEntry();
        ResetVocabularyEditorVisuals();
        VocabularyStatusText.Text = "Ready for a new entry.";
    }

    private void CancelVocabularyEdit_Click(object sender, RoutedEventArgs e)
    {
        using var work = _lifetime.Enter();
        if (work is null || !CanMutateVocabularyEntry()) return;
        _vocabularyEditor.CancelEdit();
        ResetVocabularyEditorVisuals();
        VocabularyStatusText.Text = "Edit cancelled.";
    }

    private async void SaveVocabulary_Click(object sender, RoutedEventArgs e)
    {
        using var work = _lifetime.Enter();
        if (work is null || !CanMutateVocabularyEntry()) return;
        if (!_vocabularyEditor.TryBeginEntryWrite(SpokenBox.Text, ReplacementBox.Text, out var ticket, out var error))
        {
            if (error is not null) VocabularyStatusText.Text = error;
            return;
        }
        await StartVocabularyEntryWrite(ticket);
    }

    private async void DeleteVocabulary_Click(object sender, RoutedEventArgs e)
    {
        using var work = _lifetime.Enter();
        if (work is null || !CanMutateVocabularyEntry() || !TryVocabularyRowId(sender, out var id)) return;
        if (!_vocabularyEditor.TryBeginDelete(id, _vocabulary, out var ticket))
        {
            VocabularyStatusText.Text = "That entry is no longer in the selected profile.";
            return;
        }
        await StartVocabularyEntryWrite(ticket);
    }

    private Task StartVocabularyEntryWrite(VocabularyMutationTicket ticket)
    {
        VocabularyStatusText.Text = ticket.Kind == VocabularyMutationKind.Delete ? "Deleting entry…" : "Saving entry…";
        RefreshVocabularyControls();
        return VocabularyWrites.StartAsync(
            ticket,
            () => CommitVocabularyEntryAsync(ticket),
            async () =>
            {
                var revision = _vocabularyEditor.BeginLoad();
                return new VocabularyRefresh(revision, await _store.ListVocabularyAsync());
            },
            result => PublishVocabularyEntryCommitted(ticket, result),
            error => PublishVocabularyEntryFailure(ticket, error),
            () => PublishVocabularyEntryAborted(ticket),
            () => { if (!_terminal) RefreshVocabularyControls(); });
    }

    private async Task CommitVocabularyEntryAsync(VocabularyMutationTicket ticket)
    {
        if (ticket.Kind is (VocabularyMutationKind.Update or VocabularyMutationKind.Delete) && !CapturedVocabularyRowStillExists(ticket))
            throw new InvalidOperationException("The selected vocabulary entry changed before the write started.");
        if (ticket.Kind == VocabularyMutationKind.Add)
            await _store.AddVocabularyAsync(ticket.Profile, ticket.Spoken, ticket.Replacement);
        else if (ticket.Kind == VocabularyMutationKind.Update)
            await _store.UpdateVocabularyAsync(new(ticket.EntryId!.Value, ticket.Profile, ticket.Spoken, ticket.Replacement));
        else
            await _store.DeleteVocabularyAsync(ticket.EntryId!.Value);
    }

    private void PublishVocabularyEntryCommitted(
        VocabularyMutationTicket ticket,
        VocabularyCommittedWrite<VocabularyRefresh> result)
    {
        var confirmed = true;
        if (result.Refreshed)
        {
            var refresh = result.Snapshot ?? throw new InvalidOperationException("A completed vocabulary refresh returned no snapshot.");
            confirmed = VocabularyEditorState.IsCommittedWriteVisible(ticket, refresh.Entries);
            PublishVocabularyRows(refresh.Entries, refresh.Revision);
        }
        if (!confirmed)
        {
            var notConfirmed = _vocabularyEditor.CompleteEntryWrite(ticket, committed: false, refreshed: true);
            if (notConfirmed.CanPublishOutcome)
                VocabularyStatusText.Text = "The edited entry could not be confirmed after saving; the draft was kept.";
            return;
        }

        var outcome = _vocabularyEditor.CompleteEntryWrite(ticket, committed: true, result.Refreshed);
        if (!outcome.CanPublishOutcome) return;
        if (outcome.ResetEditor) ResetVocabularyEditorVisuals();
        VocabularyStatusText.Text = outcome.Message switch
        {
            VocabularyWriteMessage.Deleted => "Entry deleted.",
            VocabularyWriteMessage.DeletedListRefreshFailed => "Entry deleted; the list could not refresh",
            VocabularyWriteMessage.SavedListRefreshFailed => "Entry saved; the list could not refresh",
            _ => "Entry saved."
        };
        if (result.RefreshError is not null) ShowError("Vocabulary list could not be refreshed", result.RefreshError);
    }

    private void PublishVocabularyEntryFailure(VocabularyMutationTicket ticket, Exception error)
    {
        var outcome = _vocabularyEditor.CompleteEntryWrite(ticket, committed: false, refreshed: false);
        if (!outcome.CanPublishOutcome) return;
        VocabularyStatusText.Text = ticket.Kind == VocabularyMutationKind.Delete ? "Entry could not be deleted." : "Entry could not be saved.";
        ShowError(ticket.Kind == VocabularyMutationKind.Delete ? "Vocabulary entry could not be deleted" : "Vocabulary entry could not be saved", error);
    }

    private void PublishVocabularyEntryAborted(VocabularyMutationTicket ticket)
    {
        var outcome = _vocabularyEditor.CompleteEntryWrite(ticket, committed: false, refreshed: false);
        if (outcome.CanPublishOutcome)
            VocabularyStatusText.Text = ticket.Kind == VocabularyMutationKind.Delete ? "Entry could not be deleted." : "Entry could not be saved.";
    }

    private bool CapturedVocabularyRowStillExists(VocabularyMutationTicket ticket) =>
        ticket.EntryId is long id && _vocabulary.Any(item => item.Id == id && string.Equals(item.Profile, ticket.Profile, StringComparison.Ordinal));

    private static bool TryVocabularyRowId(object sender, out long id) =>
        long.TryParse((sender as Button)?.Tag?.ToString(), out id);

    private Task FreezeVocabularyForTransfer()
    {
        var drain = VocabularyWrites.FreezeForTransfer();
        RefreshVocabularyControls();
        return drain;
    }

    private void UnfreezeVocabularyAfterTransfer()
    {
        VocabularyWrites.EndTransfer();
        RefreshVocabularyControls();
    }

    private sealed record VocabularyRefresh(long Revision, IReadOnlyList<VocabularyEntry> Entries);
    private sealed record VocabularyView(long Id, string Label);
}
