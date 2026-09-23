using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class PaletteShortcutSettingsTests
{
    [Fact]
    public void MissingOrNullValuesUseDisabledDefault()
    {
        var missing = PaletteShortcutSettings.FromSettings(new Dictionary<string, string?>());
        var nullValues = PaletteShortcutSettings.FromSettings(new Dictionary<string, string?>
        {
            [PaletteShortcutSettings.EnabledKey] = null,
            [PaletteShortcutSettings.ChordKey] = null
        });

        Assert.Equal(PaletteShortcutSettings.Default, missing.Settings);
        Assert.True(missing.IsValid);
        Assert.Null(missing.Error);
        Assert.Equal(PaletteShortcutSettings.Default, nullValues.Settings);
        Assert.True(nullValues.IsValid);
        Assert.Null(nullValues.Error);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    public void CanonicalEnabledValuesLoadWithDefaultChord(string enabled, bool expected)
    {
        var loaded = PaletteShortcutSettings.FromSettings(new Dictionary<string, string?>
        {
            [PaletteShortcutSettings.EnabledKey] = enabled
        });

        Assert.True(loaded.IsValid);
        Assert.Null(loaded.Error);
        Assert.Equal(expected, loaded.Settings.Enabled);
        Assert.Equal(PaletteShortcutSettings.Default.Chord, loaded.Settings.Chord);
    }

    [Theory]
    [InlineData("TRUE", "Ctrl+Alt+V")]
    [InlineData("yes", "Ctrl+Alt+V")]
    [InlineData("true", "Shift+V")]
    [InlineData("true", "Ctrl+Alt+Delete")]
    public void InvalidSavedValuesReturnDisabledFallbackAndError(string enabled, string chord)
    {
        var loaded = PaletteShortcutSettings.FromSettings(new Dictionary<string, string?>
        {
            [PaletteShortcutSettings.EnabledKey] = enabled,
            [PaletteShortcutSettings.ChordKey] = chord
        });

        Assert.False(loaded.IsValid);
        Assert.Equal(PaletteShortcutSettings.Default, loaded.Settings);
        Assert.False(loaded.Settings.Enabled);
        Assert.False(string.IsNullOrWhiteSpace(loaded.Error));
    }

    [Fact]
    public void RoundTripNormalizesChordAndWritesOnlyPaletteKeys()
    {
        var loaded = PaletteShortcutSettings.FromSettings(new Dictionary<string, string?>
        {
            [PaletteShortcutSettings.EnabledKey] = "true",
            [PaletteShortcutSettings.ChordKey] = "alt+ctrl+v",
            [RecordingShortcutSettings.EnabledKey] = "false",
            [RecordingShortcutSettings.ChordKey] = "Ctrl+Right",
            [RecordingShortcutSettings.ModeKey] = "hold"
        });

        Assert.True(loaded.IsValid);
        Assert.True(loaded.Settings.Enabled);
        Assert.Equal("Ctrl+Alt+V", loaded.Settings.Chord.Display);

        var settings = loaded.Settings.ToSettings();
        Assert.Equal(new[] { PaletteShortcutSettings.ChordKey, PaletteShortcutSettings.EnabledKey },
            settings.Keys.OrderBy(static key => key, StringComparer.Ordinal));
        Assert.Equal("true", settings[PaletteShortcutSettings.EnabledKey]);
        Assert.Equal("Ctrl+Alt+V", settings[PaletteShortcutSettings.ChordKey]);
        Assert.DoesNotContain(RecordingShortcutSettings.EnabledKey, settings.Keys);
        Assert.DoesNotContain(RecordingShortcutSettings.ChordKey, settings.Keys);
        Assert.DoesNotContain(RecordingShortcutSettings.ModeKey, settings.Keys);
    }

    [Fact]
    public void PaletteConvertsToToggleOnlyAndKeepsKeySetIndependent()
    {
        var palette = new PaletteShortcutSettings(true, RecordingShortcutChord.Parse("Ctrl+Alt+V"));
        var recording = palette.ToRecordingShortcut();

        Assert.True(recording.Enabled);
        Assert.Equal(palette.Chord, recording.Chord);
        Assert.Equal(RecordingShortcutMode.Toggle, recording.Mode);
        Assert.Equal(new[] { PaletteShortcutSettings.ChordKey, PaletteShortcutSettings.EnabledKey },
            PaletteShortcutSettings.Keys.OrderBy(static key => key, StringComparer.Ordinal));
        Assert.DoesNotContain(RecordingShortcutSettings.ModeKey, PaletteShortcutSettings.Keys);
    }
}
