using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace WhisperDesk.AsrMeasure;

internal interface IMeasureClock
{
    long Frequency { get; }
    long GetTimestamp();
    ValueTask DelayUntilAsync(long targetTicks, CancellationToken cancellationToken);
}

internal static class ExactTime
{
    internal static string? Milliseconds(long ticks, long frequency, out string? reason)
    {
        reason = null; if (ticks < 0 || frequency <= 0) { reason = "clock_order_invalid"; return null; }
        BigInteger numerator = (BigInteger)ticks * 1000, denominator = frequency; var gcd = BigInteger.GreatestCommonDivisor(numerator, denominator); numerator /= gcd; denominator /= gcd;
        var twos = 0; while (denominator % 2 == 0) { denominator /= 2; twos++; }
        var fives = 0; while (denominator % 5 == 0) { denominator /= 5; fives++; }
        if (denominator != 1) { reason = "non_decimal_clock"; return null; }
        var scale = Math.Max(twos, fives); numerator *= BigInteger.Pow(2, scale - twos) * BigInteger.Pow(5, scale - fives);
        var digits = BigInteger.Abs(numerator).ToString(CultureInfo.InvariantCulture).PadLeft(scale + 1, '0');
        var value = scale == 0 ? digits : (digits[..^scale] + "." + digits[^scale..]).TrimEnd('0').TrimEnd('.');
        if (numerator.Sign < 0) value = "-" + value; return value;
    }

    internal static bool WithinMilliseconds(long ticks, long frequency, decimal milliseconds)
    {
        if (ticks < 0 || frequency <= 0) return false;
        var bits = decimal.GetBits(milliseconds); var scale = (bits[3] >> 16) & 0x7f;
        var magnitude = ((BigInteger)(uint)bits[2] << 64) | ((BigInteger)(uint)bits[1] << 32) | (uint)bits[0];
        return (BigInteger)ticks * 1000 * BigInteger.Pow(10, scale) <= magnitude * frequency;
    }

    internal static string? RationalMilliseconds(BigInteger numerator, BigInteger denominator, out string? reason)
    {
        reason = null; if (numerator < 0 || denominator <= 0) { reason = "clock_order_invalid"; return null; }
        numerator *= 1000; var gcd = BigInteger.GreatestCommonDivisor(numerator, denominator); numerator /= gcd; denominator /= gcd;
        var twos = 0; while (denominator % 2 == 0) { denominator /= 2; twos++; } var fives = 0; while (denominator % 5 == 0) { denominator /= 5; fives++; }
        if (denominator != 1) { reason = "non_decimal_clock"; return null; } var scale = Math.Max(twos, fives);
        numerator *= BigInteger.Pow(2, scale - twos) * BigInteger.Pow(5, scale - fives); var digits = numerator.ToString(CultureInfo.InvariantCulture).PadLeft(scale + 1, '0');
        var value = scale == 0 ? digits : (digits[..^scale] + "." + digits[^scale..]).TrimEnd('0').TrimEnd('.'); return value;
    }
}

internal sealed record FrameObservation(long PullTicks, long TargetTicks, long ReleaseTicks, long NextPullTicks, long CumulativeSamples);
internal sealed record PacingSummary(int FrameCount, string? SumReleaseLatenessTicks, string? MaxReleaseLatenessTicks,
    string? SumBackpressureTicks, string? MaxBackpressureTicks, bool ClockOrderValid)
{
    internal static PacingSummary? Create(IReadOnlyList<FrameObservation>? observations, long? readyTicks, long? inputExhaustedTicks)
    {
        if (observations is null || observations.Count == 0) return null;
        if (!DeriveClockOrderValid(observations, readyTicks, inputExhaustedTicks))
            return new(observations.Count, null, null, null, null, false);
        BigInteger releaseSum = 0, releaseMax = 0, pressureSum = 0, pressureMax = 0;
        foreach (var observation in observations)
        {
            var lateness = (BigInteger)observation.ReleaseTicks - observation.TargetTicks;
            var pressure = (BigInteger)observation.NextPullTicks - observation.ReleaseTicks;
            releaseSum += lateness; pressureSum += pressure;
            releaseMax = BigInteger.Max(releaseMax, lateness); pressureMax = BigInteger.Max(pressureMax, pressure);
        }
        return new(observations.Count, releaseSum.ToString(CultureInfo.InvariantCulture), releaseMax.ToString(CultureInfo.InvariantCulture),
            pressureSum.ToString(CultureInfo.InvariantCulture), pressureMax.ToString(CultureInfo.InvariantCulture), true);
    }

    internal static bool DeriveClockOrderValid(IReadOnlyList<FrameObservation>? observations, long? readyTicks, long? inputExhaustedTicks)
    {
        if (observations is null || observations.Count == 0) return true;
        if (readyTicks is null) return false;
        for (var index = 0; index < observations.Count; index++)
        {
            var frame = observations[index];
            if (frame.PullTicks < readyTicks || frame.ReleaseTicks < frame.PullTicks || frame.ReleaseTicks < frame.TargetTicks || frame.NextPullTicks < frame.ReleaseTicks)
                return false;
            if (index > 0 && observations[index - 1].NextPullTicks != frame.PullTicks) return false;
        }
        return inputExhaustedTicks is null || inputExhaustedTicks >= observations[^1].NextPullTicks;
    }
}

