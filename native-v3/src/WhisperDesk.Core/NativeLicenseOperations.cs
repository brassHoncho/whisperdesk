using System.Globalization;

namespace WhisperDesk.Core;

public enum NativeLicenseOperationKind : byte
{
    Invalid = 0,
    Completed = 1,
    NotAdmitted = 2,
    Cancelled = 3,
    Failed = 4,
    Suppressed = 5,
}

public sealed class NativeLicenseOperationOutcome
{
    internal NativeLicenseOperationOutcome(
        NativeLicenseOperationKind kind,
        NativeLicenseStoreResult? result,
        DateOnly? localDate)
    {
        EnumContract.RequireDefinedNonZero(kind, nameof(kind));
        if (kind == NativeLicenseOperationKind.Completed)
        {
            if (result is null)
                throw new ArgumentException("A completed operation requires a store result.", nameof(result));
        }
        else if (result is not null || localDate is not null)
        {
            throw new ArgumentException("Only a completed operation can carry a result or local date.", nameof(result));
        }

        Kind = kind;
        Result = result;
        LocalDate = localDate;
    }

    public NativeLicenseOperationKind Kind { get; }
    public NativeLicenseStoreResult? Result { get; }
    public DateOnly? LocalDate { get; }

    public override string ToString() =>
        $"NativeLicenseOperationOutcome {{ Kind = {Kind}, StoreStatus = {Result?.Status.ToString() ?? "none"}, LocalDate = {LocalDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "none"} }}";
}

/// <summary>
/// Coordinates explicit native-license actions. Public members and the admission callback are confined
/// to one caller/UI synchronization context; store work alone is moved to a background worker.
/// </summary>
public sealed class NativeLicenseOperations
{
    private readonly NativeLicenseStore _service;
    private readonly TerminalOperations _lifetime;
    private readonly SemaphoreSlim _dataGate;
    private readonly Func<bool> _externalAdmission;
    private Owner? _active;

