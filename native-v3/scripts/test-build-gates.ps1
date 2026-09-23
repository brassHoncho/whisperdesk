param(
    [ValidateSet('Grammar', 'VoiceEdit', 'Insertion', 'All')][string]$Suite = 'Grammar',
    [string]$GrammarStage,
    [string]$InsertionStage,
    [string]$Descriptor,
    [string]$DescriptorSha256,
    [ValidateRange(1, 60)][int]$TimeoutSeconds = 60,
    [ValidateRange(128, 2048)][int]$MemoryLimitMiB = 2048
)
$ErrorActionPreference = 'Stop'
if (-not $IsWindows -or $PSVersionTable.PSVersion.Major -lt 7) { throw 'PowerShell 7 on Windows is required.' }
$repository = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$artifactRoot = Join-Path $repository 'native-v3/artifacts/build-gates'
[IO.Directory]::CreateDirectory($artifactRoot) | Out-Null
# Kernel-held exclusive lock: a second invocation cannot duplicate live gate workers.
$lock = [IO.File]::Open((Join-Path $artifactRoot 'runner.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
try {
    $cleanupBlock = Join-Path $artifactRoot 'cleanup-unconfirmed.json'
    if (Test-Path -LiteralPath $cleanupBlock) { throw "Previous cleanup was not confirmed. Inspect $cleanupBlock before another run." }
    if ($Suite -in @('Grammar', 'All')) {
        if ([string]::IsNullOrWhiteSpace($GrammarStage)) {
            $pointer = Join-Path $repository '.tools/latest-grammar-stage.txt'
            if ((Get-Item -LiteralPath $pointer).Length -gt 4096) { throw 'Oversized grammar stage pointer.' }
            $GrammarStage = (Get-Content -LiteralPath $pointer -Raw).Trim()
        }
        if (-not [IO.Path]::IsPathFullyQualified($GrammarStage)) { throw 'Provide an absolute grammar stage path.' }
    }
    if ($Suite -in @('VoiceEdit', 'All')) {
        if (-not [IO.Path]::IsPathFullyQualified($Descriptor) -or $DescriptorSha256 -notmatch '^[0-9a-fA-F]{64}$') {
            throw 'Provide an absolute Descriptor and its independently recorded DescriptorSha256.'
        }
    }
    if ($Suite -eq 'Insertion' -and (-not [IO.Path]::IsPathFullyQualified($InsertionStage))) {
        throw 'Provide an absolute InsertionStage for the insertion gate suite.'
    }
    if (-not ('BoundedGateProcess' -as [type])) { Add-Type -Path (Join-Path $PSScriptRoot 'BoundedGateProcess.cs') }
    $runRoot = Join-Path $artifactRoot ([Guid]::NewGuid().ToString('N'))
    [IO.Directory]::CreateDirectory($runRoot) | Out-Null
    Write-Output "GATE_RUN_ROOT=$runRoot"
    $cases = @()
    if ($Suite -in @('Grammar', 'All')) {
        foreach ($name in @('ordinary', 'prepared', 'missing-stage', 'missing-insertion-capability', 'packaged', 'stage-without-grammar', 'raw-symbol', 'invalid-boolean', 'corrupt-executable', 'corrupt-license', 'truncated-license', 'malformed-receipt', 'false-closure-receipt', 'prepared-output', 'corrupt-output-license', 'corrupt-output-receipt')) {
            $cases += @{ Suite = 'Grammar'; Case = $name }
        }
    }
    if ($Suite -in @('VoiceEdit', 'All')) {
        foreach ($name in @('ordinary', 'prepared', 'missing-descriptor', 'wrong-hash', 'no-capability', 'raw-symbol', 'invalid-boolean', 'packaged')) {
            $cases += @{ Suite = 'VoiceEdit'; Case = $name }
        }
    }
    if ($Suite -eq 'Insertion') {
        foreach ($name in @('ordinary', 'prepared', 'missing-helper', 'relative-stage', 'wrong-hash', 'packaged', 'mixed-preview', 'stale-output')) {
            $cases += @{ Suite = 'Insertion'; Case = $name }
        }
    }
    $results = [Collections.Generic.List[object]]::new()
    foreach ($case in $cases) {
        $name = $case.Suite + '-' + $case.Case
        $work = Join-Path $runRoot $name
        [IO.Directory]::CreateDirectory($work) | Out-Null
        $configPath = Join-Path $work 'configuration.json'
        $case.GrammarStage = $GrammarStage
        $case.InsertionStage = $InsertionStage
        $case.Descriptor = $Descriptor
        $case.DescriptorSha256 = $DescriptorSha256
        $case.WorkDirectory = $work
        $case | ConvertTo-Json | Set-Content -LiteralPath $configPath -Encoding utf8
        Write-Output "Running $name (deadline ${TimeoutSeconds}s, job commit cap ${MemoryLimitMiB}MiB)"
        $result = [BoundedGateProcess]::Run((Join-Path $PSHOME 'pwsh.exe'),
            @('-NoLogo', '-NoProfile', '-NonInteractive', '-File', (Join-Path $PSScriptRoot 'build-gate-worker.ps1'), '-Configuration', $configPath),
            $repository, $TimeoutSeconds, ([long]$MemoryLimitMiB * 1MB), 65536)
        if (-not $result.CleanupConfirmed) {
            @{ Name = $name; Result = $result } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $cleanupBlock -Encoding utf8
        }
        [IO.File]::WriteAllText((Join-Path $work 'stdout.log'), $result.Stdout)
        [IO.File]::WriteAllText((Join-Path $work 'stderr.log'), $result.Stderr)
        $passed = $result.ExitCode -eq 0 -and -not $result.TimedOut -and $result.CleanupConfirmed -and -not $result.OutputTruncated -and -not $result.DescendantsTerminated -and [string]::IsNullOrEmpty($result.Error)
        $receipt = [ordered]@{ Name = $name; Passed = $passed; TimeoutSeconds = $TimeoutSeconds; MemoryLimitMiB = $MemoryLimitMiB; Result = $result }
        $receipt | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $work 'result.json') -Encoding utf8
        $results.Add($receipt)
        $results | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $runRoot 'results.json') -Encoding utf8
        Write-Output "$name passed=$passed PID=$($result.ProcessId) peakCommitMiB=$([Math]::Round($result.PeakJobMemoryBytes / 1MB, 1)) cleanup=$($result.CleanupConfirmed)"
        if (-not $passed) { throw "Gate failed; stopped without retry. See $work/result.json" }
    }
    Write-Output "All $($results.Count) gate cases passed. Evidence: $runRoot/results.json"
} finally { $lock.Dispose() }
