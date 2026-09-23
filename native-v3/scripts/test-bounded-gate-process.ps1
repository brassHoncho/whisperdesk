$ErrorActionPreference = 'Stop'
$repository = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$gateRoot = Join-Path $repository 'native-v3/artifacts/build-gates'
[IO.Directory]::CreateDirectory($gateRoot) | Out-Null
$cleanupBlock = Join-Path $gateRoot 'cleanup-unconfirmed.json'
$lock = [IO.File]::Open((Join-Path $gateRoot 'runner.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
try {
    if (Test-Path -LiteralPath $cleanupBlock) { throw "Previous cleanup was not confirmed. Inspect $cleanupBlock before another runner test." }
    if (-not ('BoundedGateProcess' -as [type])) { Add-Type -Path (Join-Path $PSScriptRoot 'BoundedGateProcess.cs') }
    $runRoot = Join-Path $repository ('native-v3/artifacts/gate-runner-tests/' + [Guid]::NewGuid().ToString('N'))
    [IO.Directory]::CreateDirectory($runRoot) | Out-Null
    $results = [Collections.Generic.List[object]]::new()
    function Assert-Check([bool]$Condition, [string]$Message) { if (-not $Condition) { throw $Message } }
    # Simulate elapsed time jumping during a kernel wait, without suspending the PC.
    # Invoke the same private wait routine used by Run, with deterministic clocks.
    $deadlineWait = [BoundedGateProcess].GetMethod('WaitUntilDeadline', [Reflection.BindingFlags]'NonPublic,Static')
    Assert-Check ($null -ne $deadlineWait) 'Deadline wait routine is missing.'
    foreach ($waitResult in @([uint32]0, [uint32]258)) {
        $clockState = @{ Elapsed = 0L; Calls = 0 }
        $elapsed = [Func[long]]{ $clockState.Elapsed }
        $wait = [Func[uint32,uint32]]{ param($milliseconds)
            Assert-Check ($milliseconds -le 250 -and $milliseconds -gt 0) 'Kernel wait was not bounded to a short slice.'
            $clockState.Calls++
            $clockState.Elapsed = 180001L
            return $waitResult
        }
        $result = $deadlineWait.Invoke($null, @([long]180000, $elapsed, $wait))
        Assert-Check ($result -eq 258 -and $clockState.Calls -eq 1) 'A late process signal or timeout bypassed the elapsed deadline.'
    }
    $clockState = @{ Elapsed = 0L; Calls = 0 }
    $elapsed = [Func[long]]{ $clockState.Elapsed }
    $wait = [Func[uint32,uint32]]{ param($milliseconds)
        $clockState.Elapsed += $milliseconds
        $clockState.Calls++
        if ($clockState.Calls -eq 1) { return [uint32]258 }
        return [uint32]0
    }
    $result = $deadlineWait.Invoke($null, @([long]1000, $elapsed, $wait))
    Assert-Check ($result -eq 0 -and $clockState.Calls -eq 2) 'A completed short wait prevented a timely process exit.'
    $clockState.Elapsed = 1000L
    $result = $deadlineWait.Invoke($null, @([long]1000, $elapsed, $wait))
    Assert-Check ($result -eq 258 -and $clockState.Calls -eq 2) 'An expired deadline started another kernel wait.'
    $results.Add(@{Name='elapsed-deadline';Result=@{Passed=$true;Scenarios=4}})
    $accountingDrain = [BoundedGateProcess].GetMethod('DrainExitedJobAccounting', [Reflection.BindingFlags]'NonPublic,Static')
    Assert-Check ($null -ne $accountingDrain) 'Accounting drain routine is missing.'
    $accountingState = @{ Elapsed = 0L; Queries = 0; Pauses = 0 }
    $accountingElapsed = [Func[long]]{ $accountingState.Elapsed }
    $accountingPause = [Action[int]]{ param($milliseconds)
        Assert-Check ($milliseconds -gt 0 -and $milliseconds -le 10) 'Accounting poll exceeded its short bound.'
        $accountingState.Elapsed += $milliseconds
        $accountingState.Pauses++
    }
    $accountingQuery = [Func[uint32]]{
        $accountingState.Queries++
        if ($accountingState.Queries -lt 3) { return [uint32]1 }
        return [uint32]0
    }
    $result = $accountingDrain.Invoke($null, @([long]1000, $accountingElapsed, $accountingQuery, $accountingPause))
    Assert-Check ($result -eq 0 -and $accountingState.Elapsed -eq 20 -and $accountingState.Queries -eq 3) 'Transient exited-root accounting did not drain.'
    $accountingState.Elapsed = 0L; $accountingState.Queries = 0; $accountingState.Pauses = 0
    $accountingQuery = [Func[uint32]]{ $accountingState.Queries++; return [uint32]1 }
    $result = $accountingDrain.Invoke($null, @([long]1000, $accountingElapsed, $accountingQuery, $accountingPause))
    Assert-Check ($result -eq 1 -and $accountingState.Elapsed -eq 100 -and $accountingState.Pauses -eq 10) 'Persistent job activity was ignored or received another full timeout.'
    $accountingState.Elapsed = 0L; $accountingState.Queries = 0; $accountingState.Pauses = 0
    $accountingQuery = [Func[uint32]]{ $accountingState.Queries++; $accountingState.Elapsed = 1001L; return [uint32]0 }
    $result = $accountingDrain.Invoke($null, @([long]1000, $accountingElapsed, $accountingQuery, $accountingPause))
    Assert-Check ($result -eq 258 -and $accountingState.Pauses -eq 0) 'Late zero accounting bypassed the original deadline.'
    $accountingState.Elapsed = 995L; $accountingState.Queries = 0; $accountingState.Pauses = 0
    $accountingQuery = [Func[uint32]]{ $accountingState.Queries++; return [uint32]1 }
    $result = $accountingDrain.Invoke($null, @([long]1000, $accountingElapsed, $accountingQuery, $accountingPause))
    Assert-Check ($result -eq 258 -and $accountingState.Elapsed -eq 1000 -and $accountingState.Pauses -eq 1 -and $accountingState.Queries -eq 1) 'Accounting drain widened the original deadline.'
    $accountingState.Elapsed = 0L; $accountingState.Queries = 0; $accountingState.Pauses = 0
    $accountingQuery = [Func[uint32]]{ $accountingState.Queries++; $accountingState.Elapsed = 150L; return [uint32]0 }
    $result = $accountingDrain.Invoke($null, @([long]1000, $accountingElapsed, $accountingQuery, $accountingPause))
    Assert-Check ($result -eq 1 -and $accountingState.Queries -eq 1 -and $accountingState.Pauses -eq 0) 'Zero accounting after the grace period incorrectly passed.'
    $accountingState.Elapsed = 0L; $accountingState.Queries = 0; $accountingState.Pauses = 0
    $accountingQuery = [Func[uint32]]{ $accountingState.Queries++; return [uint32]1 }
    $oversleep = [Action[int]]{ param($milliseconds) $accountingState.Elapsed = 150L; $accountingState.Pauses++ }
    $result = $accountingDrain.Invoke($null, @([long]1000, $accountingElapsed, $accountingQuery, $oversleep))
    Assert-Check ($result -eq 1 -and $accountingState.Queries -eq 1 -and $accountingState.Pauses -eq 1) 'An overslept accounting grace started another query.'
    $results.Add(@{Name='exited-root-accounting';Result=@{Passed=$true;Scenarios=6}})
    function Write-CleanupBlock([string]$Name, $Result) {
        [ordered]@{ Name=$Name; RecordedUtc=[DateTime]::UtcNow.ToString('o'); Result=$Result } |
            ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $cleanupBlock -Encoding utf8
    }
    function Assert-NoRecordedProcess([string]$Mode, [string]$Evidence, [bool]$Required) {
        if (-not (Test-Path -LiteralPath $Evidence -PathType Leaf)) { Assert-Check (-not $Required) "$Mode did not write required descendant evidence."; return }
        $record = Get-Content -LiteralPath $Evidence -Raw | ConvertFrom-Json
        Assert-Check ($record.ProcessId -is [int] -or $record.ProcessId -is [long]) "$Mode evidence has no numeric process ID."
        Assert-Check ([long]$record.ProcessId -gt 0) "$Mode evidence has an invalid process ID."
        $started = [DateTime]::MinValue
        Assert-Check ([DateTime]::TryParse([string]$record.StartedUtc, [ref]$started)) "$Mode evidence has an invalid start time."
        $child = Get-Process -Id ([int]$record.ProcessId) -ErrorAction SilentlyContinue
        if ($null -ne $child) { try { Assert-Check ($child.StartTime.ToUniversalTime() -ne $started.ToUniversalTime()) "$Mode left the recorded descendant alive." } finally { $child.Dispose() } }
    }
    function Invoke-Probe([string]$Mode, [int]$Timeout=10, [int]$Limit=512, [int]$LogBytes=4096, [string]$Value='', [bool]$RequireEvidence=$false) {
        $evidence = Join-Path $runRoot ($Mode + '-child.json')
        $result = [BoundedGateProcess]::Run((Join-Path $PSHOME 'pwsh.exe'),
            @('-NoLogo','-NoProfile','-NonInteractive','-File',(Join-Path $PSScriptRoot 'gate-runner-test-worker.ps1'),'-Mode',$Mode,'-Evidence',$evidence,'-Value',$Value),
            $repository, $Timeout, ([long]$Limit * 1MB), $LogBytes)
        if (-not $result.CleanupConfirmed) { Write-CleanupBlock $Mode $result; throw "$Mode cleanup was not confirmed; blocker written before test receipts." }
        Assert-Check ([string]::IsNullOrEmpty($result.Error)) "$Mode runner error: $($result.Error)"
        Assert-Check ($result.DurationMilliseconds -lt (($Timeout + 9) * 1000)) "$Mode exceeded deadline plus cleanup/output grace."
        Assert-NoRecordedProcess $Mode $evidence $RequireEvidence
        $results.Add(@{Name=$Mode;Result=$result})
        $results | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $runRoot 'results.json')
        return $result
    }
    $value = 'path with spaces\and "quotes"\'
    $result = Invoke-Probe success -Value $value
    Assert-Check ($result.ExitCode -eq 0 -and $result.Stdout -ceq $value -and -not $result.TimedOut -and -not $result.DescendantsTerminated -and -not $result.OutputTruncated) 'Successful output/argument round trip failed.'
    $result = Invoke-Probe failure
    Assert-Check ($result.ExitCode -eq 23 -and $result.Stderr -eq 'expected failure' -and -not $result.OutputTruncated -and -not $result.DescendantsTerminated) 'Nonzero exit evidence was lost.'
    $result = Invoke-Probe sleep -Timeout 2
    Assert-Check ($result.TimedOut -and $result.DescendantsTerminated -and -not $result.OutputTruncated) 'Sleeping worker did not time out cleanly.'
    Assert-Check ($null -ne $result.BeforeTermination -and $result.BeforeTermination.QueryError -eq 0 -and -not $result.BeforeTermination.Truncated) 'Sleeping worker job snapshot was incomplete.'
    $rootEvidence = @($result.BeforeTermination.Processes | Where-Object { $_.IsRoot -and $_.MembershipConfirmed })
    Assert-Check ($rootEvidence.Count -eq 1 -and $rootEvidence[0].Signaled -eq $false -and $rootEvidence[0].ProcessId -eq $result.ProcessId -and $rootEvidence[0].ImageName -eq 'pwsh.exe') 'Snapshot did not identify the running owned root before termination.'
    $result = Invoke-Probe tree-timeout -Timeout 3 -RequireEvidence $true
    Assert-Check ($result.TimedOut -and $result.DescendantsTerminated -and -not $result.OutputTruncated) 'Timeout did not terminate the owned tree.'
    $result = Invoke-Probe parent-exit -RequireEvidence $true
    Assert-Check ($result.ExitCode -eq 0 -and $result.DescendantsTerminated -and -not $result.TimedOut -and -not $result.OutputTruncated) 'Early parent exit did not collect its descendant.'
    $childEvidence = @($result.BeforeTermination.Processes | Where-Object { -not $_.IsRoot -and $_.MembershipConfirmed -and $_.Signaled -eq $false })
    Assert-Check ($childEvidence.Count -gt 0 -and $childEvidence[0].ImageName -eq 'pwsh.exe') 'Snapshot did not identify the live owned child after root exit.'
    Assert-Check (@($result.BeforeTermination.Processes | Where-Object { $_.ImageName.Contains('\') -or $_.ImageName.Contains('/') }).Count -eq 0) 'Snapshot exposed a full executable path.'
    $result = Invoke-Probe flood
    Assert-Check ($result.ExitCode -eq 0 -and $result.OutputTruncated -and -not $result.DescendantsTerminated -and ($result.Stdout.Length + $result.Stderr.Length) -le 4096) 'Output flood was not drained and capped.'
    $result = Invoke-Probe memory -Timeout 15
    Assert-Check ($result.ExitCode -eq 42 -and $result.Stdout -eq 'small allocation succeeded; allocation denied' -and $result.AppliedJobMemoryLimitBytes -eq 512MB -and -not $result.OutputTruncated -and -not $result.DescendantsTerminated) 'Job committed-memory ceiling was not enforced.'

    $missing = [BoundedGateProcess]::Run((Join-Path $runRoot 'missing.exe'), @(), $repository, 1, 128MB, 4096)
    Assert-Check ($missing.ProcessId -eq 0 -and -not [string]::IsNullOrEmpty($missing.Error)) 'Missing executable did not fail closed.'
    if (-not $missing.CleanupConfirmed -and $missing.ProcessId -ne 0) { Write-CleanupBlock 'missing-executable' $missing; throw 'Missing-executable cleanup was not confirmed after a process was created.' }
    $results.Add(@{Name='missing-executable';Result=$missing})

    $fixture = [BoundedGateProcess]::Run((Join-Path $PSHOME 'pwsh.exe'), @('-NoLogo','-NoProfile','-NonInteractive','-File',(Join-Path $PSScriptRoot 'test-gate-fixtures.ps1')), $repository, 10, 512MB, 4096)
    if (-not $fixture.CleanupConfirmed) { Write-CleanupBlock 'safe-binary-fixture' $fixture; throw 'Safe binary fixture cleanup was not confirmed; blocker written before test receipts.' }
    Assert-Check ($fixture.ExitCode -eq 0 -and -not $fixture.TimedOut -and -not $fixture.OutputTruncated -and -not $fixture.DescendantsTerminated -and [string]::IsNullOrEmpty($fixture.Error)) "Safe binary fixture checks failed: $($fixture.Stderr)"
    $results.Add(@{Name='safe-binary-fixture';Result=$fixture})

    $ownerExit = [BoundedGateProcess]::Run((Join-Path $PSHOME 'pwsh.exe'), @('-NoLogo','-NoProfile','-NonInteractive','-File',(Join-Path $PSScriptRoot 'test-gate-owner-exit.ps1')), $repository, 15, 512MB, 4096)
    if (-not $ownerExit.CleanupConfirmed) { Write-CleanupBlock 'owner-exit' $ownerExit; throw 'Owner-exit cleanup was not confirmed.' }
    Assert-Check ($ownerExit.ExitCode -eq 0 -and -not $ownerExit.TimedOut -and -not $ownerExit.OutputTruncated -and -not $ownerExit.DescendantsTerminated -and [string]::IsNullOrEmpty($ownerExit.Error) -and $ownerExit.Stdout.Contains('owner exit cleaned child')) "Owner-exit containment failed: $($ownerExit.Stderr)"
    $results.Add(@{Name='owner-exit';Result=$ownerExit})

    $duplicate = [BoundedGateProcess]::Run((Join-Path $PSHOME 'pwsh.exe'), @('-NoLogo','-NoProfile','-NonInteractive','-File',(Join-Path $PSScriptRoot 'test-build-gates.ps1')), $repository, 10, 512MB, 4096)
    if (-not $duplicate.CleanupConfirmed) { Write-CleanupBlock 'overlap-lock' $duplicate; throw 'Duplicate-run cleanup was not confirmed; blocker written before test receipts.' }
    Assert-Check ($duplicate.ExitCode -ne 0 -and -not $duplicate.TimedOut -and -not $duplicate.OutputTruncated -and -not $duplicate.DescendantsTerminated -and [string]::IsNullOrEmpty($duplicate.Error) -and $duplicate.Stderr.Contains('used by another process')) 'A duplicate gate runner did not fail cleanly at the held canonical lock.'
    $results.Add(@{Name='overlap-lock';Result=$duplicate})
    $results | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $runRoot 'results.json')
    Write-Output "Passed 12 runner checks (including elapsed-deadline and binary fixture suites). Evidence: $runRoot/results.json"
} finally { $lock.Dispose() }
