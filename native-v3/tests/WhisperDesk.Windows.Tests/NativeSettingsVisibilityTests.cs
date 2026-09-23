using WhisperDesk_App;
using Xunit;

namespace WhisperDesk.Windows.Tests;

public sealed class NativeSettingsVisibilityTests
{
    [Fact]
    public void HealthyResidentStateHidesSettingsWithoutAttention()
    {
        var hidden = 0;
        var shown = 0;
        var attention = new List<string>();
        var visibility = new NativeSettingsVisibility(
            () => hidden++, () => shown++, attention.Add);

        var result = visibility.TryHide(new(false, true, true));

        Assert.True(result);
        Assert.Equal(1, hidden);
        Assert.Equal(0, shown);
        Assert.Empty(attention);
    }

    [Theory]
    [MemberData(nameof(BlockedStates))]
    public void BlockedStateKeepsSettingsVisibleAndExplainsWhy(
        bool closing, bool startupComplete, bool trayAvailable, string? visibleOperation, string expected)
    {
        var hidden = 0;
        var shown = 0;
        var attention = new List<string>();
        var visibility = new NativeSettingsVisibility(
            () => hidden++, () => shown++, attention.Add);

        var result = visibility.TryHide(new(closing, startupComplete, trayAvailable, visibleOperation));

        Assert.False(result);
        Assert.Equal(0, hidden);
        Assert.Equal(1, shown);
        Assert.Contains(expected, Assert.Single(attention), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void HideFailureRevealsWindowBeforePublishingAttention()
    {
        var order = new List<string>();
        var visibility = new NativeSettingsVisibility(
            () => { order.Add("hide"); throw new InvalidOperationException("hide failed"); },
            () => order.Add("show"),
            _ => order.Add("attention"));

        var result = visibility.TryHide(new(false, true, true));

        Assert.False(result);
        Assert.Equal(new[] { "hide", "show", "attention" }, order);
    }

    public static TheoryData<bool, bool, bool, string?, string> BlockedStates => new()
    {
        { true, true, true, null, "closing" },
        { false, false, true, null, "startup" },
        { false, true, false, null, "tray access" },
        { false, true, true, "Finish the open dialog.", "open dialog" },
    };
}
