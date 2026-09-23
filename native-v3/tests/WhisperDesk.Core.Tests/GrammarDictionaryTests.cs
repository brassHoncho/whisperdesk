using System.Text.Json;
using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class GrammarDictionaryTests
{
    [Fact]
    public void SharedLegacyVectorProducesExactOrderedAsciiTokens()
    {
        var json = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "grammar-parity-v1.json"));
        using var document = JsonDocument.Parse(json);
        var vector = document.RootElement.GetProperty("dictionary");
        var custom = vector.GetProperty("customWords").EnumerateArray().Select(x => x.GetString()!).ToArray();
        var profiles = vector.GetProperty("profiles").EnumerateArray().Select(profile =>
            new GrammarProfileProjection(profile.GetProperty("replacements").EnumerateObject()
                .Select(property => new KeyValuePair<string, string>(property.Name, property.Value.GetString()!)))).ToArray();

        var built = GrammarDictionary.Build(custom, profiles, "revision-A");

        Assert.Equal(new[] { "Flumox", "GitHub", "PyTorch", "going", "to" }, built.Words);
        Assert.Equal("Flumox\nGitHub\nPyTorch\ngoing\nto\n", System.Text.Encoding.UTF8.GetString(built.Utf8Bytes.Span));
    }

    [Fact]
    public void LaterDuplicateReplacementUpdatesValueWithoutMovingKey()
    {
        var profiles = new[]
        {
            new GrammarProfileProjection(new[] { KeyValuePair.Create("first", "Old"), KeyValuePair.Create("second", "Beta") }),
            new GrammarProfileProjection(new[] { KeyValuePair.Create("first", "New Value") }),
        };

        var built = GrammarDictionary.Build(Array.Empty<string>(), profiles, "r");

        Assert.Equal(new[] { "New", "Value", "Beta" }, built.Words);
    }

    [Fact]
    public void FirstSpellingWinsAndTokenizerKeepsTrailingApostropheAndHyphen()
    {
        var built = GrammarDictionary.Build(new[] { "GitHub github", "can't word- tail'" }, Array.Empty<GrammarProfileProjection>(), "r");

        Assert.Equal(new[] { "GitHub", "can't", "word-", "tail'" }, built.Words);
    }

    [Fact]
    public void CallerMutationCannotChangeSnapshot()
    {
        var replacements = new List<KeyValuePair<string, string>> { KeyValuePair.Create("a", "Alpha") };
        var profile = new GrammarProfileProjection(replacements);
        replacements[0] = KeyValuePair.Create("a", "Changed");
        var built = GrammarDictionary.Build(Array.Empty<string>(), new[] { profile }, "private-revision");

        Assert.Equal(new[] { "Alpha" }, built.Words);
        Assert.DoesNotContain("Alpha", built.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("private-revision", built.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void IndependentCapsRejectInsteadOfTruncating()
    {
        var exactInput = new string('1', GrammarDictionary.MaximumInputUtf8Bytes);
        Assert.Empty(GrammarDictionary.Build(new[] { exactInput }, [], "r").Words);
        Assert.Throws<GrammarValidationException>(() => GrammarDictionary.Build(
            new[] { exactInput + "1" }, [], "r"));

        var exactTokens = Enumerable.Range(0, GrammarDictionary.MaximumDistinctTokens)
            .Select(value => new string('a', 26) + AlphabeticToken(value)).ToArray();
        Assert.Equal(GrammarDictionary.MaximumOutputBytes,
            GrammarDictionary.Build(exactTokens, [], "r").Utf8Bytes.Length);
        exactTokens[0] += "a";
        Assert.Throws<GrammarValidationException>(() => GrammarDictionary.Build(exactTokens, [], "r"));

        Assert.Single(GrammarDictionary.Build(
            new[] { new string('a', GrammarDictionary.MaximumTokenAsciiUnits) }, [], "r").Words);
        Assert.Throws<GrammarValidationException>(() => GrammarDictionary.Build(
            Enumerable.Range(0, GrammarDictionary.MaximumDistinctTokens + 1).Select(AlphabeticToken), [], "r"));
        Assert.Throws<GrammarValidationException>(() => GrammarDictionary.Build(
            new[] { new string('a', GrammarDictionary.MaximumTokenAsciiUnits + 1) }, [], "r"));
    }

    private static string AlphabeticToken(int value) => "w" + new string(new[]
    {
        (char)('a' + value % 26),
        (char)('a' + value / 26 % 26),
        (char)('a' + value / (26 * 26) % 26),
        (char)('a' + value / (26 * 26 * 26) % 26),
    });
}
