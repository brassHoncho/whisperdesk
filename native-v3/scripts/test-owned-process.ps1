param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('SyntheticProcess')]
    [string]$Mode,
    [ValidateRange(1, 180)]
    [int]$TimeoutSeconds = 180
)

$ErrorActionPreference = 'Stop'
$nativeRoot = [IO.Path]::GetFullPath((Split-Path $PSScriptRoot -Parent))
$repositoryRoot = [IO.Path]::GetFullPath((Split-Path $nativeRoot -Parent))
$dotnet = [IO.Path]::GetFullPath((Join-Path $repositoryRoot '.tools/dotnet/dotnet.exe'))
$project = [IO.Path]::GetFullPath((Join-Path $nativeRoot 'tests/WhisperDesk.Core.Tests/WhisperDesk.Core.Tests.csproj'))
if (-not [IO.File]::Exists($dotnet)) { throw 'The reviewed bundled .NET runtime is missing.' }
if (-not [IO.File]::Exists($project)) { throw 'The owned-process test project is missing.' }

$artifactRoot = [IO.Path]::GetFullPath((Join-Path $nativeRoot 'artifacts/owned-process-tests'))
[IO.Directory]::CreateDirectory($artifactRoot) | Out-Null
$runRoot = [IO.Path]::GetFullPath((Join-Path $artifactRoot ([Guid]::NewGuid().ToString('N'))))
$relative = [IO.Path]::GetRelativePath($artifactRoot, $runRoot)
if ($relative -eq '.' -or [IO.Path]::IsPathFullyQualified($relative) -or $relative -eq '..' -or
    $relative.StartsWith('..' + [IO.Path]::DirectorySeparatorChar, [StringComparison]::Ordinal)) {
    throw 'The owned-process artifact directory escaped its validated root.'
}
[IO.Directory]::CreateDirectory($runRoot) | Out-Null

$windows = [Environment]::GetFolderPath([Environment+SpecialFolder]::Windows)
if ([string]::IsNullOrWhiteSpace($windows) -or -not [IO.Directory]::Exists($windows)) {
    throw 'The fixed Windows system directory is unavailable.'
}
$psi = [Diagnostics.ProcessStartInfo]::new()
$psi.FileName = $dotnet
$psi.WorkingDirectory = $repositoryRoot
$psi.UseShellExecute = $false
$psi.CreateNoWindow = $true
$psi.RedirectStandardOutput = $true
$psi.RedirectStandardError = $true
$psi.Environment.Clear()
$psi.Environment['SystemRoot'] = $windows
$psi.Environment['WINDIR'] = $windows
$psi.Environment['COMSPEC'] = [IO.Path]::Combine($windows, 'System32', 'cmd.exe')
$psi.Environment['DOTNET_ROOT'] = [IO.Path]::GetDirectoryName($dotnet)
$psi.Environment['DOTNET_CLI_HOME'] = [IO.Path]::Combine($runRoot, 'cli')
$psi.Environment['DOTNET_NOLOGO'] = '1'
$psi.Environment['DOTNET_SKIP_FIRST_TIME_EXPERIENCE'] = '1'
$psi.Environment['DOTNET_CLI_TELEMETRY_OPTOUT'] = '1'
$psi.Environment['DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE'] = 'true'
$psi.Environment['DOTNET_GENERATE_ASPNET_CERTIFICATE'] = 'false'
$psi.Environment['TEMP'] = $runRoot
$psi.Environment['TMP'] = $runRoot
$psi.Environment['USERPROFILE'] = $runRoot
$psi.Environment['WHISPERDESK_OWNED_PROCESS_TEST_ROOT'] = $runRoot
$psi.Environment['WHISPERDESK_OWNED_PROCESS_ACCEPTANCE'] = '1'
foreach ($argument in @(
    'test', $project, '--no-build', '--no-restore',
    '--filter', 'FullyQualifiedName~WhisperDesk.Core.Tests.WindowsOwnedProcessTests',
    '--logger', 'console;verbosity=minimal', '-m:1'
)) { $psi.ArgumentList.Add($argument) }

