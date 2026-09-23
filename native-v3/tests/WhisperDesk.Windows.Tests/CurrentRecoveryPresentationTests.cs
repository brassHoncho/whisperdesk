using WhisperDesk.Core;
using WhisperDesk_App;
using Xunit;

namespace WhisperDesk.Windows.Tests;

public sealed class CurrentRecoveryPresentationTests
{
    [Fact]
    public void BusyRecordingIsHiddenUnlessItIsTheOwnedManualRetry()
    {
        var busy = Snapshot(SessionState.Transcribing, capture: Capture(), canRetry: false);

        var ordinary = CurrentRecoveryPresentation.Build(busy, settled: false, admitted: false);
        var retry = CurrentRecoveryPresentation.Build(busy, settled: false, admitted: false, retryRunning: true);

        Assert.False(ordinary.Visible);
        Assert.True(retry.Visible);
        Assert.Equal("Retrying transcription", retry.Heading);
        Assert.False(retry.CanRetry);
        Assert.False(retry.CanDiscard);
    }

    [Fact]
    public void SavedCleanupOffersCleanupButNeverRetry()
    {
        var snapshot = Snapshot(SessionState.Completed, capture: Capture(), canRetry: true) with
        {
            HistorySaved = true,
            FinalText = "saved transcript"
        };

        var view = CurrentRecoveryPresentation.Build(snapshot, settled: true, admitted: true);

        Assert.True(view.Visible);
        Assert.Equal("Current transcript saved; audio cleanup remains", view.Heading);
        Assert.False(view.CanRetry);
        Assert.True(view.CanDiscard);
        Assert.Equal("Finish audio cleanup", view.DiscardLabel);
    }

    [Fact]
    public void UnsavedFinalTextOffersSaveAndUsesSnapshotTranscript()
    {
        var snapshot = Snapshot(SessionState.Error, capture: Capture(), canRetry: true) with
        {
            FinalText = "authoritative final"
        };

        var view = CurrentRecoveryPresentation.Build(snapshot, settled: true, admitted: true);

        Assert.Equal("authoritative final", view.Text);
        Assert.Equal("Transcript ready to save", view.Heading);
        Assert.Equal("Save transcript", view.RetryLabel);
        Assert.True(view.CanRetry);
        Assert.True(view.CanDiscard);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NoSpeechRetryUsesActualCoordinatorAuthority(bool canRetry)
    {
        var snapshot = Snapshot(SessionState.Completed, capture: Capture(), canRetry: canRetry) with
        {
            CompletionReason = RecorderCompletionReason.NoSpeech
        };

        var view = CurrentRecoveryPresentation.Build(snapshot, settled: true, admitted: true);

        Assert.Equal("No speech was detected", view.Heading);
        Assert.Equal(canRetry, view.CanRetry);
    }

    [Fact]
    public void RetainedAudioWithoutRestartEvidenceDoesNotPromiseRestartRecovery()
    {
        var snapshot = Snapshot(SessionState.Error, capture: null, canRetry: false) with
        {
            Recovery = new(RecorderRecoveryAction.None, false, Revision: Guid.NewGuid(),
                AudioRetained: true, RestartAvailable: false)
        };

        var view = CurrentRecoveryPresentation.Build(snapshot, settled: true, admitted: true);

        Assert.True(view.Visible);
        Assert.Equal("An earlier recording is stored locally on this PC.", view.StorageDetail);
        Assert.DoesNotContain("restart", view.StorageDetail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PresentationNeverInventsTextOutsideCurrentSnapshot()
    {
        var staleTextFromAnotherSurface = "stale text box value";
        var snapshot = Snapshot(SessionState.Error, capture: Capture(), canRetry: true) with { FinalText = null };

        var view = CurrentRecoveryPresentation.Build(snapshot, settled: true, admitted: true);

        Assert.Null(view.Text);
        Assert.DoesNotContain(staleTextFromAnotherSurface, view.Detail, StringComparison.Ordinal);
    }

    private static RecorderSnapshot Snapshot(SessionState state, CaptureResult? capture, bool canRetry) =>
        new(Guid.NewGuid(), Guid.NewGuid(), state, 1, Capture: capture, CanRetry: canRetry);
    private static CaptureResult Capture() => new(Guid.NewGuid(), CaptureOutcome.Complete,
        new("synthetic.wav", 1, 2), 80, 80, true, null);
}
