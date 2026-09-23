#Requires -PSEdition Core
param([switch]$RunTests)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'CompilerToolchain.ps1')
if (-not ('BoundedGateProcess' -as [type])) {
    Add-Type -Path @((Join-Path $PSScriptRoot 'BoundedGateProcess.cs'), (Join-Path $PSScriptRoot 'BoundedGateProcess.Toolchain.cs'))
}

function Invoke-VoiceEditChild {
    param(
        [Parameter(Mandatory)][string]$Name,
        [Parameter(Mandatory)][string]$Executable,
        [AllowEmptyCollection()][Parameter(Mandatory)][string[]]$Arguments,
        [Parameter(Mandatory)][string]$WorkingDirectory
    )
    $taskResult = [BoundedGateProcess]::Run($Executable, $Arguments, $WorkingDirectory, 180, 3GB, 65536)
    if ($taskResult.ExitCode -ne 0 -or $taskResult.TimedOut -or -not $taskResult.CleanupConfirmed -or
        $taskResult.DescendantsTerminated -or $taskResult.OutputTruncated -or
        -not [string]::IsNullOrEmpty($taskResult.Error)) {
        throw "Voice Edit $Name failed or lacked clean bounded-process evidence (exit=$($taskResult.ExitCode), timeout=$($taskResult.TimedOut), clean=$($taskResult.CleanupConfirmed), descendantsTerminated=$($taskResult.DescendantsTerminated), outputTruncated=$($taskResult.OutputTruncated), error=$($taskResult.Error)). stdout: $($taskResult.Stdout) stderr: $($taskResult.Stderr)"
    }
}

$taskRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$taskVsWhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
$taskOut = Join-Path $taskRoot ('native-v3/artifacts/voice-edit-target/build-'+[Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $taskOut | Out-Null
$taskVsWhereResult = [BoundedGateProcess]::Run($taskVsWhere, @('-latest','-products','*','-requires','Microsoft.VisualStudio.Component.VC.Tools.x86.x64','-property','installationPath'), $taskRoot, 10, 128MB, 8192)
$taskVsWhereResult | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $taskOut 'vswhere-process.json') -Encoding utf8
if ($taskVsWhereResult.ExitCode -ne 0 -or $taskVsWhereResult.TimedOut -or -not $taskVsWhereResult.CleanupConfirmed -or
    $taskVsWhereResult.DescendantsTerminated -or $taskVsWhereResult.OutputTruncated -or
    -not [string]::IsNullOrEmpty($taskVsWhereResult.Error)) {
    throw "Visual Studio discovery failed bounded-process checks (exit=$($taskVsWhereResult.ExitCode), timeout=$($taskVsWhereResult.TimedOut), clean=$($taskVsWhereResult.CleanupConfirmed), truncated=$($taskVsWhereResult.OutputTruncated), error=$($taskVsWhereResult.Error)). $($taskVsWhereResult.Stderr)"
}
$taskVs = $taskVsWhereResult.Stdout.Trim()
if (-not $taskVs) { throw 'MSVC x64 build tools are required.' }
$taskEnvironment = @{}
Get-ChildItem Env: | ForEach-Object { $taskEnvironment[$_.Name] = $_.Value }
Push-Location $taskOut
$taskCompilerLease = $null
try {
    $env:VSCMD_SKIP_SENDTELEMETRY = '1'
    Import-Module (Join-Path $taskVs 'Common7/Tools/Microsoft.VisualStudio.DevShell.dll')
    Enter-VsDevShell -VsInstallPath $taskVs -SkipAutomaticLocation -DevCmdArguments '-arch=x64 -host_arch=x64' | Out-Null
    $taskSource = Join-Path $taskRoot 'native-v3/src/WhisperDesk.VoiceEditTarget'
    $taskFlags = @('/nologo','/std:c++20','/EHsc','/utf-8','/W4','/WX','/O2','/MT','/DUNICODE','/D_UNICODE',"/I$taskSource")
    $taskCompilerPath = (Get-Command cl.exe -CommandType Application -ErrorAction Stop).Source
    if ([string]::IsNullOrWhiteSpace($env:VCToolsInstallDir)) { throw 'The selected MSVC toolchain path is unavailable.' }
    $taskExpectedCompiler = [IO.Path]::GetFullPath((Join-Path $env:VCToolsInstallDir 'bin/Hostx64/x64/cl.exe'))
    $taskSelectedVsRoot = [IO.Path]::GetFullPath($taskVs).TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    if (-not [string]::Equals([IO.Path]::GetFullPath($taskCompilerPath), $taskExpectedCompiler, [StringComparison]::OrdinalIgnoreCase) -or
        -not $taskExpectedCompiler.StartsWith($taskSelectedVsRoot, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'The active compiler does not belong to the selected installed x64 toolchain.'
    }
    $taskCompilerLease = Open-CompilerToolchain -CompilerPath $taskExpectedCompiler
    $taskCompileArguments = @($taskFlags) + @(
        (Join-Path $taskSource 'main.cpp'), '/Fe:voice-edit-target.exe', '/link', 'user32.lib', 'gdi32.lib', 'bcrypt.lib',
        '/DEPENDENTLOADFLAG:0x800', '/INCREMENTAL:NO',
        "/MANIFESTINPUT:$taskRoot/native-v3/src/WhisperDesk.Insertion/insertion.manifest", '/MANIFEST:EMBED'
    )
    Invoke-OwnedCompiler -Lease $taskCompilerLease -CompilerArguments $taskCompileArguments -WorkingDirectory $taskOut -ReceiptPath (Join-Path $taskOut 'compiler-target.json')
    $taskTests = Join-Path $taskRoot 'native-v3/tests/voice_edit_target_contract_tests.cpp'
    if ($RunTests) {
        $taskTestCompileArguments = @($taskFlags) + @($taskTests, '/Fe:voice-edit-target-contract-tests.exe')
        Invoke-OwnedCompiler -Lease $taskCompilerLease -CompilerArguments $taskTestCompileArguments -WorkingDirectory $taskOut -ReceiptPath (Join-Path $taskOut 'compiler-contract-tests.json')
        Invoke-VoiceEditChild -Name 'contract tests' -Executable (Join-Path $taskOut 'voice-edit-target-contract-tests.exe') -Arguments @() -WorkingDirectory $taskOut
    }
    $taskExe = Get-Item -LiteralPath (Join-Path $taskOut 'voice-edit-target.exe')
    $taskCompiler = Get-Item -LiteralPath $taskCompilerPath
    $taskSources = @(Get-ChildItem -LiteralPath $taskSource -File | Sort-Object Name | ForEach-Object {
        [ordered]@{name=$_.Name;bytes=$_.Length;sha256=(Get-FileHash -LiteralPath $_.FullName).Hash.ToLowerInvariant()}
    })
    [ordered]@{
        schemaVersion=1; profile='cooperative-voice-edit-v1'; architecture='x64'; protocolVersion=1
        executable=[ordered]@{name=$taskExe.Name;bytes=$taskExe.Length;sha256=(Get-FileHash -LiteralPath $taskExe.FullName).Hash.ToLowerInvariant()}
        compiler=[ordered]@{version=$taskCompiler.VersionInfo.FileVersion;sha256=(Get-FileHash -LiteralPath $taskCompiler.FullName).Hash.ToLowerInvariant()}
        sources=$taskSources; nativeContractTestsExecuted=[bool]$RunTests; desktopExecuted=$false
    } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $taskOut 'voice-edit-target-inputs.json') -Encoding utf8NoBOM
} finally {
    if ($null -ne $taskCompilerLease) { $taskCompilerLease.Dispose() }
    Pop-Location
    Get-ChildItem Env: | Where-Object { -not $taskEnvironment.ContainsKey($_.Name) } | ForEach-Object { [Environment]::SetEnvironmentVariable($_.Name,$null,'Process') }
    foreach ($taskName in $taskEnvironment.Keys) { [Environment]::SetEnvironmentVariable($taskName,$taskEnvironment[$taskName],'Process') }
}
Write-Output $taskOut
