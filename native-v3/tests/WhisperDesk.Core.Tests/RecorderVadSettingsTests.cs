using System.Globalization;
using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class RecorderVadSettingsTests
{
    private const string InvalidError = "Saved voice detection settings are invalid. Voice detection and automatic stop are off. Review settings and save again.";

    [Fact]
    public void FromSettingsRejectsNullDictionary()
    {
        Assert.Throws<ArgumentNullException>(() => RecorderVadSettings.FromSettings(null!));
    }

    [Fact]
    public void ToSettingsRejectsNullOptions()
    {
        Assert.Throws<ArgumentNullException>(() => RecorderVadSettings.ToSettings(null!));
    }

    [Fact]
    public void MissingAndNullValuesUseSafeDefaultsIndividually()
    {
        var missing = RecorderVadSettings.FromSettings(new Dictionary<string, string?>());
        var nullValues = RecorderVadSettings.FromSettings(new Dictionary<string, string?>
        {
            [RecorderVadSettings.EnabledKey] = null,
            [RecorderVadSettings.AutoStopKey] = null,
            [RecorderVadSettings.TrailingSilenceMsKey] = null
        });
        var partial = RecorderVadSettings.FromSettings(new Dictionary<string, string?>
        {
            [RecorderVadSettings.AutoStopKey] = "true"
        });

        Assert.Equal(RecorderVadOptions.Disabled, missing.Options);
        Assert.True(missing.IsValid);
        Assert.Null(missing.Error);
        Assert.Equal(RecorderVadOptions.Disabled, nullValues.Options);
        Assert.True(nullValues.IsValid);
        Assert.Null(nullValues.Error);
        Assert.Equal(new RecorderVadOptions(false, true, 2200), partial.Options);
        Assert.True(partial.IsValid);
        Assert.Null(partial.Error);
    }

    [Theory]
    [InlineData("true", "false", "200", true, false, 200)]
    [InlineData("false", "true", "10000", false, true, 10000)]
    [InlineData("false", "false", "0002200", false, false, 2200)]
    public void CanonicalValuesAndInclusiveSilenceBoundariesLoad(string enabledText, string autoStopText, string silenceText, bool enabled, bool autoStop, int silenceMs)
    {
        var loaded = RecorderVadSettings.FromSettings(new Dictionary<string, string?>
        {
            [RecorderVadSettings.EnabledKey] = enabledText,
            [RecorderVadSettings.AutoStopKey] = autoStopText,
            [RecorderVadSettings.TrailingSilenceMsKey] = silenceText
        });

        Assert.True(loaded.IsValid);
        Assert.Null(loaded.Error);
        Assert.Equal(new RecorderVadOptions(enabled, autoStop, silenceMs), loaded.Options);
    }

    [Theory]
    [InlineData(RecorderVadSettings.EnabledKey, "TRUE", "true", "2200")]
    [InlineData(RecorderVadSettings.AutoStopKey, "true", "TRUE", "2200")]
    [InlineData(RecorderVadSettings.TrailingSilenceMsKey, "true", "true", "not-a-number")]
    public void MalformedKnownValueReturnsDisabledFallbackAndFixedError(string malformedKey, string enabled, string autoStop, string silence)
    {
        var values = new Dictionary<string, string?>
        {
            [RecorderVadSettings.EnabledKey] = enabled,
            [RecorderVadSettings.AutoStopKey] = autoStop,
            [RecorderVadSettings.TrailingSilenceMsKey] = silence
        };
        values[malformedKey] = malformedKey == RecorderVadSettings.EnabledKey ? "TRUE"
            : malformedKey == RecorderVadSettings.AutoStopKey ? "TRUE" : "not-a-number";

        var loaded = RecorderVadSettings.FromSettings(values);

        Assert.False(loaded.IsValid);
        Assert.Equal(RecorderVadOptions.Disabled, loaded.Options);
        Assert.Equal(InvalidError, loaded.Error);
    }

    [Theory]
    [InlineData("+2200")]
    [InlineData("-1")]
    [InlineData(" 2200")]
    [InlineData("2200 ")]
    [InlineData("2,200")]
    [InlineData("2200.0")]
    [InlineData("2e3")]
    [InlineData("999999999999999999999999")]
    [InlineData("199")]
    [InlineData("10001")]
    public void InvalidSilenceTextIsRejectedConservatively(string silenceText)
    {
        var loaded = RecorderVadSettings.FromSettings(new Dictionary<string, string?>
        {
            [RecorderVadSettings.EnabledKey] = "true",
            [RecorderVadSettings.AutoStopKey] = "true",
            [RecorderVadSettings.TrailingSilenceMsKey] = silenceText
        });

        Assert.False(loaded.IsValid);
        Assert.Equal(RecorderVadOptions.Disabled, loaded.Options);
        Assert.Equal(InvalidError, loaded.Error);
    }

    [Fact]
    public void UnknownKeysAreIgnored()
    {
        var loaded = RecorderVadSettings.FromSettings(new Dictionary<string, string?>
        {
            [RecorderVadSettings.EnabledKey] = "true",
            [RecorderVadSettings.AutoStopKey] = "false",
            [RecorderVadSettings.TrailingSilenceMsKey] = "3000",
            ["future_vad_setting"] = "ignored"
        });

        Assert.True(loaded.IsValid);
        Assert.Equal(new RecorderVadOptions(true, false, 3000), loaded.Options);
    }

    [Fact]
    public void DisabledAnalysisCanPreserveEnabledAutomaticStopPreference()
    {
        var loaded = RecorderVadSettings.FromSettings(new Dictionary<string, string?>
        {
            [RecorderVadSettings.EnabledKey] = "false",
            [RecorderVadSettings.AutoStopKey] = "true",
            [RecorderVadSettings.TrailingSilenceMsKey] = "2200"
        });

        Assert.True(loaded.IsValid);
        Assert.False(loaded.Options.Enabled);
        Assert.True(loaded.Options.AutoStop);
    }

    [Fact]
    public void ToSettingsEmitsExactlyThreeCanonicalValues()
    {
        var values = RecorderVadSettings.ToSettings(new RecorderVadOptions(true, false, 10000));

        Assert.Equal(new Dictionary<string, string>
        {
            ["vad_enabled"] = "true",
            ["vad_auto_stop"] = "false",
            ["vad_trailing_silence_ms"] = "10000"
        }, values);
        Assert.Equal(3, values.Count);
    }

    [Fact]
    public void SerializationRoundTripsAndIsCultureInvariant()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        var originalUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("fr-FR");
            var serialized = RecorderVadSettings.ToSettings(new RecorderVadOptions(true, true, 2200));

            Assert.Equal("2200", serialized[RecorderVadSettings.TrailingSilenceMsKey]);
            var loaded = RecorderVadSettings.FromSettings(new Dictionary<string, string?>
            {
                [RecorderVadSettings.EnabledKey] = serialized[RecorderVadSettings.EnabledKey],
                [RecorderVadSettings.AutoStopKey] = serialized[RecorderVadSettings.AutoStopKey],
                [RecorderVadSettings.TrailingSilenceMsKey] = serialized[RecorderVadSettings.TrailingSilenceMsKey]
            });

            Assert.True(loaded.IsValid);
            Assert.Equal(new RecorderVadOptions(true, true, 2200), loaded.Options);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            CultureInfo.CurrentUICulture = originalUiCulture;
        }
    }

    [Fact]
    public void SerializationResultsAreIndependentAndKeysAreReadOnly()
    {
        var first = RecorderVadSettings.ToSettings(new RecorderVadOptions(true, true, 2200));
        var firstDictionary = Assert.IsType<Dictionary<string, string>>(first);
        firstDictionary[RecorderVadSettings.EnabledKey] = "false";
        firstDictionary["caller_only"] = "value";

        var second = RecorderVadSettings.ToSettings(new RecorderVadOptions(true, true, 2200));

        Assert.Equal("true", second[RecorderVadSettings.EnabledKey]);
        Assert.DoesNotContain("caller_only", second.Keys);
        Assert.Equal(new[] { "vad_enabled", "vad_auto_stop", "vad_trailing_silence_ms" }, RecorderVadSettings.Keys);
        Assert.Throws<NotSupportedException>(() => ((ICollection<string>)RecorderVadSettings.Keys).Add("caller_only"));
        Assert.Equal(new[] { "vad_enabled", "vad_auto_stop", "vad_trailing_silence_ms" }, RecorderVadSettings.Keys);
    }
}
