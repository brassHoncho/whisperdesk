using System.Runtime.InteropServices;

namespace WhisperDesk_App;

/// <summary>Best-effort recording cues. Playback never blocks or interrupts capture.</summary>
internal static class RecordingCuePlayer
{
    private const uint SoundAsync = 0x0001;
    private const uint SoundNoDefault = 0x0002;
    private const uint SoundFilename = 0x00020000;

    internal static void PlayRecordingStarted() => Play("recording-start.wav");
    internal static void PlayRecordingStopped() => Play("recording-stop.wav");

    private static void Play(string filename)
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Assets", "Cues", filename);
            _ = PlaySoundW(path, 0, SoundFilename | SoundAsync | SoundNoDefault);
        }
        catch
        {
            // Audio feedback is optional and must never change recording behavior.
        }
    }

    [DllImport("winmm.dll", EntryPoint = "PlaySoundW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PlaySoundW(string sound, nint module, uint flags);
}
