using WhisperDesk.Core;
using WhisperDesk_App;
using Xunit;

namespace WhisperDesk.Windows.Tests;

public sealed class RecorderIndicatorStateTests
{
    [Fact]
    public void RecordingOffersExactStopAndCancelCommands()
    {
        var snapshot = Active(SessionState.Recording) with { Elapsed = TimeSpan.FromSeconds(125) };

        var state = RecorderIndicatorState.Build(snapshot);

        Assert.True(state.Visible);
        Assert.True(state.ShowMeter);
        Assert.Equal("02:05", state.Elapsed);
        Assert.Equal(RecorderIndicatorAction.Stop, state.Primary!.Action);
        Assert.Equal(snapshot.RecordingId, state.Primary.RecordingId);
        Assert.Equal(snapshot.AttemptId, state.Primary.AttemptId);
        Assert.Equal(RecorderIndicatorAction.Cancel, state.Secondary!.Action);
        Assert.True(RecorderIndicatorState.Allows(state.Primary, snapshot));
        Assert.True(RecorderIndicatorState.Allows(state.Secondary, snapshot));
    }

    [Fact]
    public void StaleRecordingOrAttemptIdentityRejectsStopAndCancel()
    {
        var original = Active(SessionState.Recording);
        var state = RecorderIndicatorState.Build(original);
        var newerRecording = original with { RecordingId = Guid.NewGuid(), Revision = 2 };
        var newerAttempt = original with { AttemptId = Guid.NewGuid(), Revision = 3 };

        Assert.False(RecorderIndicatorState.Allows(state.Primary!, newerRecording));
        Assert.False(RecorderIndicatorState.Allows(state.Secondary!, newerRecording));
        Assert.False(RecorderIndicatorState.Allows(state.Primary!, newerAttempt));
        Assert.False(RecorderIndicatorState.Allows(state.Secondary!, newerAttempt));
    }

    [Fact]
    public void SameAttemptStopCannotCrossIntoProcessingOrCompletedState()
    {
        var recording = Active(SessionState.Recording);
        var stop = RecorderIndicatorState.Build(recording).Primary!;

        Assert.False(RecorderIndicatorState.Allows(stop,
            recording with { State = SessionState.Transcribing, Revision = 2 }));
        Assert.False(RecorderIndicatorState.Allows(stop,
            recording with { State = SessionState.Completed, Revision = 3, HistorySaved = true }));
    }

    [Fact]
    public void SameAttemptCancelCannotCrossIntoErrorOrRetainedReviewState()
    {
        var recording = Active(SessionState.Recording);
        var cancel = RecorderIndicatorState.Build(recording).Secondary!;
        var retained = recording with
        {
            State = SessionState.Error,
            Revision = 2,
            Capture = Capture(),
            Recovery = new(RecorderRecoveryAction.None, false, AudioRetained: true)
        };

        Assert.False(RecorderIndicatorState.Allows(cancel, retained));
    }

    [Fact]
    public void PreparationCancelRequiresCurrentRevisionAndDisappearsAfterCancellation()
    {
        var idle = new RecorderSnapshot(null, null, SessionState.Idle, 1);
        var state = RecorderIndicatorState.Build(idle, preparationRevision: 41);

        Assert.True(state.Visible);
        Assert.Equal(RecorderIndicatorAction.Cancel, state.Primary!.Action);
        Assert.Equal(41, state.Primary.PreparationRevision);
        Assert.True(RecorderIndicatorState.Allows(state.Primary, idle, 41));
        Assert.False(RecorderIndicatorState.Allows(state.Primary, idle, 42));
        Assert.False(RecorderIndicatorState.Allows(state.Primary, idle, 41, preparationCancelled: true));
        Assert.Null(RecorderIndicatorState.Build(idle, 41, preparationCancelled: true).Primary);
    }

    [Fact]
    public void CompletedSavedWithoutCaptureIsHidden()
    {
        var state = RecorderIndicatorState.Build(new RecorderSnapshot(
            Guid.NewGuid(), Guid.NewGuid(), SessionState.Completed, 1,
            FinalText: "saved", HistorySaved: true));

        Assert.False(state.Visible);
        Assert.Null(state.Primary);
        Assert.False(state.Attention);
    }

