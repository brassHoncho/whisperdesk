using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using Microsoft.Data.Sqlite;
using WhisperDesk.Core;
using Xunit.Abstractions;

namespace WhisperDesk.Core.Tests;

[Collection("RecoverySerial")]
public sealed class RecoveryProcessTests
{
    private readonly ITestOutputHelper _output;

    public RecoveryProcessTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public async Task ActualProcessesEnforceExclusiveOwnershipAndReleaseAfterGracefulOrForcedExit()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (owner, capture) = await fixture.CreateRegisteredAsync();
        var selection = owner.Descriptor!.Selection;
        var original = await File.ReadAllBytesAsync(capture.Artifact.Path);
        await owner.DisposeAsync();

        await using (var holder = await OwnedFixtureProcess.StartAsync(fixture.Root, "hold-open", selection, _output))
        {
            Assert.StartsWith("OPEN Success", await holder.ReadLineAsync());
            await OwnedFixtureProcess.ProbeAsync(fixture.Root, selection, RecoveryResultCode.Busy, _output);
            Assert.Equal(original, await File.ReadAllBytesAsync(capture.Artifact.Path));
            Assert.Single((await fixture.Service.ListAsync()).Items);
            await holder.ReleaseAsync();
        }
        await OwnedFixtureProcess.ProbeAsync(fixture.Root, selection, RecoveryResultCode.Success, _output);

