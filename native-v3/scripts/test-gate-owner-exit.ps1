param(
    [ValidateSet('Supervisor', 'Owner', 'Leaf')]
    [string]$Mode = 'Supervisor',
    [string]$Evidence
)

$ErrorActionPreference = 'Stop'
$taskScript = [IO.Path]::GetFullPath($PSCommandPath)
$taskScriptsRoot = $PSScriptRoot
$taskPowerShell = Join-Path $PSHOME 'pwsh.exe'

if ([string]::IsNullOrWhiteSpace($Evidence)) {
    $taskEvidenceRoot = Join-Path $PSScriptRoot '..\artifacts\gate-owner-exit-tests'
    [IO.Directory]::CreateDirectory($taskEvidenceRoot) | Out-Null
    $Evidence = Join-Path $taskEvidenceRoot (([guid]::NewGuid().ToString('N')) + '.txt')
}
$Evidence = [IO.Path]::GetFullPath($Evidence)

switch ($Mode) {
    'Leaf' {
        $self = [Diagnostics.Process]::GetCurrentProcess()
        try { $taskLeafEvidence = "PID=$PID`nStartedUtc=$($self.StartTime.ToUniversalTime().ToString('o'))`n" }
        finally { $self.Dispose() }
        [IO.File]::WriteAllText($Evidence, $taskLeafEvidence)
        Start-Sleep -Seconds 20
        exit 0
    }

    'Owner' {
        Add-Type -Path (Join-Path $taskScriptsRoot 'BoundedGateProcess.cs')
        $taskResult = [BoundedGateProcess]::Run(
            $taskPowerShell,
            @('-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', $taskScript, '-Mode', 'Leaf', '-Evidence', $Evidence),
            $taskScriptsRoot,
            20,
            512MB,
            4096)
        if (-not $taskResult.CleanupConfirmed -or $taskResult.ExitCode -ne 0) {
            throw 'Owned leaf did not finish with confirmed cleanup.'
        }
        exit 0
    }

    'Supervisor' {
        if (Test-Path -LiteralPath $Evidence) { throw 'Evidence path already exists.' }
        $taskEvidenceParent = Split-Path -Parent $Evidence
        [IO.Directory]::CreateDirectory($taskEvidenceParent) | Out-Null

        $taskOwnerInfo = [Diagnostics.ProcessStartInfo]::new()
        $taskOwnerInfo.FileName = $taskPowerShell
        $taskOwnerInfo.UseShellExecute = $false
        $taskOwnerInfo.CreateNoWindow = $true
        $taskOwnerInfo.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
        $taskOwnerInfo.WorkingDirectory = $taskScriptsRoot
        foreach ($taskArgument in @('-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', $taskScript, '-Mode', 'Owner', '-Evidence', $Evidence)) {
            $taskOwnerInfo.ArgumentList.Add($taskArgument)
        }

        $taskOwner = $null
        $taskLeafPid = 0
        $taskLeafProcess = $null
        try {
            $taskOwner = [Diagnostics.Process]::Start($taskOwnerInfo)
            if ($null -eq $taskOwner) { throw 'Could not start owner process.' }

            $taskDeadline = [DateTime]::UtcNow.AddSeconds(8)
            $taskEvidenceText = $null
            while ([DateTime]::UtcNow -lt $taskDeadline) {
                if (Test-Path -LiteralPath $Evidence) {
                    $taskLength = (Get-Item -LiteralPath $Evidence).Length
                    if ($taskLength -gt 4096) { throw 'Evidence exceeds the 4096-byte bound.' }
                    if ($taskLength -gt 0) {
                        $taskEvidenceText = [IO.File]::ReadAllText($Evidence)
                        break
                    }
                }
                Start-Sleep -Milliseconds 100
            }
            if ($null -eq $taskEvidenceText) { throw 'Leaf did not publish evidence within eight seconds.' }
            $taskPidMatch = [regex]::Match($taskEvidenceText, '(?m)^PID=(\d+)$')
            $taskStartedMatch = [regex]::Match($taskEvidenceText, '(?m)^StartedUtc=([^\r\n]+)$')
            if (-not $taskPidMatch.Success -or -not $taskStartedMatch.Success) {
                throw 'Leaf evidence format is invalid.'
            }
            $taskLeafPid = [int]$taskPidMatch.Groups[1].Value
            $taskLeafProcess = [Diagnostics.Process]::GetProcessById($taskLeafPid)
            if ($taskLeafProcess.StartTime.ToUniversalTime().ToString('o') -ne $taskStartedMatch.Groups[1].Value) { throw 'Leaf process identity changed.' }

            if (-not $taskOwner.HasExited) {
                $taskOwner.Kill()
                if (-not $taskOwner.WaitForExit(2000)) { throw 'Owner did not exit within two seconds after termination.' }
            }

            $taskLeafGone = $taskLeafProcess.WaitForExit(3000)
            if (-not $taskLeafGone) { throw 'Owner exit did not clean its bounded child within three seconds.' }
            Write-Output 'owner exit cleaned child'
        }
        finally {
            if ($null -ne $taskOwner) {
                if (-not $taskOwner.HasExited) {
                    try { $taskOwner.Kill($true) } catch { }
                    try { [void]$taskOwner.WaitForExit(2000) } catch { }
                }
                $taskOwner.Dispose()
            }
            # The caller's outer bounded job owns any remaining leaf; never kill by a stale PID.
            if ($null -ne $taskLeafProcess) { $taskLeafProcess.Dispose() }
        }
        exit 0
    }
}