    [Theory]
    [InlineData(SessionState.Error, RecorderCompletionReason.None, false)]
    [InlineData(SessionState.Completed, RecorderCompletionReason.NoSpeech, true)]
    public void ErrorOrRetainedNoSpeechIsReviewOnly(
        SessionState recorderState, RecorderCompletionReason completionReason, bool retained)
    {
        var capture = retained ? Capture() : null;
        var snapshot = new RecorderSnapshot(Guid.NewGuid(), Guid.NewGuid(), recorderState, 1,
            Capture: capture, CompletionReason: completionReason,
            Recovery: retained ? new(RecorderRecoveryAction.None, false, AudioRetained: true) : null);

        var state = RecorderIndicatorState.Build(snapshot);

        Assert.True(state.Visible);
        Assert.True(state.Attention);
        Assert.Equal(RecorderIndicatorAction.Review, state.Primary!.Action);
        Assert.Null(state.Secondary);
        Assert.Equal(retained ? "No speech detected" : "Recording needs attention", state.Label);
        Assert.Equal(retained ? "Review" : "Details", state.PrimaryLabel);
    }

    [Theory]
    [InlineData(DictationDeliveryState.Pending, "Inserting…")]
    [InlineData(DictationDeliveryState.Confirmed, "Inserted")]
    [InlineData(DictationDeliveryState.Unconfirmed, "Insertion unconfirmed — check the field")]
    public void MatchingDeliveryOutcomeIsVisibleWithoutAction(DictationDeliveryState outcome, string label)
    {
        var snapshot = Active(SessionState.Completed) with { FinalText = "final text", Message = null };
        var delivery = new DictationDeliverySnapshot(snapshot.RecordingId!.Value, snapshot.AttemptId!.Value,
            Guid.NewGuid(), 4, outcome);

        var state = RecorderIndicatorState.Build(snapshot, delivery: delivery);

        Assert.True(state.Visible); Assert.Equal(label, state.Label);
        Assert.Null(state.Primary); Assert.Null(state.Secondary); Assert.False(state.Attention);
        Assert.False(RecorderIndicatorState.Allows(new(RecorderIndicatorAction.Review,
            snapshot.RecordingId, snapshot.AttemptId), snapshot, delivery: delivery));
    }

    [Fact]
    public void FinalBeforeHistorySaveIsTransientAndStaleDeliveryIsIgnored()
    {
        var snapshot = Active(SessionState.Completed) with { FinalText = "final text", Message = null };
        var stale = new DictationDeliverySnapshot(snapshot.RecordingId!.Value, Guid.NewGuid(), Guid.NewGuid(), 1,
            DictationDeliveryState.Confirmed);

        Assert.False(RecorderIndicatorState.Build(snapshot).Visible);
        Assert.False(RecorderIndicatorState.Build(snapshot, delivery: stale).Visible);
    }

    [Fact]
    public void RecoveryErrorTakesPrecedenceOverMatchingDeliveryOutcome()
    {
        var snapshot = Active(SessionState.Error) with
        {
            FinalText = "final text", Capture = Capture(), Message = "The recording failed."
        };
        var delivery = new DictationDeliverySnapshot(snapshot.RecordingId!.Value, snapshot.AttemptId!.Value,
            Guid.NewGuid(), 2, DictationDeliveryState.Confirmed);

        var state = RecorderIndicatorState.Build(snapshot, delivery: delivery);

        Assert.Equal("Recording needs attention", state.Label);
        Assert.Equal(RecorderIndicatorAction.Review, state.Primary!.Action);
        Assert.Equal("Details", state.PrimaryLabel);
        Assert.True(state.Attention);
    }

    [Theory]
    [InlineData(DictationDeliveryState.ManualCopy, false, "Saving transcript…")]
    [InlineData(DictationDeliveryState.ManualCopy, true, "Saved — available in Clipboard")]
    [InlineData(DictationDeliveryState.Refused, false, "Couldn’t insert here — text available")]
    [InlineData(DictationDeliveryState.Refused, true, "Couldn’t insert here — text saved")]
    [InlineData(DictationDeliveryState.Cancelled, false, "Saving transcript…")]
    [InlineData(DictationDeliveryState.Cancelled, true, "Text available in History")]
    public void DeliveryLabelsReflectHistoryPersistence(DictationDeliveryState outcome, bool saved, string label)
    {
        var snapshot = Active(SessionState.Completed) with { FinalText = "final text", HistorySaved = saved };
        var delivery = new DictationDeliverySnapshot(snapshot.RecordingId!.Value, snapshot.AttemptId!.Value,
            Guid.NewGuid(), 3, outcome);

        var state = RecorderIndicatorState.Build(snapshot, delivery: delivery);

        Assert.True(state.Visible); Assert.Equal(label, state.Label); Assert.False(state.Attention);
        Assert.Null(state.Primary); Assert.Null(state.Secondary);
    }

