using System.Runtime.InteropServices;
using Windows.Media.Audio;
using WhisperDesk.Core;
using WhisperDesk.Windows;
using Xunit;

namespace WhisperDesk.Windows.Tests;

public sealed class AudioGraphMicrophoneFailureTests
{
    [Fact]
    public void AccessDenied_status_maps_to_structured_access_denied_code()
    {
        var error = AudioGraphMicrophoneFailure.FromInputFailure(AudioDeviceNodeCreationStatus.AccessDenied);

        Assert.Equal(TranscriptionErrorCode.MicrophoneAccessDenied, error.Code);
        Assert.Contains("Windows denied microphone access", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Unauthorized_access_exception_maps_to_structured_access_denied_code()
    {
        var error = AudioGraphMicrophoneFailure.FromInputFailure(
            AudioDeviceNodeCreationStatus.UnknownFailure,
            new UnauthorizedAccessException());

        Assert.Equal(TranscriptionErrorCode.MicrophoneAccessDenied, error.Code);
    }

    [Fact]
    public void Access_denied_hresult_maps_to_structured_access_denied_code()
    {
        var error = AudioGraphMicrophoneFailure.FromInputFailure(
            AudioDeviceNodeCreationStatus.UnknownFailure,
            new COMException("denied", unchecked((int)0x80070005)));

        Assert.Equal(TranscriptionErrorCode.MicrophoneAccessDenied, error.Code);
    }

    [Theory]
    [InlineData(AudioDeviceNodeCreationStatus.DeviceNotAvailable)]
    [InlineData(AudioDeviceNodeCreationStatus.FormatNotSupported)]
    [InlineData(AudioDeviceNodeCreationStatus.UnknownFailure)]
    public void Non_access_node_statuses_map_to_microphone_unavailable(AudioDeviceNodeCreationStatus status)
    {
        var error = AudioGraphMicrophoneFailure.FromInputFailure(status);

        Assert.Equal(TranscriptionErrorCode.MicrophoneUnavailable, error.Code);
    }

    [Fact]
    public void Unrelated_exception_maps_to_microphone_unavailable()
    {
        var error = AudioGraphMicrophoneFailure.FromInputFailure(
            AudioDeviceNodeCreationStatus.UnknownFailure,
            new InvalidOperationException());

        Assert.Equal(TranscriptionErrorCode.MicrophoneUnavailable, error.Code);
    }
}
