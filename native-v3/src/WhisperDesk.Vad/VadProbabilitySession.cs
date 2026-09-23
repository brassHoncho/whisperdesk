namespace WhisperDesk.Vad;

/// <summary>
/// Host-side building block: owned by one analysis worker in the isolated VAD host.
/// Not approved for App-process inference; not thread-safe or suitable for audio callbacks.
/// Consumes exactly 512 finite mono float samples at 16 kHz per call. Returns a finite
/// probability in [0,1]; does not endpoint, trim, transcribe, or store audio.
/// The owner must finish using the session before disposing it.
/// </summary>
public interface IVadProbabilitySession : IDisposable
{
    float Predict(ReadOnlySpan<float> samples);
    void Reset();
}
