using WhisperDesk.Core;
using WhisperDesk.Vad.Protocol;

namespace WhisperDesk.VadHost.Tests;

public sealed class HostRejectionTests
{
    [Fact]
    public async Task WrongArchitecturePrivateDllIsRejectedBeforeNativeExecution()
    {
        var root = ActualHostTests.Stage();
        File.Copy(ActualHostTests.Cache + "/microsoft.ml.onnxruntime/1.30.0/runtimes/win-arm64/native/onnxruntime.dll", root + "/native/onnxruntime.dll", true);
        await WithChild(root, root, async pipe =>
        {
            await VadWireStream.WriteAsync(pipe.Stream, VadServerTests.Hello());
            Assert.Equal(VadErrorCode.RuntimeUnavailable, Assert.IsType<VadErrorMessage>(await Reply(pipe)).Code);
        });
    }

    [Theory]
    [InlineData(false)][InlineData(true)]
    public async Task ReparseControlledDirectoryOrRootIsRejected(bool wholeRoot)
    {
        var root = ActualHostTests.Stage();
        var target = wholeRoot ? root : root + "/native";
        Directory.Move(target, target + "-original");
        Directory.CreateSymbolicLink(target, target + "-original");
        await WithChild(root, root, async pipe =>
        {
            await VadWireStream.WriteAsync(pipe.Stream, VadServerTests.Hello());
            Assert.Equal(VadErrorCode.RuntimeUnavailable, Assert.IsType<VadErrorMessage>(await Reply(pipe)).Code);
        });
    }

    public static IEnumerable<object[]> BadArguments()
    {
        const string name = "whisperdesk-vad-0123456789abcdef0123456789abcdef";
        yield return new object[] { Array.Empty<string>() };
        foreach (var suffix in new[] { "", "0", "0123456789ABCDEF0123456789ABCDEF", "../escape", "0123456789abcdef0123456789abcdef0" })
            yield return new object[] { new[] { "--pipe", "whisperdesk-vad-" + suffix, "--parent-pid", "1" } };
        foreach (var pid in new[] { "0", "-1", "+1", " 1", "2147483648", "1.0" })
            yield return new object[] { new[] { "--pipe", name, "--parent-pid", pid } };
        yield return new object[] { new[] { "--pipe", name, "--pipe", name } };
        yield return new object[] { new[] { "--pipe", name, "--parent-pid", "1", "--extra" } };
    }

    [Theory]
    [MemberData(nameof(BadArguments))]
    public async Task InvalidArgumentsExitSilently(string[] args)
    {
        // No private runtime needed: invalid arguments must terminate before connection/loading.
        await using var owner = WindowsOwnedProcess.Create(new ProcessRequest(ActualHostTests.Repo + "/.tools/task-16c-publish/WhisperDesk.VadHost.exe", args),
            ActualHostTests.Repo + "/.tools/task-16c-publish", OwnedProcessOutputMode.DiscardBytes);
        try
        {
            Assert.Equal(OwnedProcessStartStatus.Started, (await owner.StartAsync()).Status);
            Assert.NotEqual(0, (await owner.ParentExit.WaitAsync(TimeSpan.FromSeconds(5))).ExitCode);
            Assert.Equal(string.Empty, (await owner.Completion).StandardError);
        }
        finally
        {
            owner.RequestStop();
            Assert.Equal(OwnedRetirementObservationKind.Confirmed, (await owner.ObserveRetirementAsync(TimeSpan.FromSeconds(30))).Kind);
            await owner.RetirementConfirmed;
        }
    }

    public static IEnumerable<object[]> BrokenNative() => ActualHostTests.NativeNames.SelectMany(name => new[] { new object[] { name, false }, new object[] { name, true } });

