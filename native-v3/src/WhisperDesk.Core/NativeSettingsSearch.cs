using System.Collections.ObjectModel;

namespace WhisperDesk.Core;

public enum NativeSettingsSectionId
{
    Dictation,
    Models,
    Vocabulary,
    Integrations,
    Privacy,
    Advanced,
    Audio,
    VoiceDetection,
    Output,
    Appearance,
}

public sealed class NativeSettingsSection
{
    public NativeSettingsSection(NativeSettingsSectionId id, string title, string description)
    {
        Id = id;
        Title = title;
        Description = description;
    }

    public NativeSettingsSectionId Id { get; }
    public string Title { get; }
    public string Description { get; }
}

public static class NativeSettingsSearch
{
    public const int MaxQueryLength = 128;

    private sealed record CatalogueEntry(NativeSettingsSection Section, string Keywords);

    private static readonly ReadOnlyCollection<CatalogueEntry> Entries = Array.AsReadOnly(
        new[]
        {
            new CatalogueEntry(
                new NativeSettingsSection(NativeSettingsSectionId.Audio, "Audio", "Microphone selection and input readiness."),
                "microphone mic audio input device access permission"),
            new CatalogueEntry(
                new NativeSettingsSection(NativeSettingsSectionId.Dictation, "Recording shortcuts", "Keyboard shortcut and recording behavior."),
                "record recording hotkey shortcut keyboard hold toggle ctrl clipboard palette"),
            new CatalogueEntry(
                new NativeSettingsSection(NativeSettingsSectionId.VoiceDetection, "Voice detection", "Automatic stop after speech and silence."),
                "vad voice detection silence automatic stop pause duration"),
            new CatalogueEntry(
                new NativeSettingsSection(NativeSettingsSectionId.Output, "Output", "Save for Copy, supported-field insertion, and transcript cleanup."),
                "copy clipboard output supported field grammar polish custom word automatic insertion cleanup smart spacing"),
            new CatalogueEntry(
                new NativeSettingsSection(NativeSettingsSectionId.Appearance, "Appearance", "Windows, light, and dark themes."),
                "appearance theme light dark color colour contrast windows"),
            new CatalogueEntry(
                new NativeSettingsSection(NativeSettingsSectionId.Models, "Speech models", "Local speech models and built-in CPU preview status."),
                "model download resume local speech nemotron whisper cpu preview built-in runtime package status"),
            new CatalogueEntry(
                new NativeSettingsSection(NativeSettingsSectionId.Vocabulary, "Vocabulary", "Profiles and literal transcript replacements."),
                "vocabulary profile spoken replacement word phrase spelling dictionary"),
            new CatalogueEntry(
                new NativeSettingsSection(NativeSettingsSectionId.Privacy, "Privacy", "Local processing, diagnostic export, and history cleanup."),
                "privacy local processing diagnostics diagnostic export history retention cleanup delete"),
            new CatalogueEntry(
                new NativeSettingsSection(NativeSettingsSectionId.Advanced, "Advanced", "Custom runtime configuration and offline license controls."),
                "advanced runtime executable host directory path file hash sha256 model bytes gpu device license activation bound storage"),
        });

    public static IReadOnlyList<NativeSettingsSection> Catalogue { get; } =
        Array.AsReadOnly(Entries.Select(static entry => entry.Section).ToArray());

    public static IReadOnlyList<NativeSettingsSection> Search(string? query)
    {
        if (query is { Length: > MaxQueryLength })
            return Array.AsReadOnly(Array.Empty<NativeSettingsSection>());
        if (string.IsNullOrWhiteSpace(query))
            return Catalogue;

        var tokens = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var matches = Entries
            .Where(entry => tokens.All(token => Matches(entry, token)))
            .Select(static entry => entry.Section)
            .ToArray();
        return Array.AsReadOnly(matches);
    }

    private static bool Matches(CatalogueEntry entry, string token) =>
        entry.Section.Title.Contains(token, StringComparison.OrdinalIgnoreCase) ||
        entry.Section.Description.Contains(token, StringComparison.OrdinalIgnoreCase) ||
        entry.Keywords.Contains(token, StringComparison.OrdinalIgnoreCase);
}
