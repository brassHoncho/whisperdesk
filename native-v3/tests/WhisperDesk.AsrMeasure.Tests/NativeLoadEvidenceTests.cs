using System.Text.Json;
using WhisperDesk.Core;

namespace WhisperDesk.AsrMeasure.Tests;

public sealed class NativeLoadEvidenceTests
{
    private static readonly Guid Session = Guid.Parse("12345678-1234-1234-1234-123456789abc");
    [Theory]
    [InlineData(10, 27, 1000, "17", "eligible")]
    [InlineData(10, 10, 1000, "0", "eligible")]
    [InlineData(-20, -3, 1000, "17", "eligible")]
    [InlineData(long.MinValue, long.MaxValue, 1, "18446744073709551615000", "eligible")]
    [InlineData(0, 1, 0, null, "clock_order_invalid")]
    [InlineData(0, 1, -1, null, "clock_order_invalid")]
    [InlineData(2, 1, 1000, null, "clock_order_invalid")]
    [InlineData(0, 1, 3, null, "non_decimal_clock")]
    [InlineData(0, 3, 3, "1000", "eligible")]
    [InlineData(0, 1, 40, "25", "eligible")]
    [InlineData(0, 1, 2147483648L, "0.0000004656612873077392578125", "eligible")]
    [InlineData(0, 1, 4294967296L, null, "decimal_range_invalid")]
    [InlineData(0, long.MaxValue, 2147483648L, null, "decimal_range_invalid")]
    public void ExactDerivationWidensBeforeSubtractingAndNeverRounds(long start, long end, long frequency, string? milliseconds, string reason)
    {
        var raw = new NativeLoadObservation(Session, start, end, frequency, false); var evidence = NativeLoadEvidence.Capture(raw, Session);
        Assert.Equal(raw, evidence.Observation); Assert.Equal(milliseconds, evidence.RequestToValidatedLoadedMs); Assert.Equal(reason, evidence.Eligibility);
        NativeLoadEvidence.Validate(evidence, Session, false, "failure");
    }

    [Fact]
    public void AbsentForeignAndIncompleteObservationsStayExplicit()
    {
        Assert.Equal(NativeLoadEvidence.Unavailable("observation_missing"), NativeLoadEvidence.Capture(null, Session));
        var raw = new NativeLoadObservation(Session, -20, null, 1000, null);
        Assert.Equal(new NativeLoadEvidence(raw, null, "load_not_completed"), NativeLoadEvidence.Capture(raw, Session));
        Assert.Equal(NativeLoadEvidence.Unavailable("observation_session_mismatch"), NativeLoadEvidence.Capture(raw, Guid.NewGuid()));
        Assert.Equal(NativeLoadEvidence.Unavailable("observation_session_mismatch"), NativeLoadEvidence.Capture(raw with { SessionId = Guid.Empty }, Session));
        Assert.Throws<PlanValidationException>(() => NativeLoadEvidence.Capture(raw with { ValidatedLoadedTicks = 1 }, Session));
        Assert.Throws<PlanValidationException>(() => NativeLoadEvidence.Capture(raw with { ReusedRecognizer = false }, Session));
    }

    [Fact]
    public void SerializedClaimsMustExactlyMatchRawDerivationAndFailedRowsRemainLegal()
    {
        var evidence = NativeLoadEvidence.Capture(new(Session, 0, 17, 1000, false), Session);
        foreach (var forged in new[] { evidence with { RequestToValidatedLoadedMs = "18" }, evidence with { RequestToValidatedLoadedMs = "17.0" }, evidence with { Eligibility = "clock_order_invalid" }, evidence with { Observation = evidence.Observation! with { SessionId = Guid.Empty } } })
            Assert.Throws<PlanValidationException>(() => NativeLoadEvidence.Validate(forged, Session, false, "failure"));
        Assert.Throws<PlanValidationException>(() => NativeLoadEvidence.Validate(evidence, Session, true, "failure"));
        var mismatch = NativeLoadEvidence.Unavailable("observation_reuse_mismatch"); NativeLoadEvidence.Validate(mismatch, Session, null, "failure");
        Assert.Throws<PlanValidationException>(() => NativeLoadEvidence.Validate(mismatch, Session, null, "success"));
    }

    [Fact]
    public void VersionProjectionKeepsV1ExactAndCountsV2Bytes()
    {
        var item = PrivateRunWriter.NotAttempted("one"); var v1 = PrivateRunWriter.SerializeItem(item, 1); var v2 = PrivateRunWriter.SerializeItem(item, 2);
        using var old = JsonDocument.Parse(v1); using var current = JsonDocument.Parse(v2);
        Assert.False(old.RootElement.TryGetProperty("native_load", out _)); Assert.Equal("not_attempted", current.RootElement.GetProperty("native_load").GetProperty("eligibility").GetString());
        Assert.True(v2.Length > v1.Length); PrivateRunWriter.EnsureFinalBudget(v2.Length * 2, 0, v2.Length);
        Assert.Throws<PlanValidationException>(() => PrivateRunWriter.EnsureFinalBudget(v2.Length * 2 - 1, 0, v2.Length));
        var observed = item with { SessionId = Session, NativeLoad = NativeLoadEvidence.Capture(new(Session, 0, 1, 1000, false), Session) };
        Assert.Throws<PlanValidationException>(() => PrivateRunWriter.SerializeItem(observed, 1));
    }
}
