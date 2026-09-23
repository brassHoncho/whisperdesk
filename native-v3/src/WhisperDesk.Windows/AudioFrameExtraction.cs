using System.Runtime.InteropServices;
using Windows.Media;
using WinRT;
using WhisperDesk.Core;

namespace WhisperDesk.Windows;

[ComImport, Guid("5B0D3235-4DBA-4D44-865E-8F1D0E4FD04D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public unsafe interface IMemoryBufferByteAccess
{
    void GetBuffer(out byte* buffer, out uint capacity);
}

public static class AudioFrameExtraction
{
    /// <summary>The caller owns frame lifetime; buffer/reference/pointer never leave this synchronous call.</summary>
    public static unsafe void Read(AudioFrame frame, CaptureSamples sink)
    {
        using var buffer = frame.LockBuffer(AudioBufferAccessMode.Read);
        using var reference = buffer.CreateReference();
        reference.As<IMemoryBufferByteAccess>().GetBuffer(out var pointer, out var capacity);
        var length = buffer.Length;
        if (length == 0) return;
        if (pointer == null || length > capacity || length % sizeof(float) != 0 || length > int.MaxValue || ((nuint)pointer % sizeof(float)) != 0)
            throw new CaptureException(CaptureErrorCode.InvalidFrame, "The microphone returned invalid float buffer bounds.");
        var samples = new ReadOnlySpan<float>(pointer, checked((int)length / sizeof(float)));
        foreach (var sample in samples)
            if (!float.IsFinite(sample)) throw new CaptureException(CaptureErrorCode.InvalidSample, "The microphone returned a nonfinite sample.");
        sink(samples);
    }
}
