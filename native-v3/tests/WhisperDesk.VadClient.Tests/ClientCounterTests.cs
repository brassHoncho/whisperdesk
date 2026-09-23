using WhisperDesk.Core;
using Xunit;

namespace WhisperDesk.VadClient.Tests;

public sealed class ClientCounterTests
{
    [Fact]
    public void Last_wire_representable_full_window_preserves_exact_count_for_end()
    {
        var last = new VadSessionPosition(9, 18014398509481982, 9223372036854774784);
        var end = last.Advance(512);
        Assert.Equal(10UL, end.NextRequest); Assert.Equal(18014398509481983UL, end.Sequence);
        Assert.Equal(9223372036854775296UL, end.RealCount);
        Assert.Throws<OverflowException>(() => end.Advance(512));
    }
    [Fact]
    public void Request_limit_reserves_exact_end_and_shutdown_ids_without_rollover()
    {
        var last = new VadSessionPosition(18446744073709551613, 0, 0).Advance(1);
        Assert.Equal(18446744073709551614UL, last.NextRequest);
        Assert.Equal(18446744073709551615UL, checked(last.NextRequest + 1));
        Assert.Throws<OverflowException>(() => new VadSessionPosition(18446744073709551614, 1, 512).Advance(512));
    }
    [Theory]
    [InlineData(2UL, 0UL, 0UL)]
    [InlineData(3UL, 1UL, 0UL)]
    [InlineData(3UL, 0UL, 18446744073709551615UL)]
    public void Invalid_position_is_rejected_before_any_wire_allocation(ulong request, ulong sequence, ulong count)
    {
        Assert.Throws<OverflowException>(() => new VadSessionPosition(request, sequence, count).Advance(512));
    }
}
