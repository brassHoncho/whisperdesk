using System.Text.Json;

namespace WhisperDesk.Core.Tests;

public sealed class CleanupSettingsCodecTests
{
    [Fact]
    public void AbsentValuesUseIndependentDefaults()
    {
        var result = CleanupSettingsCodec.Load(new Dictionary<string, string?>());
        Assert.True(result.IsValid);
        Assert.Equal(CleanupSettingsLoadError.None, result.Error);
        Assert.True(result.Settings.Enabled);
        Assert.True(result.Settings.SmartSpacingEnabled);
        Assert.Empty(result.Settings.DisabledApps);
        Assert.Empty(result.Settings.PerAppInstructions);
        Assert.Equal(4, result.CanonicalValues.Count);
    }

    [Fact]
    public void PresentNullOrEmptyIsInvalidAndSafe()
    {
        foreach (var key in CleanupSettingsCodec.Keys)
        {
            var result = CleanupSettingsCodec.Load(new Dictionary<string, string?> { [key] = null });
            Assert.False(result.IsValid);
            Assert.False(result.Settings.Enabled);
            Assert.False(result.Settings.SmartSpacingEnabled);
            Assert.Empty(result.CanonicalValues);
            Assert.True(result.StoredValues.ContainsKey(key));
            Assert.DoesNotContain("sentinel", result.ToString(), StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void ValidValuesNormalizeCollectionsButPreserveInstructionsExactly()
    {
        var result = CleanupSettingsCodec.Load(new Dictionary<string, string?>
        {
            [CleanupSettingsCodec.EnabledKey] = "false",
            [CleanupSettingsCodec.SmartSpacingKey] = "true",
            [CleanupSettingsCodec.DisabledAppsKey] = "[\" Foo.EXE \"]",
            [CleanupSettingsCodec.PerAppInstructionsKey] = "{\"FOO.EXE\":\"  keep  \"}",
            ["unrelated"] = new string('x', 100000),
        });
        Assert.True(result.IsValid);
        Assert.False(result.Settings.Enabled);
        Assert.Contains("foo.exe", result.Settings.DisabledApps);
        Assert.Equal("  keep  ", result.Settings.PerAppInstructions["foo.exe"]);
        Assert.DoesNotContain("unrelated", result.StoredValues.Keys);
        Assert.DoesNotContain("keep", result.ToString());
        Assert.DoesNotContain("foo.exe", JsonSerializer.Serialize(result));
    }

    [Fact]
    public void DuplicateNormalizedSelectorsAreRejectedWithinEachCollection()
    {
        var duplicateDisabled = CleanupSettingsCodec.Load(new Dictionary<string, string?>
        { [CleanupSettingsCodec.DisabledAppsKey] = "[\"foo.exe\",\" FOO.EXE \"]" });
        var duplicateInstructions = CleanupSettingsCodec.Load(new Dictionary<string, string?>
        { [CleanupSettingsCodec.PerAppInstructionsKey] = "{\"foo.exe\":\"a\",\"FOO.EXE\":\"b\"}" });
        Assert.Equal(CleanupSettingsLoadError.DuplicateSelector, duplicateDisabled.Error);
        Assert.Equal(CleanupSettingsLoadError.DuplicateSelector, duplicateInstructions.Error);
    }

    [Fact]
    public void CrossCollectionOverlapIsAllowedAndCanonicalIsStable()
    {
        var input = new Dictionary<string, string?>
        {
            [CleanupSettingsCodec.DisabledAppsKey] = "[\"z.exe\",\"a.exe\"]",
            [CleanupSettingsCodec.PerAppInstructionsKey] = "{\"z.exe\":\"x\",\"a.exe\":\"y\"}",
        };
        var first = CleanupSettingsCodec.Load(input);
        var second = CleanupSettingsCodec.Load(new Dictionary<string, string?>(input));
        Assert.True(first.IsValid);
        Assert.Equal("[\"a.exe\",\"z.exe\"]", first.CanonicalValues[CleanupSettingsCodec.DisabledAppsKey]);
        Assert.Equal("{\"a.exe\":\"y\",\"z.exe\":\"x\"}", first.CanonicalValues[CleanupSettingsCodec.PerAppInstructionsKey]);
        foreach (var key in CleanupSettingsCodec.Keys)
            Assert.Equal(first.CanonicalValues[key], second.CanonicalValues[key]);
    }

    [Theory]
    [InlineData("bad/name.exe")]
    [InlineData("bad name.exe")]
    [InlineData("é.exe")]
    [InlineData("")]
    public void InvalidSelectorsAreRejected(string selector)
    {
        var result = CleanupSettingsCodec.Load(new Dictionary<string, string?>
        { [CleanupSettingsCodec.DisabledAppsKey] = JsonSerializer.Serialize(new[] { selector }) });
        Assert.False(result.IsValid);
        Assert.Equal(CleanupSettingsLoadError.InvalidSelector, result.Error);
    }

    [Fact]
    public void InstructionLimitsAndSurrogatesAreEnforced()
    {
        var tooLong = CleanupSettingsCodec.Load(new Dictionary<string, string?>
        { [CleanupSettingsCodec.PerAppInstructionsKey] = JsonSerializer.Serialize(new Dictionary<string, string> { ["a.exe"] = new string('x', 4097) }) });
        var invalidUnicode = CleanupSettingsCodec.Load(new Dictionary<string, string?>
        { [CleanupSettingsCodec.PerAppInstructionsKey] = "{\"a.exe\":\"\uD800\"}" });
        Assert.Equal(CleanupSettingsLoadError.InvalidInstruction, tooLong.Error);
        Assert.Equal(CleanupSettingsLoadError.InvalidInstruction, invalidUnicode.Error);
    }

    [Fact]
    public void WrongTypesCommentsAndTrailingCommasAreInvalidJson()
    {
        Assert.Equal(CleanupSettingsLoadError.InvalidJson, CleanupSettingsCodec.Load(new Dictionary<string, string?>
        { [CleanupSettingsCodec.DisabledAppsKey] = "{}" }).Error);
        Assert.Equal(CleanupSettingsLoadError.InvalidJson, CleanupSettingsCodec.Load(new Dictionary<string, string?>
        { [CleanupSettingsCodec.DisabledAppsKey] = "[1]" }).Error);
        Assert.Equal(CleanupSettingsLoadError.InvalidJson, CleanupSettingsCodec.Load(new Dictionary<string, string?>
        { [CleanupSettingsCodec.DisabledAppsKey] = "[//x\n\"a.exe\"]" }).Error);
        Assert.Equal(CleanupSettingsLoadError.InvalidJson, CleanupSettingsCodec.Load(new Dictionary<string, string?>
        { [CleanupSettingsCodec.DisabledAppsKey] = "[\"a.exe\",]" }).Error);
    }

    [Fact]
    public void RawPayloadBoundRejectsBeforeParsingAndUnknownHugeInputIsIgnored()
    {
        var unknownOnly = CleanupSettingsCodec.Load(new Dictionary<string, string?> { ["unknown"] = new string('x', 300000) });
        var knownHuge = CleanupSettingsCodec.Load(new Dictionary<string, string?> { [CleanupSettingsCodec.DisabledAppsKey] = new string('x', 300000) });
        Assert.True(unknownOnly.IsValid);
        Assert.Equal(CleanupSettingsLoadError.TooLarge, knownHuge.Error);
    }
}
