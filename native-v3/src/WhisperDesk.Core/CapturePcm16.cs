using System.Buffers.Binary;

namespace WhisperDesk.Core;

public static class CapturePcm16
{
    public const int SampleRate = 16_000;
    public const int BytesPerSample = 2;
    public const int MaxFrameSamples = 1_280;
    public const int MaxFrameBytes = MaxFrameSamples * BytesPerSample;
    public const long MaxCaptureSamples = 28_800_000;
    public const long MaxCaptureBytes = MaxCaptureSamples * BytesPerSample;

    public static byte[] Convert(ReadOnlySpan<float> samples)
    {
        var result = new byte[checked(samples.Length * BytesPerSample)];
        for (var index = 0; index < samples.Length; index++)
        {
            var sample = samples[index];
            if (!float.IsFinite(sample))
                throw new CaptureException(CaptureErrorCode.InvalidSample, "A capture frame contains a non-finite sample.");

            var scaled = Math.Round(Math.Clamp((double)sample, -1d, 1d) * 32768d, MidpointRounding.AwayFromZero);
            var pcm = (short)Math.Clamp(scaled, short.MinValue, short.MaxValue);
            BinaryPrimitives.WriteInt16LittleEndian(result.AsSpan(index * BytesPerSample, BytesPerSample), pcm);
        }

        return result;
    }
}
