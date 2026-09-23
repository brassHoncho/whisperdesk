namespace WhisperDesk_App;

/// <summary>
/// Owns the normal completion boundary for a reserved data operation. Async
/// preparation runs while the reservation is held; terminal state is checked
/// again before the one synchronous release and normal UI publication.
/// Shutdown disposal is deliberately outside this policy.
/// </summary>
public sealed class DataOperationCompletion
{
    private readonly DataOperationReservation _reservation;
    private readonly Func<bool> _isTerminal;

    public DataOperationCompletion(DataOperationReservation reservation, Func<bool> isTerminal)
    {
        _reservation = reservation ?? throw new ArgumentNullException(nameof(reservation));
        _isTerminal = isTerminal ?? throw new ArgumentNullException(nameof(isTerminal));
    }

    public async Task<bool> CompleteAsync(
        Func<Task> prepareAsync,
        Func<Task> publishAsync,
        bool retainForReconciliation = false)
    {
        ArgumentNullException.ThrowIfNull(prepareAsync);
        ArgumentNullException.ThrowIfNull(publishAsync);
        if (retainForReconciliation || _isTerminal()) return false;
        await prepareAsync();
        if (_isTerminal()) return false;
        if (!_reservation.Release()) return false;
        if (_isTerminal()) return false;
        await publishAsync();
        return !_isTerminal();
    }
}
