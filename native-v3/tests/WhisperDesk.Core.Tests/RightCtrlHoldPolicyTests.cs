using WhisperDesk.Core;
using Xunit;

namespace WhisperDesk.Core.Tests;

public sealed class RightCtrlHoldPolicyTests
{
    private const int Selected = 29;
    private const int LeftCtrl = 30;
    private const int LetterC = 46;

    [Fact]
    public void RecommendedMaximumComesFromCaptureCapacityAndDurationsUseWholePositiveMilliseconds()
    {
        Assert.Equal(TimeSpan.FromSeconds(1_800), RightCtrlHoldPolicy.RecommendedMaximumGestureDuration);
        Assert.Throws<ArgumentOutOfRangeException>(() => new RightCtrlHoldPolicy(TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RightCtrlHoldPolicy(TimeSpan.FromTicks(1)));

        _ = new RightCtrlHoldPolicy(TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    public void ResetCopiesSeedAndInvalidSlotsFailClosedWithinFixedOccupancy()
    {
        var slots = new[] { LetterC };
        var policy = CreatePolicy();
        policy.Reset(1, new KeyOccupancy(slots));
        slots[0] = LeftCtrl;

        Assert.Equal(RightCtrlHoldState.Unarmed, policy.State);
        Assert.Equal(RightCtrlHoldEffectKind.None, policy.Observe(Up(1, Selected, RightCtrlKeyIdentity.Selected), 10, 4, true).Kind);
        Assert.Equal(RightCtrlHoldEffectKind.None, policy.Observe(Up(1, LetterC, RightCtrlKeyIdentity.Other), 11, 4, true).Kind);
        Assert.Equal(RightCtrlHoldState.Ready, policy.State);

        var invalid = policy.Reset(2, new KeyOccupancy(0, 255, 256));
        Assert.Equal(RightCtrlHoldEffectKind.SourceUnavailable, invalid.Kind);
        Assert.Equal(RightCtrlHoldState.Unavailable, policy.State);
    }

    [Fact]
    public void StartupAndRecoveryRequireWitnessedCurrentEpochSelectedUp()
    {
        var policy = CreatePolicy();
        policy.Reset(7, new KeyOccupancy());

        Assert.Equal(RightCtrlHoldEffectKind.None, policy.Observe(Up(6, Selected, RightCtrlKeyIdentity.Selected), 1, 99, true).Kind);
        Assert.Equal(RightCtrlHoldState.Unarmed, policy.State);
        Assert.Equal(RightCtrlHoldEffectKind.None, policy.Observe(Up(7, Selected, RightCtrlKeyIdentity.Selected), 2, 99, true).Kind);
        Assert.Equal(RightCtrlHoldState.Ready, policy.State);

        var press = policy.Observe(Down(7, Selected, RightCtrlKeyIdentity.Selected), 3, 99, true);
        Assert.Equal(RightCtrlHoldEffectKind.Press, press.Kind);
        Assert.Equal(7, press.Receipt!.Epoch);
        Assert.Equal(99, press.Receipt.AdmissionGeneration);
    }

    [Fact]
    public void PreheldOtherBlocksSelectedAndLiftingOtherDoesNotStartHeldStroke()
    {
        var policy = ReadyPolicy();

        policy.Observe(Down(1, LeftCtrl, RightCtrlKeyIdentity.Other), 10, 1, true);
        Assert.Equal(RightCtrlHoldEffectKind.None, policy.Observe(Down(1, Selected, RightCtrlKeyIdentity.Selected), 11, 1, true).Kind);
        Assert.Equal(RightCtrlHoldState.BlockedUntilUp, policy.State);
        Assert.Equal(RightCtrlHoldEffectKind.None, policy.Observe(Up(1, LeftCtrl, RightCtrlKeyIdentity.Other), 12, 1, true).Kind);
        Assert.Equal(RightCtrlHoldState.BlockedUntilUp, policy.State);
        Assert.Null(policy.LatestReceipt);

        policy.Observe(Up(1, Selected, RightCtrlKeyIdentity.Selected), 13, 1, true);
        Assert.Equal(RightCtrlHoldState.Ready, policy.State);
    }

    [Fact]
    public void OtherDownAfterSelectedCancelsWithoutStartingAgainWhenOtherLifts()
    {
        var policy = ReadyPolicy();
        var press = policy.Observe(Down(1, Selected, RightCtrlKeyIdentity.Selected), 10, 1, true);

        var cancelled = policy.Observe(Down(1, LetterC, RightCtrlKeyIdentity.Other), 11, 1, true);

        Assert.Equal(RightCtrlHoldEffectKind.End, cancelled.Kind);
        Assert.Same(press.Receipt, cancelled.Receipt);
        AssertEnd(cancelled.Receipt!, RightCtrlHoldEndKind.Cancelled, RightCtrlCancelReason.Combination);
        Assert.Equal(RightCtrlHoldState.BlockedUntilUp, policy.State);
        Assert.Equal(RightCtrlHoldEffectKind.None, policy.Observe(Up(1, LetterC, RightCtrlKeyIdentity.Other), 12, 1, true).Kind);
        Assert.Equal(RightCtrlHoldState.BlockedUntilUp, policy.State);
        policy.Observe(Up(1, Selected, RightCtrlKeyIdentity.Selected), 13, 1, true);
        Assert.Equal(RightCtrlHoldState.Ready, policy.State);
    }

    [Fact]
    public void SelectedRepeatNeverMintsReceiptOrExtendsDeadline()
    {
        var policy = ReadyPolicy(TimeSpan.FromMilliseconds(100));
        var press = policy.Observe(Down(1, Selected, RightCtrlKeyIdentity.Selected), 1_000, 8, true);

        Assert.Equal(RightCtrlHoldEffectKind.None,
            policy.Observe(Down(1, Selected, RightCtrlKeyIdentity.Selected), 1_099, 8, true).Kind);
        Assert.Same(press.Receipt, policy.LatestReceipt);
        var deadline = policy.CheckEvidence(new(1, RightCtrlEvidenceKind.SelectedDown), 1_100);
        Assert.Equal(RightCtrlHoldEffectKind.End, deadline.Kind);
        AssertEnd(press.Receipt!, RightCtrlHoldEndKind.Cancelled, RightCtrlCancelReason.Deadline);
    }

    [Fact]
    public void InjectedSelectedNeverArmsStartsOrFinishesAndInjectedOtherOccupies()
    {
        var policy = CreatePolicy();
        policy.Reset(1, new KeyOccupancy());

        Assert.Equal(RightCtrlHoldEffectKind.SourceUnavailable,
            policy.Observe(Up(1, Selected, RightCtrlKeyIdentity.Selected, injected: true), 1, 1, true).Kind);
        Assert.Equal(RightCtrlHoldState.Unavailable, policy.State);

        policy.Reset(2, new KeyOccupancy());
        policy.Observe(Up(2, Selected, RightCtrlKeyIdentity.Selected), 2, 1, true);
        policy.Observe(Down(2, LetterC, RightCtrlKeyIdentity.Other, injected: true), 3, 1, true);
        Assert.Equal(RightCtrlHoldEffectKind.None,
            policy.Observe(Down(2, Selected, RightCtrlKeyIdentity.Selected), 4, 1, true).Kind);
        Assert.Equal(RightCtrlHoldState.BlockedUntilUp, policy.State);

        policy.Observe(Up(2, Selected, RightCtrlKeyIdentity.Selected), 5, 1, true);
        policy.Observe(Up(2, LetterC, RightCtrlKeyIdentity.Other, injected: true), 6, 1, true);
        Assert.Equal(RightCtrlHoldState.Ready, policy.State);
    }

    [Theory]
    [InlineData(-1, RightCtrlKeyIdentity.Selected)]
    [InlineData(256, RightCtrlKeyIdentity.Other)]
    [InlineData(29, RightCtrlKeyIdentity.Ambiguous)]
    public void UnknownOrAmbiguousIdentityFailsClosed(int slot, RightCtrlKeyIdentity identity)
    {
        var policy = ReadyPolicy();

        var effect = policy.Observe(Down(1, slot, identity), 10, 1, true);

        Assert.Equal(RightCtrlHoldEffectKind.SourceUnavailable, effect.Kind);
        Assert.Equal(RightCtrlHoldState.Unavailable, policy.State);
    }

    [Fact]
    public void UnexpectedOtherUpCancelsHeldReceiptAsLostEvidence()
    {
        var policy = ReadyPolicy();
        var receipt = policy.Observe(Down(1, Selected, RightCtrlKeyIdentity.Selected), 10, 1, true).Receipt!;

        var effect = policy.Observe(Up(1, LetterC, RightCtrlKeyIdentity.Other), 11, 1, true);

        Assert.Equal(RightCtrlHoldEffectKind.End, effect.Kind);
        AssertEnd(receipt, RightCtrlHoldEndKind.Cancelled, RightCtrlCancelReason.EvidenceLost);
        Assert.Equal(RightCtrlHoldState.Unavailable, policy.State);
    }

    [Fact]
    public void OnlyExplicitConsistentSelectedUpProducesRelease()
    {
        var explicitPolicy = ReadyPolicy();
        var released = explicitPolicy.Observe(Down(1, Selected, RightCtrlKeyIdentity.Selected), 10, 1, true).Receipt!;
        Assert.Equal(RightCtrlHoldEffectKind.End,
            explicitPolicy.Observe(Up(1, Selected, RightCtrlKeyIdentity.Selected), 11, 1, true).Kind);
        AssertEnd(released, RightCtrlHoldEndKind.Released, RightCtrlCancelReason.None);

        var sampledPolicy = ReadyPolicy();
        var sampled = sampledPolicy.Observe(Down(1, Selected, RightCtrlKeyIdentity.Selected), 10, 1, true).Receipt!;
        var sampledEffect = sampledPolicy.CheckEvidence(new(1, RightCtrlEvidenceKind.SelectedUp), 11);
        Assert.Equal(RightCtrlHoldEffectKind.End, sampledEffect.Kind);
        AssertEnd(sampled, RightCtrlHoldEndKind.Cancelled, RightCtrlCancelReason.EvidenceLost);
    }

    [Fact]
    public void EvidenceBeforeDeadlineContinuesButRegressionCancels()
    {
        var policy = ReadyPolicy(TimeSpan.FromMilliseconds(100));
        var receipt = policy.Observe(Down(1, Selected, RightCtrlKeyIdentity.Selected), 100, 1, true).Receipt!;

        Assert.Equal(RightCtrlHoldEffectKind.None,
            policy.CheckEvidence(new(1, RightCtrlEvidenceKind.SelectedDown), 199).Kind);
        var regressed = policy.CheckEvidence(new(1, RightCtrlEvidenceKind.SelectedDown), 198);

        Assert.Equal(RightCtrlHoldEffectKind.End, regressed.Kind);
        AssertEnd(receipt, RightCtrlHoldEndKind.Cancelled, RightCtrlCancelReason.EvidenceLost);
    }

    [Fact]
    public void DeadlineComparisonDoesNotOverflowAcrossSignedClockRange()
    {
        var policy = CreatePolicy(TimeSpan.FromMilliseconds(100));
        policy.Reset(1, new KeyOccupancy());
        policy.Observe(Up(1, Selected, RightCtrlKeyIdentity.Selected), long.MinValue, 1, true);
        var receipt = policy.Observe(
            Down(1, Selected, RightCtrlKeyIdentity.Selected), long.MinValue + 1, 1, true).Receipt!;

        var effect = policy.CheckEvidence(new(1, RightCtrlEvidenceKind.SelectedDown), long.MaxValue);

        Assert.Equal(RightCtrlHoldEffectKind.End, effect.Kind);
        AssertEnd(receipt, RightCtrlHoldEndKind.Cancelled, RightCtrlCancelReason.Deadline);
    }

    [Theory]
    [InlineData(RightCtrlEvidenceKind.SelectedUp)]
    [InlineData(RightCtrlEvidenceKind.Uncertain)]
    [InlineData(RightCtrlEvidenceKind.SourceLost)]
    [InlineData(RightCtrlEvidenceKind.Saturated)]
    public void UnusableSampledEvidenceCancelsAndNeverReleases(RightCtrlEvidenceKind evidence)
    {
        var policy = ReadyPolicy();
        var receipt = policy.Observe(Down(1, Selected, RightCtrlKeyIdentity.Selected), 10, 1, true).Receipt!;

        var effect = policy.CheckEvidence(new(1, evidence), 11);

        Assert.Equal(RightCtrlHoldEffectKind.End, effect.Kind);
        AssertEnd(receipt, RightCtrlHoldEndKind.Cancelled, RightCtrlCancelReason.EvidenceLost);
    }

    [Fact]
    public void ResetRevokesPriorReceiptAndOldEpochCannotAffectNewEpoch()
    {
        var policy = ReadyPolicy();
        var old = policy.Observe(Down(1, Selected, RightCtrlKeyIdentity.Selected), 10, 40, true).Receipt!;

        var reset = policy.Reset(2, new KeyOccupancy());

        Assert.Equal(RightCtrlHoldEffectKind.End, reset.Kind);
        AssertEnd(old, RightCtrlHoldEndKind.Cancelled, RightCtrlCancelReason.Lifecycle);
        Assert.Equal(RightCtrlHoldEffectKind.None,
            policy.Observe(Up(1, Selected, RightCtrlKeyIdentity.Selected), 11, 999, true).Kind);
        Assert.Equal(RightCtrlHoldState.Unarmed, policy.State);
        policy.Observe(Up(2, Selected, RightCtrlKeyIdentity.Selected), 12, 41, true);
        Assert.Equal(RightCtrlHoldState.Ready, policy.State);
    }

    [Fact]
    public void AdmissionFailureBlocksStrokeAndManualVersusDisabledHaveDistinctRecovery()
    {
        var denied = ReadyPolicy();
        Assert.Equal(RightCtrlHoldEffectKind.None,
            denied.Observe(Down(1, Selected, RightCtrlKeyIdentity.Selected), 10, 1, canStart: false).Kind);
        Assert.Equal(RightCtrlHoldState.BlockedUntilUp, denied.State);

        var manual = ReadyPolicy();
        var manualReceipt = manual.Observe(Down(1, Selected, RightCtrlKeyIdentity.Selected), 10, 1, true).Receipt!;
        Assert.Equal(RightCtrlHoldEffectKind.End, manual.Cancel(RightCtrlCancelReason.Manual).Kind);
        AssertEnd(manualReceipt, RightCtrlHoldEndKind.Cancelled, RightCtrlCancelReason.Manual);
        manual.Observe(Up(1, Selected, RightCtrlKeyIdentity.Selected), 11, 1, true);
        Assert.Equal(RightCtrlHoldState.Ready, manual.State);

        var disabled = ReadyPolicy();
        disabled.Observe(Down(1, Selected, RightCtrlKeyIdentity.Selected), 10, 1, true);
        disabled.Cancel(RightCtrlCancelReason.Disabled);
        disabled.Observe(Up(1, Selected, RightCtrlKeyIdentity.Selected), 11, 1, true);
        Assert.Equal(RightCtrlHoldState.Unavailable, disabled.State);
        disabled.Reset(2, new KeyOccupancy());
        disabled.Observe(Up(2, Selected, RightCtrlKeyIdentity.Selected), 12, 2, true);
        Assert.Equal(RightCtrlHoldState.Ready, disabled.State);
    }

    [Fact]
    public void ExternallyCancelledOtherDownRemainsOccupiedThroughBlockedStrokeAndFreshRecovery()
    {
        var policy = ReadyPolicy();
        var cancelled = policy.Observe(
            Down(1, Selected, RightCtrlKeyIdentity.Selected), 10, 1, true).Receipt!;
        Assert.True(cancelled.Cancel(RightCtrlCancelReason.EvidenceLost));

        var terminal = policy.Observe(Down(1, LetterC, RightCtrlKeyIdentity.Other), 11, 1, true);

        Assert.Equal(RightCtrlHoldEffectKind.End, terminal.Kind);
        Assert.Same(cancelled, terminal.Receipt);
        AssertEnd(cancelled, RightCtrlHoldEndKind.Cancelled, RightCtrlCancelReason.EvidenceLost);
        Assert.True(cancelled.TryConsumeEnd(out var consumed));
        Assert.Equal(RightCtrlHoldEndKind.Cancelled, consumed.Kind);
        Assert.Equal(RightCtrlHoldEffectKind.None,
            policy.Observe(Up(1, Selected, RightCtrlKeyIdentity.Selected), 12, 1, true).Kind);
        Assert.Equal(RightCtrlHoldEffectKind.None,
            policy.Observe(Down(1, Selected, RightCtrlKeyIdentity.Selected), 13, 1, true).Kind);
        Assert.Equal(RightCtrlHoldState.BlockedUntilUp, policy.State);
        Assert.Equal(RightCtrlHoldEffectKind.None,
            policy.Observe(Up(1, LetterC, RightCtrlKeyIdentity.Other), 14, 1, true).Kind);
        Assert.Equal(RightCtrlHoldState.BlockedUntilUp, policy.State);
        policy.Observe(Up(1, Selected, RightCtrlKeyIdentity.Selected), 15, 1, true);
        Assert.Equal(RightCtrlHoldState.Ready, policy.State);

        var fresh = policy.Observe(Down(1, Selected, RightCtrlKeyIdentity.Selected), 16, 2, true);
        Assert.Equal(RightCtrlHoldEffectKind.Press, fresh.Kind);
        Assert.NotSame(cancelled, fresh.Receipt);
    }

    [Fact]
    public void ExactDeadlineOtherDownRemainsOccupiedThroughBlockedStrokeAndFreshRecovery()
    {
        var policy = ReadyPolicy(TimeSpan.FromMilliseconds(100));
        var cancelled = policy.Observe(
            Down(1, Selected, RightCtrlKeyIdentity.Selected), 10, 1, true).Receipt!;

        var terminal = policy.Observe(Down(1, LetterC, RightCtrlKeyIdentity.Other), 110, 1, true);

        Assert.Equal(RightCtrlHoldEffectKind.End, terminal.Kind);
        Assert.Same(cancelled, terminal.Receipt);
        AssertEnd(cancelled, RightCtrlHoldEndKind.Cancelled, RightCtrlCancelReason.Deadline);
        Assert.True(cancelled.TryConsumeEnd(out var consumed));
        Assert.Equal(RightCtrlHoldEndKind.Cancelled, consumed.Kind);
        policy.Observe(Up(1, Selected, RightCtrlKeyIdentity.Selected), 111, 1, true);
        Assert.Equal(RightCtrlHoldEffectKind.None,
            policy.Observe(Down(1, Selected, RightCtrlKeyIdentity.Selected), 112, 1, true).Kind);
        Assert.Equal(RightCtrlHoldState.BlockedUntilUp, policy.State);
        policy.Observe(Up(1, LetterC, RightCtrlKeyIdentity.Other), 113, 1, true);
        Assert.Equal(RightCtrlHoldState.BlockedUntilUp, policy.State);
        policy.Observe(Up(1, Selected, RightCtrlKeyIdentity.Selected), 114, 1, true);
        Assert.Equal(RightCtrlHoldState.Ready, policy.State);

        var fresh = policy.Observe(Down(1, Selected, RightCtrlKeyIdentity.Selected), 115, 2, true);
        Assert.Equal(RightCtrlHoldEffectKind.Press, fresh.Kind);
        Assert.NotSame(cancelled, fresh.Receipt);
    }

    [Fact]
    public void ExternallyCancelledCurrentSelectedUpRecoversButStaysCancelled()
    {
        var policy = ReadyPolicy();
        var cancelled = policy.Observe(
            Down(1, Selected, RightCtrlKeyIdentity.Selected), 10, 1, true).Receipt!;
        Assert.True(cancelled.Cancel(RightCtrlCancelReason.EvidenceLost));

        var terminal = policy.Observe(Up(1, Selected, RightCtrlKeyIdentity.Selected), 11, 1, true);

        Assert.Equal(RightCtrlHoldEffectKind.End, terminal.Kind);
        Assert.Same(cancelled, terminal.Receipt);
        AssertEnd(cancelled, RightCtrlHoldEndKind.Cancelled, RightCtrlCancelReason.EvidenceLost);
        Assert.Equal(RightCtrlHoldState.Ready, policy.State);
        Assert.True(cancelled.TryConsumeEnd(out var consumed));
        Assert.Equal(RightCtrlHoldEndKind.Cancelled, consumed.Kind);
        Assert.Equal(RightCtrlHoldEffectKind.Press,
            policy.Observe(Down(1, Selected, RightCtrlKeyIdentity.Selected), 12, 2, true).Kind);
    }

    [Fact]
    public void ExactDeadlineCurrentSelectedUpRecoversButStaysCancelled()
    {
        var policy = ReadyPolicy(TimeSpan.FromMilliseconds(100));
        var cancelled = policy.Observe(
            Down(1, Selected, RightCtrlKeyIdentity.Selected), 10, 1, true).Receipt!;

        var terminal = policy.Observe(Up(1, Selected, RightCtrlKeyIdentity.Selected), 110, 1, true);

        Assert.Equal(RightCtrlHoldEffectKind.End, terminal.Kind);
        Assert.Same(cancelled, terminal.Receipt);
        AssertEnd(cancelled, RightCtrlHoldEndKind.Cancelled, RightCtrlCancelReason.Deadline);
        Assert.Equal(RightCtrlHoldState.Ready, policy.State);
        Assert.True(cancelled.TryConsumeEnd(out var consumed));
        Assert.Equal(RightCtrlHoldEndKind.Cancelled, consumed.Kind);
        Assert.Equal(RightCtrlHoldEffectKind.Press,
            policy.Observe(Down(1, Selected, RightCtrlKeyIdentity.Selected), 111, 2, true).Kind);
    }

    [Fact]
    public void ReceiptConsumesTerminalExactlyOnceAndConsumedDecisionIsImmutable()
    {
        var receipt = new RightCtrlHoldReceipt(4, 9, 17, 1_000);

        Assert.True(receipt.TryRelease());
        Assert.True(receipt.TryConsumeEnd(out var first));
        Assert.Equal(RightCtrlHoldEndKind.Released, first.Kind);
        Assert.Equal(RightCtrlCancelReason.None, first.Reason);
        Assert.False(receipt.TryConsumeEnd(out _));
        Assert.False(receipt.Cancel(RightCtrlCancelReason.EvidenceLost));
        Assert.True(receipt.TryPeekEnd(out var retained));
        Assert.Equal(first, retained);
        Assert.Equal(4, receipt.Epoch);
        Assert.Equal(9, receipt.Sequence);
        Assert.Equal(17, receipt.AdmissionGeneration);
        Assert.Equal(1_000, receipt.StartTimestampMilliseconds);
    }

    [Fact]
    public void CancellationOverridesUnconsumedRelease()
    {
        var receipt = new RightCtrlHoldReceipt(1, 1, 1, 10);

        Assert.True(receipt.TryRelease());
        Assert.True(receipt.Cancel(RightCtrlCancelReason.EvidenceLost));
        Assert.True(receipt.TryConsumeEnd(out var end));
        Assert.Equal(RightCtrlHoldEndKind.Cancelled, end.Kind);
        Assert.Equal(RightCtrlCancelReason.EvidenceLost, end.Reason);
    }

    [Fact]
    public async Task AtomicReleaseAndCancellationContentionEndsCancelledWithoutSleeps()
    {
        var receipt = new RightCtrlHoldReceipt(1, 1, 1, 10);
        var ready = new CountdownEvent(2);
        var start = new ManualResetEventSlim();
        var finished = new CountdownEvent(2);
        var release = Task.Run(() => Race(() => receipt.TryRelease(), ready, start, finished));
        var cancel = Task.Run(() => Race(() => receipt.Cancel(RightCtrlCancelReason.Lifecycle), ready, start, finished));
        var workers = Task.WhenAll(release, cancel);
        var workersSettled = false;

        try
        {
            Assert.True(ready.Wait(TimeSpan.FromSeconds(5)));
            start.Set();
            Assert.True(finished.Wait(TimeSpan.FromSeconds(5)));
            await workers.WaitAsync(TimeSpan.FromSeconds(5));
            workersSettled = true;
        }
        finally
        {
            start.Set();
            if (!workersSettled)
            {
                try { await workers.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (TimeoutException) { }
                catch { }
                workersSettled = workers.IsCompleted;
            }
            if (workersSettled)
            {
                finished.Dispose();
                start.Dispose();
                ready.Dispose();
            }
        }

        Assert.True(workersSettled, "Receipt contention workers did not settle within the bounded cleanup window; gates were retained safely.");
        Assert.True(receipt.TryConsumeEnd(out var end));
        Assert.Equal(RightCtrlHoldEndKind.Cancelled, end.Kind);
        Assert.Equal(RightCtrlCancelReason.Lifecycle, end.Reason);
    }

    private static void Race(Action action, CountdownEvent ready, ManualResetEventSlim start, CountdownEvent finished)
    {
        ready.Signal();
        try
        {
            start.Wait();
            action();
        }
        finally
        {
            finished.Signal();
        }
    }

    private static RightCtrlHoldPolicy CreatePolicy(TimeSpan? duration = null) =>
        new(duration ?? TimeSpan.FromSeconds(5));

    private static RightCtrlHoldPolicy ReadyPolicy(TimeSpan? duration = null)
    {
        var policy = CreatePolicy(duration);
        policy.Reset(1, new KeyOccupancy());
        policy.Observe(Up(1, Selected, RightCtrlKeyIdentity.Selected), 0, 1, true);
        return policy;
    }

    private static RightCtrlKeyTransition Down(long epoch, int slot, RightCtrlKeyIdentity identity, bool injected = false) =>
        new(epoch, slot, RightCtrlKeyDirection.Down, identity, injected);

    private static RightCtrlKeyTransition Up(long epoch, int slot, RightCtrlKeyIdentity identity, bool injected = false) =>
        new(epoch, slot, RightCtrlKeyDirection.Up, identity, injected);

    private static void AssertEnd(RightCtrlHoldReceipt receipt, RightCtrlHoldEndKind kind, RightCtrlCancelReason reason)
    {
        Assert.True(receipt.TryPeekEnd(out var end));
        Assert.Equal(kind, end.Kind);
        Assert.Equal(reason, end.Reason);
    }
}
