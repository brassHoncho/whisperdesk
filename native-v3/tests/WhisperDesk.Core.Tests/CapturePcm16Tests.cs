using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class CapturePcm16Tests
{
    [Fact]
    public void ConvertsEndpointsMidpointsAndFiniteClippingToLittleEndianPcm16()
    {
        float halfStep = 0.5f / 32768f;
        float[] samples = [-2f, -1f, -halfStep, 0f, halfStep, 1f, 2f];

        var pcm = CapturePcm16.Convert(samples);

        Assert.Equal(new byte[]
        {
            0x00, 0x80,
            0x00, 0x80,
            0xff, 0xff,
            0x00, 0x00,
            0x01, 0x00,
            0xff, 0x7f,
            0xff, 0x7f,
        }, pcm);
    }

    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(float.NegativeInfinity)]
    public void RejectsNonFiniteSamplesWithoutInventingSilence(float invalid)
    {
        var error = Assert.Throws<CaptureException>(() => CapturePcm16.Convert([0.25f, invalid, 0.5f]));

        Assert.Equal(CaptureErrorCode.InvalidSample, error.Code);
        Assert.DoesNotContain(invalid.ToString(), error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ReturnsAnOwnedCopyIndependentOfTheBorrowedFloatBuffer()
    {
        float[] samples = [0.25f, -0.25f];

        var pcm = CapturePcm16.Convert(samples);
        samples.AsSpan().Clear();

        Assert.Equal(new byte[] { 0x00, 0x20, 0x00, 0xe0 }, pcm);
    }
}
