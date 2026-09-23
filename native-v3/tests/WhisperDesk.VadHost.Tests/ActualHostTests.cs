using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using WhisperDesk.Core;
using WhisperDesk.Vad.Protocol;
using Xunit.Abstractions;

namespace WhisperDesk.VadHost.Tests;

public sealed class ActualHostTests(ITestOutputHelper output)
{
    internal const string Repo = "C:/tools/whisper_dictation/text_to_voice_v4/.claude/worktrees/native-overhaul";
    internal const string Cache = Repo + "/.tools/task-16a-cli/.nuget/packages";
    internal const string Vc = "C:/Program Files/Microsoft Visual Studio/18/Community/VC/Redist/MSVC/14.50.35710/x64/Microsoft.VC145.CRT";
    internal static readonly string[] NativeNames = ["vcruntime140.dll", "vcruntime140_1.dll", "msvcp140.dll", "msvcp140_1.dll", "onnxruntime_providers_shared.dll", "onnxruntime.dll"];

    [Fact]
    public void DefaultStageReturnsResolvedVadRootWithCompletePayload()
    {
        var root = Stage();

        Assert.EndsWith(Path.Combine("Runtime", "Vad"), root, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(root, "host", "WhisperDesk.VadHost.exe")));
        Assert.True(File.Exists(Path.Combine(root, "model", "silero-v6.2.1.onnx")));
        Assert.All(NativeNames, name => Assert.True(File.Exists(Path.Combine(root, "native", name))));
    }

    [Fact]
    public async Task PublishedHostAuthenticatesAndPerformsRealPrivateInference()
    {
        await ExecutePublishedHostAuthenticatesAndPerformsRealPrivateInference(Stage());
    }

    [Theory]
    [InlineData(205, 246, 257, 242, 276, 222)]
    [InlineData(280, 321, 332, 317, 351, 297)]
    public async Task PublishedHostAtLongStageGeometryAuthenticatesAndPerformsRealPrivateInference(
        int stageRootLength, int executableLength, int providerLength, int modelLength, int maximumPayloadLength,
        int hostDirectoryLength)
    {
        var stageRoot = Stage(stageRootLength);
        var vadRoot = Path.Combine(stageRoot, "Runtime", "Vad");
        var executable = Path.Combine(vadRoot, "host", "WhisperDesk.VadHost.exe");
        var provider = Path.Combine(vadRoot, "native", "onnxruntime_providers_shared.dll");
        var model = Path.Combine(vadRoot, "model", "silero-v6.2.1.onnx");
        var maximumPayload = StageEntries().Max(entry => Path.Combine(stageRoot, NativeRelative(entry.Path)).Length);

        Assert.Equal(stageRootLength, stageRoot.Length);
        Assert.Equal(executableLength, executable.Length);
        Assert.Equal(providerLength, provider.Length);
        Assert.Equal(modelLength, model.Length);
        Assert.Equal(maximumPayloadLength, maximumPayload);
        Assert.Equal(hostDirectoryLength, Path.Combine(vadRoot, "host").Length);
        Assert.All(stageRoot.Split(Path.DirectorySeparatorChar), component => Assert.InRange(component.Length, 1, 255));
        output.WriteLine($"GEOMETRY stage={stageRoot.Length} executable={executable.Length} provider={provider.Length} model={model.Length} maximumPayload={maximumPayload}");

        await ExecutePublishedHostAuthenticatesAndPerformsRealPrivateInference(vadRoot);
    }

    private async Task ExecutePublishedHostAuthenticatesAndPerformsRealPrivateInference(string root)
    {
        var completedInference = false;
        using var pipe = OwnedChildPrivatePipe.Create("whisperdesk-vad-");
        var executable = Path.Combine(root, "host", "WhisperDesk.VadHost.exe");
        var physicalHostDirectory = Path.Combine(root, "host");
        var requestedWorkingDirectory = VadWindowsBindings.ProcessWorkingDirectory;
        output.WriteLine($"LAUNCH executable={executable.Length} physicalHostDirectory={physicalHostDirectory.Length} requestedWorkingDirectory={requestedWorkingDirectory} requestedWorkingDirectoryLength={requestedWorkingDirectory.Length} productionFactory=true");
        await using var owner = VadWindowsBindings.CreateOwnedProcess(executable, pipe.Name);
        try
        {
            var wait = pipe.Stream.WaitForConnectionAsync();
            var started = await owner.StartAsync();
            output.WriteLine($"LIFECYCLE startStatus={started.Status} startFault={started.Fault} ownerFault={owner.Fault} pid={started.ProcessId}");
            Assert.Equal(OwnedProcessStartStatus.Started, started.Status);
            Assert.True(await Task.WhenAny(wait, Task.Delay(6000)) == wait, "Published child did not connect.");
            await wait;
            pipe.Authenticate(started.ProcessId); // Authenticate exact owned child before Hello or samples.
            output.WriteLine($"LIFECYCLE started pid={started.ProcessId} authenticated=true");
            using (var beforeHello = Process.GetProcessById(started.ProcessId))
                Assert.DoesNotContain(beforeHello.Modules.Cast<ProcessModule>(), m => string.Equals(m.ModuleName, "onnxruntime.dll", StringComparison.OrdinalIgnoreCase));
            await VadWireStream.WriteAsync(pipe.Stream, VadServerTests.Hello());
            var ready = await VadWireStream.ReadAsync(pipe.Stream).AsTask().WaitAsync(TimeSpan.FromSeconds(15));
            output.WriteLine($"PROTOCOL hello-reply={ready?.Kind} error={((ready as VadErrorMessage)?.Code.ToString() ?? "none")}");
            Assert.Equal(VadMessageKind.Ready, ready?.Kind);
            var session = Guid.NewGuid();
            await VadWireStream.WriteAsync(pipe.Stream, new VadSignalMessage(VadMessageKind.Start, 2, session));
            Assert.Equal(VadMessageKind.Started, (await VadWireStream.ReadAsync(pipe.Stream))?.Kind);
            await VadWireStream.WriteAsync(pipe.Stream, new VadInferMessage(3, session, 0, 0, 512, new float[512]));
            var probability = Assert.IsType<VadResultMessage>(await VadWireStream.ReadAsync(pipe.Stream));
            Assert.InRange(probability.Probability, 0.00166f, 0.00168f);
            await VadWireStream.WriteAsync(pipe.Stream, new VadInferMessage(4, session, 1, 512, 512, new float[512]));
            var second = Assert.IsType<VadResultMessage>(await VadWireStream.ReadAsync(pipe.Stream));
            Assert.InRange(second.Probability, 0.0068738596f, 0.0068938596f);
            Assert.Equal(1ul, second.FrameSequence); Assert.Equal(512ul, second.SampleOffset);
            using var child = Process.GetProcessById(started.ProcessId);
            foreach (var name in NativeNames)
            {
                var module = child.Modules.Cast<ProcessModule>().Single(m => string.Equals(m.ModuleName, name, StringComparison.OrdinalIgnoreCase));
                Assert.Equal(Path.GetFullPath(root + "/native/" + name), PrivateVadRuntime.NormalizeLocalProcessPath(module.FileName), ignoreCase: true);
                output.WriteLine("MODULE " + module.FileName + " SHA256=" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(module.FileName))));
                Assert.Throws<IOException>(() => { using var replacement = new FileStream(module.FileName, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete); });
            }
            foreach (var directory in new[] { root, root + "/native", root + "/model", root + "/host" })
                Assert.Throws<IOException>(() => Directory.Move(directory, directory + "-replacement"));
            Assert.DoesNotContain(Process.GetCurrentProcess().Modules.Cast<ProcessModule>(), m => string.Equals(m.ModuleName, "onnxruntime.dll", StringComparison.OrdinalIgnoreCase));
            await VadWireStream.WriteAsync(pipe.Stream, new VadEndMessage(VadMessageKind.End, 5, session, 1024));
            Assert.Equal(VadMessageKind.Ended, (await VadWireStream.ReadAsync(pipe.Stream))?.Kind);
            await VadWireStream.WriteAsync(pipe.Stream, new VadSignalMessage(VadMessageKind.Shutdown, 6, Guid.Empty));
            Assert.Equal(VadMessageKind.Bye, (await VadWireStream.ReadAsync(pipe.Stream))?.Kind);
            Assert.Equal(0, (await owner.ParentExit.WaitAsync(TimeSpan.FromSeconds(10))).ExitCode);
            completedInference = true;
        }
        finally
        {
            owner.RequestStop();
            var retirement = await owner.ObserveRetirementAsync(TimeSpan.FromSeconds(30));
            output.WriteLine($"RETIREMENT observation={retirement.Kind} retirement={retirement.Retirement?.Kind.ToString() ?? "none"} fault={retirement.Fault}");
            Assert.Equal(OwnedRetirementObservationKind.Confirmed, retirement.Kind);
            if (completedInference) Assert.Equal(OwnedRetirementKind.CreatedChildTreeExited, retirement.Retirement?.Kind);
            await owner.RetirementConfirmed;
        }
    }

    internal static string Stage()
    {
        var root = Path.GetFullPath(Repo + "/.tools/task-16c-fixtures/" + Guid.NewGuid().ToString("N"));
        return Path.Combine(CopyVerifiedStage(root), "Runtime", "Vad");
    }

    private static string Stage(int requiredLength)
    {
        var ownershipRoot = Path.GetFullPath(Repo + "/.tools/task-16c-p2h-tests/" + Guid.NewGuid().ToString("N"));
        var root = ownershipRoot;
        while (root.Length < requiredLength)
        {
            var remaining = requiredLength - root.Length;
            if (remaining < 2) throw new InvalidOperationException("The requested stage geometry cannot be represented canonically.");
            root = Path.Combine(root, new string('p', Math.Min(255, remaining - 1)));
        }
        Assert.Equal(requiredLength, root.Length);
        Assert.False(Directory.Exists(Native(root)), "The resolved owned stage root must start absent.");
        return CopyVerifiedStage(root);
    }

    private static string CopyVerifiedStage(string destination)
    {
        var staged = Path.GetFullPath(Environment.GetEnvironmentVariable("WD_VAD_TEST_STAGE")
            ?? throw new InvalidOperationException("The approved stage is required."));
        var entries = StageEntries();
        var inventory = Directory.GetFiles(Path.Combine(staged, "Runtime", "Vad"), "*", SearchOption.AllDirectories)
            .Select(file => "Runtime/Vad/" + Path.GetRelativePath(Path.Combine(staged, "Runtime", "Vad"), file).Replace('\\', '/'))
            .Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(entries.Select(entry => entry.Path).Order(StringComparer.Ordinal), inventory);

        foreach (var entry in entries)
        {
            var relative = NativeRelative(entry.Path);
            var source = Path.Combine(staged, relative);
            var bytes = File.ReadAllBytes(source);
            Assert.Equal(entry.Bytes, bytes.LongLength);
            Assert.Equal(entry.Sha256, Convert.ToHexString(SHA256.HashData(bytes)), ignoreCase: true);

            var target = Path.Combine(destination, relative);
            Directory.CreateDirectory(Native(Path.GetDirectoryName(target)!));
            using (var stream = new FileStream(Native(target), FileMode.CreateNew, FileAccess.Write, FileShare.None))
                stream.Write(bytes);
            var copied = File.ReadAllBytes(Native(target));
            Assert.Equal(entry.Bytes, copied.LongLength);
            Assert.Equal(entry.Sha256, Convert.ToHexString(SHA256.HashData(copied)), ignoreCase: true);
        }
        return destination;
    }

    private static StageEntry[] StageEntries()
    {
        var staged = Path.GetFullPath(Environment.GetEnvironmentVariable("WD_VAD_TEST_STAGE")
            ?? throw new InvalidOperationException("The approved stage is required."));
        using var manifest = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(staged, "manifest.json")));
        Assert.Equal(1, manifest.RootElement.GetProperty("schemaVersion").GetInt32());
        var entries = manifest.RootElement.GetProperty("files").EnumerateArray().Select(file => new StageEntry(
            file.GetProperty("path").GetString() ?? throw new InvalidDataException(),
            file.GetProperty("bytes").GetInt64(),
            file.GetProperty("sha256").GetString() ?? throw new InvalidDataException())).ToArray();
        Assert.NotEmpty(entries);
        Assert.Equal(entries.Length, entries.Select(entry => entry.Path).Distinct(StringComparer.Ordinal).Count());
        Assert.All(entries, entry =>
        {
            Assert.StartsWith("Runtime/Vad/", entry.Path, StringComparison.Ordinal);
            Assert.DoesNotContain('\\', entry.Path);
            Assert.DoesNotContain("/../", entry.Path, StringComparison.Ordinal);
        });
        return entries;
    }

    private static string NativeRelative(string manifestPath) => manifestPath.Replace('/', Path.DirectorySeparatorChar);
    private static string Native(string canonicalPath) => @"\\?\" + canonicalPath;
    private sealed record StageEntry(string Path, long Bytes, string Sha256);
}
