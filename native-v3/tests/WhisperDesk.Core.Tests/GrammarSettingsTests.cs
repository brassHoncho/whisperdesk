using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class GrammarSettingsTests
{
    [Fact]
    public void MissingValuesUseEnabledMediumAndEmptyDefaults()
    {
        var loaded = GrammarSettingsCodec.Load(new Dictionary<string, string?>());

        Assert.True(loaded.IsValid);
        Assert.True(loaded.Settings.Enabled);
        Assert.Equal(GrammarLevel.Medium, loaded.Settings.Level);
        Assert.Empty(loaded.Settings.CustomWords);
        Assert.Null(loaded.Warning);
    }

    [Theory]
    [InlineData(" HIGH ", GrammarLevel.High, null)]
    [InlineData("bogus", GrammarLevel.Medium, GrammarSettingsWarning.UnknownLevel)]
    public void LevelNormalizationIsFiniteAndVisible(string saved, GrammarLevel expected, GrammarSettingsWarning? warning)
    {
        var loaded = GrammarSettingsCodec.Load(new Dictionary<string, string?> { [GrammarSettingsCodec.LevelKey] = saved });

        Assert.True(loaded.IsValid);
        Assert.Equal(expected, loaded.Settings.Level);
        Assert.Equal(warning, loaded.Warning);
    }

    [Theory]
    [InlineData("TRUE")]
    [InlineData("yes")]
    public void InvalidEnabledPreservesSourceAndDisablesUse(string saved)
    {
        var source = new Dictionary<string, string?> { [GrammarSettingsCodec.EnabledKey] = saved };
        var loaded = GrammarSettingsCodec.Load(source);

        Assert.False(loaded.IsValid);
        Assert.False(loaded.Settings.Enabled);
        Assert.Equal(saved, loaded.StoredValues[GrammarSettingsCodec.EnabledKey]);
        Assert.DoesNotContain(saved, loaded.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void InvalidOrOversizedCustomWordsAreRejectedWithoutNormalization()
    {
        var malformed = "[\"valid\",1]";
        var bad = GrammarSettingsCodec.Load(new Dictionary<string, string?> { [GrammarSettingsCodec.CustomWordsKey] = malformed });
        Assert.False(bad.IsValid);
        Assert.Equal(malformed, bad.StoredValues[GrammarSettingsCodec.CustomWordsKey]);

        var oversized = "[\"" + new string('a', GrammarSettingsCodec.MaximumSerializedCustomWordsBytes) + "\"]";
        Assert.False(GrammarSettingsCodec.Load(new Dictionary<string, string?> { [GrammarSettingsCodec.CustomWordsKey] = oversized }).IsValid);
    }

    [Fact]
    public void SerializationUsesOnlyOwnedCanonicalKeysAndDefensiveCopies()
    {
        var mutable = new List<string> { "Alpha" };
        var settings = new GrammarSettings(true, GrammarLevel.High, mutable);
        mutable[0] = "changed";

        var saved = GrammarSettingsCodec.Serialize(settings);

        Assert.Equal(new[] { GrammarSettingsCodec.EnabledKey, GrammarSettingsCodec.LevelKey, GrammarSettingsCodec.CustomWordsKey }, saved.Keys);
        Assert.Equal("true", saved[GrammarSettingsCodec.EnabledKey]);
        Assert.Equal("high", saved[GrammarSettingsCodec.LevelKey]);
        Assert.Equal("[\"Alpha\"]", saved[GrammarSettingsCodec.CustomWordsKey]);
        Assert.DoesNotContain("Alpha", settings.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void SerializationRejectsTypedCustomWordsThatExceedThePersistentByteLimit()
    {
        var settings = new GrammarSettings(true, GrammarLevel.Medium,
            new[] { new string('a', GrammarSettingsCodec.MaximumSerializedCustomWordsBytes) });

        Assert.Throws<GrammarValidationException>(() => GrammarSettingsCodec.Serialize(settings));
    }
}
