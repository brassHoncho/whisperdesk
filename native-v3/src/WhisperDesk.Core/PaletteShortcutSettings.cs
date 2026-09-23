namespace WhisperDesk.Core;

public sealed record PaletteShortcutSettings(bool Enabled, RecordingShortcutChord Chord)
{
    public const string EnabledKey = "palette_hotkey_enabled";
    public const string ChordKey = "palette_hotkey_chord";
    public static readonly IReadOnlyCollection<string> Keys = Array.AsReadOnly([EnabledKey, ChordKey]);
    public static PaletteShortcutSettings Default { get; } = new(false, RecordingShortcutChord.Parse("Ctrl+Alt+V"));

    private const string InvalidError = "Saved clipboard palette shortcut is invalid. The palette shortcut is off. Review settings and save again.";

    public static PaletteShortcutSettingsLoad FromSettings(IReadOnlyDictionary<string, string?> values)
    {
        ArgumentNullException.ThrowIfNull(values);

        var enabledText = values.TryGetValue(EnabledKey, out var savedEnabled) ? savedEnabled : null;
        var chordText = values.TryGetValue(ChordKey, out var savedChord) ? savedChord : null;
        var enabledValid = enabledText is null or "true" or "false";
        var enabled = enabledText == "true";
        var chordValid = RecordingShortcutChord.TryParse(chordText ?? Default.Chord.Display, out var chord, out _);

        if (!enabledValid || !chordValid)
            return new(Default, false, InvalidError);

        return new(new(enabled, chord!), true, null);
    }

    public IReadOnlyDictionary<string, string> ToSettings() => new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [EnabledKey] = Enabled ? "true" : "false",
        [ChordKey] = Chord.Display
    };

    public RecordingShortcutSettings ToRecordingShortcut() =>
        new(Enabled, Chord, RecordingShortcutMode.Toggle);
}

public sealed record PaletteShortcutSettingsLoad(PaletteShortcutSettings Settings, bool IsValid, string? Error);