    [Theory]
    [MemberData(nameof(BrokenNative))]
    public async Task EachPrivateNativeDependencyFailsClosedDespiteUnrelatedCwdCopy(string name, bool corrupt)
    {
        var root = ActualHostTests.Stage();
        var unrelated = Path.GetDirectoryName(Path.GetDirectoryName(root)!)! + "/unrelated";
        Directory.CreateDirectory(unrelated);
        File.Copy(root + "/native/" + name, unrelated + "/" + name);
        if (corrupt) { using var file = File.OpenWrite(root + "/native/" + name); file.WriteByte(0); }
        else File.Delete(root + "/native/" + name);
        await WithChild(root, unrelated, async pipe =>
        {
            await VadWireStream.WriteAsync(pipe.Stream, VadServerTests.Hello());
            Assert.Equal(VadErrorCode.RuntimeUnavailable, Assert.IsType<VadErrorMessage>(await Reply(pipe)).Code);
        });
    }

    [Theory]
    [InlineData(false)][InlineData(true)]
    public async Task MissingOrCorruptModelReturnsOnlyModelUnavailable(bool corrupt)
    {
        var root = ActualHostTests.Stage();
        if (corrupt) { using var file = File.OpenWrite(root + "/model/silero-v6.2.1.onnx"); file.WriteByte(0); }
        else File.Delete(root + "/model/silero-v6.2.1.onnx");
        await WithChild(root, root, async pipe =>
        {
            await VadWireStream.WriteAsync(pipe.Stream, VadServerTests.Hello());
            var error = Assert.IsType<VadErrorMessage>(await Reply(pipe));
            Assert.Equal(VadErrorCode.ModelUnavailable, error.Code); Assert.Equal(1ul, error.RequestId);
        });
    }

    [Theory]
    [InlineData("parent")][InlineData("malformed")][InlineData("replay")][InlineData("disconnect")]
    public async Task BadPeersRetireWithNonzeroExit(string kind)
    {
        var root = ActualHostTests.Stage();
        await WithChild(root, root, async pipe =>
        {
            if (kind == "parent") { Assert.Null(await Reply(pipe)); return; }
            if (kind == "disconnect") { pipe.Dispose(); return; }
            if (kind == "malformed") { await pipe.Stream.WriteAsync(new byte[] { 1, 0, 0, 0 }); Assert.Null(await Reply(pipe)); return; }
            await VadWireStream.WriteAsync(pipe.Stream, VadServerTests.Hello());
            Assert.Equal(VadMessageKind.Ready, (await Reply(pipe))?.Kind);
            await VadWireStream.WriteAsync(pipe.Stream, VadServerTests.Hello());
            Assert.Equal(VadErrorCode.ProtocolError, Assert.IsType<VadErrorMessage>(await Reply(pipe)).Code);
        }, wrongParent: kind == "parent");
    }

    private static Task<VadMessage?> Reply(OwnedChildPrivatePipe pipe) => VadWireStream.ReadAsync(pipe.Stream).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
    private static async Task WithChild(string root, string cwd, Func<OwnedChildPrivatePipe, Task> exercise, bool wrongParent = false)
    {
        using var pipe = OwnedChildPrivatePipe.Create("whisperdesk-vad-");
        await using var owner = WindowsOwnedProcess.Create(new ProcessRequest(root + "/host/WhisperDesk.VadHost.exe",
            ["--pipe", pipe.Name, "--parent-pid", (wrongParent ? int.MaxValue : Environment.ProcessId).ToString()]), cwd, OwnedProcessOutputMode.DiscardBytes);
        try
        {
            var waiting = pipe.Stream.WaitForConnectionAsync();
            var started = await owner.StartAsync(); Assert.Equal(OwnedProcessStartStatus.Started, started.Status);
            await waiting.WaitAsync(TimeSpan.FromSeconds(6)); pipe.Authenticate(started.ProcessId);
            await exercise(pipe);
            Assert.NotEqual(0, (await owner.ParentExit.WaitAsync(TimeSpan.FromSeconds(10))).ExitCode);
        }
        finally
        {
            owner.RequestStop();
            Assert.Equal(OwnedRetirementObservationKind.Confirmed, (await owner.ObserveRetirementAsync(TimeSpan.FromSeconds(30))).Kind);
            await owner.RetirementConfirmed;
        }
    }
}
