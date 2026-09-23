using System.Security.Cryptography;
using WhisperDesk.Core.Windows;

namespace WhisperDesk.Core.Tests;

#pragma warning disable CA1416 // Contract enum values are injected data; these tests never call Windows DPAPI.

public sealed class WindowsLicenseDataProtectorContractTests
{
    [Fact]
    public void ProtectUsesCurrentUserEmptyEntropyAndExactBoundedDestination()
    {
        var calls = 0;
        var adapter = Create(
            protect: (ReadOnlyMemory<byte> source, DataProtectionScope scope, ReadOnlyMemory<byte> entropy, Memory<byte> destination, out int written) =>
            {
                calls++;
                Assert.Equal([1, 2, 3], source.ToArray());
                Assert.Equal(DataProtectionScope.CurrentUser, scope);
                Assert.Empty(entropy.ToArray());
                Assert.Equal(65_536, destination.Length);
                destination.Span[..3].CopyFrom([4, 5, 6]);
                written = 3;
                return true;
            });

        Assert.True(adapter.TryProtect(new byte[] { 1, 2, 3 }, out var protectedBytes));
        Assert.Equal([4, 5, 6], protectedBytes);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void UnprotectUsesCurrentUserEmptyEntropyBoundedDestinationAndClearsTemporaryPlaintext()
    {
        Memory<byte> observedDestination = default;
        var adapter = Create(
            unprotect: (ReadOnlyMemory<byte> source, DataProtectionScope scope, ReadOnlyMemory<byte> entropy, Memory<byte> destination, out int written) =>
            {
                Assert.Equal([4, 5], source.ToArray());
                Assert.Equal(DataProtectionScope.CurrentUser, scope);
                Assert.Empty(entropy.ToArray());
                Assert.Equal(24_576, destination.Length);
                destination.Span[..3].CopyFrom([7, 8, 9]);
                observedDestination = destination;
                written = 3;
                return true;
            });

        Assert.True(adapter.TryUnprotect(new byte[] { 4, 5 }, out var plaintext));
        Assert.Equal([7, 8, 9], plaintext);
        Assert.All(observedDestination.ToArray(), value => Assert.Equal(0, value));
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    [InlineData(true, -1)]
    [InlineData(true, 65_537)]
    public void FalseOrBadProtectCountsAreFiniteFailures(bool success, int written)
    {
        var adapter = Create(protect: (ReadOnlyMemory<byte> source, DataProtectionScope scope, ReadOnlyMemory<byte> entropy, Memory<byte> destination, out int actual) => { actual = written; return success; });
        Assert.False(adapter.TryProtect(new byte[] { 1 }, out var output));
        Assert.Empty(output);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    [InlineData(true, -1)]
    [InlineData(true, 24_577)]
    public void FalseOrBadUnprotectCountsFailAndClearTemporaryPlaintext(bool success, int written)
    {
        Memory<byte> observed = default;
        var adapter = Create(unprotect: (ReadOnlyMemory<byte> source, DataProtectionScope scope, ReadOnlyMemory<byte> entropy, Memory<byte> destination, out int actual) =>
        {
            destination.Span.Fill(0x5a);
            observed = destination;
            actual = written;
            return success;
        });

        Assert.False(adapter.TryUnprotect(new byte[] { 1 }, out var output));
        Assert.Empty(output);
        Assert.All(observed.ToArray(), value => Assert.Equal(0, value));
    }

    [Fact]
    public void RecoverableExceptionsAreFiniteAndUnprotectStillClearsTemporaryPlaintext()
    {
        Memory<byte> observed = default;
        var protect = Create(protect: (ReadOnlyMemory<byte> source, DataProtectionScope scope, ReadOnlyMemory<byte> entropy, Memory<byte> destination, out int written) => throw new DllNotFoundException("private-protect"));
        var unprotect = Create(unprotect: (ReadOnlyMemory<byte> source, DataProtectionScope scope, ReadOnlyMemory<byte> entropy, Memory<byte> destination, out int written) =>
        {
            destination.Span.Fill(0x5a);
            observed = destination;
            throw new CryptographicException("private-unprotect");
        });

        Assert.False(protect.TryProtect(new byte[] { 1 }, out var protectedBytes));
        Assert.Empty(protectedBytes);
        Assert.False(unprotect.TryUnprotect(new byte[] { 2 }, out var plaintext));
        Assert.Empty(plaintext);
        Assert.All(observed.ToArray(), value => Assert.Equal(0, value));
    }

    [Fact]
    public void PlatformRejectionNeverInvokesManagedOperations()
    {
        var calls = 0;
        ManagedProtectedDataOperation operation = (ReadOnlyMemory<byte> source, DataProtectionScope scope, ReadOnlyMemory<byte> entropy, Memory<byte> destination, out int written) => { calls++; written = 1; return true; };
        var adapter = new WindowsLicenseDataProtector(() => false, operation, operation);

        Assert.False(adapter.TryProtect(new byte[] { 1 }, out var protectedBytes));
        Assert.False(adapter.TryUnprotect(new byte[] { 1 }, out var plaintext));
        Assert.Empty(protectedBytes);
        Assert.Empty(plaintext);
        Assert.Equal(0, calls);
    }

    private static WindowsLicenseDataProtector Create(
        ManagedProtectedDataOperation? protect = null,
        ManagedProtectedDataOperation? unprotect = null) => new(
            () => true,
            protect ?? ((ReadOnlyMemory<byte> source, DataProtectionScope scope, ReadOnlyMemory<byte> entropy, Memory<byte> destination, out int written) => { written = 1; destination.Span[0] = 1; return true; }),
            unprotect ?? ((ReadOnlyMemory<byte> source, DataProtectionScope scope, ReadOnlyMemory<byte> entropy, Memory<byte> destination, out int written) => { written = 1; destination.Span[0] = 1; return true; }));
}

internal static class SpanCopyExtensions
{
    internal static void CopyFrom(this Span<byte> destination, ReadOnlySpan<byte> source) => source.CopyTo(destination);
}
