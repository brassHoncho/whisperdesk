using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class WindowsOwnedProcessTests : IDisposable
{
    private readonly string _selectedRoot;
    private readonly string _root;
    private readonly List<WindowsOwnedProcess> _owners = [];

    public WindowsOwnedProcessTests()
    {
        var acceptance = Environment.GetEnvironmentVariable("WHISPERDESK_OWNED_PROCESS_ACCEPTANCE") == "1";
        if (acceptance)
        {
            var requested = Environment.GetEnvironmentVariable("WHISPERDESK_OWNED_PROCESS_TEST_ROOT");
            if (string.IsNullOrWhiteSpace(requested) || !Path.IsPathFullyQualified(requested) ||
                Path.GetFullPath(requested).StartsWith(@"\\", StringComparison.Ordinal) || !Directory.Exists(requested))
                throw new InvalidOperationException("The owned-process acceptance root is invalid.");
            _selectedRoot = Path.GetFullPath(requested);
        }
        else
        {
            _selectedRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "WhisperDeskOwnedProcessTests"));
            Directory.CreateDirectory(_selectedRoot);
        }
        _root = Path.GetFullPath(Path.Combine(_selectedRoot, Guid.NewGuid().ToString("N")));
        if (!IsStrictChild(_selectedRoot, _root)) throw new InvalidOperationException("The owned-process test directory escaped its root.");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        var unconfirmed = _owners.Where(owner => !owner.RetirementConfirmed.IsCompletedSuccessfully).ToArray();
        if (unconfirmed.Length != 0)
            throw new InvalidOperationException($"Owned-process retirement is unconfirmed; artifacts retained at {_root}; PIDs: {string.Join(',', unconfirmed.Select(owner => owner.ProcessId))}.");
        if (!IsStrictChild(_selectedRoot, _root))
            throw new InvalidOperationException("Owned-process cleanup target is outside its selected root.");
        Directory.Delete(_root, true);
    }

    [Fact]
    public async Task LaunchReturnsWhileOwnedProcessIsStillRunning()
    {
        WindowsOwnedProcess? owned = null;
        try
        {
            owned = await WindowsOwnedProcess.LaunchAsync(new(PowerShellPath(),
                ["-NoProfile", "-Command", "Start-Sleep -Seconds 30"]));
            _owners.Add(owned);

            using var process = Process.GetProcessById(owned.ProcessId);
            Assert.False(process.HasExited);
            Assert.False(owned.Completion.IsCompleted);
        }
        finally
        {
            if (owned is not null) await owned.DisposeAsync();
        }
    }

    [Fact]
    public async Task CompletionReportsNaturalExitStatusAndBoundedDiagnostic()
    {
        await using var owned = await LaunchPowerShellAsync("[Console]::Error.Write('synthetic diagnostic'); exit 23");

        var result = await owned.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(23, result.ExitCode);
        Assert.Equal("synthetic diagnostic", result.StandardError);
        Assert.Equal(23, (await owned.ParentExit).ExitCode);
        Assert.Equal(OwnedRetirementKind.CreatedChildTreeExited, (await owned.RetirementConfirmed).Kind);
    }

    [Fact]
    public async Task CompletedLifetimesReleasePipeHandlesWithoutGarbageCollection()
    {
        const int warmupCount = 12;
        const int lifetimeCount = 12;
        using var currentProcess = Process.GetCurrentProcess();
        var retainedLifetimes = new List<WindowsOwnedProcess>(warmupCount + lifetimeCount);
        try
        {
            async Task LaunchAndRetainAsync()
            {
                var owned = await LaunchPowerShellAsync("exit 0");
                retainedLifetimes.Add(owned);
                var result = await owned.Completion.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(0, result.ExitCode);
                await owned.DisposeAsync();
            }

            for (var index = 0; index < warmupCount; index++) await LaunchAndRetainAsync();
            currentProcess.Refresh();
            var baselineHandles = currentProcess.HandleCount;

            for (var index = 0; index < lifetimeCount; index++) await LaunchAndRetainAsync();

            currentProcess.Refresh();
            var handlesAfterCompletion = currentProcess.HandleCount;

            Assert.True(handlesAfterCompletion <= baselineHandles + 6,
                $"Completed retained lifetimes increased this process's handle count from {baselineHandles} to {handlesAfterCompletion}.");
        }
        finally
        {
            foreach (var owned in retainedLifetimes) await owned.DisposeAsync();
        }
    }

    [Fact]
    public async Task ExplicitStopKillsDirectProcessWithinBound()
    {
        var owned = await LaunchPowerShellAsync("Start-Sleep -Seconds 30");
        var processId = owned.ProcessId;

        await owned.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));

        await AssertProcessExitedAsync(processId);
        Assert.Equal(OwnedRetirementKind.CreatedChildTreeExited, (await owned.RetirementConfirmed).Kind);
        await owned.DisposeAsync();
    }

    [Fact]
    public async Task ExplicitStopKillsDescendantProcessWithinBound()
    {
        var pidFile = Path.Combine(_root, "descendant.pid");
        var escapedExe = PowerShellPath().Replace("'", "''");
        var escapedPid = pidFile.Replace("'", "''");
        var script = $"$p=Start-Process -FilePath '{escapedExe}' -ArgumentList @('-NoProfile','-Command','Start-Sleep -Seconds 30') -NoNewWindow -PassThru; Set-Content -LiteralPath '{escapedPid}' -Value $p.Id; Start-Sleep -Seconds 30";
        var owned = await LaunchPowerShellAsync(script);
        try
        {
            var descendantId = await ReadPublishedPidAsync(pidFile);
            using var descendant = Process.GetProcessById(descendantId);
            var descendantHandle = descendant.SafeHandle;
            Assert.False(descendantHandle.IsInvalid);
            Assert.False(descendantHandle.IsClosed);

            await owned.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));

            await descendant.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(descendant.HasExited);
            Assert.False(descendantHandle.IsClosed);
            await AssertProcessExitedAsync(descendantId);
            Assert.Equal(OwnedRetirementKind.CreatedChildTreeExited, (await owned.RetirementConfirmed).Kind);
        }
        finally
        {
            await owned.DisposeAsync();
        }
    }

    [Fact]
    public async Task ParentExitKillsChildHoldingInheritedPipesBeforeCompletion()
    {
        var pidFile = Path.Combine(_root, "pipe-child.pid");
        var handleAcknowledgment = Path.Combine(_root, "pipe-child-handle-opened.ack");
        var escapedExe = PowerShellPath().Replace("'", "''");
        var escapedPid = pidFile.Replace("'", "''");
        var escapedAcknowledgment = handleAcknowledgment.Replace("'", "''");
        var childCommand = "[Console]::Error.WriteLine('held'); Start-Sleep -Seconds 30";
        var script = $"$p=Start-Process -FilePath '{escapedExe}' -ArgumentList @('-NoProfile','-Command',\"{childCommand}\") -NoNewWindow -PassThru; Set-Content -LiteralPath '{escapedPid}' -Value $p.Id; $deadline=[DateTime]::UtcNow.AddSeconds(10); while (-not (Test-Path -LiteralPath '{escapedAcknowledgment}')) {{ if ([DateTime]::UtcNow -ge $deadline) {{ exit 81 }}; Start-Sleep -Milliseconds 25 }}";
        await using var owned = await LaunchPowerShellAsync(script);
        var descendantId = await ReadPublishedPidAsync(pidFile);
        using var descendant = Process.GetProcessById(descendantId);
        var descendantHandle = descendant.SafeHandle;
        Assert.False(descendantHandle.IsInvalid);
        Assert.False(descendantHandle.IsClosed);
        await File.WriteAllTextAsync(handleAcknowledgment, "retained-handle-opened");

        var result = await owned.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, result.ExitCode);
        await descendant.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(descendant.HasExited);
        Assert.False(descendantHandle.IsClosed);
        await AssertProcessExitedAsync(descendantId);
        Assert.Equal(OwnedRetirementKind.CreatedChildTreeExited, (await owned.RetirementConfirmed).Kind);
    }

    [Fact]
    public async Task LaunchDoesNotInheritUnrelatedInheritableHandle()
    {
        using var sentinel = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        _ = sentinel.GetClientHandleAsString();
        var owned = await LaunchPowerShellAsync("Start-Sleep -Seconds 30");
        try
        {
            sentinel.DisposeLocalCopyOfClientHandle();
            var buffer = new byte[1];

            var read = await sentinel.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(1));

            Assert.Equal(0, read);
        }
        finally
        {
            await owned.DisposeAsync();
        }
    }

    [Fact]
    public async Task PreCancelledLaunchNeverStartsChild()
    {
        var marker = Path.Combine(_root, "should-not-exist.txt");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => LaunchPowerShellAsync(
            $"Set-Content -LiteralPath '{marker.Replace("'", "''")}' -Value started", cancellation.Token));

        Assert.False(File.Exists(marker));
    }

    [Fact]
    public async Task InertOwnerPreCancelledStartRetiresWithoutCreatingAChild()
    {
        var marker = Path.Combine(_root, "inert-should-not-exist.txt");
        var owned = WindowsOwnedProcess.Create(new(PowerShellPath(),
            ["-NoProfile", "-Command", $"Set-Content -LiteralPath '{marker.Replace("'", "''")}' -Value started"]));
        _owners.Add(owned);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var start = await owned.StartAsync(cancellation.Token);

        Assert.Equal(OwnedProcessStartStatus.Cancelled, start.Status);
        Assert.Equal(OwnedRetirementKind.NoChildCreated, (await owned.RetirementConfirmed).Kind);
        Assert.Equal(0, owned.ProcessId);
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public async Task InvalidExecutableReturnsSanitizedTypedError()
    {
        var missing = Path.Combine(_root, "synthetic-secret-runtime.exe");

        var error = await Assert.ThrowsAsync<TranscriptionException>(() =>
            WindowsOwnedProcess.LaunchAsync(new(missing, [])));

        Assert.Equal(TranscriptionErrorCode.RuntimeMissing, error.Code);
        Assert.DoesNotContain(missing, error.Message);
    }

    [Fact]
    public async Task ConcurrentRepeatedStopAndDisposeShareOneCompletion()
    {
        var owned = await LaunchPowerShellAsync("Start-Sleep -Seconds 30");
        var completion = owned.Completion;

        var calls = Enumerable.Range(0, 16)
            .Select(index => index % 2 == 0 ? owned.StopAsync() : owned.DisposeAsync().AsTask());
        await Task.WhenAll(calls).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Same(completion, owned.Completion);
        Assert.True(completion.IsCompletedSuccessfully);
        await AssertProcessExitedAsync(owned.ProcessId);
    }

    [Fact]
    public async Task ArgumentsRoundTripSpacesQuotesTrailingBackslashesAndEmptyValues()
    {
        var scriptPath = Path.Combine(_root, "echo-arguments.ps1");
        await File.WriteAllTextAsync(scriptPath,
            "$json=ConvertTo-Json -Compress -InputObject @($args); [Console]::Error.Write([Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($json)))");
        string[] expected = ["space value", "quote\"inside", "trailing\\\\", ""];
        await using var owned = await WindowsOwnedProcess.LaunchAsync(new(PowerShellPath(),
            ["-NoProfile", "-File", scriptPath, .. expected]));
        _owners.Add(owned);

        var result = await owned.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        var json = Encoding.UTF8.GetString(Convert.FromBase64String(result.StandardError));

        Assert.Equal(expected, JsonSerializer.Deserialize<string[]>(json));
    }

    [Fact]
    public async Task LargeStdoutAndStderrAreDrainedWithoutDeadlockAndDiagnosticIsBounded()
    {
        await using var owned = await LaunchPowerShellAsync(
            "[Console]::Out.Write(('o' * 1048576)); [Console]::Error.Write(('e' * 1048576)); exit 0");

        var result = await owned.Completion.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(16 * 1024, result.StandardError.Length);
        Assert.All(result.StandardError, character => Assert.Equal('e', character));
    }

    [Fact]
    public async Task DiscardModeDrainsInvalidUtf8AndFloodWithoutRetainingDiagnostics()
    {
        var script = "$o=[Console]::OpenStandardOutput();$e=[Console]::OpenStandardError();" +
            "$b=New-Object byte[] 8192;for($j=0;$j-lt $b.Length;$j++){$b[$j]=255};" +
            "for($i=0;$i-lt 129;$i++){$o.Write($b,0,$b.Length);$e.Write($b,0,$b.Length)};exit 7";
        var owned = WindowsOwnedProcess.Create(new(PowerShellPath(), ["-NoProfile", "-Command", script]),
            outputMode: OwnedProcessOutputMode.DiscardBytes);
        _owners.Add(owned);

        Assert.Equal(OwnedProcessStartStatus.Started, (await owned.StartAsync()).Status);
        var result = await owned.Completion.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(7, result.ExitCode);
        Assert.Equal(string.Empty, result.StandardError);
        Assert.Equal(OwnedRetirementKind.CreatedChildTreeExited, (await owned.RetirementConfirmed).Kind);
        await owned.DisposeAsync();
    }

    [Fact]
    public async Task StandardInputIsPrivateNullInput()
    {
        await using var owned = await LaunchPowerShellAsync(
            "$line=[Console]::In.ReadLine(); if ($null -eq $line) { exit 0 } else { exit 9 }");

        var result = await owned.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, result.ExitCode);
    }

    private async Task<WindowsOwnedProcess> LaunchPowerShellAsync(string script, CancellationToken cancellationToken = default)
    {
        var owned = await WindowsOwnedProcess.LaunchAsync(new(PowerShellPath(), ["-NoProfile", "-Command", script]),
            cancellationToken: cancellationToken);
        _owners.Add(owned);
        return owned;
    }

    private static bool IsStrictChild(string root, string candidate)
    {
        var relative = Path.GetRelativePath(root, candidate);
        return relative != "." && !Path.IsPathFullyQualified(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static string PowerShellPath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.Windows),
        "System32", "WindowsPowerShell", "v1.0", "powershell.exe");

    private static async Task<int> ReadPublishedPidAsync(string path)
    {
        for (var i = 0; i < 200; i++)
        {
            try
            {
                if (File.Exists(path) && int.TryParse((await File.ReadAllTextAsync(path)).Trim(), out var processId) && processId > 0)
                    return processId;
            }
            catch (IOException) { }
            await Task.Delay(25);
        }
        Assert.Fail("Subprocess did not publish a readable PID.");
        return 0;
    }

    private static async Task AssertProcessExitedAsync(int processId)
    {
        for (var i = 0; i < 200; i++)
        {
            try
            {
                using var process = Process.GetProcessById(processId);
                if (process.HasExited) return;
            }
            catch (ArgumentException) { return; }
            await Task.Delay(25);
        }
        Assert.Fail($"Owned process {processId} survived cleanup.");
    }
}