    [Fact]
    public void CancellingHasNoCommands()
    {
        var state = RecorderIndicatorState.Build(Active(SessionState.Cancelling));

        Assert.True(state.Visible);
        Assert.Equal("Stopping\u2026", state.Label);
        Assert.Null(state.Primary);
        Assert.Null(state.Secondary);
    }

    [Theory]
    [InlineData(RecorderRecoveryAction.Cleanup)]
    [InlineData(RecorderRecoveryAction.Discard)]
    public void ReservedCleanupOrDiscardHasNoCancelCommand(RecorderRecoveryAction action)
    {
        var snapshot = Active(SessionState.Error) with
        {
            Recovery = new(action, true, Revision: Guid.NewGuid(), AudioRetained: true)
        };

        var state = RecorderIndicatorState.Build(snapshot);

        Assert.True(state.Visible);
        Assert.Equal("Stopping\u2026", state.Label);
        Assert.Null(state.Primary);
        Assert.Null(state.Secondary);
    }

    [Fact]
    public void TranscriptionAndReservedRetryAreProcessingWithExactCancelIdentity()
    {
        var transcribing = Active(SessionState.Transcribing);
        var normal = RecorderIndicatorState.Build(transcribing);
        Assert.Equal("Processing\u2026", normal.Label);
        Assert.Equal(RecorderIndicatorAction.Cancel, normal.Primary!.Action);

        var recoveryRevision = Guid.NewGuid();
        var retrying = transcribing with
        {
            State = SessionState.Error,
            Recovery = new(RecorderRecoveryAction.Retry, true, Revision: recoveryRevision, AudioRetained: true)
        };
        var retry = RecorderIndicatorState.Build(retrying);
        Assert.Equal("Processing\u2026", retry.Label);
        Assert.Equal(RecorderIndicatorAction.Cancel, retry.Primary!.Action);
        Assert.Equal(recoveryRevision, retry.Primary.RecoveryRevision);
        Assert.True(RecorderIndicatorState.Allows(retry.Primary, retrying));
        Assert.False(RecorderIndicatorState.Allows(retry.Primary,
            retrying with { Recovery = retrying.Recovery! with { Revision = Guid.NewGuid() } }));
    }

    [Theory]
    [InlineData(96u, 400, 92, 16)]
    [InlineData(144u, 600, 138, 24)]
    [InlineData(192u, 800, 184, 32)]
    public void BoundsScaleAtCommonDpiAndRemainInsideNegativeCoordinateMonitor(
        uint dpi, int expectedWidth, int expectedHeight, int expectedMargin)
    {
        const int workX = -1920, workY = -1080, workWidth = 1600, workHeight = 900;

        var bounds = IndicatorBounds.Place(workX, workY, workWidth, workHeight, dpi);

        Assert.Equal(expectedWidth, bounds.Width);
        Assert.Equal(expectedHeight, bounds.Height);
        Assert.Equal(workX + (workWidth - expectedWidth) / 2, bounds.X);
        Assert.Equal(workY + workHeight - expectedHeight - expectedMargin, bounds.Y);
        AssertContained(bounds, workX, workY, workWidth, workHeight);
    }

    [Fact]
    public void BoundsCollapseToSmallWorkAreaWithoutEscapingIt()
    {
        const int workX = -37, workY = 19, workWidth = 50, workHeight = 40;

        var bounds = IndicatorBounds.Place(workX, workY, workWidth, workHeight, 192);

        Assert.Equal(new IndicatorBounds(workX, workY, workWidth, workHeight), bounds);
        AssertContained(bounds, workX, workY, workWidth, workHeight);
    }

    private static RecorderSnapshot Active(SessionState state) =>
        new(Guid.NewGuid(), Guid.NewGuid(), state, 1);

    private static CaptureResult Capture() => new(Guid.NewGuid(), CaptureOutcome.Complete,
        new("synthetic.wav", 1, 2), 80, 80, true, null);

    private static void AssertContained(IndicatorBounds bounds,
        int workX, int workY, int workWidth, int workHeight)
    {
        Assert.InRange(bounds.X, workX, workX + workWidth - bounds.Width);
        Assert.InRange(bounds.Y, workY, workY + workHeight - bounds.Height);
        Assert.True(bounds.X + bounds.Width <= workX + workWidth);
        Assert.True(bounds.Y + bounds.Height <= workY + workHeight);
    }
}
