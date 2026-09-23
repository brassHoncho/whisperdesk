namespace WhisperDesk.AsrMeasure.Tests;

public sealed class PacedFramesTests
{
    [Fact]
    public async Task PreservesSamplesAndReleasesFirstFullFrameAtEightyMilliseconds()
    {
        var clock = new ManualClock(1000); var source = Frames(new byte[2560], new byte[] { 7, 8 });
        var paced = new PacedFrames(source, clock, 1m); var delivered = new List<byte>();
        await foreach (var frame in paced.Frames()) delivered.AddRange(frame.ToArray());
        Assert.Equal(2562, delivered.Count); Assert.Equal(80, paced.Observations[0].TargetTicks);
        Assert.Equal(80, paced.Observations[0].ReleaseTicks); Assert.Equal(81, paced.Observations[1].TargetTicks);
        Assert.Equal(81, paced.InputExhaustedTicks); Assert.True(paced.TimingEligible);
    }

    [Fact]
    public async Task LatePullCatchesUpWithoutMovingTheAbsoluteTimelineOrDroppingFrames()
    {
        var clock = new ManualClock(1000); var paced = new PacedFrames(Frames(new byte[2560], new byte[2560]), clock, 10m);
        var count = 0;
        await foreach (var frame in paced.Frames()) { count += frame.Length; if (count == 2560) clock.Now = 95; }
        Assert.Equal(new long[] { 80, 160 }, paced.Observations.Select(x => x.TargetTicks));
        Assert.Equal(5120, count); Assert.Equal(15, paced.Observations[0].NextPullTicks - paced.Observations[0].ReleaseTicks);
    }

    [Theory]
    [InlineData(10, true)]
    [InlineData(11, false)]
    public async Task LatenessBoundaryUsesExactRationalComparison(long lateTicks, bool eligible)
    {
        var clock = new ManualClock(1000) { DelayExtraTicks = lateTicks };
        var paced = new PacedFrames(Frames(new byte[2560]), clock, 10m);
        await foreach (var _ in paced.Frames()) { }
        Assert.Equal(eligible, paced.TimingEligible);
    }

    [Theory]
    [InlineData(1, 3, null, "non_decimal_clock")]
    [InlineData(1, 1000, "1", null)]
    [InlineData(3, 2000, "1.5", null)]
    public void TickConversionIsExactOrExplicitlyUnavailable(long ticks, long frequency, string? expected, string? reason)
    {
        Assert.Equal(expected, ExactTime.Milliseconds(ticks, frequency, out var actualReason));
        Assert.Equal(reason, actualReason);
    }

    [Fact]
    public async Task SampleDeadlineUsesCeilingAtLowNonDivisibleClockFrequency()
    {
        var clock=new ManualClock(3);var paced=new PacedFrames(Frames(new byte[2]),clock,1000m);await foreach(var _ in paced.Frames()){}
        Assert.Equal(1,paced.Observations[0].TargetTicks);Assert.Equal(1,paced.Observations[0].ReleaseTicks);
    }

    [Fact]
    public async Task PacingSummaryUsesExactTicksForLatenessAndBackpressure()
    {
        var clock = new ManualClock(1000) { DelayExtraTicks = 5 }; var paced = new PacedFrames(Frames(new byte[2560], new byte[2560]), clock, 20m);
        var seen = 0; await foreach (var _ in paced.Frames()) { seen++; if (seen == 1) clock.Now += 7; }
        var summary = Assert.IsType<PacingSummary>(paced.Summary);
        Assert.Equal(2, summary.FrameCount); Assert.Equal("10", summary.SumReleaseLatenessTicks); Assert.Equal("5", summary.MaxReleaseLatenessTicks);
        Assert.Equal("7", summary.SumBackpressureTicks); Assert.Equal("7", summary.MaxBackpressureTicks); Assert.True(summary.ClockOrderValid);
    }

    [Fact]
    public void PacingSummaryDoesNotInventEmptyOrInvalidMeasurementsAndUsesWideArithmetic()
    {
        Assert.Null(PacingSummary.Create([], null, null));
        var invalid = PacingSummary.Create([new(10, 10, 9, 8, 1)], 10, 8);
        Assert.NotNull(invalid); Assert.False(invalid!.ClockOrderValid); Assert.Null(invalid.SumReleaseLatenessTicks); Assert.Null(invalid.SumBackpressureTicks);
        var huge = PacingSummary.Create([new(long.MinValue, long.MinValue, long.MaxValue, long.MaxValue, 1), new(long.MaxValue, long.MinValue, long.MaxValue, long.MaxValue, 2)], long.MinValue, null);
        Assert.Equal("36893488147419103230", huge!.SumReleaseLatenessTicks); Assert.Equal("18446744073709551615", huge.MaxReleaseLatenessTicks);
    }

    [Fact]
    public void PacingSummaryDerivesCrossFrameOrderFromRawTimestamps()
    {
        var valid = PacingSummary.Create([new(0, 80, 80, 90, 1280), new(90, 160, 160, 170, 2560)], 0, 170);
        Assert.True(valid!.ClockOrderValid);
        var invalid = PacingSummary.Create([new(0, 80, 80, 90, 1280), new(91, 160, 160, 170, 2560)], 0, 170);
        Assert.False(invalid!.ClockOrderValid);
    }

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> Frames(params byte[][] values)
    { foreach (var value in values) { yield return value; await Task.Yield(); } }

    private sealed class ManualClock(long frequency) : IMeasureClock
    {
        public long Now { get; set; }
        public long DelayExtraTicks { get; set; }
        public long Frequency { get; } = frequency;
        public long GetTimestamp() => Now;
        public ValueTask DelayUntilAsync(long targetTicks, CancellationToken cancellationToken) { cancellationToken.ThrowIfCancellationRequested(); if (Now < targetTicks) Now = targetTicks + DelayExtraTicks; return ValueTask.CompletedTask; }
    }
}
