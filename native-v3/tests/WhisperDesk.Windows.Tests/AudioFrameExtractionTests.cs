using Windows.Media;
using WinRT;
using WhisperDesk.Core;
using WhisperDesk.Windows;
using Xunit;

public sealed class AudioFrameExtractionTests
{
    [Fact]
    public unsafe void ActualWinRtReferenceUsesLengthAndOwnsCopyAfterDisposal()
    {
        float[]? copied = null;
        using (var frame = new AudioFrame(64))
        {
            using (var buffer = frame.LockBuffer(AudioBufferAccessMode.Write))
            using (var reference = buffer.CreateReference())
            {
                reference.As<IMemoryBufferByteAccess>().GetBuffer(out var bytes, out var capacity);
                Assert.True(capacity >= 64);
                var floats = new Span<float>(bytes, 16); floats.Fill(99);
                floats[0] = -1; floats[1] = 0.25f; floats[2] = 1;
                buffer.Length = 12;
            }
            AudioFrameExtraction.Read(frame, samples => copied = samples.ToArray());
            using var overwrite = frame.LockBuffer(AudioBufferAccessMode.Write);
            using var reference2 = overwrite.CreateReference();
            reference2.As<IMemoryBufferByteAccess>().GetBuffer(out var pointer, out _);
            new Span<byte>(pointer, 64).Clear();
        }
        Assert.Equal(new[] { -1f, 0.25f, 1f }, copied);
        Assert.Equal(new byte[] { 0, 128, 0, 32, 255, 127 }, CapturePcm16.Convert(copied));
    }

    [Fact]
    public void ZeroLengthStartupIsSkippedAndMisalignedLengthRejected()
    {
        using var frame = new AudioFrame(8);
        using (var buffer = frame.LockBuffer(AudioBufferAccessMode.Write)) buffer.Length = 0;
        AudioFrameExtraction.Read(frame, _ => throw new Exception("empty callback"));
        using (var buffer = frame.LockBuffer(AudioBufferAccessMode.Write)) buffer.Length = 3;
        Assert.Throws<CaptureException>(() => AudioFrameExtraction.Read(frame, _ => { }));
    }

    [Fact]
    public unsafe void NonfiniteSamplesFailWithoutCallingSink()
    {
        using var frame = new AudioFrame(4);
        using (var buffer = frame.LockBuffer(AudioBufferAccessMode.Write))
        using (var reference = buffer.CreateReference())
        { reference.As<IMemoryBufferByteAccess>().GetBuffer(out var pointer, out _); *(float*)pointer = float.NaN; buffer.Length = 4; }
        Assert.Throws<CaptureException>(() => AudioFrameExtraction.Read(frame, _ => throw new Exception("invalid callback")));
    }
}
