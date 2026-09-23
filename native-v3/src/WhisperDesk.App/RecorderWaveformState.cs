using System.Collections.ObjectModel;
using WhisperDesk.Core;

namespace WhisperDesk_App;

internal sealed class RecorderWaveformState
{
    internal const int Capacity = 28;

    private readonly List<double> _samples = new(Capacity);
    private readonly ReadOnlyCollection<double> _samplesView;
    private Guid? _recordingId;
    private Guid? _attemptId;
    private long? _acceptedSamples;

    internal RecorderWaveformState()
    {
        _samplesView = _samples.AsReadOnly();
    }

    internal IReadOnlyList<double> Samples => _samplesView;

    internal IReadOnlyList<double> Update(RecorderSnapshot snapshot)
    {
        if (snapshot.State != SessionState.Recording)
        {
            Reset(snapshot.RecordingId, snapshot.AttemptId);
            return _samplesView;
        }

        if (_recordingId != snapshot.RecordingId || _attemptId != snapshot.AttemptId)
            Reset(snapshot.RecordingId, snapshot.AttemptId);

        if (_acceptedSamples is null)
        {
            _acceptedSamples = snapshot.AcceptedSamples;
            if (snapshot.AcceptedSamples > 0)
                Append(snapshot.Amplitude);
            return _samplesView;
        }

        if (snapshot.AcceptedSamples < _acceptedSamples.Value)
        {
            _samples.Clear();
            _acceptedSamples = snapshot.AcceptedSamples;
            Append(snapshot.Amplitude);
        }
        else if (snapshot.AcceptedSamples > _acceptedSamples.Value)
        {
            _acceptedSamples = snapshot.AcceptedSamples;
            Append(snapshot.Amplitude);
        }

        return _samplesView;
    }

    private void Reset(Guid? recordingId, Guid? attemptId)
    {
        _samples.Clear();
        _recordingId = recordingId;
        _attemptId = attemptId;
        _acceptedSamples = null;
    }

    private void Append(double amplitude)
    {
        if (_samples.Count == Capacity)
            _samples.RemoveAt(0);

        _samples.Add(double.IsFinite(amplitude) ? Math.Clamp(amplitude, 0d, 1d) : 0d);
    }
}
