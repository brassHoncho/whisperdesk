namespace WhisperDesk.Core;

internal sealed class VadEndpointPolicy
{
    private const int WindowSamples = 512;
    private const int SustainedSpeechSamples = 2560;
    private readonly bool _eligible;
    private readonly long _trailingSilenceSamples;
    private int _speechSamples;
    private long _silenceSamples;
    private bool _sustainedSpeech;
    private bool _published;

    internal VadEndpointPolicy(RecorderVadOptions options, RecordingOrigin origin)
    {
        ArgumentNullException.ThrowIfNull(options);
        _eligible = options.Enabled && options.AutoStop && origin is RecordingOrigin.Button or RecordingOrigin.Toggle;
        _trailingSilenceSamples = checked(options.TrailingSilenceMs * 16L);
    }

    internal bool SustainedSpeech => _sustainedSpeech;

    internal long? Observe(float probability, ushort realSamples, long analyzedEndOffset, bool modelEligible)
    {
        if (_published || realSamples != WindowSamples ||
            !float.IsFinite(probability) || probability is < 0 or > 1)
        {
            return null;
        }

        if (!_sustainedSpeech)
        {
            if (probability >= 0.5f)
            {
                _speechSamples += WindowSamples;
                _sustainedSpeech = _speechSamples >= SustainedSpeechSamples;
            }
            else
            {
                _speechSamples = 0;
            }

            return null;
        }

        if (!_eligible || !modelEligible) return null;

        if (probability < 0.35f)
        {
            _silenceSamples += WindowSamples;
            if (_silenceSamples >= _trailingSilenceSamples)
            {
                _published = true;
                return analyzedEndOffset;
            }
        }
        else
        {
            _silenceSamples = 0;
        }

        return null;
    }
}