    public NativeLicenseOperations(
        NativeLicenseStore service,
        TerminalOperations lifetime,
        SemaphoreSlim dataGate,
        Func<bool> externalAdmission)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _lifetime = lifetime ?? throw new ArgumentNullException(nameof(lifetime));
        _dataGate = dataGate ?? throw new ArgumentNullException(nameof(dataGate));
        _externalAdmission = externalAdmission ?? throw new ArgumentNullException(nameof(externalAdmission));
    }

    public bool IsBusy => _active is not null;
    public bool IsCancellationRequested => _active?.Cancellation.IsCancellationRequested == true;
    public bool CanStart
    {
        get
        {
            if (_active is not null || _lifetime.IsClosing) return false;
            try { return _externalAdmission(); }
            catch (Exception exception) when (IsRoutine(exception)) { return false; }
        }
    }

    public Task<NativeLicenseOperationOutcome> ReadAsync(DateOnly localDate)
    {
        var reservation = Reserve();
        return reservation.Owner is null
            ? Task.FromResult(reservation.Rejection!)
            : RunStoreOperationAsync(reservation.Owner, token => _service.ReadAsync(localDate, token), localDate);
    }

    public Task<NativeLicenseOperationOutcome> StoreAsync(string? code, DateOnly localDate)
    {
        var reservation = Reserve();
        return reservation.Owner is null
            ? Task.FromResult(reservation.Rejection!)
            : RunStoreOperationAsync(reservation.Owner, token => _service.StoreAsync(code, localDate, token), localDate);
    }

    public Task<NativeLicenseOperationOutcome> RemoveAsync(Func<Task<bool>> confirmRemoval)
    {
        ArgumentNullException.ThrowIfNull(confirmRemoval);
        var reservation = Reserve();
        return reservation.Owner is null
            ? Task.FromResult(reservation.Rejection!)
            : RunRemoveAsync(reservation.Owner, confirmRemoval);
    }

    public void Cancel()
    {
        var owner = _active;
        if (owner is null || owner.Cancellation.IsCancellationRequested) return;
        owner.Cancellation.Cancel();
    }

    private Reservation Reserve()
    {
        if (_active is not null || _lifetime.IsClosing) return Reservation.Rejected(NotAdmitted());
        bool admitted;
        try { admitted = _externalAdmission(); }
        catch (Exception exception) when (IsRoutine(exception)) { return Reservation.Rejected(Failed()); }
        if (!admitted) return Reservation.Rejected(NotAdmitted());

        var lease = _lifetime.Enter();
        if (lease is null) return Reservation.Rejected(NotAdmitted());
        var owner = new Owner(lease);
        _active = owner;
        return Reservation.Admitted(owner);
    }

    private async Task<NativeLicenseOperationOutcome> RunStoreOperationAsync(
        Owner owner,
        Func<CancellationToken, Task<NativeLicenseStoreResult>> operation,
        DateOnly localDate)
    {
        var acquired = false;
        try
        {
            await _dataGate.WaitAsync(owner.Cancellation.Token);
            acquired = true;
            var rejected = Recheck(owner);
            if (rejected is not null) return rejected;

            var result = await Task.Run(
                () => operation(owner.Cancellation.Token),
                CancellationToken.None);
            return _lifetime.IsClosing
                ? Suppressed()
                : Completed(result, localDate);
        }
        catch (Exception exception) when (IsRoutine(exception))
        {
            return RoutineFailure(owner, exception);
        }
        finally
        {
            if (acquired) _dataGate.Release();
            Complete(owner);
        }
    }

    private async Task<NativeLicenseOperationOutcome> RunRemoveAsync(
        Owner owner,
        Func<Task<bool>> confirmRemoval)
    {
        var acquired = false;
        try
        {
            var confirmed = await confirmRemoval();
            var rejected = Recheck(owner);
            if (rejected is not null) return rejected;
            if (!confirmed) return Cancelled();

            await _dataGate.WaitAsync(owner.Cancellation.Token);
            acquired = true;
            rejected = Recheck(owner);
            if (rejected is not null) return rejected;

            var result = await Task.Run(
                () => _service.RemoveAsync(owner.Cancellation.Token),
                CancellationToken.None);
            return _lifetime.IsClosing
                ? Suppressed()
                : Completed(result, null);
        }
        catch (Exception exception) when (IsRoutine(exception))
        {
            return RoutineFailure(owner, exception);
        }
        finally
        {
            if (acquired) _dataGate.Release();
            Complete(owner);
        }
    }

    private NativeLicenseOperationOutcome? Recheck(Owner owner)
    {
        if (_lifetime.IsClosing) return Suppressed();
        if (owner.Cancellation.IsCancellationRequested) return Cancelled();
        try { return _externalAdmission() ? null : NotAdmitted(); }
        catch (Exception exception) when (IsRoutine(exception)) { return Failed(); }
    }

    private NativeLicenseOperationOutcome RoutineFailure(Owner owner, Exception exception)
    {
        if (_lifetime.IsClosing) return Suppressed();
        return exception is OperationCanceledException && owner.Cancellation.IsCancellationRequested
            ? Cancelled()
            : Failed();
    }

    private void Complete(Owner owner)
    {
        if (ReferenceEquals(_active, owner)) _active = null;
        owner.Cancellation.Dispose();
        owner.Lease.Dispose();
    }

    private static bool IsRoutine(Exception exception) =>
        exception is not (OutOfMemoryException or StackOverflowException or AccessViolationException);

    private static NativeLicenseOperationOutcome Completed(NativeLicenseStoreResult result, DateOnly? date) =>
        new(NativeLicenseOperationKind.Completed, result, date);
    private static NativeLicenseOperationOutcome NotAdmitted() =>
        new(NativeLicenseOperationKind.NotAdmitted, null, null);
    private static NativeLicenseOperationOutcome Cancelled() =>
        new(NativeLicenseOperationKind.Cancelled, null, null);
    private static NativeLicenseOperationOutcome Failed() =>
        new(NativeLicenseOperationKind.Failed, null, null);
    private static NativeLicenseOperationOutcome Suppressed() =>
        new(NativeLicenseOperationKind.Suppressed, null, null);

    private sealed class Owner(IDisposable lease)
    {
        public CancellationTokenSource Cancellation { get; } = new();
        public IDisposable Lease { get; } = lease;
    }

    private sealed record Reservation(Owner? Owner, NativeLicenseOperationOutcome? Rejection)
    {
        public static Reservation Admitted(Owner owner) => new(owner, null);
        public static Reservation Rejected(NativeLicenseOperationOutcome outcome) => new(null, outcome);
    }
}
