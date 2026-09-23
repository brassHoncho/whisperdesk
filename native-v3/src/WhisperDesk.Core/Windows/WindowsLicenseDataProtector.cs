using System.Security.Cryptography;

namespace WhisperDesk.Core.Windows;

#pragma warning disable CA1416 // The injected platform guard is exercised before the Windows-only contract values and operations.

internal delegate bool ManagedProtectedDataOperation(
    ReadOnlyMemory<byte> source,
    DataProtectionScope scope,
    ReadOnlyMemory<byte> optionalEntropy,
    Memory<byte> destination,
    out int bytesWritten);

internal sealed class WindowsLicenseDataProtector : INativeLicenseDataProtector
{
    private readonly Func<bool> _isWindows;
    private readonly ManagedProtectedDataOperation _protect;
    private readonly ManagedProtectedDataOperation _unprotect;

    internal WindowsLicenseDataProtector()
        : this(
            OperatingSystem.IsWindows,
            static (ReadOnlyMemory<byte> source, DataProtectionScope scope, ReadOnlyMemory<byte> entropy, Memory<byte> destination, out int written) =>
                ProtectedData.TryProtect(source.Span, scope, destination.Span, out written, entropy.Span),
            static (ReadOnlyMemory<byte> source, DataProtectionScope scope, ReadOnlyMemory<byte> entropy, Memory<byte> destination, out int written) =>
                ProtectedData.TryUnprotect(source.Span, scope, destination.Span, out written, entropy.Span))
    {
    }

    internal WindowsLicenseDataProtector(
        Func<bool> isWindows,
        ManagedProtectedDataOperation protect,
        ManagedProtectedDataOperation unprotect)
    {
        _isWindows = isWindows ?? throw new ArgumentNullException(nameof(isWindows));
        _protect = protect ?? throw new ArgumentNullException(nameof(protect));
        _unprotect = unprotect ?? throw new ArgumentNullException(nameof(unprotect));
    }

    public bool TryProtect(ReadOnlyMemory<byte> plaintext, out byte[] ciphertext)
    {
        ciphertext = [];
        if (!_isWindows()) return false;
        var destination = new byte[NativeLicenseStore.MaxCiphertextBytes];
        try
        {
            if (!_protect(plaintext, DataProtectionScope.CurrentUser, ReadOnlyMemory<byte>.Empty, destination, out var written) ||
                written is < 1 or > NativeLicenseStore.MaxCiphertextBytes) return false;
            ciphertext = destination.AsSpan(0, written).ToArray();
            return true;
        }
        catch (Exception exception) when (NativeLicenseStore.IsRecoverableException(exception))
        {
            return false;
        }
    }

    public bool TryUnprotect(ReadOnlyMemory<byte> ciphertext, out byte[] plaintext)
    {
        plaintext = [];
        if (!_isWindows()) return false;
        var destination = new byte[NativeLicenseStore.MaxPlaintextBytes];
        try
        {
            if (!_unprotect(ciphertext, DataProtectionScope.CurrentUser, ReadOnlyMemory<byte>.Empty, destination, out var written) ||
                written is < 1 or > NativeLicenseStore.MaxPlaintextBytes) return false;
            plaintext = destination.AsSpan(0, written).ToArray();
            return true;
        }
        catch (Exception exception) when (NativeLicenseStore.IsRecoverableException(exception))
        {
            return false;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(destination);
        }
    }
}
