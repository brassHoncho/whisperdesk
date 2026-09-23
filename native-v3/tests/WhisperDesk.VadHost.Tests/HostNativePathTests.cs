using WhisperDesk.Core;

namespace WhisperDesk.VadHost.Tests;

public sealed class HostNativePathTests
{
    [Fact]
    public void CanonicalAndExactExtendedLocalProcessPathsHaveOneCanonicalIdentity()
    {
        const string canonical = @"C:\valid-用户\Runtime\Vad\host\WhisperDesk.VadHost.exe";

        Assert.Equal(canonical, PrivateVadRuntime.NormalizeLocalProcessPath(canonical));
        Assert.Equal(canonical, PrivateVadRuntime.NormalizeLocalProcessPath(@"\\?\" + canonical));
    }

    [Fact]
    public void ValidLongUnicodeLocalProcessPathRetainsCanonicalIdentity()
    {
        var canonical = BuildCanonicalLength(@"C:\valid-用户", 300);

        Assert.Equal(300, canonical.Length);
        Assert.Equal(canonical, PrivateVadRuntime.NormalizeLocalProcessPath(@"\\?\" + canonical));
    }

    [Theory]
    [MemberData(nameof(RejectedProcessPaths))]
    public void UntrustedOrNoncanonicalProcessPathIsRejected(string path)
    {
        Assert.Throws<IOException>(() => PrivateVadRuntime.NormalizeLocalProcessPath(path));
    }

    [Fact]
    public void LoadedModulePathNormalizesOnlyCompleteCanonicalOrExactExtendedLocalResults()
    {
        const string canonical = @"C:\private\Runtime\Vad\native\onnxruntime.dll";
        var extended = @"\\?\" + canonical;

        Assert.Equal(canonical, PrivateVadRuntime.NormalizeLoadedModulePath(canonical, (uint)canonical.Length, 32768));
        Assert.Equal(canonical, PrivateVadRuntime.NormalizeLoadedModulePath(extended, (uint)extended.Length, 32768));
    }

    [Theory]
    [InlineData(0, 32768)]
    [InlineData(32768, 32768)]
    [InlineData(32769, 32768)]
    public void ZeroOrTruncatedLoadedModuleResultIsRejected(uint returnedLength, int bufferCapacity)
    {
        const string canonical = @"C:\private\Runtime\Vad\native\onnxruntime.dll";

        Assert.Throws<IOException>(() => PrivateVadRuntime.NormalizeLoadedModulePath(canonical, returnedLength, bufferCapacity));
    }

    [Fact]
    public void VadProcessWorkingDirectoryIsTheValidatedCanonicalSystemDirectory()
    {
        var expected = Path.GetFullPath(Environment.SystemDirectory);

        Assert.Equal(expected, VadWindowsBindings.ProcessWorkingDirectory);
        Assert.DoesNotContain(@"\\?\", VadWindowsBindings.ProcessWorkingDirectory, StringComparison.Ordinal);
    }

    public static IEnumerable<object[]> RejectedProcessPaths()
    {
        yield return [@"relative\host.exe"];
        yield return [@"C:relative\host.exe"];
        yield return [@"\\server\share\host.exe"];
        yield return [@"\\?\UNC\server\share\host.exe"];
        yield return [@"\\.\C:\host.exe"];
        yield return [@"\\?\Volume{11111111-1111-1111-1111-111111111111}\host.exe"];
        yield return [@"\\??\C:\host.exe"];
        yield return [@"\\?\"];
        yield return [@"\\?\C:relative\host.exe"];
        yield return [@"C:\parent\..\host.exe"];
        yield return [@"C:\trailing.\host.exe"];
        yield return [@"C:\trailing \host.exe"];
        yield return [@"C:\host.exe:stream"];
        yield return [@"C:\forward/host.exe"];
        yield return [@"C:\CON\host.exe"];
        yield return [@"C:\" + new string('x', 256) + @"\host.exe"];
        yield return [BuildCanonicalLength(@"C:\root", 32763)];
    }

    private static string BuildCanonicalLength(string root, int length)
    {
        var path = root;
        while (length - path.Length > 256) path = Path.Combine(path, new string('x', 255));
        var remaining = length - path.Length;
        return remaining == 0 ? path : Path.Combine(path, new string('x', remaining - 1));
    }
}
