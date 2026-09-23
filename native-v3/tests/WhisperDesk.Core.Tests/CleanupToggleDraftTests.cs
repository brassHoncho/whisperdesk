using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class CleanupToggleDraftTests
{
    [Fact]
    public void BuildChangesOnlyTogglesAndPreservesCanonicalPerAppPayloads()
    {
        var loaded = CleanupSettingsCodec.Load(new Dictionary<string, string?>
        {
            [CleanupSettingsCodec.EnabledKey] = "true",
            [CleanupSettingsCodec.SmartSpacingKey] = "true",
            [CleanupSettingsCodec.DisabledAppsKey] = "[\"notes.exe\"]",
            [CleanupSettingsCodec.PerAppInstructionsKey] = "{\"notes.exe\":\"  keep   this  \"}",
        });
        var draft = CleanupToggleDraft.FromLoaded(loaded);

        var result = draft.Build(false, false);

        Assert.True(result.IsValid);
        Assert.Equal("false", result.CanonicalValues[CleanupSettingsCodec.EnabledKey]);
        Assert.Equal("false", result.CanonicalValues[CleanupSettingsCodec.SmartSpacingKey]);
        Assert.Equal(loaded.CanonicalValues[CleanupSettingsCodec.DisabledAppsKey],
            result.CanonicalValues[CleanupSettingsCodec.DisabledAppsKey]);
        Assert.Equal(loaded.CanonicalValues[CleanupSettingsCodec.PerAppInstructionsKey],
            result.CanonicalValues[CleanupSettingsCodec.PerAppInstructionsKey]);
        Assert.Equal("  keep   this  ", result.Settings.PerAppInstructions["notes.exe"]);
    }

    [Fact]
    public void InvalidLoadedStateRejectsEdits()
    {
        var loaded = CleanupSettingsCodec.Load(new Dictionary<string, string?>
        {
            [CleanupSettingsCodec.EnabledKey] = "TRUE",
        });

        Assert.False(loaded.IsValid);
        Assert.Throws<ArgumentException>(() => CleanupToggleDraft.FromLoaded(loaded));
    }

    [Fact]
    public void DraftCopiesLoadedCanonicalValuesAndBuildDoesNotMutateCallerInput()
    {
        var input = new Dictionary<string, string?>
        {
            [CleanupSettingsCodec.EnabledKey] = "true",
            [CleanupSettingsCodec.SmartSpacingKey] = "false",
            [CleanupSettingsCodec.DisabledAppsKey] = "[\"notes.exe\"]",
            [CleanupSettingsCodec.PerAppInstructionsKey] = "{\"notes.exe\":\"private\"}",
        };
        var loaded = CleanupSettingsCodec.Load(input);
        var draft = CleanupToggleDraft.FromLoaded(loaded);
        input[CleanupSettingsCodec.PerAppInstructionsKey] = "mutated";

        var result = draft.Build(true, true);

        Assert.Equal("{\"notes.exe\":\"private\"}",
            result.CanonicalValues[CleanupSettingsCodec.PerAppInstructionsKey]);
        Assert.Equal("false", loaded.CanonicalValues[CleanupSettingsCodec.SmartSpacingKey]);
        Assert.True(draft.Enabled);
        Assert.False(draft.SmartSpacingEnabled);
    }

    [Fact]
    public void DefaultsCreateAnEditableIndependentCanonicalBundle()
    {
        var draft = CleanupToggleDraft.Defaults();
        var result = draft.Build(false, true);

        Assert.True(draft.Enabled);
        Assert.True(draft.SmartSpacingEnabled);
        Assert.True(result.IsValid);
        Assert.Equal(4, result.CanonicalValues.Count);
        Assert.False(result.Settings.Enabled);
        Assert.True(result.Settings.SmartSpacingEnabled);
        Assert.Empty(result.Settings.DisabledApps);
        Assert.Empty(result.Settings.PerAppInstructions);
    }
}
