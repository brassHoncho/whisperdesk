using System.Security.Cryptography;
using System.Text;

namespace WhisperDesk.Core;

public enum NativeLicenseStoreStatus : byte
{
    Invalid = 0,
    Missing = 1,
    Verified = 2,
    Stored = 3,
    Removed = 4,
    Rejected = 5,
    AcquisitionUnavailable = 6,
    AcquisitionUnsupported = 7,
    CorruptStorage = 8,
    ProtectionUnavailable = 9,
    StorageUnavailable = 10,
    WriteUncertain = 11,
}

public sealed class NativeLicenseStoreResult
{
    internal NativeLicenseStoreResult(NativeLicenseStoreStatus status, OfflineLicenseResult? verification)
    {
        EnumContract.RequireDefinedNonZero(status, nameof(status));
        if (verification is not null && !Enum.IsDefined(verification.Status))
            throw new ArgumentOutOfRangeException(nameof(verification), "Verification status must be defined.");
        var valid = verification?.Status == OfflineLicenseStatus.ValidBound;
        if (status is NativeLicenseStoreStatus.Verified or NativeLicenseStoreStatus.Stored)
        {
            if (!valid) throw new ArgumentException("A verified or stored result requires a valid bound verification.", nameof(verification));
        }
        else if (status == NativeLicenseStoreStatus.Rejected)
        {
            if (verification is null || valid) throw new ArgumentException("A rejected result requires a finite non-valid verification.", nameof(verification));
        }
        else if (verification is not null)
        {
            throw new ArgumentException("This result status cannot carry verification details.", nameof(verification));
        }

        Status = status;
        Verification = verification;
    }

    public NativeLicenseStoreStatus Status { get; }
    public OfflineLicenseResult? Verification { get; }
    public bool IsEntitled => Status == NativeLicenseStoreStatus.Verified && Verification?.Status == OfflineLicenseStatus.ValidBound;

    public override string ToString() =>
        $"NativeLicenseStoreResult {{ Status = {Status}, VerificationStatus = {Verification?.Status.ToString() ?? "none"}, IsEntitled = {IsEntitled} }}";
}

internal interface INativeLicensePersistence
{
    Task<string?> ReadAsync(string key, CancellationToken cancellationToken);
    Task WriteAsync(string key, string value);
    Task DeleteAsync(string key);
}

internal interface INativeLicenseDataProtector
{
    bool TryProtect(ReadOnlyMemory<byte> plaintext, out byte[] ciphertext);
    bool TryUnprotect(ReadOnlyMemory<byte> ciphertext, out byte[] plaintext);
}

internal interface INativeLicenseFingerprintAcquisition
{
    FingerprintAcquisitionResult GetSnapshot();
}

// The import capability is intentionally internal and opaque. The implementation
// is added in the license integration slice; this shape keeps the transaction
// callback from reaching the existing standalone persistence adapter.
internal sealed class NativeLicenseImportPreparation
{
    private readonly NativeLicenseStore _owner;
    private readonly string _protectedEnvelope;

    internal NativeLicenseImportPreparation(NativeLicenseStore owner, string protectedEnvelope)
    {
        _owner = owner ?? throw new ArgumentNullException(nameof(owner));
        _protectedEnvelope = protectedEnvelope ?? throw new ArgumentNullException(nameof(protectedEnvelope));
    }

    internal NativeLicenseStore Owner => _owner;
    internal string ProtectedEnvelope => _protectedEnvelope;

    private int _consumed;
    internal bool IsConsumed => Volatile.Read(ref _consumed) != 0;
    internal bool TryConsume() => Interlocked.CompareExchange(ref _consumed, 1, 0) == 0;
}

internal sealed class NativeLicenseImportPreparationResult
{
    internal NativeLicenseImportPreparationResult(
        NativeLicenseStoreStatus status,
        OfflineLicenseResult? verification,
        NativeLicenseImportPreparation? preparation)
    {
        EnumContract.RequireDefinedNonZero(status, nameof(status));
        if (verification is not null && !Enum.IsDefined(verification.Status))
            throw new ArgumentOutOfRangeException(nameof(verification), "Verification status must be defined.");
        if (preparation is not null && (status != NativeLicenseStoreStatus.Verified || verification?.Status != OfflineLicenseStatus.ValidBound))
            throw new ArgumentException("Only a verified preparation may carry an import capability.", nameof(preparation));
        Status = status;
        Verification = verification;
        Preparation = preparation;
    }

