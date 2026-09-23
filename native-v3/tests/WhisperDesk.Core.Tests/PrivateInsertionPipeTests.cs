using WhisperDesk.Core;
using System.IO.Pipes;

namespace WhisperDesk.Core.Tests;

public sealed class PrivateInsertionPipeTests
{
    [Fact]
    public async Task UsesInsertionPrefixAndSanitizedWrongPidFailure()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var pipe = PrivateInsertionPipe.Create();
        Assert.Matches("^whisperdesk-insertion-[0-9a-f]{32}$", pipe.Name);
        using var client = new NamedPipeClientStream(".", pipe.Name, PipeDirection.InOut, PipeOptions.Asynchronous);
        var wait = pipe.Stream.WaitForConnectionAsync();
        await client.ConnectAsync(2000);
        await wait.WaitAsync(TimeSpan.FromSeconds(2));
        var error = Assert.Throws<InsertionProtocolException>(() => pipe.Authenticate(unchecked(Environment.ProcessId + 1)));
        Assert.Equal("The local insertion protocol failed validation.", error.Message);
        pipe.Authenticate(Environment.ProcessId);
    }
}
