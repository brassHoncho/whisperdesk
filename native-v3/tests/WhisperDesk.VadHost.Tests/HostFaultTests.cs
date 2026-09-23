using WhisperDesk.Core;
using WhisperDesk.Vad.Protocol;

namespace WhisperDesk.VadHost.Tests;

public sealed class HostFaultTests
{
    [Theory]
    [InlineData("output")][InlineData("contained-output")][InlineData("managed-fault")][InlineData("crash")][InlineData("hang")]
    public async Task OwnedFaultHelperRetiresWithoutRetainingNativeOrManagedDiagnostics(string mode)
    {
        var root = HelperStage();
        using var pipe = OwnedChildPrivatePipe.Create("whisperdesk-vad-");
        await using var owner = WindowsOwnedProcess.Create(new ProcessRequest(root + "/host/WhisperDesk.VadHost.TestHelper.exe", [mode, pipe.Name]), root, OwnedProcessOutputMode.DiscardBytes);
        try
        {
            var waiting = pipe.Stream.WaitForConnectionAsync();
            var started = await owner.StartAsync(); Assert.Equal(OwnedProcessStartStatus.Started, started.Status);
            await waiting.WaitAsync(TimeSpan.FromSeconds(6)); pipe.Authenticate(started.ProcessId);
            var ready = new byte[1]; Assert.Equal(1, await pipe.Stream.ReadAsync(ready).AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(1, ready[0]); await pipe.Stream.WriteAsync(new byte[] { 1 });
            if (mode == "hang")
            {
                await Task.Delay(250); Assert.False(owner.ParentExit.IsCompleted); owner.RequestStop();
            }
            var exit = await owner.ParentExit.WaitAsync(TimeSpan.FromSeconds(10));
            if (mode is "output" or "contained-output") Assert.Equal(0, exit.ExitCode); else Assert.NotEqual(0, exit.ExitCode);
            Assert.Equal(string.Empty, (await owner.Completion.WaitAsync(TimeSpan.FromSeconds(10))).StandardError);
        }
        finally
        {
            owner.RequestStop();
            Assert.Equal(OwnedRetirementObservationKind.Confirmed, (await owner.ObserveRetirementAsync(TimeSpan.FromSeconds(30))).Kind);
            await owner.RetirementConfirmed;
        }
    }

    [Theory]
    [InlineData(false)][InlineData(true)]
    public async Task PrivateBootstrapRejectsConflictingPreloadAndIgnoresChildOnlyHostilePath(bool preload)
    {
        var root = HelperStage();
        Directory.CreateDirectory(root + "/unrelated");
        File.Copy(root + "/native/vcruntime140.dll", root + "/unrelated/vcruntime140.dll");
        File.Copy(root + "/native/onnxruntime.dll", root + "/unrelated/onnxruntime.dll");
        using var pipe = OwnedChildPrivatePipe.Create("whisperdesk-vad-");
        await using var owner = WindowsOwnedProcess.Create(new ProcessRequest(root + "/host/WhisperDesk.VadHost.TestHelper.exe",
            [preload ? "preload" : "hostile-path", "--pipe", pipe.Name, "--parent-pid", Environment.ProcessId.ToString()]), root + "/unrelated", OwnedProcessOutputMode.DiscardBytes);
        try
        {
            var waiting = pipe.Stream.WaitForConnectionAsync();
            var started = await owner.StartAsync(); Assert.Equal(OwnedProcessStartStatus.Started, started.Status);
            await waiting.WaitAsync(TimeSpan.FromSeconds(6)); pipe.Authenticate(started.ProcessId);
            await VadWireStream.WriteAsync(pipe.Stream, VadServerTests.Hello());
            var reply = await VadWireStream.ReadAsync(pipe.Stream).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            if (preload) Assert.Equal(VadErrorCode.RuntimeUnavailable, Assert.IsType<VadErrorMessage>(reply).Code);
            else
            {
                Assert.Equal(VadMessageKind.Ready, reply?.Kind);
                await VadWireStream.WriteAsync(pipe.Stream, new VadSignalMessage(VadMessageKind.Shutdown, 2, Guid.Empty));
                Assert.Equal(VadMessageKind.Bye, (await VadWireStream.ReadAsync(pipe.Stream))?.Kind);
            }
            var exit = (await owner.ParentExit.WaitAsync(TimeSpan.FromSeconds(10))).ExitCode;
            if (preload) Assert.NotEqual(0, exit); else Assert.Equal(0, exit);
        }
        finally
        {
            owner.RequestStop();
            Assert.Equal(OwnedRetirementObservationKind.Confirmed, (await owner.ObserveRetirementAsync(TimeSpan.FromSeconds(30))).Kind);
            await owner.RetirementConfirmed;
        }
    }

    private static string HelperStage()
    {
        var root = ActualHostTests.Stage();
        foreach (var file in Directory.GetFiles(ActualHostTests.Repo + "/.tools/task-16c-helper-publish"))
            if (!ActualHostTests.NativeNames.Contains(Path.GetFileName(file), StringComparer.OrdinalIgnoreCase) && !file.EndsWith(".lib", StringComparison.OrdinalIgnoreCase))
                File.Copy(file, root + "/host/" + Path.GetFileName(file), overwrite: true);
        return root;
    }
}
