using Windows.Media.Audio;
using WhisperDesk.Core;

namespace WhisperDesk.Windows;

/// <summary>Classifies only failures from microphone input-node creation.</summary>
public static class AudioGraphMicrophoneFailure
{
    public static TranscriptionException FromInputFailure(AudioDeviceNodeCreationStatus status, Exception? error = null) =>
        status == AudioDeviceNodeCreationStatus.AccessDenied || error is UnauthorizedAccessException ||
        error?.HResult == unchecked((int)0x80070005)
            ? new(TranscriptionErrorCode.MicrophoneAccessDenied,
                "Windows denied microphone access. Review Windows microphone settings, then try recording again.")
            : new(TranscriptionErrorCode.MicrophoneUnavailable,
                "The selected microphone could not start. Check its connection and availability.");
}