    internal NativeLicenseStoreStatus Status { get; }
    internal OfflineLicenseResult? Verification { get; }
    internal NativeLicenseImportPreparation? Preparation { get; }

    public override string ToString() =>
        $"NativeLicenseImportPreparationResult {{ Status = {Status}, VerificationStatus = {Verification?.Status.ToString() ?? "none"}, HasPreparation = {Preparation is not null} }}";
}

internal delegate Task NativeLicenseImportPersistenceCallback(string protectedEnvelope, CancellationToken cancellationToken);

internal sealed class NativeStoreLicensePersistence(NativeStore store) : INativeLicensePersistence
{
    private readonly NativeStore _store = store ?? throw new ArgumentNullException(nameof(store));
    public Task<string?> ReadAsync(string key, CancellationToken cancellationToken) => _store.GetSettingAsync(key, cancellationToken);
    public Task WriteAsync(string key, string value) => _store.SetSettingAsync(key, value, CancellationToken.None);
    public Task DeleteAsync(string key) => _store.DeleteSettingAsync(key, CancellationToken.None);
}

internal sealed class NativeLicenseFingerprintAcquisition(LegacyFingerprintAcquisition acquisition) : INativeLicenseFingerprintAcquisition
{
    private readonly LegacyFingerprintAcquisition _acquisition = acquisition ?? throw new ArgumentNullException(nameof(acquisition));
    public FingerprintAcquisitionResult GetSnapshot() => _acquisition.GetSnapshot();
}

public sealed class NativeLicenseStore : IDisposable
{
    internal const string SettingKey = "native_license_dpapi_v1";
    internal const string EnvelopePrefix = "wd-license:1:";
    internal const int MaxCodeUtf16CodeUnits = 8_192;
    internal const int MaxPlaintextBytes = 24_576;
    internal const int MaxCiphertextBytes = 65_536;
    internal const int MaxEnvelopeCharacters = 87_397;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private readonly INativeLicensePersistence _persistence;
    private readonly OfflineLicenseVerifier _verifier;
    private readonly INativeLicenseDataProtector _protector;
    private readonly INativeLicenseFingerprintAcquisition _acquisition;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _disposed;

    internal NativeLicenseStore(
        INativeLicensePersistence persistence,
        OfflineLicenseVerifier verifier,
        INativeLicenseDataProtector protector,
        INativeLicenseFingerprintAcquisition acquisition)
    {
        _persistence = persistence ?? throw new ArgumentNullException(nameof(persistence));
        _verifier = verifier ?? throw new ArgumentNullException(nameof(verifier));
        _protector = protector ?? throw new ArgumentNullException(nameof(protector));
        _acquisition = acquisition ?? throw new ArgumentNullException(nameof(acquisition));
    }