$maximumLogCharacters = 128 * 1024
$process = [Diagnostics.Process]::new()
$process.StartInfo = $psi
$stopwatch = [Diagnostics.Stopwatch]::StartNew()
$timedOut = $false
$killFailed = $false
$started = $false
$processExited = $false
$collectionConfirmed = $false
$drainFailure = $null
$exitCode = $null
$stdoutBuffer = [char[]]::new(4096)
$stderrBuffer = [char[]]::new(4096)
$stdoutBuilder = [Text.StringBuilder]::new($maximumLogCharacters)
$stderrBuilder = [Text.StringBuilder]::new($maximumLogCharacters)
$stdoutRead = $null
$stderrRead = $null
$stdout = ''
$stderr = ''
try {
    if (-not $process.Start()) { throw 'The owned-process test host did not start.' }
    $started = $true
    Write-Output "OWNED_TEST_HOST_PID=$($process.Id)"
    Write-Output "OWNED_TEST_ARTIFACT_ROOT=$runRoot"
    $stdoutRead = $process.StandardOutput.ReadAsync($stdoutBuffer, 0, $stdoutBuffer.Length)
    $stderrRead = $process.StandardError.ReadAsync($stderrBuffer, 0, $stderrBuffer.Length)
    $phaseDeadlineMilliseconds = [double]($TimeoutSeconds * 1000)
    $watchdogKillIssued = $false

    while ($true) {
        $processExited = $process.HasExited
        if ($processExited -and $null -eq $stdoutRead -and $null -eq $stderrRead) {
            $collectionConfirmed = $null -eq $drainFailure
            break
        }

        $remainingMilliseconds = [int][Math]::Floor($phaseDeadlineMilliseconds - $stopwatch.Elapsed.TotalMilliseconds)
        if ($remainingMilliseconds -le 0) {
            if (-not $watchdogKillIssued -and -not $processExited) {
                $timedOut = $true
                $watchdogKillIssued = $true
                try { $process.Kill($true) } catch { $killFailed = $true }
                $phaseDeadlineMilliseconds = $stopwatch.Elapsed.TotalMilliseconds + 5000
                continue
            }
            break
        }

        $activeReads = [Collections.Generic.List[Threading.Tasks.Task]]::new()
        if ($null -ne $stdoutRead) { $activeReads.Add($stdoutRead) }
        if ($null -ne $stderrRead) { $activeReads.Add($stderrRead) }
        $waitMilliseconds = [Math]::Min(250, $remainingMilliseconds)
        if ($activeReads.Count -eq 0) {
            [void]$process.WaitForExit($waitMilliseconds)
            continue
        }

        $completedIndex = [Threading.Tasks.Task]::WaitAny($activeReads.ToArray(), $waitMilliseconds)
        if ($completedIndex -lt 0) { continue }
        $completedRead = $activeReads[$completedIndex]
        $isStandardOutput = [object]::ReferenceEquals($completedRead, $stdoutRead)
        try {
            $characterCount = $completedRead.GetAwaiter().GetResult()
            if ($characterCount -gt 0) {
                if ($isStandardOutput) {
                    $retainedCount = [Math]::Min($characterCount, $maximumLogCharacters - $stdoutBuilder.Length)
                    if ($retainedCount -gt 0) { [void]$stdoutBuilder.Append($stdoutBuffer, 0, $retainedCount) }
                    [Array]::Clear($stdoutBuffer, 0, $stdoutBuffer.Length)
                    $stdoutRead = $process.StandardOutput.ReadAsync($stdoutBuffer, 0, $stdoutBuffer.Length)
                } else {
                    $retainedCount = [Math]::Min($characterCount, $maximumLogCharacters - $stderrBuilder.Length)
                    if ($retainedCount -gt 0) { [void]$stderrBuilder.Append($stderrBuffer, 0, $retainedCount) }
                    [Array]::Clear($stderrBuffer, 0, $stderrBuffer.Length)
                    $stderrRead = $process.StandardError.ReadAsync($stderrBuffer, 0, $stderrBuffer.Length)
                }
            } elseif ($isStandardOutput) {
                $stdoutRead = $null
            } else {
                $stderrRead = $null
            }
        } catch {
            $streamName = if ($isStandardOutput) { 'stdout' } else { 'stderr' }
            $drainFailure = "$streamName diagnostic drain failed: $($_.Exception.GetType().FullName)"
            if ($isStandardOutput) { $stdoutRead = $null } else { $stderrRead = $null }
        }
    }

    $processExited = $process.HasExited
    if ($processExited) { $exitCode = $process.ExitCode }
    $stdout = $stdoutBuilder.ToString()
    $stderr = $stderrBuilder.ToString()
} finally {
    [IO.File]::WriteAllText((Join-Path $runRoot 'stdout.log'), $stdout)
    [IO.File]::WriteAllText((Join-Path $runRoot 'stderr.log'), $stderr)
    if (-not $started -or $processExited) { $process.Dispose() }
}

if ($timedOut) {
    if ($killFailed -or -not $processExited) {
        throw "Owned-process acceptance timed out and exact test-host termination is unconfirmed; artifacts retained at $runRoot."
    }
    throw "Owned-process acceptance timed out. The exact test host exited after one tree-kill request, but nested-helper retirement was not independently proven; artifacts retained at $runRoot."
}

if (-not $processExited) {
    throw "Owned-process acceptance ended without observing exact test-host exit; artifacts retained at $runRoot."
}
if (-not $collectionConfirmed) {
    $detail = if ($null -ne $drainFailure) { $drainFailure } else { 'redirected diagnostic EOF was not observed before the deadline' }
    throw "Owned-process acceptance cleanup is unconfirmed: $detail; artifacts retained at $runRoot."
}

Write-Output $stdout
if ($stderr.Length -ne 0) { [Console]::Error.WriteLine($stderr) }
Write-Output "OWNED_TEST_HOST_EXIT=$exitCode"
if ($exitCode -ne 0) { throw "Owned-process acceptance failed with exit code $exitCode; artifacts retained at $runRoot." }
