#Requires -PSEdition Core
#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AcceptedBuildRecord,
    [Parameter(Mandatory)][string]$AcceptedBuildRecordSha256,
    [Parameter(Mandatory)][string]$ModelPath,
    [Parameter(Mandatory)][string]$RuntimeInputs,
    [Parameter(Mandatory)][string]$PythonExecutable,
    [string]$TargetBuildRecord,
    [string]$TargetBuildRecordSha256
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$taskRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$taskGitHead = & git -c "safe.directory=$taskRoot" -C $taskRoot rev-parse HEAD
if ($LASTEXITCODE -ne 0 -or $taskGitHead -cnotmatch '^[0-9a-f]{40}$') { throw 'Cannot record the candidate source revision.' }
$taskPython = (Resolve-Path -LiteralPath $PythonExecutable).Path
$taskInputs = (Resolve-Path -LiteralPath $RuntimeInputs).Path
$taskTargetIncluded = -not [string]::IsNullOrWhiteSpace($TargetBuildRecord) -or -not [string]::IsNullOrWhiteSpace($TargetBuildRecordSha256)
$taskTargetRecord = $null
$taskTargetExeSource = $null
$taskTargetStream = $null
if ($taskTargetIncluded) {
    if ([string]::IsNullOrWhiteSpace($TargetBuildRecord) -or [string]::IsNullOrWhiteSpace($TargetBuildRecordSha256)) { throw 'TargetBuildRecord and TargetBuildRecordSha256 must be supplied together.' }
    if (-not [IO.Path]::IsPathFullyQualified($TargetBuildRecord) -or $TargetBuildRecordSha256 -cnotmatch '^[0-9a-fA-F]{64}$') { throw 'Target build record requires an absolute path and SHA-256.' }
    $taskTargetRecordPath = (Resolve-Path -LiteralPath $TargetBuildRecord).Path
    if (-not (Test-Path -LiteralPath $taskTargetRecordPath -PathType Leaf)) { throw 'Target build record is missing.' }
    $taskTargetRecordBytes = [IO.File]::ReadAllBytes($taskTargetRecordPath)
    $taskTargetRecordDigest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($taskTargetRecordBytes))
    if ($taskTargetRecordDigest -cne $TargetBuildRecordSha256.ToUpperInvariant()) { throw 'Target build record identity differs.' }
    $taskTargetRecord = ([Text.Encoding]::UTF8.GetString($taskTargetRecordBytes) | ConvertFrom-Json)
    if ($taskTargetRecord.schemaVersion -ne 1 -or $taskTargetRecord.profile -cne 'cooperative-voice-edit-v1' -or
        $taskTargetRecord.architecture -cne 'x64' -or $taskTargetRecord.protocolVersion -ne 1 -or
        $taskTargetRecord.nativeContractTestsExecuted -ne $true -or
        $taskTargetRecord.executable.name -cne 'voice-edit-target.exe' -or $taskTargetRecord.executable.bytes -le 0 -or
        $taskTargetRecord.executable.sha256 -cnotmatch '^[0-9a-fA-F]{64}$') { throw 'Invalid Voice Edit target build record.' }
    $taskTargetExeSource = Join-Path (Split-Path $taskTargetRecordPath -Parent) $taskTargetRecord.executable.name
    if (-not (Test-Path -LiteralPath $taskTargetExeSource -PathType Leaf)) { throw 'Target build executable is missing beside its record.' }
    $taskTargetStream = [IO.File]::Open($taskTargetExeSource, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    if ($taskTargetStream.Length -ne $taskTargetRecord.executable.bytes -or
        [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($taskTargetStream)) -cne $taskTargetRecord.executable.sha256.ToUpperInvariant()) { throw 'Target build executable identity differs from its record.' }
    $taskTargetStream.Position = 0
}
$taskDescriptor = & (Join-Path $PSScriptRoot 'test-local-edit-native.ps1') -Mode PreparePreview `
    -AcceptedBuildRecord $AcceptedBuildRecord -AcceptedBuildRecordSha256 $AcceptedBuildRecordSha256 -ModelPath $ModelPath
if ($null -eq $taskDescriptor -or $taskDescriptor.name -cne 'LocalEditPreviewBuild.g.cs') {
    throw 'Voice Edit descriptor preparation did not complete.'
}
$taskOut = Join-Path $taskRoot ('native-v3/artifacts/voice-edit-preview/build-'+[Guid]::NewGuid().ToString('N'))
$taskApp = Join-Path $taskOut 'app'
$taskStage = Join-Path $taskOut 'runtime-stage'
$taskTargetDescriptor = $null
New-Item -ItemType Directory -Path $taskOut | Out-Null
$taskDescriptorCopy = Join-Path $taskOut 'LocalEditPreviewBuild.g.cs'
Copy-Item -LiteralPath $taskDescriptor.path -Destination $taskDescriptorCopy
if ((Get-FileHash -LiteralPath $taskDescriptorCopy).Hash.ToLowerInvariant() -cne $taskDescriptor.sha256) {
    throw 'Prepared Voice Edit descriptor changed during copying.'
}
Copy-Item -LiteralPath (Join-Path (Split-Path $taskDescriptor.path -Parent) 'phase-summary.json') -Destination (Join-Path $taskOut 'descriptor-preparation.json')
if ($taskTargetIncluded) {
    $taskTargetDescriptor = Join-Path $taskOut 'VoiceEditTargetBuild.g.cs'
    @"
namespace WhisperDesk_App;
internal static class VoiceEditTargetBuild
{
    internal static System.Threading.Tasks.Task<WhisperDesk.Core.VoiceEditTargetArtifacts> OpenAsync(System.Threading.CancellationToken token = default) =>
        WhisperDesk.Core.VoiceEditTargetArtifacts.OpenAsync(System.IO.Path.Combine(System.AppContext.BaseDirectory, "Runtime", "voice-edit-target", "voice-edit-target.exe"), $($taskTargetRecord.executable.bytes), "$($taskTargetRecord.executable.sha256.ToLowerInvariant())", token);
}
"@ | Set-Content -LiteralPath $taskTargetDescriptor -Encoding utf8NoBOM
}
$taskOldEnvironment = @{}
foreach ($taskName in @('DOTNET_CLI_HOME','DOTNET_CLI_TELEMETRY_OPTOUT','DOTNET_GENERATE_ASPNET_CERTIFICATE','NUGET_PACKAGES')) {
    $taskOldEnvironment[$taskName] = [Environment]::GetEnvironmentVariable($taskName, 'Process')
}
Push-Location $taskRoot
try {
    $env:DOTNET_CLI_HOME = Join-Path $taskRoot '.tools/dotnet-home'
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
    $env:NUGET_PACKAGES = Join-Path $taskRoot '.tools/nuget'
    & $taskPython native-v3/tools/stage_native_runtime.py --workspace-root $taskRoot --inputs $taskInputs --output $taskStage
    if ($LASTEXITCODE -ne 0) { throw 'Speech runtime staging failed.' }
    $taskArguments = @('build','native-v3/src/WhisperDesk.App/WhisperDesk.App.csproj','-c','Release',
        '-p:Platform=x64','-p:WindowsPackageType=None','-p:WhisperDeskVoiceEditEngineeringPreview=true',
        "-p:WhisperDeskVoiceEditDescriptor=$taskDescriptorCopy","-p:WhisperDeskVoiceEditDescriptorSha256=$($taskDescriptor.sha256)",
        '-p:WhisperDeskRuntimeProfile=speech-cpu-v1',"-p:WhisperDeskRuntimeStage=$taskStage",
        '--no-restore','--output',"$taskApp\",'-v:minimal')
    if ($taskTargetIncluded) {
        $taskArguments += '-p:WhisperDeskVoiceEditTargetEngineeringPreview=true'
        $taskArguments += "-p:WhisperDeskVoiceEditTargetDescriptor=$taskTargetDescriptor"
        $taskArguments += "-p:WhisperDeskVoiceEditTargetDescriptorSha256=$((Get-FileHash -LiteralPath $taskTargetDescriptor -Algorithm SHA256).Hash.ToLowerInvariant())"
    }
    & (Join-Path $taskRoot '.tools/dotnet/dotnet.exe') @taskArguments
    if ($LASTEXITCODE -ne 0) { throw 'Voice Edit App build failed.' }
    if ($taskTargetIncluded) {
        $taskTargetDestination = Join-Path $taskApp 'Runtime/voice-edit-target'
        New-Item -ItemType Directory -Path $taskTargetDestination | Out-Null
        $taskTargetDestinationExe = Join-Path $taskTargetDestination 'voice-edit-target.exe'
        $taskTargetDestinationStream = [IO.File]::Open($taskTargetDestinationExe, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
        try { $taskTargetStream.CopyTo($taskTargetDestinationStream) } finally { $taskTargetDestinationStream.Dispose() }
        if ((Get-Item -LiteralPath $taskTargetDestinationExe).Length -ne $taskTargetRecord.executable.bytes -or (Get-FileHash -LiteralPath $taskTargetDestinationExe -Algorithm SHA256).Hash -cne $taskTargetRecord.executable.sha256.ToUpperInvariant()) { throw 'Target executable copy verification failed.' }
        Copy-Item -LiteralPath $taskTargetRecordPath -Destination (Join-Path $taskOut 'voice-edit-target-inputs.json')
        if ((Get-FileHash -LiteralPath (Join-Path $taskOut 'voice-edit-target-inputs.json') -Algorithm SHA256).Hash -cne $TargetBuildRecordSha256.ToUpperInvariant()) { throw 'Target build record copy verification failed.' }
    } elseif (Test-Path -LiteralPath (Join-Path $taskApp 'Runtime/voice-edit-target') -PathType Container) {
        throw 'Target-disabled output contains a stale Voice Edit target directory.'
    }
    @'
@echo off
start "" "%~dp0app\WhisperDesk.App.exe" --data-root "%~dp0preview-data"
'@ | Set-Content -LiteralPath (Join-Path $taskOut 'Launch Voice Edit preview.cmd') -Encoding ascii
    $taskReadme = if ($taskTargetIncluded) { 'native-v3/docs/VOICE_EDIT_SELECTED_TEXT_PREVIEW.md' } else { 'native-v3/docs/VOICE_EDIT_RUNTIME_RECOVERY.md' }
    Copy-Item -LiteralPath (Join-Path $taskRoot $taskReadme) -Destination (Join-Path $taskOut 'README.md')
    $taskSourceRows = @(Get-ChildItem -LiteralPath (Join-Path $taskRoot 'native-v3') -Recurse -File |
        Where-Object { $_.FullName -notmatch '\\(bin|obj|artifacts)\\' -and $_.Extension -in '.cs','.xaml','.csproj','.targets','.cpp','.h','.hpp','.ps1' } |
        ForEach-Object { [IO.Path]::GetRelativePath($taskRoot,$_.FullName).Replace('\','/')+"`t"+$_.Length+"`t"+(Get-FileHash -LiteralPath $_.FullName).Hash.ToLowerInvariant() } | Sort-Object)
    ($taskSourceRows -join "`n")+"`n" | Set-Content -LiteralPath (Join-Path $taskOut 'source-inventory.tsv') -Encoding utf8NoBOM -NoNewline
    $taskGitStatus = @(& git -c "safe.directory=$taskRoot" -C $taskRoot status --short)
    if ($LASTEXITCODE -ne 0) { throw 'Cannot record the candidate source status.' }
    [ordered]@{
        schemaVersion=1; profile='voice-edit-engineering-preview'; createdUtc=[DateTimeOffset]::UtcNow.ToString('O')
        gitHead=$taskGitHead; gitStatus=$taskGitStatus
        acceptedBuildRecord=$AcceptedBuildRecord; acceptedBuildRecordSha256=$AcceptedBuildRecordSha256
        descriptorSha256=$taskDescriptor.sha256
        targetBuildRecordSha256=if ($taskTargetIncluded) { $TargetBuildRecordSha256.ToLowerInvariant() } else { $null }
        targetExecutableBytes=if ($taskTargetIncluded) { $taskTargetRecord.executable.bytes } else { $null }
        targetExecutableSha256=if ($taskTargetIncluded) { $taskTargetRecord.executable.sha256.ToLowerInvariant() } else { $null }
        targetDescriptorSha256=if ($taskTargetIncluded) { (Get-FileHash -LiteralPath $taskTargetDescriptor -Algorithm SHA256).Hash.ToLowerInvariant() } else { $null }
        sourceInventorySha256=(Get-FileHash -LiteralPath (Join-Path $taskOut 'source-inventory.tsv')).Hash.ToLowerInvariant()
        appAssemblySha256=(Get-FileHash -LiteralPath (Join-Path $taskApp 'WhisperDesk.App.dll')).Hash.ToLowerInvariant()
        speechRuntimeManifestSha256=(Get-FileHash -LiteralPath (Join-Path $taskApp 'Runtime/speech-cpu/runtime-package.json')).Hash.ToLowerInvariant()
        machineBound=$true; selectedTextApplyUndo=[bool]$taskTargetIncluded; targetScope=if ($taskTargetIncluded) { 'cooperative-voice-edit-v1' } else { $null }; packaged=$false; signed=$false; liveDesktopAcceptance=$false; thirdPartyTargetAcceptance=$false
    } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $taskOut 'build-report.json') -Encoding utf8NoBOM
} finally {
    if ($null -ne $taskTargetStream) { $taskTargetStream.Dispose() }
    Pop-Location
    foreach ($taskName in $taskOldEnvironment.Keys) { [Environment]::SetEnvironmentVariable($taskName,$taskOldEnvironment[$taskName],'Process') }
}
Write-Output $taskOut
