using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public class SmartSpacingTests
{
    [Theory]
    [InlineData("Hello world.", "", "", "Hello world.")]
    [InlineData("Continue with this.", "We should", "", " continue with this.")]
    [InlineData("Continue with this.", "We should ", "", "continue with this.")]
    [InlineData("Next sentence.", "First sentence.", "", " Next sentence.")]
    [InlineData("New paragraph.", "First paragraph.\n", "", "New paragraph.")]
    [InlineData(",", "Hello", "world", ", ")]
    [InlineData("Hello", "", "world", "Hello ")]
    [InlineData("hello", "Say ", ", world", "hello")]
    public void LegacySpacingCasesRemainStable(string text, string before, string after, string expected)
    {
        Assert.Equal(expected, SmartSpacing.Adjust(text, new CursorContext(before, after)));
    }

    [Fact]
    public void MissingContextLeavesTranscriptUnchanged()
    {
        const string transcript = "Continue with this.";
        Assert.Equal(transcript, SmartSpacing.Adjust(transcript, null));
    }

    [Fact]
    public void EmptyTranscriptIsUnchanged()
    {
        Assert.Equal(string.Empty, SmartSpacing.Adjust(string.Empty, new CursorContext("We should", "world")));
    }

    [Theory]
    [InlineData('\u00A0')]
    [InlineData('\u1680')]
    [InlineData('\u2003')]
    [InlineData('\u202F')]
    [InlineData('\u3000')]
    [InlineData('\u001C')]
    public void PythonUnicodeWhitespaceDoesNotDuplicateSpaces(char whitespace)
    {
        var before = $"We should{whitespace}";
        var after = $"{whitespace}world";

        Assert.Equal("continue", SmartSpacing.Adjust("Continue", new CursorContext(before, after)));
    }

    [Theory]
    [InlineData(")")]
    [InlineData("]")]
    [InlineData("}")]
    [InlineData("'")]
    [InlineData("\"")]
    [InlineData("»")]
    [InlineData("”")]
    [InlineData("’")]
    public void SentenceEndingBeforeClosingQuotePreservesCapitalization(string closer)
    {
        var before = $"First sentence.{closer}";

        Assert.Equal(" Next sentence.", SmartSpacing.Adjust("Next sentence.", new CursorContext(before, "")));
    }

    [Fact]
    public void SentenceEndingThroughWhitespaceAndMultipleClosersPreservesCapitalization()
    {
        Assert.Equal(
            "Next sentence.",
            SmartSpacing.Adjust("Next sentence.", new CursorContext("First sentence.)”  ", "")));
    }

    [Fact]
    public void MidSentencePreservesIAndAllCapsInitialWords()
    {
        Assert.Equal(" I agree.", SmartSpacing.Adjust("I agree.", new CursorContext("We should", "")));
        Assert.Equal(" NASA agrees.", SmartSpacing.Adjust("NASA agrees.", new CursorContext("We should", "")));
        Assert.Equal(" a little.", SmartSpacing.Adjust("A little.", new CursorContext("We should", "")));
    }

    [Fact]
    public void InitialWordSearchUsesAsciiLettersOnly()
    {
        Assert.Equal(" écontinue.", SmartSpacing.Adjust("éContinue.", new CursorContext("We should", "")));
        Assert.Equal(" 123 continue.", SmartSpacing.Adjust("123 Continue.", new CursorContext("We should", "")));
        Assert.Equal(" 123 CONTINUE.", SmartSpacing.Adjust("123 CONTINUE.", new CursorContext("We should", "")));
    }

    [Fact]
    public void PunctuationAndDelimitersAttachToTheExpectedSide()
    {
        Assert.Equal("hello", SmartSpacing.Adjust("hello", new CursorContext("Say (", ") world")));
        Assert.Equal(" (", SmartSpacing.Adjust("(", new CursorContext("Say", "world")));
        Assert.Equal("hello ", SmartSpacing.Adjust("hello", new CursorContext("Say (", "world")));
        Assert.Equal(" hello, ", SmartSpacing.Adjust("hello,", new CursorContext("Say", "world")));
    }

    [Fact]
    public void CursorContextDefaultsToUiaSource()
    {
        Assert.Equal("uia", new CursorContext("before", "after").Source);
    }
}
