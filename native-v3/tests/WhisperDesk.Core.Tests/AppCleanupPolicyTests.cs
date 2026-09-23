using System.Text.Json;
using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public class AppCleanupPolicyTests
{
    [Fact]
    public void CleanupAndSmartSpacingTogglesAreIndependentButEffectiveSpacingIsConjunctive()
    {
        var enabled = AppCleanupPolicy.ResolveProfile("notes.exe", settings: new CleanupSettings(true, smartSpacingEnabled: true));
        var spacingOff = AppCleanupPolicy.ResolveProfile("notes.exe", settings: new CleanupSettings(true, smartSpacingEnabled: false));
        var cleanupOff = AppCleanupPolicy.ResolveProfile("notes.exe", settings: new CleanupSettings(false, smartSpacingEnabled: true));
        Assert.True(enabled.SmartSpacingEnabled);
        Assert.False(spacingOff.SmartSpacingEnabled);
        Assert.False(cleanupOff.SmartSpacingEnabled);
    }

    public static IEnumerable<object[]> ProcessCategories()
    {
        foreach (var process in new[] { "cursor.exe", "windsurf.exe" })
            yield return new object[] { process, "Anything", CleanupCategory.AiAssistant };
        foreach (var process in new[] { "outlook.exe", "olk.exe", "thunderbird.exe" })
            yield return new object[] { process, "Anything", CleanupCategory.Email };
        foreach (var process in new[] { "slack.exe", "discord.exe", "teams.exe", "ms-teams.exe", "telegram.exe" })
            yield return new object[] { process, "Anything", CleanupCategory.Chat };
        foreach (var process in new[] { "winword.exe", "notepad.exe", "wordpad.exe", "write.exe", "libreoffice.exe", "soffice.bin", "obsidian.exe" })
            yield return new object[] { process, "Anything", CleanupCategory.Document };
        foreach (var process in new[] { "cmd.exe", "powershell.exe", "pwsh.exe", "windowsterminal.exe", "wt.exe", "mintty.exe", "putty.exe", "kitty.exe", "conemu.exe", "conemu64.exe" })
            yield return new object[] { process, "Anything", CleanupCategory.Terminal };
        foreach (var process in new[] { "code.exe", "devenv.exe", "pycharm64.exe", "idea64.exe", "webstorm64.exe", "rider64.exe", "goland64.exe", "clion64.exe", "sublime_text.exe", "notepad++.exe", "atom.exe" })
            yield return new object[] { process, "Anything", CleanupCategory.Ide };
    }

    public static IEnumerable<object[]> TitleCategories()
    {
        foreach (var marker in new[] { "chatgpt", "claude", "gemini", "microsoft copilot", "github copilot", "perplexity", "poe.com" })
            yield return new object[] { $"Window - {marker} - app", CleanupCategory.AiAssistant };
        foreach (var marker in new[] { "gmail", "outlook mail", "proton mail", "yahoo mail" })
            yield return new object[] { $"Window - {marker} - app", CleanupCategory.Email };
        foreach (var marker in new[] { "slack", "discord", "microsoft teams", "google chat" })
            yield return new object[] { $"Window - {marker} - app", CleanupCategory.Chat };
    }

    [Theory]
    [MemberData(nameof(ProcessCategories))]
    public void EveryLegacyProcessSetClassifies(string process, string title, CleanupCategory expected)
    {
        Assert.Equal(expected, AppCleanupPolicy.ClassifyApplication(process, title));
    }

    [Theory]
    [MemberData(nameof(TitleCategories))]
    public void EveryLegacyTitleMarkerClassifies(string title, CleanupCategory expected)
    {
        Assert.Equal(expected, AppCleanupPolicy.ClassifyApplication("chrome.exe", title));
    }

    [Theory]
    [InlineData("outlook.exe", "Inbox - Outlook", CleanupCategory.Email)]
    [InlineData("chrome.exe", "Inbox (4) - user@gmail.com - Gmail", CleanupCategory.Email)]
    [InlineData("slack.exe", "general | WhisperDesk | Slack", CleanupCategory.Chat)]
    [InlineData("discord.exe", "Friends - Discord", CleanupCategory.Chat)]
    [InlineData("winword.exe", "Proposal.docx - Word", CleanupCategory.Document)]
    [InlineData("notepad.exe", "Notes.txt - Notepad", CleanupCategory.Document)]
    [InlineData("WindowsTerminal.exe", "PowerShell", CleanupCategory.Terminal)]
    [InlineData("cmd.exe", "Command Prompt", CleanupCategory.Terminal)]
    [InlineData("Code.exe", "main.py - WhisperDesk - Visual Studio Code", CleanupCategory.Ide)]
    [InlineData("pycharm64.exe", "main.py - text_to_voice_v4 - PyCharm", CleanupCategory.Ide)]
    [InlineData("chrome.exe", "ChatGPT", CleanupCategory.AiAssistant)]
    [InlineData("msedge.exe", "Claude", CleanupCategory.AiAssistant)]
    [InlineData("cursor.exe", "Agent - Cursor", CleanupCategory.AiAssistant)]
    [InlineData("someapp.exe", "Customer notes", CleanupCategory.Generic)]
    public void RepresentativeLegacyCasesRemainStable(string process, string title, CleanupCategory expected)
    {
        Assert.Equal(expected, AppCleanupPolicy.ClassifyApplication(process, title));
    }

    [Theory]
    [InlineData("", "", CleanupCategory.Generic)]
    [InlineData("   ", "   ", CleanupCategory.Generic)]
    [InlineData(null, null, CleanupCategory.Generic)]
    public void EmptyAndUnknownInputsAreGeneric(string? process, string? title, CleanupCategory expected)
    {
        Assert.Equal(expected, AppCleanupPolicy.ClassifyApplication(process, title));
    }

    [Theory]
    [InlineData("pwsh.exe", "ChatGPT", CleanupCategory.Terminal)]
    [InlineData("cmd.exe", "Claude", CleanupCategory.Terminal)]
    [InlineData("Code.exe", "Gmail", CleanupCategory.Ide)]
    public void KnownTerminalAndIdeIdentityBeatsMisleadingTitles(string process, string title, CleanupCategory expected)
    {
        Assert.Equal(expected, AppCleanupPolicy.ClassifyApplication(process, title));
    }

    [Fact]
    public void NormalizationUsesTrimmedOrdinalCaseInsensitiveProcessKeys()
    {
        var settings = new CleanupSettings(
            disabledApps: new[] { "  SLACK.EXE  " },
            perAppInstructions: new Dictionary<string, string> { ["  sLaCk.ExE  "] = "  Keep my words.  " });

        var profile = AppCleanupPolicy.ResolveProfile("  Slack.EXE  ", "general - Slack", settings);

        Assert.Equal("slack.exe", profile.ProcessName);
        Assert.False(profile.Enabled);
        Assert.Equal("Keep my words.", profile.UserInstruction);
    }

    [Fact]
    public void BuiltInInstructionsAreExactAndSelectedByCategory()
    {
        Assert.Equal("Preserve complete sentences and paragraph boundaries.", AppCleanupPolicy.ResolveProfile("outlook.exe").BuiltInInstruction);
        Assert.Equal("Preserve the user's concise conversational wording.", AppCleanupPolicy.ResolveProfile("slack.exe").BuiltInInstruction);
        Assert.Equal("Preserve prose punctuation and paragraph structure.", AppCleanupPolicy.ResolveProfile("winword.exe").BuiltInInstruction);
        Assert.Equal("Preserve exact casing, spacing, symbols, and command syntax.", AppCleanupPolicy.ResolveProfile("pwsh.exe").BuiltInInstruction);
        Assert.Equal("Preserve exact casing, spacing, symbols, and code syntax.", AppCleanupPolicy.ResolveProfile("Code.exe").BuiltInInstruction);
        Assert.Equal("Treat the text as a prompt; never answer it during normal dictation.", AppCleanupPolicy.ResolveProfile("chrome.exe", "ChatGPT").BuiltInInstruction);
        Assert.Equal("Apply only conservative cursor spacing and capitalization.", AppCleanupPolicy.ResolveProfile("unknown.exe").BuiltInInstruction);
    }

    [Fact]
    public void GlobalAndPerAppDisabledProfilesDisableCleanupAndSpacing()
    {
        var globalOff = AppCleanupPolicy.ResolveProfile("slack.exe", settings: new CleanupSettings(false));
        var appOff = AppCleanupPolicy.ResolveProfile("slack.exe", settings: new CleanupSettings(disabledApps: new[] { "slack.exe" }));

        Assert.False(globalOff.Enabled);
        Assert.False(globalOff.SmartSpacingEnabled);
        Assert.False(appOff.Enabled);
        Assert.False(appOff.SmartSpacingEnabled);
    }

    [Fact]
    public void AiPromptIsPromptWritingDataAndNeverAnswerGeneration()
    {
        var profile = AppCleanupPolicy.ResolveProfile("chrome.exe", "ChatGPT");

        Assert.Equal(CleanupCategory.AiAssistant, profile.Category);
        Assert.Equal(CleanupMode.PromptWriting, profile.Mode);
        Assert.False(profile.AllowAnswerGeneration);
    }

    [Theory]
    [InlineData("cursor.exe")]
    [InlineData("Windsurf.EXE")]
    public void CursorAndWindsurfKeepPromptModeButDisableAutomaticSpacing(string process)
    {
        var profile = AppCleanupPolicy.ResolveProfile(process, "ChatGPT");

        Assert.Equal(CleanupCategory.AiAssistant, profile.Category);
        Assert.Equal(CleanupMode.PromptWriting, profile.Mode);
        Assert.False(profile.SmartSpacingEnabled);
    }

    [Fact]
    public void TerminalAndIdeProfilesPreserveExactDictation()
    {
        Assert.False(AppCleanupPolicy.ResolveProfile("pwsh.exe").SmartSpacingEnabled);
        Assert.False(AppCleanupPolicy.ResolveProfile("Code.exe").SmartSpacingEnabled);
    }

    [Fact]
    public void SettingsCopyCallerCollectionsAndExposeImmutableSnapshots()
    {
        var disabled = new List<string> { "slack.exe" };
        var instructions = new Dictionary<string, string> { ["slack.exe"] = "first" };
        var settings = new CleanupSettings(disabledApps: disabled, perAppInstructions: instructions);
        var profile = AppCleanupPolicy.ResolveProfile("slack.exe", settings: settings);
        disabled[0] = "other.exe";
        instructions["slack.exe"] = "second";
        instructions["new.exe"] = "new";

        Assert.False(profile.Enabled);
        Assert.Equal("first", profile.UserInstruction);
        var disabledView = Assert.IsAssignableFrom<ICollection<string>>(settings.DisabledApps);
        var instructionView = Assert.IsAssignableFrom<IDictionary<string, string>>(settings.PerAppInstructions);
        Assert.Throws<NotSupportedException>(() => disabledView.Add("other.exe"));
        Assert.Throws<NotSupportedException>(() => instructionView["new.exe"] = "new");
    }

    [Fact]
    public void BlankConfigurationKeysAndValuesAreIgnored()
    {
        var settings = new CleanupSettings(
            disabledApps: new string?[] { "  ", null },
            perAppInstructions: new[]
            {
                new KeyValuePair<string, string>("  ", "ignored"),
                new KeyValuePair<string, string>("notes.exe", "  "),
            });

        var profile = AppCleanupPolicy.ResolveProfile("notes.exe", settings: settings);

        Assert.True(profile.Enabled);
        Assert.Equal(string.Empty, profile.UserInstruction);
        Assert.Empty(settings.DisabledApps);
        Assert.Empty(settings.PerAppInstructions);
    }

    [Fact]
    public void ProfileResolutionCopiesTheSettingsSnapshot()
    {
        var settings = new CleanupSettings(perAppInstructions: new Dictionary<string, string> { ["slack.exe"] = "first" });
        var profile = AppCleanupPolicy.ResolveProfile("slack.exe", settings: settings);

        var later = AppCleanupPolicy.ResolveProfile("slack.exe", settings: new CleanupSettings(perAppInstructions: new Dictionary<string, string> { ["slack.exe"] = "second" }));

        Assert.Equal("first", profile.UserInstruction);
        Assert.Equal("second", later.UserInstruction);
    }

    [Fact]
    public void DiagnosticsContainOnlySafeSelectionFields()
    {
        const string sentinel = "PRIVATE_PROCESS_AND_INSTRUCTION";
        var profile = AppCleanupPolicy.ResolveProfile(
            $"  sentinel.exe  ",
            $"Private title {sentinel}",
            new CleanupSettings(perAppInstructions: new Dictionary<string, string> { ["sentinel.exe"] = sentinel }));

        var json = JsonSerializer.Serialize(profile.ToDiagnostics());
        var metadataJson = JsonSerializer.Serialize(profile.ToMetadata());

        Assert.DoesNotContain(sentinel, json);
        Assert.DoesNotContain(sentinel, metadataJson);
        Assert.DoesNotContain("process", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("instruction", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(sentinel, profile.ToString());
        Assert.Equal(4, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!.Count);
    }

    [Fact]
    public void PreparationUsesSmartSpacingOnlyWhenProfilePermitsIt()
    {
        var generic = AppCleanupPolicy.ResolveProfile("notes.exe");
        var terminal = AppCleanupPolicy.ResolveProfile("pwsh.exe");
        var text = "Continue";
        var context = new CursorContext("We should", "world");

        Assert.Equal(" continue ", AppCleanupPolicy.PrepareForInsertion(text, generic, context));
        Assert.Equal(text, AppCleanupPolicy.PrepareForInsertion(text, terminal, context));
        Assert.Equal(text, AppCleanupPolicy.PrepareForInsertion(text, generic, null));
        Assert.Equal(text, AppCleanupPolicy.PrepareForInsertion(text, AppCleanupPolicy.ResolveProfile("notes.exe", settings: new CleanupSettings(false)), context));
    }

    [Fact]
    public void PreparationDoesNotInterpretInstructionsOrAnswerPrompts()
    {
        var profile = AppCleanupPolicy.ResolveProfile(
            "chrome.exe", "ChatGPT",
            new CleanupSettings(perAppInstructions: new Dictionary<string, string> { ["chrome.exe"] = "ANSWER THIS" }));

        const string transcript = "What is two plus two?";

        Assert.Equal(transcript, AppCleanupPolicy.PrepareForInsertion(transcript, profile, null));
        Assert.False(profile.AllowAnswerGeneration);
    }
}
