namespace WhisperDesk_App;

/// <summary>
/// The single reservation used by data transfer and privacy-cleanup surfaces.
/// It owns the real recorder gate and vocabulary freeze lifetime; callers only
/// provide the current external admission facts and render the resulting UI.
/// </summary>
public sealed class DataOperationReservation : IDisposable
{
    private readonly SemaphoreSlim _recorderGate;
    private readonly Action _freezeVocabulary;
    private readonly Action _unfreezeVocabulary;
    private readonly object _sync = new();
    private bool _held;
    private bool _disposed;

    public DataOperationReservation(
        SemaphoreSlim recorderGate,
        Action freezeVocabulary,
        Action unfreezeVocabulary)
    {
        _recorderGate = recorderGate ?? throw new ArgumentNullException(nameof(recorderGate));
        _freezeVocabulary = freezeVocabulary ?? throw new ArgumentNullException(nameof(freezeVocabulary));
        _unfreezeVocabulary = unfreezeVocabulary ?? throw new ArgumentNullException(nameof(unfreezeVocabulary));
    }

    public bool IsHeld { get { lock (_sync) return _held; } }

    /// <summary>Consumes all admission facts before the first async operation.</summary>
    public bool TryBegin(Func<bool> admissionFacts)
    {
        ArgumentNullException.ThrowIfNull(admissionFacts);
        lock (_sync)
        {
            if (_disposed || _held || !admissionFacts() || !_recorderGate.Wait(0))
                return false;
            try
            {
                _freezeVocabulary();
                _held = true;
                return true;
            }
            catch
            {
                _recorderGate.Release();
                throw;
            }
        }
    }

    /// <summary>Releases the gate and thaw lifetime exactly once.</summary>
    public bool Release()
    {
        lock (_sync)
        {
            if (!_held) return false;
            _held = false;
            try { _unfreezeVocabulary(); }
            finally { _recorderGate.Release(); }
            return true;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            if (_held)
            {
                _held = false;
                try { _unfreezeVocabulary(); }
                finally { _recorderGate.Release(); }
            }
        }
    }
}
