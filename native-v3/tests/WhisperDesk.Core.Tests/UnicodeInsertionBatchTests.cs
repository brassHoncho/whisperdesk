using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class UnicodeInsertionBatchTests
{
    [Theory]
    [InlineData("AΩ", new ushort[] { 0x0041, 0x03A9 })]
    [InlineData("😀", new ushort[] { 0xD83D, 0xDE00 })]
    [InlineData("é‍👩", new ushort[] { 0x0065, 0x0301, 0x200D, 0xD83D, 0xDC69 })]
    public void ValidTextMapsEachOriginalUtf16UnitToDownThenUp(string text, ushort[] units)
    {
        var built = Assert.IsType<UnicodeBatchCreated>(UnicodeInsertionBatch.TryCreate(text));

        Assert.Same(text, built.Batch.Text);
        Assert.Equal(units.Length, built.Batch.Utf16Length);
        Assert.Equal(units.SelectMany(unit => new[]
        {
            new UnicodeKeyEvent(unit, false), new UnicodeKeyEvent(unit, true)
        }), built.Batch.Events);
        Assert.DoesNotContain(text, built.Batch.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void BoundaryAccepts4096UnitsAndRejects4097WithoutTruncating()
    {
        var accepted = new string('x', 4096);
        var rejected = new string('y', 4097);

        var created = Assert.IsType<UnicodeBatchCreated>(UnicodeInsertionBatch.TryCreate(accepted));
        var refused = Assert.IsType<UnicodeBatchRejected>(UnicodeInsertionBatch.TryCreate(rejected));

        Assert.Equal(8192, created.Batch.Events.Count);
        Assert.Equal(UnicodeBatchRejectionReason.TooLong, refused.Reason);
    }

    [Theory]
    [InlineData("")]
    [InlineData("\0")]
    [InlineData("\t")]
    [InlineData("\r")]
    [InlineData("\n")]
    [InlineData("\u007f")]
    [InlineData("\u0085")]
    [InlineData("\u2028")]
    [InlineData("\u2029")]
    public void EmptyControlsAndLineSeparatorsAreRejected(string text)
    {
        Assert.IsType<UnicodeBatchRejected>(UnicodeInsertionBatch.TryCreate(text));
    }

    [Fact]
    public void EveryMalformedSurrogateShapeIsRejected()
    {
        string[] malformed =
        [
            new(['\uD800']),
            new(['\uDC00']),
            new(['\uDC00', '\uD800']),
            new(['a', '\uD800', 'b']),
            new(['a', '\uDC00', 'b']),
            new(['\uD800', '\uD800']),
            new(['\uDC00', '\uDC00'])
        ];

        foreach (var text in malformed)
        {
            var result = Assert.IsType<UnicodeBatchRejected>(UnicodeInsertionBatch.TryCreate(text));
            Assert.Equal(UnicodeBatchRejectionReason.InvalidSurrogate, result.Reason);
        }
    }

    [Fact]
    public void EventCollectionCannotMutateBackingStorage()
    {
        var batch = Assert.IsType<UnicodeBatchCreated>(UnicodeInsertionBatch.TryCreate("safe")).Batch;

        Assert.False(batch.Events is UnicodeKeyEvent[]);
        var list = Assert.IsAssignableFrom<IList<UnicodeKeyEvent>>(batch.Events);
        Assert.Throws<NotSupportedException>(() => list[0] = new UnicodeKeyEvent(0, false));
        Assert.Equal(new UnicodeKeyEvent((ushort)'s', false), batch.Events[0]);
    }

    [Fact]
    public void NullInputIsAValidatedRejection()
    {
        var result = Assert.IsType<UnicodeBatchRejected>(UnicodeInsertionBatch.TryCreate(null!));
        Assert.Equal(UnicodeBatchRejectionReason.NullText, result.Reason);
    }
}
