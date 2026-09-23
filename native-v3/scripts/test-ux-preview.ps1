# A bounded controller for assembling and inspecting a separate utility candidate.
param(
    [ValidateSet('Build','Verify','CoreTests','InsertionTests','PaletteTests','ShortcutTests','SettingsTests','MicrophoneTests','RecoveryTests','RecorderSmoke','Desktop')][string]$Mode = 'Build',
    [string]$RuntimeInputs,
    [string]$PythonExecutable,
    [string]$ExistingModel,
    [string]$InsertionStage,
    [string]$Candidate,
    [ValidateRange(60,1800)][int]$DesktopSeconds = 600
)
$ErrorActionPreference = 'Stop'
if (-not $IsWindows -or $PSVersionTable.PSVersion.Major -lt 7) { throw 'PowerShell 7 on Windows is required.' }
$repository = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$gateRoot = Join-Path $repository 'native-v3/artifacts/build-gates'
[IO.Directory]::CreateDirectory($gateRoot) | Out-Null
$lock = [IO.File]::Open((Join-Path $gateRoot 'runner.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
$oldEnvironment = @{}
function Demand-File([string]$Path) {
    if ([string]::IsNullOrWhiteSpace($Path) -or -not [IO.Path]::IsPathFullyQualified($Path) -or
        -not (Test-Path -LiteralPath $Path -PathType Leaf)) { throw 'Supply an existing absolute input file path.' }
}
function Demand-Candidate([string]$Path) {
    if ([string]::IsNullOrWhiteSpace($Path) -or -not [IO.Path]::IsPathFullyQualified($Path)) { throw 'Supply an absolute candidate path.' }
    $full = [IO.Path]::GetFullPath($Path).TrimEnd([IO.Path]::DirectorySeparatorChar)
    $parent = [IO.Path]::GetFullPath((Join-Path $repository 'native-v3/artifacts/ux-readiness'))
    if (-not [string]::Equals([IO.Path]::GetDirectoryName($full), $parent, [StringComparison]::OrdinalIgnoreCase) -or
        [IO.Path]::GetFileName($full) -notmatch '^build-[0-9a-f]{32}$' -or -not (Test-Path -LiteralPath $full -PathType Container)) {
        throw 'Candidate must be an existing direct ux-readiness/build-<guid> output.'
    }
    for ($cursor = [IO.DirectoryInfo]::new($full); $null -ne $cursor; $cursor = $cursor.Parent) {
        if (($cursor.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'Candidate paths cannot contain directory links.' }
    }
    return $full
}
try {
    $block = Join-Path $gateRoot 'cleanup-unconfirmed.json'
    if (Test-Path -LiteralPath $block) { throw 'A previous worker has unconfirmed cleanup.' }
    Add-Type -Path (Join-Path $PSScriptRoot 'BoundedGateProcess.cs')
    $run = Join-Path $repository ('native-v3/artifacts/utility-verification/' + [Guid]::NewGuid().ToString('N'))
    [IO.Directory]::CreateDirectory($run) | Out-Null
    $results = [Collections.Generic.List[object]]::new()
    function Invoke-Check([string]$Name, [string]$Exe, [string[]]$Arguments, [int]$Seconds, [long]$Memory = 4GB) {
        $result = [BoundedGateProcess]::Run($Exe, $Arguments, $repository, $Seconds, $Memory, 131072)
        [IO.File]::WriteAllText((Join-Path $run ($Name + '.stdout.log')), $result.Stdout)
        [IO.File]::WriteAllText((Join-Path $run ($Name + '.stderr.log')), $result.Stderr)
        $result | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $run ($Name + '.process.json'))
        $passed = $result.ExitCode -eq 0 -and -not $result.TimedOut -and $result.CleanupConfirmed -and
            -not $result.DescendantsTerminated -and -not $result.OutputTruncated -and [string]::IsNullOrEmpty($result.Error)
        $results.Add([ordered]@{ Name = $Name; Passed = $passed; Result = $result })
        $results.ToArray() | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $run 'results.json')
        if (-not $result.CleanupConfirmed) { $result | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $block }
        Write-Host "$Name passed=$passed PID=$($result.ProcessId) peakMiB=$([Math]::Round($result.PeakJobMemoryBytes / 1MB,1)) clean=$($result.CleanupConfirmed)"
        if (-not $passed) { throw "Candidate $Name failed. Inspect $run" }
        return $result
    }
    Write-Output "UTILITY_VERIFY_RUN=$run"
    foreach ($name in @('DOTNET_CLI_HOME','NUGET_PACKAGES','DOTNET_CLI_TELEMETRY_OPTOUT','DOTNET_SKIP_FIRST_TIME_EXPERIENCE','MSBUILDDISABLENODEREUSE','DOTNET_CLI_USE_MSBUILD_SERVER','TEMP','TMP','WHISPERDESK_INSERTION_FAKE_HOST','WHISPERDESK_INSERTION_REAL_HOST')) {
        $oldEnvironment[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
    }
    $env:DOTNET_CLI_HOME = Join-Path $repository '.tools/dotnet-home'
    $env:NUGET_PACKAGES = Join-Path $repository '.tools/nuget'
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
    $env:MSBUILDDISABLENODEREUSE = '1'
    $env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'
    $env:TEMP = Join-Path $repository ('.tools/tmp/' + [Guid]::NewGuid().ToString('N').Substring(0,8))
    [IO.Directory]::CreateDirectory($env:TEMP) | Out-Null
    $env:TMP = $env:TEMP
    $dotnet = Join-Path $repository '.tools/dotnet/dotnet.exe'
    if ($Mode -in @('Build','Verify')) { Demand-File $RuntimeInputs; Demand-File $PythonExecutable }
    if ($Mode -eq 'Build') {
        Demand-File $ExistingModel
        if (-not [IO.Path]::IsPathFullyQualified($InsertionStage)) { throw 'Supply the absolute reviewed insertion stage.' }
        Demand-File (Join-Path $InsertionStage 'insertion-host.exe')
        $result = Invoke-Check 'build' (Join-Path $PSHOME 'pwsh.exe') @('-NoLogo','-NoProfile','-NonInteractive','-File',
            (Join-Path $PSScriptRoot 'build-ux-preview.ps1'), '-RuntimeInputs', $RuntimeInputs, '-PythonExecutable', $PythonExecutable,
            '-ExistingModel', $ExistingModel, '-InsertionStage', $InsertionStage) 180
        $candidateLines = @($result.Stdout -split "`r?`n" | Where-Object { $_ -match '[\\/]ux-readiness[\\/]build-[0-9a-f]{32}$' })
        if ($candidateLines.Count -ne 1) { throw 'Build did not return one candidate directory.' }
        $Candidate = Demand-Candidate $candidateLines[0]
        [IO.File]::WriteAllText((Join-Path $run 'candidate.txt'), $Candidate)
        Write-Output "Candidate=$Candidate"
    } elseif ($Mode -notin @('CoreTests','InsertionTests','PaletteTests','ShortcutTests','SettingsTests','MicrophoneTests','RecoveryTests')) { $Candidate = Demand-Candidate $Candidate }
    if ($Mode -eq 'MicrophoneTests') {
        $null = Invoke-Check 'microphone-tests' $dotnet @('test', (Join-Path $repository 'native-v3/tests/WhisperDesk.Windows.Tests/WhisperDesk.Windows.Tests.csproj'),
            '--no-restore','-c','Release','-m:1','-nr:false','-p:UseSharedCompilation=false','-v:minimal',
            '--filter','FullyQualifiedName~MicrophoneInventoryObserverTests|FullyQualifiedName~NativeAppSessionTests|FullyQualifiedName~NativeRecordingStateTests',
            '--logger','trx;LogFileName=microphones.trx','--results-directory',$run) 180 1GB
    }
    if ($Mode -eq 'SettingsTests') {
        $null = Invoke-Check 'settings-tests' $dotnet @('test', (Join-Path $repository 'native-v3/tests/WhisperDesk.Core.Tests/WhisperDesk.Core.Tests.csproj'),
            '--no-restore','-c','Release','-m:1','-nr:false','-p:UseSharedCompilation=false','-v:minimal',
            '--filter','FullyQualifiedName~NativeSettingsSearchTests',
            '--logger','trx;LogFileName=settings.trx','--results-directory',$run) 180
    }
    if ($Mode -eq 'RecoveryTests') {
        $recoveryProject = Join-Path $repository 'native-v3/tests/WhisperDesk.VadClient.Tests/WhisperDesk.VadClient.Tests.csproj'
        $null = Invoke-Check 'recovery-restore' $dotnet @('restore', $recoveryProject,
            '--source', (Join-Path $repository '.tools/nuget'), '--ignore-failed-sources',
            '-p:NuGetAudit=false','-m:1','-nr:false','-p:UseSharedCompilation=false','-v:minimal') 180
        $null = Invoke-Check 'recovery-tests' $dotnet @('test', (Join-Path $repository 'native-v3/tests/WhisperDesk.VadClient.Tests/WhisperDesk.VadClient.Tests.csproj'),
            '--no-restore','-c','Release','-m:1','-nr:false','-p:UseSharedCompilation=false','-v:minimal',
            # RecorderVadIntegrationActualTests requires the separately provisioned private host fixture.
            '--filter','FullyQualifiedName~RecorderRecoveryIntegrationTests|FullyQualifiedName~RecorderVadIntegration&FullyQualifiedName!~RecorderVadIntegrationActualTests',
            '--logger','trx;LogFileName=recovery.trx','--results-directory',$run) 180
    }
    if ($Mode -eq 'ShortcutTests') {
        $null = Invoke-Check 'shortcut-key-tests' $dotnet @('test', (Join-Path $repository 'native-v3/tests/WhisperDesk.Core.Tests/WhisperDesk.Core.Tests.csproj'),
            '--no-restore','-c','Release','-m:1','-nr:false','-p:UseSharedCompilation=false','-v:minimal',
            '--filter','FullyQualifiedName~RecordingShortcutTests|FullyQualifiedName~PaletteShortcutSettingsTests',
            '--logger','trx;LogFileName=shortcut-keys.trx','--results-directory',$run) 180 1GB
        $null = Invoke-Check 'shortcut-tests' $dotnet @('test', (Join-Path $repository 'native-v3/tests/WhisperDesk.Windows.Tests/WhisperDesk.Windows.Tests.csproj'),
            '--no-restore','-c','Release','-m:1','-nr:false','-p:UseSharedCompilation=false','-v:minimal',
            '--filter','FullyQualifiedName~HotkeyServiceTests|FullyQualifiedName~RightCtrlInputAdapterTests|FullyQualifiedName~ResidentTrayMenuTests|FullyQualifiedName~RightCtrlAppFlowTests|FullyQualifiedName~ResidentInputHostTests|FullyQualifiedName~NativeExitFlowTests',
            '--logger','trx;LogFileName=shortcuts.trx','--results-directory',$run) 180
    }
    if ($Mode -eq 'PaletteTests') {
        $null = Invoke-Check 'palette-tests' $dotnet @('test', (Join-Path $repository 'native-v3/tests/WhisperDesk.Windows.Tests/WhisperDesk.Windows.Tests.csproj'),
            '--no-restore','-c','Release','-m:1','-nr:false','-p:UseSharedCompilation=false','-v:minimal',
            '--filter','FullyQualifiedName~PaletteInsertionSessionTests|FullyQualifiedName~ClipboardPaletteFlowTests|FullyQualifiedName~NativeExitFlowTests|FullyQualifiedName~GrammarInsertionAppFlowTests|FullyQualifiedName~RecorderIndicatorStateTests',
            '--logger','trx;LogFileName=palette.trx','--results-directory',$run) 180
    }
    if ($Mode -eq 'InsertionTests') {
        Demand-File (Join-Path $InsertionStage 'fake-insertion-host.exe')
        Demand-File (Join-Path $InsertionStage 'insertion-host.exe')
        $env:WHISPERDESK_INSERTION_FAKE_HOST = Join-Path $InsertionStage 'fake-insertion-host.exe'
        $env:WHISPERDESK_INSERTION_REAL_HOST = Join-Path $InsertionStage 'insertion-host.exe'
        $null = Invoke-Check 'insertion-tests' $dotnet @('test', (Join-Path $repository 'native-v3/tests/WhisperDesk.Core.Tests/WhisperDesk.Core.Tests.csproj'),
            '--no-restore','-c','Release','-m:1','-nr:false','-p:UseSharedCompilation=false','-v:minimal',
            '--filter','FullyQualifiedName~InsertionWireTests|FullyQualifiedName~WindowsInsertionAdapterTests|FullyQualifiedName~InsertionCoordinatorTests|FullyQualifiedName~ExpectedTargetNativeTests|FullyQualifiedName~InsertionRuntimeArtifactTests|FullyQualifiedName~DictationOutputSettingsTests',
            '--logger','trx;LogFileName=insertion.trx','--results-directory',$run) 180
    }
    if ($Mode -eq 'CoreTests') {
        $null = Invoke-Check 'model-ux-tests' $dotnet @('test', (Join-Path $repository 'native-v3/tests/WhisperDesk.Core.Tests/WhisperDesk.Core.Tests.csproj'),
            '--no-restore','-c','Release','-m:1','-nr:false','-p:UseSharedCompilation=false','-v:minimal',
            '--filter','FullyQualifiedName~ModelPagePresentationTests|FullyQualifiedName~ModelSetupTests|FullyQualifiedName~RuntimeSetupPolicyTests|FullyQualifiedName~RuntimeSettingsDraftTests|FullyQualifiedName~DictationReadinessTests',
            '--logger','trx;LogFileName=model-ux.trx','--results-directory',$run) 180
    }
    if ($Mode -in @('Build','Verify')) {
        $null = Invoke-Check 'closure' $PythonExecutable @((Join-Path $repository 'native-v3/tools/verify_ux_candidate.py'),
            $Candidate, '--inputs', $RuntimeInputs, '--output', (Join-Path $run 'candidate-closure.json')) 60 1GB
    }
    if ($Mode -eq 'RecorderSmoke') {
        $harness = Join-Path $run 'recorder-smoke'
        $null = Invoke-Check 'smoke-build' $dotnet @('build', (Join-Path $repository 'native-v3/tests/WhisperDesk.RecorderSmoke/WhisperDesk.RecorderSmoke.csproj'),
            '--no-restore','-c','Release','-m:1','-nr:false','-p:UseSharedCompilation=false','--output', ($harness + '\'), '-v:minimal') 180
        $null = Invoke-Check 'recorder-smoke' $dotnet @((Join-Path $harness 'WhisperDesk.RecorderSmoke.dll'),
            (Join-Path $Candidate 'app/Runtime/speech-cpu/speech-host.exe'),
            (Join-Path $Candidate 'app/Runtime/speech-cpu/runtime'),
            (Join-Path $Candidate 'preview-data/Models/nemotron-speech-streaming-en-0.6b.q8_0.gguf'),
            (Join-Path $repository 'native-v3/artifacts/smoke/synthetic-dictation.wav'), (Join-Path $run 'sessions')) 180
    }
    if ($Mode -eq 'Desktop') {
        # This is the candidate's isolated first-run store; no normal user data or
        # frozen preview is selected. Exit through the UI before the hard deadline.
        Write-Output "Desktop candidate has a ${DesktopSeconds}s deadline. Close it through Exit WhisperDesk."
        $null = Invoke-Check 'desktop' (Join-Path $Candidate 'app/WhisperDesk.App.exe') @('--data-root', (Join-Path $Candidate 'preview-data')) $DesktopSeconds
    }
    Write-Output "Utility $Mode passed. Evidence=$run"
} finally {
    foreach ($name in $oldEnvironment.Keys) { [Environment]::SetEnvironmentVariable($name, $oldEnvironment[$name], 'Process') }
    $lock.Dispose()
}