internal sealed class PacedFrames
{
    private readonly IAsyncEnumerable<ReadOnlyMemory<byte>> _source; private readonly IMeasureClock _clock; private readonly decimal _maxLatenessMs;
    private readonly List<FrameObservation> _observations = [];
    internal PacedFrames(IAsyncEnumerable<ReadOnlyMemory<byte>> source, IMeasureClock clock, decimal maxLatenessMs) { _source = source; _clock = clock; _maxLatenessMs = maxLatenessMs; }
    internal IReadOnlyList<FrameObservation> Observations => _observations;
    internal PacingSummary? Summary => PacingSummary.Create(_observations, ReadyTicks, InputExhaustedTicks);
    internal long? ReadyTicks { get; private set; }
    internal long? InputExhaustedTicks { get; private set; }
    internal bool ClockOrderValid => PacingSummary.DeriveClockOrderValid(_observations, ReadyTicks, InputExhaustedTicks);
    internal bool TimingEligible => ClockOrderValid && _observations.All(x => ExactTime.WithinMilliseconds(x.ReleaseTicks - x.TargetTicks, _clock.Frequency, _maxLatenessMs));
    internal async IAsyncEnumerable<ReadOnlyMemory<byte>> Frames([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (ReadyTicks is not null) throw new InvalidOperationException("paced_frames_single_use");
        var origin = _clock.GetTimestamp(); ReadyTicks = origin; long cumulative = 0; var pending = -1;
        await using var enumerator = _source.GetAsyncEnumerator(cancellationToken);
        while (true)
        {
            var pull = _clock.GetTimestamp();
            if (pending >= 0) { var old = _observations[pending]; _observations[pending] = old with { NextPullTicks = pull }; }
            if (!await enumerator.MoveNextAsync().ConfigureAwait(false)) { InputExhaustedTicks = _clock.GetTimestamp(); yield break; }
            var frame = enumerator.Current; if (frame.Length is < 2 or > 2560 || frame.Length % 2 != 0) throw new PlanValidationException("audio_frame_invalid");
            cumulative = checked(cumulative + frame.Length / 2); if (cumulative > 28_800_000) throw new PlanValidationException("audio_duration_invalid");
            var delta = ((BigInteger)cumulative * _clock.Frequency + 15_999) / 16_000; if (delta > long.MaxValue - origin) throw new PlanValidationException("clock_range_invalid");
            var target = origin + (long)delta; await _clock.DelayUntilAsync(target, cancellationToken).ConfigureAwait(false); var release = _clock.GetTimestamp();
            _observations.Add(new(pull, target, release, release, cumulative)); pending = _observations.Count - 1; yield return frame;
        }
    }
}

internal sealed class StopwatchMeasureClock : IMeasureClock
{
    internal static readonly StopwatchMeasureClock Instance = new();
    public long Frequency => Stopwatch.Frequency;
    public long GetTimestamp() => Stopwatch.GetTimestamp();
    public async ValueTask DelayUntilAsync(long targetTicks, CancellationToken cancellationToken)
    {
        while (true)
        {
            var remaining = targetTicks - Stopwatch.GetTimestamp(); if (remaining <= 0) return;
            var milliseconds = (long)(((BigInteger)remaining * 1000) / Stopwatch.Frequency);
            if (milliseconds > 1) await Task.Delay(TimeSpan.FromMilliseconds(milliseconds - 1), cancellationToken).ConfigureAwait(false); else await Task.Yield();
        }
    }
}
