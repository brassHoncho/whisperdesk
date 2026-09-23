using System.Security.Cryptography;
using System.Text;
using System.IO.Pipes;
using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class LocalCliProviderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "WhisperDeskCliTests", Guid.NewGuid().ToString("N"));
    public LocalCliProviderTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    [Theory]
    [InlineData("success")][InlineData("nonzero")][InlineData("missing")][InlineData("hash")]
    [InlineData("startup")][InlineData("cancel")][InlineData("query_failure")]
    [InlineData("short_start")][InlineData("oversize")][InlineData("create_failed")]
    public async Task ResourceCompositionUsesActualExecutorRunnerAndOwner(string scenario)
    {
        var fixture = CreateFixture(); var query = new OwnedProcessResourceTests.Query { Fail = scenario == "query_failure" };
        var native = new WindowsOwnedProcessLifecycleTests.ScriptedNative
        {
            SignalParentOnResume = scenario != "cancel", SignalParentOnTerminateProcess = true, ActiveProcesses = 0,
            ExitCode = scenario == "nonzero" ? 7 : 0, FailureAt = scenario == "startup" ? "resume" : scenario == "create_failed" ? "create" : null,
            BlockThreadClose = scenario == "short_start"
        };
        native.OnResume = () =>
        {
            if (scenario is "success" or "query_failure" or "short_start" or "oversize")
            {
                var match = System.Text.RegularExpressions.Regex.Match(native.CommandLine, "-of (?:\"([^\"]+)\"|(\\S+))");
                Assert.True(match.Success); File.WriteAllText((match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value) + ".txt", scenario == "oversize" ? new string('x', 8 * 1024 * 1024 + 1) : "synthetic result");
            }
        };
        var settings = fixture.Settings with { CollectOwnedProcessResources = true };
        if (scenario == "hash") settings = settings with { ExpectedModelSha256 = new string('0', 64) };
        var provider = new LocalCliProvider(LocalCliKind.WhisperCpp, settings, new LocalProcessExecutor(native, query, TimeProvider.System), _root);
        using var cancellation = new CancellationTokenSource(); var session = Guid.NewGuid();
        var invocation = provider.TranscribeAsync(new(session, fixture.Wav), cancellation.Token);
        if (scenario == "short_start")
        {
            Assert.True(native.ThreadCloseBlocked.Wait(TimeSpan.FromSeconds(3)));
            try
            {
                var deadline = DateTime.UtcNow.AddSeconds(3);
                while (query.Calls.Count < 4 && DateTime.UtcNow < deadline) await Task.Delay(10);
                Assert.Equal(4, query.Calls.Count); Assert.False(invocation.IsCompleted);
            }
            finally { native.AllowThreadClose.Set(); }
        }
        if (scenario == "cancel")
        {
            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (native.ResumeCalls == 0 && DateTime.UtcNow < deadline) await Task.Delay(10);
            Assert.Equal(1, native.ResumeCalls); cancellation.Cancel();
        }
        if (scenario is "success" or "query_failure" or "short_start") Assert.Equal("synthetic result", (await invocation).Text);
        else await Assert.ThrowsAsync<TranscriptionException>(() => invocation);
        var snapshot = provider.ResourceObservation!; Assert.Equal(session, snapshot.SessionId);
        if (scenario is "hash" or "create_failed") { Assert.Null(snapshot.ProcessGeneration); Assert.Empty(query.Calls); }
        else
        {
            Assert.NotNull(snapshot.CreatedSuspended); Assert.NotNull(snapshot.ExitObserved); Assert.Null(snapshot.Settled);
            Assert.All(query.Calls, h => Assert.Equal(native.ProcessHandle, h)); Assert.True(native.AllAcquiredHandlesReleasedExactlyOnce());
            if (scenario == "query_failure") Assert.Equal("query_failed", snapshot.CreatedSuspended.Cpu.Status);
        }
        Assert.Empty(Directory.GetFiles(_root, "*.txt"));
    }

    [Fact]
    public async Task ResourceAdmissionRejectsCompetitorsAndSameGuidNextAttemptResetsEvidence()
    {
        var fixture = CreateFixture(); var query = new OwnedProcessResourceTests.Query { Block = true };
        var native = new WindowsOwnedProcessLifecycleTests.ScriptedNative { SignalParentOnResume = true, ActiveProcesses = 0 };
        var provider = new LocalCliProvider(LocalCliKind.WhisperCpp, fixture.Settings with { CollectOwnedProcessResources = true },
            new LocalProcessExecutor(native, query, TimeProvider.System), _root);
        var session = Guid.NewGuid(); var invocation = provider.TranscribeAsync(new(session, fixture.Wav), default);
        Assert.True(query.Entered.Wait(TimeSpan.FromSeconds(3)));
        try
        {
            await Assert.ThrowsAsync<TranscriptionException>(() => provider.TranscribeAsync(new(Guid.NewGuid(), fixture.Wav), default));
            Assert.Null(provider.ResourceObservation);
        }
        finally { query.Release.Set(); }
        await Assert.ThrowsAsync<TranscriptionException>(() => invocation); var first = provider.ResourceObservation;
        Assert.NotNull(first!.CreatedSuspended);
        await File.WriteAllBytesAsync(fixture.Wav, [0]);
        await Assert.ThrowsAsync<TranscriptionException>(() => provider.TranscribeAsync(new(session, fixture.Wav), default));
        Assert.NotSame(first, provider.ResourceObservation); Assert.Null(provider.ResourceObservation!.ProcessGeneration);
    }

    [Fact]
    public async Task IgnoringCustomExecutorCannotFabricateResourceEvidence()
    {
        var fixture = CreateFixture(); var provider = new LocalCliProvider(LocalCliKind.WhisperCpp,
            fixture.Settings with { CollectOwnedProcessResources = true }, new FakeExecutor(writeOutput: true), _root);
        await provider.TranscribeAsync(new(Guid.NewGuid(), fixture.Wav), default);
        Assert.Equal("observation_missing", provider.ResourceObservation!.AcquisitionStatus); Assert.Null(provider.ResourceObservation.ProcessGeneration);
    }

    [Fact]
    public async Task WrongHashRejectsBeforeLaunch()
    {
        var fixture = CreateFixture(); var executor = new FakeExecutor();
        var provider = new LocalCliProvider(LocalCliKind.WhisperCpp, fixture.Settings with { ExpectedModelSha256 = new string('0', 64) }, executor);
        var ex = await Assert.ThrowsAsync<TranscriptionException>(() => provider.TranscribeAsync(new(Guid.NewGuid(), fixture.Wav), default));
        Assert.Equal(TranscriptionErrorCode.ModelHashMismatch, ex.Code); Assert.Equal(0, executor.Calls);
    }

    [Fact]
    public async Task WhisperArgumentsAreTypedAndOutputIsReadAndCleaned()
    {
        var fixture = CreateFixture(); var executor = new FakeExecutor(writeOutput: true);
        var provider = new LocalCliProvider(LocalCliKind.WhisperCpp, fixture.Settings, executor); var id = Guid.NewGuid();
        var result = await provider.TranscribeAsync(new(id, fixture.Wav), default);
        Assert.Equal("safe result", result.Text); Assert.Equal(id, result.SessionId);
        Assert.Contains("-otxt", executor.Last!.Arguments); Assert.Contains(fixture.Model, executor.Last.Arguments); Assert.DoesNotContain("serve", executor.Last.Arguments);
        var outputBase = executor.Last.Arguments[executor.Last.Arguments.ToList().IndexOf("-of") + 1]; Assert.False(File.Exists(outputBase + ".txt"));
    }

    [Fact]
    public async Task NonzeroExitIsStructuredFailure()
    {
        var fixture = CreateFixture(); var provider = new LocalCliProvider(LocalCliKind.Nemo, fixture.Settings, new FakeExecutor(exitCode: 7));
        var ex = await Assert.ThrowsAsync<TranscriptionException>(() => provider.TranscribeAsync(new(Guid.NewGuid(), fixture.Wav), default));
        Assert.Equal(TranscriptionErrorCode.ProviderFailed, ex.Code); Assert.DoesNotContain(fixture.Wav, ex.Message);
    }

    [Fact]
    public async Task InvalidWavRejectsBeforeLaunch()
    {
        var fixture = CreateFixture(); await File.WriteAllTextAsync(fixture.Wav, "invalid"); var executor = new FakeExecutor();
        var provider = new LocalCliProvider(LocalCliKind.WhisperCpp, fixture.Settings, executor);
        var ex = await Assert.ThrowsAsync<TranscriptionException>(() => provider.TranscribeAsync(new(Guid.NewGuid(), fixture.Wav), default));
        Assert.Equal(TranscriptionErrorCode.AudioInvalid, ex.Code); Assert.Equal(0, executor.Calls);
    }

    [Theory]
    [InlineData(4, 37)] // RIFF extent excludes bytes
    [InlineData(28, 12345)] // byte rate
    [InlineData(32, 4)] // block alignment
    [InlineData(40, 1)] // sample data not aligned to 16-bit samples
    public async Task MalformedWavStructureRejectsBeforeLaunch(int offset, int value)
    {
        var fixture = CreateFixture(); var bytes = await File.ReadAllBytesAsync(fixture.Wav);
        if (offset is 32) BitConverter.GetBytes((short)value).CopyTo(bytes, offset); else BitConverter.GetBytes(value).CopyTo(bytes, offset);
        await File.WriteAllBytesAsync(fixture.Wav, bytes); var executor = new FakeExecutor();
        var provider = new LocalCliProvider(LocalCliKind.WhisperCpp, fixture.Settings, executor);
        var error = await Assert.ThrowsAsync<TranscriptionException>(() => provider.TranscribeAsync(new(Guid.NewGuid(), fixture.Wav), default));
        Assert.Equal(TranscriptionErrorCode.AudioInvalid, error.Code); Assert.Equal(0, executor.Calls);
    }

    [Fact]
    public async Task TranscriptOutputHasHardSizeLimitAndIsCleaned()
    {
        var fixture = CreateFixture(); var executor = new FakeExecutor(writeOutput: true, outputSize: 8 * 1024 * 1024 + 1);
        var provider = new LocalCliProvider(LocalCliKind.WhisperCpp, fixture.Settings, executor);
        var error = await Assert.ThrowsAsync<TranscriptionException>(() => provider.TranscribeAsync(new(Guid.NewGuid(), fixture.Wav), default));
        Assert.Equal(TranscriptionErrorCode.ProviderFailed, error.Code);
        var args = executor.Last!.Arguments.ToList(); Assert.False(File.Exists(args[args.IndexOf("-of") + 1] + ".txt"));
    }

    [Fact]
    public async Task SuppliedScratchDirectoryOwnsOnlyTheGeneratedOutput()
    {
        var fixture = CreateFixture(); var scratch = Path.Combine(_root, "private-scratch"); Directory.CreateDirectory(scratch);
        var sentinel = Path.Combine(scratch, "sentinel.keep"); await File.WriteAllTextAsync(sentinel, "owned elsewhere");
        var executor = new FakeExecutor(writeOutput: true);
        var provider = new LocalCliProvider(LocalCliKind.WhisperCpp, fixture.Settings, executor, scratch);
        var result = await provider.TranscribeAsync(new(Guid.NewGuid(), fixture.Wav), default);
        Assert.Equal("safe result", result.Text);
        var args = executor.Last!.Arguments.ToList(); var outputBase = args[args.IndexOf("-of") + 1];
        Assert.Equal(scratch, Path.GetDirectoryName(outputBase));
        Assert.False(File.Exists(outputBase + ".txt")); Assert.True(File.Exists(sentinel));
    }

    [Theory]
    [InlineData("relative")]
    [InlineData("")]
    public void InvalidSuppliedScratchIsRejectedBeforeExecutorUse(string scratch)
    {
        var fixture = CreateFixture(); var executor = new FakeExecutor();
        Assert.Throws<ArgumentException>(() => new LocalCliProvider(LocalCliKind.Nemo, fixture.Settings, executor, scratch));
        Assert.Equal(0, executor.Calls);
    }

    [Fact]
    public async Task RealProcessCancellationReturnsWithinBound()
    {
        var powershell = PowerShellPath(); var pidFile = Path.Combine(_root, "direct.pid"); using var cancellation = new CancellationTokenSource();
        var script = $"Set-Content -LiteralPath '{pidFile.Replace("'", "''")}' -Value $PID; Start-Sleep -Seconds 30";
        var started = DateTime.UtcNow;
        var execution = new LocalProcessExecutor().ExecuteAsync(new(powershell, new[] { "-NoProfile", "-Command", script }), cancellation.Token);
        await WaitForFileAsync(pidFile); var pid = int.Parse((await File.ReadAllTextAsync(pidFile)).Trim()); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5));
        await AssertProcessExitedAsync(pid);
    }

    [Fact]
    public async Task CancellationKillsDescendantProcess()
    {
        var powershell = PowerShellPath(); var pidFile = Path.Combine(_root, "descendant.pid"); using var cancellation = new CancellationTokenSource();
        var escapedExe = powershell.Replace("'", "''"); var escapedPid = pidFile.Replace("'", "''");
        var script = $"$p=Start-Process -FilePath '{escapedExe}' -ArgumentList @('-NoProfile','-Command','Start-Sleep -Seconds 30') -NoNewWindow -PassThru; Set-Content -LiteralPath '{escapedPid}' -Value $p.Id; Start-Sleep -Seconds 30";
        var execution = new LocalProcessExecutor().ExecuteAsync(new(powershell, new[] { "-NoProfile", "-Command", script }), cancellation.Token);
        await WaitForFileAsync(pidFile); var childPid = int.Parse((await File.ReadAllTextAsync(pidFile)).Trim()); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution);
        await AssertProcessExitedAsync(childPid);
    }

    [Fact]
    public async Task ParentExitWithChildHoldingPipesDoesNotHangDrains()
    {
        var powershell = PowerShellPath(); var pidFile = Path.Combine(_root, "child.pid");
        var escapedExe = powershell.Replace("'", "''"); var escapedPid = pidFile.Replace("'", "''");
        var childCommand = "[Console]::Error.WriteLine('held'); Start-Sleep -Seconds 30";
        var script = $"$p=Start-Process -FilePath '{escapedExe}' -ArgumentList @('-NoProfile','-Command',\"{childCommand}\") -NoNewWindow -PassThru; Set-Content -LiteralPath '{escapedPid}' -Value $p.Id";
        var started = DateTime.UtcNow;
        var result = await new LocalProcessExecutor().ExecuteAsync(new(powershell, new[] { "-NoProfile", "-Command", script }), default);
        Assert.Equal(0, result.ExitCode); Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5)); Assert.True(File.Exists(pidFile));
        var childPid = int.Parse((await File.ReadAllTextAsync(pidFile)).Trim());
        await AssertProcessExitedAsync(childPid);
    }

    [Fact]
    public async Task LaunchDoesNotInheritUnrelatedInheritableHandle()
    {
        // This pipe models another overlapping invocation's still-inheritable write handle.
        // EOF arrives only after every write handle closes; a broad inheritHandles launch would
        // keep it alive in the sleeping child and make this assertion time out.
        using var sentinel = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        _ = sentinel.GetClientHandleAsString();
        using var cancellation = new CancellationTokenSource();
        var execution = new LocalProcessExecutor().ExecuteAsync(new(PowerShellPath(),
            new[] { "-NoProfile", "-Command", "Start-Sleep -Seconds 30" }), cancellation.Token);
        sentinel.DisposeLocalCopyOfClientHandle();
        var buffer = new byte[1];
        var read = await sentinel.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(0, read);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution);
    }

    private static string PowerShellPath() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "WindowsPowerShell", "v1.0", "powershell.exe");

    private static async Task WaitForFileAsync(string path)
    {
        for (var i = 0; i < 100 && !File.Exists(path); i++) await Task.Delay(25);
        Assert.True(File.Exists(path), "Subprocess did not publish its PID.");
    }

    private static async Task AssertProcessExitedAsync(int pid)
    {
        for (var i = 0; i < 100; i++)
        {
            try { if (System.Diagnostics.Process.GetProcessById(pid).HasExited) return; }
            catch (ArgumentException) { return; }
            await Task.Delay(25);
        }
        Assert.Fail($"Process {pid} survived its owning CLI invocation.");
    }

    private (string Wav, string Model, ProviderSettings Settings) CreateFixture()
    {
        var exe = Path.Combine(_root, "runtime.exe"); File.WriteAllBytes(exe, [1]);
        var model = Path.Combine(_root, "model.gguf"); File.WriteAllText(model, "small fake model");
        var wav = Path.Combine(_root, "audio.wav"); WriteWav(wav);
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(model)));
        return (wav, model, new(exe, model, hash, 4));
    }

    private static void WriteWav(string path)
    {
        using var file = File.Create(path); using var w = new BinaryWriter(file, Encoding.ASCII);
        w.Write(Encoding.ASCII.GetBytes("RIFF")); w.Write(38); w.Write(Encoding.ASCII.GetBytes("WAVEfmt ")); w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(16000); w.Write(32000); w.Write((short)2); w.Write((short)16); w.Write(Encoding.ASCII.GetBytes("data")); w.Write(2); w.Write((short)0);
    }

    private sealed class FakeExecutor(int exitCode = 0, bool writeOutput = false, int outputSize = 0) : IProcessExecutor
    {
        public int Calls { get; private set; } public ProcessRequest? Last { get; private set; }
        public Task<ProcessResult> ExecuteAsync(ProcessRequest request, CancellationToken cancellationToken)
        {
            Calls++; Last = request;
            if (writeOutput)
            {
                var list = request.Arguments.ToList(); var index = list.IndexOf("-of"); var path = index >= 0 ? list[index + 1] + ".txt" : list[list.IndexOf("--output") + 1];
                File.WriteAllText(path, outputSize > 0 ? new string('x', outputSize) : "safe result\n");
            }
            return Task.FromResult(new ProcessResult(exitCode, "bounded diagnostic"));
        }
    }
}
