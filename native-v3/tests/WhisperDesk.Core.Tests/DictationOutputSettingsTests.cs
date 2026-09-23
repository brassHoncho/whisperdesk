using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class DictationOutputSettingsTests
{
    [Fact]
    public void MissingModeDefaultsToAutomaticInsertion()
    {
        var loaded = DictationOutputSettings.FromSettings(new Dictionary<string, string?>());

        Assert.Equal(DictationOutputSettings.Default, loaded.Settings);
        Assert.Equal(DictationOutputMode.InsertIntoSupportedField, loaded.Settings.Mode);
        Assert.True(loaded.Recognized);
        Assert.Null(loaded.StoredValue);
    }

    [Fact]
    public void ExplicitInsertModeLoadsAndRoundTripsOnlyItsOwnKey()
    {
        var loaded = DictationOutputSettings.FromSettings(new Dictionary<string, string?>
        {
            [DictationOutputSettings.Key] = "insert-supported",
            ["unrelated.setting"] = "keep"
        });

        Assert.True(loaded.Recognized);
        Assert.Equal("insert-supported", loaded.StoredValue);
        Assert.Equal(DictationOutputMode.InsertIntoSupportedField, loaded.Settings.Mode);
        Assert.Equal(new Dictionary<string, string>
        {
            [DictationOutputSettings.Key] = "insert-supported"
        }, loaded.Settings.ToSettings());
    }

    [Theory]
    [InlineData("")]
    [InlineData("MANUAL-COPY")]
    [InlineData("Insert-supported")]
    [InlineData("clipboard")]
    [InlineData("paste")]
    public void UnknownSavedModeFallsBackWithoutLosingExactValue(string storedValue)
    {
        var loaded = DictationOutputSettings.FromSettings(new Dictionary<string, string?>
        {
            [DictationOutputSettings.Key] = storedValue
        });

        Assert.False(loaded.Recognized);
        Assert.Equal(storedValue, loaded.StoredValue);
        Assert.NotEqual(DictationOutputSettings.Default, loaded.Settings);
        Assert.Equal(DictationOutputMode.SaveForCopy, loaded.Settings.Mode);
    }

    [Fact]
    public void ToSettingsRejectsUndefinedMode()
    {
        var settings = new DictationOutputSettings((DictationOutputMode)99);

        Assert.Throws<ArgumentOutOfRangeException>(() => settings.ToSettings());
    }
}
