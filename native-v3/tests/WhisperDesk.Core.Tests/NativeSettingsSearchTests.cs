using System.Collections;
using System.Globalization;
using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class NativeSettingsSearchTests
{
    private static readonly NativeSettingsSectionId[] ExpectedOrder =
    [
        NativeSettingsSectionId.Audio,
        NativeSettingsSectionId.Dictation,
        NativeSettingsSectionId.VoiceDetection,
        NativeSettingsSectionId.Output,
        NativeSettingsSectionId.Appearance,
        NativeSettingsSectionId.Models,
        NativeSettingsSectionId.Vocabulary,
        NativeSettingsSectionId.Privacy,
        NativeSettingsSectionId.Advanced,
    ];

    [Fact]
    public void CatalogueHasNineSectionsInProductOrderWithExactCopy()
    {
        var sections = NativeSettingsSearch.Catalogue;

        Assert.Equal(ExpectedOrder, sections.Select(static section => section.Id));
        Assert.Collection(
            sections,
            section => AssertDescriptor(section, NativeSettingsSectionId.Audio, "Audio", "Microphone selection and input readiness."),
            section => AssertDescriptor(section, NativeSettingsSectionId.Dictation, "Recording shortcuts", "Keyboard shortcut and recording behavior."),
            section => AssertDescriptor(section, NativeSettingsSectionId.VoiceDetection, "Voice detection", "Automatic stop after speech and silence."),
            section => AssertDescriptor(section, NativeSettingsSectionId.Output, "Output", "Save for Copy, supported-field insertion, and transcript cleanup."),
            section => AssertDescriptor(section, NativeSettingsSectionId.Appearance, "Appearance", "Windows, light, and dark themes."),
            section => AssertDescriptor(section, NativeSettingsSectionId.Models, "Speech models", "Local speech models and built-in CPU preview status."),
            section => AssertDescriptor(section, NativeSettingsSectionId.Vocabulary, "Vocabulary", "Profiles and literal transcript replacements."),
            section => AssertDescriptor(section, NativeSettingsSectionId.Privacy, "Privacy", "Local processing, diagnostic export, and history cleanup."),
            section => AssertDescriptor(section, NativeSettingsSectionId.Advanced, "Advanced", "Custom runtime configuration and offline license controls."));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \t\r\n\u2003 ")]
    public void EmptyQueriesReturnAllSectionsInStableOrder(string? query)
    {
        Assert.Equal(ExpectedOrder, Ids(NativeSettingsSearch.Search(query)));
    }

    [Fact]
    public void MatchingIsOrdinalCaseInsensitiveAndCultureIndependent()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        var originalUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("tr-TR");

            Assert.Empty(NativeSettingsSearch.Search("INTEGRATION"));
            Assert.Equal([NativeSettingsSectionId.Privacy], Ids(NativeSettingsSearch.Search("DiAgNoStIc")));
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            CultureInfo.CurrentUICulture = originalUiCulture;
        }
    }

    [Fact]
    public void EveryTokenMustMatchAndMayComeFromDifferentFields()
    {
        Assert.Equal([NativeSettingsSectionId.Dictation], Ids(NativeSettingsSearch.Search("recording keyboard")));
        Assert.Equal([NativeSettingsSectionId.Models], Ids(NativeSettingsSearch.Search("speech package")));
        Assert.Empty(NativeSettingsSearch.Search("microphone license"));
    }

    [Theory]
    [InlineData("mic", NativeSettingsSectionId.Audio)]
    [InlineData("microphone", NativeSettingsSectionId.Audio)]
    [InlineData("shortcut", NativeSettingsSectionId.Dictation)]
    [InlineData("voice detection", NativeSettingsSectionId.VoiceDetection)]
    [InlineData("silence", NativeSettingsSectionId.VoiceDetection)]
    [InlineData("automatic stop", NativeSettingsSectionId.VoiceDetection)]
    [InlineData("grammar", NativeSettingsSectionId.Output)]
    [InlineData("save for copy", NativeSettingsSectionId.Output)]
    [InlineData("polish", NativeSettingsSectionId.Output)]
    [InlineData("custom word", NativeSettingsSectionId.Output)]
    [InlineData("automatic insertion", NativeSettingsSectionId.Output)]
    [InlineData("smart spacing", NativeSettingsSectionId.Output)]
    [InlineData("theme", NativeSettingsSectionId.Appearance)]
    [InlineData("dark", NativeSettingsSectionId.Appearance)]
    [InlineData("colour contrast", NativeSettingsSectionId.Appearance)]
    [InlineData("license", NativeSettingsSectionId.Advanced)]
    [InlineData("hash", NativeSettingsSectionId.Advanced)]
    [InlineData("retention", NativeSettingsSectionId.Privacy)]
    public void KnownSettingTermsFindTheirOwnedSection(string query, NativeSettingsSectionId expected)
    {
        Assert.Equal([expected], Ids(NativeSettingsSearch.Search(query)));
    }

    [Theory]
    [InlineData("recording", NativeSettingsSectionId.Dictation)]
    [InlineData("nemotron", NativeSettingsSectionId.Models)]
    [InlineData("spelling", NativeSettingsSectionId.Vocabulary)]
    [InlineData("history cleanup", NativeSettingsSectionId.Privacy)]
    [InlineData("gpu", NativeSettingsSectionId.Advanced)]
    public void EachCategoryCanBeDiscoveredByAuthoredMetadata(string query, NativeSettingsSectionId expected)
    {
        Assert.Equal([expected], Ids(NativeSettingsSearch.Search(query)));
    }

    [Theory]
    [InlineData("integration")]
    [InlineData("wake word")]
    [InlineData("obsidian")]
    [InlineData("ocr")]
    public void UnavailableIntegrationTopicsAreNotListedAsSettings(string query)
    {
        Assert.Empty(NativeSettingsSearch.Search(query));
    }

    [Fact]
    public void CleanupFindsBothInsertionPreferencesAndHistoryRetention()
    {
        Assert.Equal([NativeSettingsSectionId.Output, NativeSettingsSectionId.Privacy],
            Ids(NativeSettingsSearch.Search("cleanup")));
    }

    [Theory]
    [InlineData("definitely-unknown-setting")]
    [InlineData("\u0001")]
    public void UnknownOrControlOnlyQueriesReturnNoResults(string query)
    {
        Assert.Empty(NativeSettingsSearch.Search(query));
    }

    [Fact]
    public void DuplicateTokensDoNotDuplicateASection()
    {
        var result = NativeSettingsSearch.Search("local local local");

        Assert.Equal(
            [NativeSettingsSectionId.Models, NativeSettingsSectionId.Privacy],
            Ids(result));
        Assert.Equal(result.Count, result.Select(static section => section.Id).Distinct().Count());
    }

    [Fact]
    public void QueryLengthBoundaryIsEnforcedBeforeWhitespaceHandling()
    {
        var withinLimit = "mic" + new string(' ', 125);
        var overLimit = "mic" + new string(' ', 126);

        Assert.Equal(128, withinLimit.Length);
        Assert.Equal([NativeSettingsSectionId.Audio], Ids(NativeSettingsSearch.Search(withinLimit)));
        Assert.Equal(129, overLimit.Length);
        Assert.Empty(NativeSettingsSearch.Search(overLimit));
        Assert.Empty(NativeSettingsSearch.Search(new string(' ', 129)));
    }

    [Fact]
    public void CatalogueAndResultsRejectCallerMutation()
    {
        Assert.Equal(128, NativeSettingsSearch.MaxQueryLength);
        AssertReadOnly(NativeSettingsSearch.Catalogue);
        AssertReadOnly(NativeSettingsSearch.Search(null));
        AssertReadOnly(NativeSettingsSearch.Search("local"));
        Assert.Equal(ExpectedOrder, Ids(NativeSettingsSearch.Search(null)));
    }

    private static NativeSettingsSectionId[] Ids(IReadOnlyList<NativeSettingsSection> sections) =>
        sections.Select(static section => section.Id).ToArray();

    private static void AssertDescriptor(
        NativeSettingsSection section,
        NativeSettingsSectionId id,
        string title,
        string description)
    {
        Assert.Equal(id, section.Id);
        Assert.Equal(title, section.Title);
        Assert.Equal(description, section.Description);
    }

    private static void AssertReadOnly(IReadOnlyList<NativeSettingsSection> sections)
    {
        var list = Assert.IsAssignableFrom<IList>(sections);
        Assert.True(list.IsReadOnly || list.IsFixedSize);
        Assert.Throws<NotSupportedException>(() => list.Add(sections[0]));
    }
}
