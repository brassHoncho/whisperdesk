using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class RecordingShortcutTests
{
    [Theory]
    [InlineData(" ctrl + alt + space ", "Ctrl+Alt+Space", RecordingShortcutModifiers.Control | RecordingShortcutModifiers.Alt, 0x20)]
    [InlineData("SHIFT+CTRL+right", "Ctrl+Shift+Right", RecordingShortcutModifiers.Control | RecordingShortcutModifiers.Shift, 0x27)]
    [InlineData("alt+9", "Alt+9", RecordingShortcutModifiers.Alt, 0x39)]
    [InlineData("Ctrl+A", "Ctrl+A", RecordingShortcutModifiers.Control, 0x41)]
    [InlineData("Alt+Z", "Alt+Z", RecordingShortcutModifiers.Alt, 0x5A)]
    [InlineData("Ctrl+0", "Ctrl+0", RecordingShortcutModifiers.Control, 0x30)]
    [InlineData("f9", "F9", RecordingShortcutModifiers.None, 0x78)]
    [InlineData("F1", "F1", RecordingShortcutModifiers.None, 0x70)]
    [InlineData("F24", "F24", RecordingShortcutModifiers.None, 0x87)]
    [InlineData("Alt+Left", "Alt+Left", RecordingShortcutModifiers.Alt, 0x25)]
    [InlineData("Ctrl+Up", "Ctrl+Up", RecordingShortcutModifiers.Control, 0x26)]
    [InlineData("Alt+Down", "Alt+Down", RecordingShortcutModifiers.Alt, 0x28)]
    [InlineData("Ctrl+Home", "Ctrl+Home", RecordingShortcutModifiers.Control, 0x24)]
    [InlineData("Alt+End", "Alt+End", RecordingShortcutModifiers.Alt, 0x23)]
    [InlineData("Ctrl+PageUp", "Ctrl+PageUp", RecordingShortcutModifiers.Control, 0x21)]
    [InlineData("Alt+Insert", "Alt+Insert", RecordingShortcutModifiers.Alt, 0x2D)]
    [InlineData("Ctrl+Delete", "Ctrl+Delete", RecordingShortcutModifiers.Control, 0x2E)]
    [InlineData("Alt+F1", "Alt+F1", RecordingShortcutModifiers.Alt, 0x70)]
    [InlineData("Ctrl+F11", "Ctrl+F11", RecordingShortcutModifiers.Control, 0x7A)]
    [InlineData("Alt+F13", "Alt+F13", RecordingShortcutModifiers.Alt, 0x7C)]
    [InlineData("Ctrl+F24", "Ctrl+F24", RecordingShortcutModifiers.Control, 0x87)]
    [InlineData("Ctrl+Alt+Shift+PageDown", "Ctrl+Alt+Shift+PageDown", RecordingShortcutModifiers.Control | RecordingShortcutModifiers.Alt | RecordingShortcutModifiers.Shift, 0x22)]
    public void ValidChordParsesToCanonicalImmutableValue(string text, string display, RecordingShortcutModifiers modifiers, int virtualKey)
    {
        Assert.True(RecordingShortcutChord.TryParse(text, out var chord, out var error), error);
        Assert.Equal(display, chord!.Display);
        Assert.Equal(modifiers, chord.Modifiers);
        Assert.Equal(virtualKey, chord.VirtualKey);
        Assert.Equal(chord, RecordingShortcutChord.Parse(display.ToUpperInvariant()));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Ctrl")]
    [InlineData("Space")]
    [InlineData("A")]
    [InlineData("9")]
    [InlineData("F12")]
    [InlineData("Shift+A")]
    [InlineData("Ctrl++A")]
    [InlineData("Ctrl+Ctrl+A")]
    [InlineData("Ctrl+Win+A")]
    [InlineData("Ctrl+Control+A")]
    [InlineData("Ctrl+PgUp")]
    [InlineData("Ctrl+F12")]
    [InlineData("Ctrl+F01")]
    [InlineData("Ctrl+F25")]
    [InlineData("Ctrl+LControl")]
    [InlineData("Ctrl+ſ")]
    [InlineData("Ctrl+Alt+Delete")]
    [InlineData("Ctrl+Alt+Shift+Delete")]
    [InlineData("Ctrl+,")]
    [InlineData("Ctrl+A,B")]
    [InlineData("Ctrl+A+B")]
    public void InvalidOrReservedChordIsRejected(string text)
    {
        Assert.False(RecordingShortcutChord.TryParse(text, out var chord, out var error));
        Assert.Null(chord);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Theory]
    [InlineData(RecordingShortcutModifiers.None, 0x78, "F9")]
    [InlineData(RecordingShortcutModifiers.Control, 0x41, "Ctrl+A")]
    [InlineData(RecordingShortcutModifiers.Alt, 0x30, "Alt+0")]
    [InlineData(RecordingShortcutModifiers.Control, 0x20, "Ctrl+Space")]
    [InlineData(RecordingShortcutModifiers.Alt, 0x27, "Alt+Right")]
    [InlineData(RecordingShortcutModifiers.Control, 0x24, "Ctrl+Home")]
    [InlineData(RecordingShortcutModifiers.Alt, 0x70, "Alt+F1")]
    [InlineData(RecordingShortcutModifiers.Control, 0x7A, "Ctrl+F11")]
    [InlineData(RecordingShortcutModifiers.Alt, 0x87, "Alt+F24")]
    public void Key_capture_normalizes_to_the_same_chord_domain(
        RecordingShortcutModifiers modifiers, int virtualKey, string display)
    {
        Assert.True(RecordingShortcutChord.TryFromKey(modifiers, virtualKey, out var chord, out var error), error);
        Assert.Equal(display, chord!.Display);
        Assert.Equal(RecordingShortcutChord.Parse(display), chord);
    }

    [Theory]
    [InlineData(RecordingShortcutModifiers.None, 0x41)]
    [InlineData(RecordingShortcutModifiers.None, 0x7B)] // F12 is reserved.
    [InlineData(RecordingShortcutModifiers.Control, 0x7B)]
    [InlineData(RecordingShortcutModifiers.Control, 0x88)]
    [InlineData(RecordingShortcutModifiers.Control, 0x61)] // Numpad1, not the ASCII letter a.
    [InlineData(RecordingShortcutModifiers.Control, 0x11)] // Modifier-only input.
    [InlineData(RecordingShortcutModifiers.Control | (RecordingShortcutModifiers)8, 0x41)]
    [InlineData(RecordingShortcutModifiers.Control | RecordingShortcutModifiers.Alt, 0x2E)]
    public void Key_capture_rejects_missing_unsupported_or_reserved_combinations(
        RecordingShortcutModifiers modifiers, int virtualKey)
    {
        Assert.False(RecordingShortcutChord.TryFromKey(modifiers, virtualKey, out var chord, out var error));
        Assert.Null(chord);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void MissingSettingsUseNativeDefaults()
    {
        var loaded = RecordingShortcutSettings.FromSettings(new Dictionary<string, string?>());

        Assert.True(loaded.IsValid);
        Assert.Null(loaded.Error);
        Assert.True(loaded.Settings.Enabled);
        Assert.Equal("Ctrl+Alt+Space", loaded.Settings.Chord.Display);
        Assert.Equal(RecordingShortcutMode.Toggle, loaded.Settings.Mode);
    }

    [Theory]
    [InlineData("TRUE", "Ctrl+Alt+Space", "toggle")]
    [InlineData("true", "Ctrl+F12", "toggle")]
    [InlineData("true", "Ctrl+Right", "push")]
    [InlineData("false", "Ctrl+Right", "HOLD")]
    public void InvalidPresentSettingDisablesRuntimeAndPreservesAnActionableError(string enabled, string chord, string mode)
    {
        var loaded = RecordingShortcutSettings.FromSettings(new Dictionary<string, string?>
        {
            [RecordingShortcutSettings.EnabledKey] = enabled,
            [RecordingShortcutSettings.ChordKey] = chord,
            [RecordingShortcutSettings.ModeKey] = mode
        });

        Assert.False(loaded.IsValid);
        Assert.False(loaded.Settings.Enabled);
        Assert.Contains("shortcut", loaded.Error!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SettingsSerializeExactlyTheThreeCanonicalValues()
    {
        var settings = new RecordingShortcutSettings(false, RecordingShortcutChord.Parse("alt+ctrl+right"), RecordingShortcutMode.Hold);

        Assert.Equal(new Dictionary<string, string>
        {
            ["hotkey_enabled"] = "false",
            ["hotkey_chord"] = "Ctrl+Alt+Right",
            ["hotkey_mode"] = "hold"
        }, settings.ToSettings());
    }

    [Theory]
    [InlineData(RecordingShortcutMode.Toggle, "toggle")]
    [InlineData(RecordingShortcutMode.Hold, "hold")]
    public void BareFunctionKeyAndModeSurviveSettingsRoundTrip(RecordingShortcutMode mode, string savedMode)
    {
        var settings = new RecordingShortcutSettings(true, RecordingShortcutChord.Parse("F9"), mode);
        var saved = settings.ToSettings().ToDictionary(static pair => pair.Key, static pair => (string?)pair.Value);
        var loaded = RecordingShortcutSettings.FromSettings(saved);

        Assert.True(loaded.IsValid);
        Assert.Equal(settings, loaded.Settings);
        Assert.Equal("F9", loaded.Settings.Chord.Display);
        Assert.Equal(savedMode, settings.ToSettings()[RecordingShortcutSettings.ModeKey]);
    }
}