    internal async Task<NativeLicenseImportPreparationResult> PrepareImportAsync(
        string? code,
        DateOnly localDate,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _disposed) != 0)
                return new NativeLicenseImportPreparationResult(NativeLicenseStoreStatus.Rejected, new OfflineLicenseResult(OfflineLicenseStatus.Malformed), null);
            var prepared = PrepareEnvelope(code, localDate, cancellationToken);
            if (prepared.Envelope is null)
                return new NativeLicenseImportPreparationResult(prepared.Status, prepared.Verification, null);
            cancellationToken.ThrowIfCancellationRequested();
            return new NativeLicenseImportPreparationResult(
                NativeLicenseStoreStatus.Verified,
                prepared.Verification,
                new NativeLicenseImportPreparation(this, prepared.Envelope));
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task<NativeLicenseStoreResult> CommitPreparedImportAsync(
        NativeLicenseImportPreparation preparation,
        DateOnly localDate,
        NativeLicenseImportPersistenceCallback persistAsync,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(preparation);
        ArgumentNullException.ThrowIfNull(persistAsync);
        if (Volatile.Read(ref _disposed) != 0) return RejectedImportResult();
        if (!ReferenceEquals(preparation.Owner, this)) return RejectedImportResult();

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _disposed) != 0) return RejectedImportResult();
            if (preparation.IsConsumed) return RejectedImportResult();
            var verification = VerifyEnvelope(preparation.ProtectedEnvelope, localDate, cancellationToken);
            if (verification.Status != NativeLicenseStoreStatus.Verified) return verification;
            cancellationToken.ThrowIfCancellationRequested();
            if (!preparation.TryConsume()) return RejectedImportResult();
            await persistAsync(preparation.ProtectedEnvelope, cancellationToken).ConfigureAwait(false);
            return Result(NativeLicenseStoreStatus.Stored, verification.Verification);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _disposed, 1);
    }

    public static NativeLicenseStore CreateWindows(
        NativeStore store,
        OfflineLicenseVerifier verifier,
        LegacyFingerprintAcquisition acquisition)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(verifier);
        ArgumentNullException.ThrowIfNull(acquisition);
        return new NativeLicenseStore(
            new NativeStoreLicensePersistence(store),
            verifier,
            new Windows.WindowsLicenseDataProtector(),
            new NativeLicenseFingerprintAcquisition(acquisition));
    }

    public async Task<NativeLicenseStoreResult> ReadAsync(DateOnly localDate, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfDisposed();
            string? envelope;
            try
            {
                envelope = await _persistence.ReadAsync(SettingKey, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (IsRecoverableException(exception))
            {
                return Result(NativeLicenseStoreStatus.StorageUnavailable);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (envelope is null) return Result(NativeLicenseStoreStatus.Missing);
            return VerifyEnvelope(envelope, localDate, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<NativeLicenseStoreResult> StoreAsync(string? code, DateOnly localDate, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfDisposed();
            var prepared = PrepareEnvelope(code, localDate, cancellationToken);
            if (prepared.Envelope is null)
                return Result(prepared.Status, prepared.Verification);

            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await _persistence.WriteAsync(SettingKey, prepared.Envelope).ConfigureAwait(false);
            }
            catch (Exception exception) when (IsMutationFailure(exception))
            {
                return Result(NativeLicenseStoreStatus.WriteUncertain);
            }

            return Result(NativeLicenseStoreStatus.Stored, prepared.Verification);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<NativeLicenseStoreResult> RemoveAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfDisposed();
            try
            {
                await _persistence.DeleteAsync(SettingKey).ConfigureAwait(false);
            }
            catch (Exception exception) when (IsMutationFailure(exception))
            {
                return Result(NativeLicenseStoreStatus.WriteUncertain);
            }

            return Result(NativeLicenseStoreStatus.Removed);
        }
        finally
        {
            _gate.Release();
        }
    }

    internal static bool IsRecoverableException(Exception exception) =>
        exception is not (OperationCanceledException or OutOfMemoryException or StackOverflowException or AccessViolationException);

    private PreparedEnvelopeOutcome PrepareEnvelope(string? code, DateOnly localDate, CancellationToken cancellationToken)
    {
        if (code is null || code.Length == 0 || code.Length > MaxCodeUtf16CodeUnits)
            return new(NativeLicenseStoreStatus.Rejected, new OfflineLicenseResult(OfflineLicenseStatus.Malformed), null);

        cancellationToken.ThrowIfCancellationRequested();
        var acquisition = _acquisition.GetSnapshot();
        var failure = MapAcquisitionFailure(acquisition.Status);
        if (failure is not null) return new(failure.Value, null, null);

        var verification = _verifier.Verify(code, localDate, acquisition.Fingerprint);
        if (verification.Status != OfflineLicenseStatus.ValidBound)
            return new(NativeLicenseStoreStatus.Rejected, verification, null);

        byte[] plaintext = [];
        try
        {
            try
            {
                plaintext = StrictUtf8.GetBytes(code);
            }
            catch (EncoderFallbackException)
            {
                return new(NativeLicenseStoreStatus.Rejected, new OfflineLicenseResult(OfflineLicenseStatus.Malformed), null);
            }

            if (plaintext.Length is < 1 or > MaxPlaintextBytes)
                return new(NativeLicenseStoreStatus.Rejected, new OfflineLicenseResult(OfflineLicenseStatus.Malformed), null);

            byte[] ciphertext;
            try
            {
                if (!_protector.TryProtect(plaintext, out ciphertext) || ciphertext is null || ciphertext.Length is < 1 or > MaxCiphertextBytes)
                    return new(NativeLicenseStoreStatus.ProtectionUnavailable, null, null);
            }
            catch (Exception exception) when (IsRecoverableException(exception))
            {
                return new(NativeLicenseStoreStatus.ProtectionUnavailable, null, null);
            }

            return new(NativeLicenseStoreStatus.Verified, verification, EnvelopePrefix + Convert.ToBase64String(ciphertext));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private NativeLicenseStoreResult VerifyEnvelope(string envelope, DateOnly localDate, CancellationToken cancellationToken)
    {
        if (!TryParseEnvelope(envelope, out var ciphertext)) return Result(NativeLicenseStoreStatus.CorruptStorage);

        byte[] plaintext = [];
        try
        {
            bool unprotected;
            try
            {
                unprotected = _protector.TryUnprotect(ciphertext, out plaintext);
            }
            catch (Exception exception) when (IsRecoverableException(exception))
            {
                return Result(NativeLicenseStoreStatus.ProtectionUnavailable);
            }

            if (!unprotected) return Result(NativeLicenseStoreStatus.ProtectionUnavailable);
            if (!TryDecodeCode(plaintext, out var code)) return Result(NativeLicenseStoreStatus.CorruptStorage);
            cancellationToken.ThrowIfCancellationRequested();
            var acquisition = _acquisition.GetSnapshot();
            var failure = MapAcquisitionFailure(acquisition.Status);
            if (failure is not null) return Result(failure.Value);
            var verification = _verifier.Verify(code, localDate, acquisition.Fingerprint);
            cancellationToken.ThrowIfCancellationRequested();
            return verification.Status == OfflineLicenseStatus.ValidBound
                ? Result(NativeLicenseStoreStatus.Verified, verification)
                : Result(NativeLicenseStoreStatus.Rejected, verification);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static NativeLicenseStoreResult RejectedImportResult() =>
        Result(NativeLicenseStoreStatus.Rejected, new OfflineLicenseResult(OfflineLicenseStatus.Malformed));

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(NativeLicenseStore));
    }

    private sealed class PreparedEnvelopeOutcome
    {
        internal PreparedEnvelopeOutcome(
            NativeLicenseStoreStatus status,
            OfflineLicenseResult? verification,
            string? envelope)
        {
            Status = status;
            Verification = verification;
            Envelope = envelope;
        }

        internal NativeLicenseStoreStatus Status { get; }
        internal OfflineLicenseResult? Verification { get; }
        internal string? Envelope { get; }

        public override string ToString() =>
            $"{nameof(PreparedEnvelopeOutcome)} {{ Status = {Status}, VerificationStatus = {Verification?.Status.ToString() ?? "none"}, HasEnvelope = {Envelope is not null} }}";
    }

    private static bool IsMutationFailure(Exception exception) =>
        exception is not (OutOfMemoryException or StackOverflowException or AccessViolationException);

    private static NativeLicenseStoreResult Result(NativeLicenseStoreStatus status, OfflineLicenseResult? verification = null) => new(status, verification);

    private static NativeLicenseStoreStatus? MapAcquisitionFailure(FingerprintAcquisitionStatus status) => status switch
    {
        FingerprintAcquisitionStatus.Ready => null,
        FingerprintAcquisitionStatus.Unavailable => NativeLicenseStoreStatus.AcquisitionUnavailable,
        FingerprintAcquisitionStatus.Unsupported => NativeLicenseStoreStatus.AcquisitionUnsupported,
        _ => throw new InvalidOperationException("The acquisition returned an invalid status."),
    };

    private static bool TryParseEnvelope(string envelope, out byte[] ciphertext)
    {
        ciphertext = [];
        if (envelope.Length is < 1 or > MaxEnvelopeCharacters || !envelope.StartsWith(EnvelopePrefix, StringComparison.Ordinal)) return false;
        var payload = envelope.AsSpan(EnvelopePrefix.Length);
        if (payload.Length == 0 || payload.Length % 4 != 0 || payload.IndexOfAny(" \t\r\n".AsSpan()) >= 0) return false;
        for (var index = 0; index < payload.Length; index++)
        {
            var character = payload[index];
            var isAlphabet = character is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '+' or '/';
            var isPadding = character == '=' && index >= payload.Length - 2;
            if (!isAlphabet && !isPadding) return false;
        }

        try
        {
            ciphertext = Convert.FromBase64String(payload.ToString());
        }
        catch (FormatException)
        {
            return false;
        }

        return ciphertext.Length is >= 1 and <= MaxCiphertextBytes &&
               string.Equals(Convert.ToBase64String(ciphertext), payload.ToString(), StringComparison.Ordinal);
    }

    private static bool TryDecodeCode(byte[] plaintext, out string code)
    {
        code = string.Empty;
        if (plaintext.Length is < 1 or > MaxPlaintextBytes ||
            plaintext.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) return false;
        try
        {
            code = StrictUtf8.GetString(plaintext);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }

        return code.Length is >= 1 and <= MaxCodeUtf16CodeUnits && code.IndexOf('\0') < 0;
    }
}
