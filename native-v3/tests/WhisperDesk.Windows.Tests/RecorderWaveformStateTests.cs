using WhisperDesk.Core;
using WhisperDesk_App;
using Xunit;

namespace WhisperDesk.Windows.Tests;

public sealed class RecorderWaveformStateTests
{
    private readonly Guid _recordingId = Guid.NewGuid();
    private readonly Guid _attemptId = Guid.NewGuid();

    [Fact]
    public void StartsEmpty()
    {
        var waveform = new RecorderWaveformState();

        Assert.Empty(waveform.Samples);
    }

    [Fact]
    public void AppendsNewAcceptedSamplesAndKeepsOnlyLatestTwentyEight()
    {
        var waveform = new RecorderWaveformState();

        for (var count = 1L; count <= 30; count++)
            waveform.Update(Snapshot(count, count / 30d));

        Assert.Equal(28, waveform.Samples.Count);
        Assert.Equal(3d / 30d, waveform.Samples[0], 8);
        Assert.Equal(1d, waveform.Samples[^1], 8);
    }

    [Fact]
    public void RepeatedAcceptedSampleCountDoesNotAdvance()
    {
        var waveform = new RecorderWaveformState();

        waveform.Update(Snapshot(1, 0.25));
        waveform.Update(Snapshot(1, 0.9));

        Assert.Equal(new[] { 0.25 }, waveform.Samples);
    }

    [Fact]
    public void AcceptedSilenceIsPreservedAsZero()
    {
        var waveform = new RecorderWaveformState();

        waveform.Update(Snapshot(1, 0));

        Assert.Equal(new[] { 0d }, waveform.Samples);
    }

    [Fact]
    public void NewRecordingClearsPreviousSignalBeforeUsingItsSample()
    {
        var waveform = new RecorderWaveformState();
        waveform.Update(Snapshot(1, 0.8));

        waveform.Update(Snapshot(1, 0.2) with { RecordingId = Guid.NewGuid() });

        Assert.Equal(new[] { 0.2 }, waveform.Samples);
    }

    [Fact]
    public void NewAttemptClearsPreviousSignalBeforeUsingItsSample()
    {
        var waveform = new RecorderWaveformState();
        waveform.Update(Snapshot(1, 0.8));

        waveform.Update(Snapshot(1, 0.3) with { AttemptId = Guid.NewGuid() });

        Assert.Equal(new[] { 0.3 }, waveform.Samples);
    }

    [Fact]
    public void AcceptedSampleRollbackClearsHistoryBeforeUsingCurrentSample()
    {
        var waveform = new RecorderWaveformState();
        waveform.Update(Snapshot(4, 0.7));
        waveform.Update(Snapshot(5, 0.8));

        waveform.Update(Snapshot(2, 0.15));

        Assert.Equal(new[] { 0.15 }, waveform.Samples);
    }

    public static TheoryData<SessionState> NonRecordingStates => new()
    {
        SessionState.Idle,
        SessionState.Starting,
        SessionState.Transcribing,
        SessionState.Cancelling,
        SessionState.Completed,
        SessionState.Error
    };

    [Theory]
    [MemberData(nameof(NonRecordingStates))]
    public void EveryNonRecordingStateClearsImmediately(SessionState state)
    {
        var waveform = new RecorderWaveformState();
        waveform.Update(Snapshot(1, 0.8));

        waveform.Update(Snapshot(1, 0.8) with { State = state });

        Assert.Empty(waveform.Samples);
    }

    [Theory]
    [InlineData(double.NaN, 0)]
    [InlineData(double.PositiveInfinity, 0)]
    [InlineData(double.NegativeInfinity, 0)]
    [InlineData(-0.01, 0)]
    [InlineData(1.01, 1)]
    [InlineData(0.45, 0.45)]
    public void AmplitudesAreFiniteAndClamped(double amplitude, double expected)
    {
        var waveform = new RecorderWaveformState();

        waveform.Update(Snapshot(1, amplitude));

        Assert.Equal(expected, waveform.Samples.Single());
    }

    [Fact]
    public void ExposedViewCannotMutateBackingHistory()
    {
        var waveform = new RecorderWaveformState();
        waveform.Update(Snapshot(1, 0.4));
        var view = Assert.IsAssignableFrom<IList<double>>(waveform.Samples);

        Assert.Throws<NotSupportedException>(() => view[0] = 1);
        Assert.Equal(0.4, waveform.Samples.Single());
    }

    private RecorderSnapshot Snapshot(long acceptedSamples, double amplitude) =>
        new(_recordingId, _attemptId, SessionState.Recording, acceptedSamples,
            Amplitude: amplitude, AcceptedSamples: acceptedSamples);
}
