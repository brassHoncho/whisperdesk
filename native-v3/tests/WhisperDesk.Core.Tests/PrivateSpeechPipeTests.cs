using System.IO.Pipes;
using WhisperDesk.Core;
namespace WhisperDesk.Core.Tests;
public sealed class PrivateSpeechPipeTests
{
    [Fact]
    public async Task RejectsConnectedProcessWhosePidIsNotOwnedChild()
    {
        using var pipe = PrivateSpeechPipe.Create();
        var executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
        await using var owned = await WindowsOwnedProcess.LaunchAsync(new(executable, ["-NoProfile", "-Command", "Start-Sleep -Seconds 30"]));
        using var client = new NamedPipeClientStream(".", pipe.Name, PipeDirection.InOut, PipeOptions.Asynchronous);
        var wait = pipe.Stream.WaitForConnectionAsync();
        await client.ConnectAsync(2000);
        await wait.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Throws<TranscriptionException>(() => pipe.Authenticate(owned.ProcessId));
        pipe.Authenticate(Environment.ProcessId);
    }
}
