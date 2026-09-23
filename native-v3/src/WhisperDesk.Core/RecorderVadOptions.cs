namespace WhisperDesk.Core;

public enum RecordingOrigin
{
    Manual,
    Button,
    Toggle,
    Hold
}

public sealed record RecorderVadOptions
{
    public static RecorderVadOptions Disabled { get; } = new(enabled: false, autoStop: false);

    public RecorderVadOptions(bool enabled = true, bool autoStop = false, int trailingSilenceMs = 2200)
    {
        if (trailingSilenceMs is < 200 or > 10000)
        {
            throw new ArgumentOutOfRangeException(nameof(trailingSilenceMs));
        }

        Enabled = enabled;
        AutoStop = autoStop;
        TrailingSilenceMs = trailingSilenceMs;
    }

    public bool Enabled { get; }
    public bool AutoStop { get; }
    public int TrailingSilenceMs { get; }
}