        await using (var crashed = await OwnedFixtureProcess.StartAsync(fixture.Root, "hold-open", selection, _output))
        {
            Assert.StartsWith("OPEN Success", await crashed.ReadLineAsync());
            await crashed.ForceExitAsync();
        }
        await OwnedFixtureProcess.ProbeAsync(fixture.Root, selection, RecoveryResultCode.Success, _output);
        Assert.Equal(0, new FileInfo(Path.Combine(fixture.Paths.Data, "native-v3-recovery.lock")).Length);
        Assert.Equal(original, await File.ReadAllBytesAsync(capture.Artifact.Path));
        Assert.Single((await fixture.Service.ListAsync()).Items);
    }

    [Fact]
    public async Task ForcedExitAfterPublicRegistrationReturnLeavesRecoverablePendingItem()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var recordingId = Guid.NewGuid();
        await using (var child = await OwnedFixtureProcess.StartRegistrationAsync(fixture.Root, recordingId, _output))
        {
            Assert.StartsWith("REGISTER Success", await child.ReadLineAsync());
            await child.ForceExitAsync();
        }

        var item = Assert.Single((await fixture.Service.ListAsync()).Items);
        Assert.Equal(recordingId, item.Selection!.RecordingId);
        Assert.Equal(RecoveryState.Pending, item.State);
        var opened = await fixture.Service.OpenSelectedAsync(item.Selection);
        Assert.Equal(RecoveryResultCode.Success, opened.Code);
        Assert.Equal(RecoveryResultCode.Success, (await opened.Session!.OpenReadAsync()).Code);
        await opened.Session.DisposeAsync();
    }

    [Fact]
    public async Task ForcedExitAfterAtomicHistoryCommitReopensCleanupOnlyWithOneExactHistoryRow()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (owner, _) = await fixture.CreateRegisteredAsync();
        var selection = owner.Descriptor!.Selection;
        var created = owner.Descriptor.CreatedUtc;
        await owner.DisposeAsync();
        await using (var child = await OwnedFixtureProcess.StartAsync(fixture.Root, "history-hold", selection, _output))
        {
            var line = await child.ReadLineAsync();
            Assert.StartsWith("COMMIT Success", line);
            Assert.Contains("STATE=SavedCleanupPending", line);
            Assert.Contains("HISTORY=True", line);
            await child.ForceExitAsync();
        }

        var item = Assert.Single((await fixture.Service.ListAsync()).Items);
        Assert.Equal(RecoveryState.SavedCleanupPending, item.State);
        var history = Assert.Single(await fixture.Store.ListTranscriptsAsync());
        Assert.Equal(selection.RecordingId.ToString("D"), history.Id);
        Assert.Equal("process committed final", history.Text);
        Assert.Equal(created, history.CreatedUtc);
        Assert.Equal("local-provider", history.ProviderId);
    }

    [Fact]
    public async Task ForcedExitAfterCheckedDeleteBeforeRowRemovalPreservesAuthorizedRowAndReplacement()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (owner, capture) = await fixture.CreateRegisteredAsync();
        using (var sharingBlocker = new FileStream(capture.Artifact.Path, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Equal(RecoveryResultCode.CleanupPending, (await owner.DiscardAsync()).Code);
        var cleanupSelection = owner.Descriptor!.Selection;
        await owner.DisposeAsync();

        await using var connection = new SqliteConnection($"Data Source={fixture.Paths.Database};Pooling=False;Default Timeout=5");
        await connection.OpenAsync();
        await using var reserved = connection.BeginTransaction(System.Data.IsolationLevel.Serializable, deferred: false);
        await using (var child = await OwnedFixtureProcess.StartAsync(fixture.Root, "cleanup-block", cleanupSelection, _output))
        {
            Assert.StartsWith("CLEANUP_READY", await child.ReadLineAsync());
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            while (File.Exists(capture.Artifact.Path)) await Task.Delay(25, deadline.Token);
            var query = connection.CreateCommand();
            query.Transaction = reserved;
            query.CommandText = "SELECT count(*) FROM pending_recordings WHERE recording_id=$id";
            query.Parameters.AddWithValue("$id", cleanupSelection.RecordingId.ToString("D"));
            Assert.Equal(1L, await query.ExecuteScalarAsync());
            await child.ForceExitAsync();
        }
        await reserved.RollbackAsync();

        var replacement = Enumerable.Repeat((byte)0x7b, 52).ToArray();
        await File.WriteAllBytesAsync(capture.Artifact.Path, replacement);
        var opened = await fixture.Service.OpenSelectedAsync(cleanupSelection);
        Assert.Equal(RecoveryResultCode.Success, opened.Code);
        Assert.Equal(RecoveryResultCode.CleanupPending, (await opened.Session!.CompleteCleanupAsync()).Code);
        Assert.Equal(replacement, await File.ReadAllBytesAsync(capture.Artifact.Path));
        await opened.Session.DisposeAsync();

        File.Delete(capture.Artifact.Path);
        opened = await fixture.Service.OpenSelectedAsync(cleanupSelection);
        Assert.Equal(RecoveryResultCode.Success, opened.Code);
        Assert.Equal(RecoveryResultCode.Success, (await opened.Session!.CompleteCleanupAsync()).Code);
        await opened.Session.DisposeAsync();
        Assert.Empty((await fixture.Service.ListAsync()).Items);
    }

    private sealed class OwnedFixtureProcess : IAsyncDisposable
    {
        private readonly NamedPipeServerStream _pipe;
        private readonly Process _process;
        private readonly Task<string> _stdout;
        private readonly Task<string> _stderr;
        private readonly ITestOutputHelper _output;
        private bool _settled;

        private OwnedFixtureProcess(NamedPipeServerStream pipe, Process process, ITestOutputHelper output)
        {
            _pipe = pipe;
            _process = process;
            _output = output;
            _stdout = process.StandardOutput.ReadToEndAsync();
            _stderr = process.StandardError.ReadToEndAsync();
        }

        internal static Task<OwnedFixtureProcess> StartRegistrationAsync(string root, Guid recordingId, ITestOutputHelper output) =>
            StartCoreAsync(["register-hold", root, recordingId.ToString("D")], output);

        internal static Task<OwnedFixtureProcess> StartAsync(string root, string mode, RecoverySelection selection, ITestOutputHelper output) =>
            StartCoreAsync([mode, root, selection.RecordingId.ToString("D"), selection.Revision.ToString("D"), selection.State.ToString()], output);

        private static async Task<OwnedFixtureProcess> StartCoreAsync(IReadOnlyList<string> arguments, ITestOutputHelper output)
        {
            var pipeName = $"whisperdesk-recovery-{Guid.NewGuid():N}";
            var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            var executable = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "WhisperDesk.Recovery.ProcessFixture", "debug", "WhisperDesk.Recovery.ProcessFixture.exe"));
            Assert.True(File.Exists(executable), $"Expected isolated recovery fixture output: {executable}");
            var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            start.ArgumentList.Add(pipeName);
            var process = Process.Start(start) ?? throw new InvalidOperationException("The owned recovery fixture process did not start.");
            var owned = new OwnedFixtureProcess(pipe, process, output);
            try
            {
                await pipe.WaitForConnectionAsync().WaitAsync(TimeSpan.FromSeconds(10));
                output.WriteLine($"READY ownedPid={process.Id} mode={arguments[0]} pipe={pipeName} executable={executable}");
                return owned;
            }
            catch
            {
                await owned.ForceExitAsync();
                await owned.DisposeAsync();
                throw;
            }
        }

        internal async Task<string> ReadLineAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var line = await ReceiveAsync(_pipe, timeout.Token);
            _output.WriteLine($"PIPE ownedPid={_process.Id} {line}");
            return line;
        }

        internal async Task ReleaseAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await SendAsync(_pipe, "release", timeout.Token);
            Assert.StartsWith("RELEASED", await ReadLineAsync());
            await SettleAsync(expectZero: true);
        }

        internal async Task ForceExitAsync()
        {
            if (_settled) return;
            if (!_process.HasExited)
            {
                try { _process.Kill(entireProcessTree: true); }
                catch (Exception treeError)
                {
                    _output.WriteLine($"KILL_TREE_FALLBACK ownedPid={_process.Id} error={treeError.GetType().Name}");
                    if (!_process.HasExited) _process.Kill();
                }
            }
            await SettleAsync(expectZero: false);
        }

        internal static async Task ProbeAsync(string root, RecoverySelection selection, RecoveryResultCode expected, ITestOutputHelper output)
        {
            await using var child = await StartAsync(root, "probe", selection, output);
            Assert.StartsWith($"OPEN {expected}", await child.ReadLineAsync());
            await child.SettleAsync(expectZero: true);
        }

        private async Task SettleAsync(bool expectZero)
        {
            if (_settled) return;
            await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            var stdout = await _stdout.WaitAsync(TimeSpan.FromSeconds(5));
            var stderr = await _stderr.WaitAsync(TimeSpan.FromSeconds(5));
            _settled = true;
            _output.WriteLine($"EXIT ownedPid={_process.Id} actualExit={_process.ExitCode} stdoutSettled=True stderrSettled=True stdout={stdout.Trim()} stderr={stderr.Trim()}");
            if (expectZero) Assert.Equal(0, _process.ExitCode);
        }

        public async ValueTask DisposeAsync()
        {
            if (!_settled) await ForceExitAsync();
            _pipe.Dispose();
            _process.Dispose();
        }

        private static async Task SendAsync(PipeStream pipe, string message, CancellationToken ct)
        {
            var bytes = Encoding.UTF8.GetBytes(message + "\n");
            await pipe.WriteAsync(bytes, ct);
            await pipe.FlushAsync(ct);
        }

        private static async Task<string> ReceiveAsync(PipeStream pipe, CancellationToken ct)
        {
            using var buffer = new MemoryStream();
            var one = new byte[1];
            while (true)
            {
                if (await pipe.ReadAsync(one, ct) != 1) throw new EndOfStreamException();
                if (one[0] == (byte)'\n') return Encoding.UTF8.GetString(buffer.ToArray()).TrimEnd('\r');
                if (buffer.Length == 4096) throw new InvalidDataException("Pipe message exceeds its bound.");
                buffer.WriteByte(one[0]);
            }
        }
    }
}
