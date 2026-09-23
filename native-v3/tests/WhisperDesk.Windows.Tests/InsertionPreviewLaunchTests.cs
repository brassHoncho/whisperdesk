using WhisperDesk_App;
using Xunit;

namespace WhisperDesk.Windows.Tests;

public sealed class InsertionPreviewLaunchTests
{
    private static readonly string Normal = Path.Combine(Path.GetTempPath(), "WhisperDeskLaunchTests", "normal");
    private static readonly string Preview = Path.Combine(Path.GetTempPath(), "WhisperDeskLaunchTests", "isolated");
    [Fact]
    public void OrdinaryLaunchDoesNotActivatePreview() =>
        Assert.False(InsertionPreviewLaunch.Parse(["app"], true, Normal).Enabled);

    [Fact]
    public void EngineeringLaunchRequiresCapabilityAndOneIsolatedRoot()
    {
        string[] valid = ["app", "--insertion-engineering-preview", "--data-root", Preview];
        Assert.False(InsertionPreviewLaunch.Parse(valid, false, Normal).Accepted);
        var result = InsertionPreviewLaunch.Parse(valid, true, Normal);
        Assert.True(result.Accepted);
        Assert.True(result.Enabled);
        Assert.Equal(Preview, result.DataRoot);
        Assert.False(InsertionPreviewLaunch.Parse([.. valid, "--insertion-engineering-preview"], true, Normal).Accepted);
        Assert.False(InsertionPreviewLaunch.Parse([.. valid, "--data-root", Preview], true, Normal).Accepted);
        Assert.False(InsertionPreviewLaunch.Parse([.. valid, "--smoke-wav", "test.wav"], true, Normal).Accepted);
        Assert.False(InsertionPreviewLaunch.Parse([.. valid, "--vad-engineering-preview"], true, Normal).Accepted);
    }

    [Fact]
    public void ProductionTreeRelativesAndDriveRootAreRefused()
    {
        foreach (var root in new[] { Normal, Path.Combine(Normal, "child"), Path.GetDirectoryName(Normal)!,
            Path.GetPathRoot(Normal)!, "relative", @"\\server\share\preview", Preview + "\\..\\other" })
            Assert.False(InsertionPreviewLaunch.Parse(["app", "--insertion-engineering-preview", "--data-root", root], true, Normal).Accepted);
    }
}
