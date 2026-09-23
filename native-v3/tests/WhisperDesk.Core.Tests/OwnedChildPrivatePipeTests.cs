using System.IO.Pipes;
using System.Runtime.InteropServices;
using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class OwnedChildPrivatePipeTests
{
    [Theory]
    [InlineData("whisperdesk-edit-")]
    [InlineData("whisperdesk-vad-")]
    public async Task PrefixIsAcceptedWithExactRandomSuffixAndAuthenticatedClient(string prefix)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var pipe = OwnedChildPrivatePipe.Create(prefix);
        Assert.StartsWith(prefix, pipe.Name, StringComparison.Ordinal);
        var suffix = pipe.Name[prefix.Length..];
        Assert.Equal(32, suffix.Length);
        Assert.All(suffix, character => Assert.True(Uri.IsHexDigit(character)));
        using var client = new NamedPipeClientStream(".", pipe.Name, PipeDirection.InOut, PipeOptions.Asynchronous);
        var wait = pipe.Stream.WaitForConnectionAsync();
        await client.ConnectAsync(2000);
        await wait.WaitAsync(TimeSpan.FromSeconds(2));
        pipe.Authenticate(Environment.ProcessId);
    }

    [Fact]
    public void UnsupportedEditLikePrefixRemainsRejected()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.Throws<OwnedChildPrivatePipeValidationException>(() => OwnedChildPrivatePipe.Create("whisperdesk-edit-test-"));
        Assert.Throws<OwnedChildPrivatePipeValidationException>(() => OwnedChildPrivatePipe.Create("whisperdesk-vad-test-"));
    }

    [Fact]
    public async Task SharedPrimitiveRejectsWrongPidAndUsesImmutablePrivateFlags()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var pipe = OwnedChildPrivatePipe.Create("whisperdesk-insertion-");
        Assert.StartsWith("whisperdesk-insertion-", pipe.Name, StringComparison.Ordinal);
        Assert.Equal(32, pipe.Name["whisperdesk-insertion-".Length..].Length);
        using var client = new NamedPipeClientStream(".", pipe.Name, PipeDirection.InOut, PipeOptions.Asynchronous);
        var wait = pipe.Stream.WaitForConnectionAsync();
        await client.ConnectAsync(2000);
        await wait.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Throws<OwnedChildPrivatePipeValidationException>(() => pipe.Authenticate(unchecked(Environment.ProcessId + 1)));
        pipe.Authenticate(Environment.ProcessId);
    }

    [Fact]
    public void ServerHandleIsNotInheritable()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var pipe = OwnedChildPrivatePipe.Create("whisperdesk-insertion-");
        Assert.True(GetHandleInformation(pipe.Stream.SafePipeHandle, out var flags));
        Assert.Equal(0u, flags & 1u);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetHandleInformation(Microsoft.Win32.SafeHandles.SafePipeHandle handle, out uint flags);
}
