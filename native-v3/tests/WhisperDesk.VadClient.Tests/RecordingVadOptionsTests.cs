using WhisperDesk.Core;

namespace WhisperDesk.VadClient.Tests;

public sealed class RecordingVadOptionsTests
{
    [Fact]
    public void Defaults_enable_analysis_without_enabling_auto_stop()
    {
        var options = new RecorderVadOptions();

        Assert.True(options.Enabled);
        Assert.False(options.AutoStop);
        Assert.Equal(2200, options.TrailingSilenceMs);
        Assert.False(RecorderVadOptions.Disabled.Enabled);
        Assert.False(RecorderVadOptions.Disabled.AutoStop);
        Assert.Equal(2200, RecorderVadOptions.Disabled.TrailingSilenceMs);
    }

    [Theory]
    [InlineData(199)]
    [InlineData(10001)]
    public void Rejects_trailing_silence_outside_supported_range(int milliseconds)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new RecorderVadOptions(trailingSilenceMs: milliseconds));
    }
}
