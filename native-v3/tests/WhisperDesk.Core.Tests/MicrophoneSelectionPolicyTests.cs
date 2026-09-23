namespace WhisperDesk.Core.Tests;

public sealed class MicrophoneSelectionPolicyTests
{
    [Fact]
    public void ValidSavedSelectionWinsOverSystemDefault()
    {
        var selected = WhisperDesk.Core.MicrophoneSelectionPolicy.Choose(
            "saved",
            ["default", "saved"],
            "default");

        Assert.Equal("saved", selected);
    }

    [Fact]
    public void MissingSavedSelectionDoesNotFallBack()
    {
        var selected = WhisperDesk.Core.MicrophoneSelectionPolicy.Choose(
            "stale",
            ["default", "other"],
            "default");

        Assert.Null(selected);
    }

    [Fact]
    public void FreshSelectionUsesMatchingSystemDefault()
    {
        var selected = WhisperDesk.Core.MicrophoneSelectionPolicy.Choose(
            null,
            ["default", "other"],
            "default");

        Assert.Equal("default", selected);
    }

    [Fact]
    public void FreshSelectionUsesSoleDevice()
    {
        var selected = WhisperDesk.Core.MicrophoneSelectionPolicy.Choose(
            null,
            ["only"],
            null);

        Assert.Equal("only", selected);
    }

    [Fact]
    public void SeveralDevicesWithoutMatchingDefaultRemainUnselected()
    {
        var selected = WhisperDesk.Core.MicrophoneSelectionPolicy.Choose(
            null,
            ["one", "two"],
            "missing");

        Assert.Null(selected);
    }

    [Fact]
    public void NoDevicesRemainUnselected()
    {
        var selected = WhisperDesk.Core.MicrophoneSelectionPolicy.Choose(
            null,
            [],
            null);

        Assert.Null(selected);
    }

    [Fact]
    public void MatchingUsesOrdinalComparison()
    {
        var selected = WhisperDesk.Core.MicrophoneSelectionPolicy.Choose(
            "Mic",
            ["mic"],
            null);

        Assert.Null(selected);
    }
}
