using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class GrammarEditApplierTests
{
    [Fact]
    public void AppliesLegacyEditsRightToLeft()
    {
        var edits = new[]
        {
            Edit(0, 0, 0, 1, "I", 0), Edit(0, 2, 0, 5, "have", 1), Edit(0, 6, 0, 10, "gone", 2),
        };

        var result = GrammarEditApplier.Apply("i has went", edits);

        Assert.True(result.Applied);
        Assert.Equal("I have gone", result.Text);
    }

    [Fact]
    public void OverlapKeepsEarliestAndAdjacentRangesAreAllowed()
    {
        Assert.Equal("Xdef", GrammarEditApplier.Apply("abcdef", new[]
        {
            Edit(0,0,0,3,"X",0), Edit(0,2,0,5,"Y",1),
        }).Text);
        Assert.Equal("XYef", GrammarEditApplier.Apply("abcdef", new[]
        {
            Edit(0,0,0,2,"X",0), Edit(0,2,0,4,"Y",1),
        }).Text);
    }

    [Fact]
    public void MapsUtf16SurrogatesCrlfAndTrailingEmptyLineWithoutAllowingSplitEndpoints()
    {
        const string text = "😀 a\r\nb\n";
        Assert.Equal("😀 A\r\nb\n", GrammarEditApplier.Apply(text,
            new[] { Edit(0,3,0,4,"A",0) }, allowMultiline: true).Text);
        Assert.False(GrammarEditApplier.Apply(text,
            new[] { Edit(0,1,0,2,"x",0) }, allowMultiline: true).IsValid);
        Assert.Equal(text + "c", GrammarEditApplier.Apply(text,
            new[] { Edit(2,0,2,0,"c",0) }, allowMultiline: true).Text);
    }

    [Fact]
    public void InvalidEditInvalidatesWholeCandidateEvenWhenItWouldBeDiscardedAsOverlap()
    {
        var result = GrammarEditApplier.Apply("abcdef", new[]
        {
            Edit(0,0,0,3,"X",0), Edit(0,2,0,99,"Y",1),
        });

        Assert.False(result.IsValid);
        Assert.Same(result.OriginalText, result.Text);
        Assert.DoesNotContain("abcdef", result.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void ForbiddenReplacementInvalidatesWholeCandidateEvenWhenOverlapWouldDiscardIt()
    {
        var result = GrammarEditApplier.Apply("abcdef", new[]
        {
            Edit(0,0,0,3,"X",0), Edit(0,2,0,5,"\n",1),
        });

        Assert.False(result.IsValid);
        Assert.Equal("abcdef", result.Text);
    }

    [Fact]
    public void ZeroWidthTieRulesAreDeterministic()
    {
        var same = GrammarEditApplier.Apply("abc", new[]
        {
            Edit(0,1,0,1,"X",0), Edit(0,1,0,1,"Y",1),
        });
        Assert.Equal("aXbc", same.Text);

        var atEnd = GrammarEditApplier.Apply("abc", new[]
        {
            Edit(0,0,0,1,"A",0), Edit(0,1,0,1,"!",1),
        });
        Assert.Equal("A!bc", atEnd.Text);
    }

    [Fact]
    public void DeletionForbiddenOutputAndCapsFailAtomically()
    {
        Assert.False(GrammarEditApplier.Apply("a", new[] { Edit(0,0,0,1,"",0) }).IsValid);
        Assert.False(GrammarEditApplier.Apply("abc", new[] { Edit(0,1,0,2,"\n",0) }).IsValid);
        var many = new string('a', GrammarEditApplier.MaximumSelectedEdits + 1);
        Assert.False(GrammarEditApplier.Apply(many, Enumerable.Range(0, GrammarEditApplier.MaximumSelectedEdits + 1)
            .Select(i => Edit(0,i,0,i + 1,"x",i))).IsValid);
        Assert.False(GrammarEditApplier.Apply("a", new[]
        {
            Edit(0,0,0,0,new string('x', GrammarEditApplier.MaximumAggregateReplacementUnits + 1),0),
        }).IsValid);
    }

    [Fact]
    public void TextAndReplacementBoundsCountUtf16UnitsExactly()
    {
        var exact = new string('a', GrammarEditApplier.MaximumTextUnits - 2) + "😀";
        Assert.Equal(GrammarEditApplier.MaximumTextUnits, exact.Length);
        Assert.True(GrammarEditApplier.Apply(exact, Array.Empty<GrammarTextEdit>()).IsValid);
        Assert.False(GrammarEditApplier.Apply(exact + "a", Array.Empty<GrammarTextEdit>()).IsValid);

        var replacement = new string('b', GrammarEditApplier.MaximumAggregateReplacementUnits);
        Assert.True(GrammarEditApplier.Apply(new string('a', GrammarEditApplier.MaximumTextUnits),
            new[] { Edit(0, 0, 0, GrammarEditApplier.MaximumTextUnits, replacement, 0) }).IsValid);
        Assert.False(GrammarEditApplier.Apply(new string('a', GrammarEditApplier.MaximumTextUnits),
            new[] { Edit(0, 0, 0, GrammarEditApplier.MaximumTextUnits, replacement + "b", 0) }).IsValid);
    }

    private static GrammarTextEdit Edit(int sl, int sc, int el, int ec, string text, int order) =>
        new(new GrammarTextPosition(sl, sc), new GrammarTextPosition(el, ec), text, order, order);
}
