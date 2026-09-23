#Requires -PSEdition Core
#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AcceptedBuildRecord,
    [Parameter(Mandatory)][string]$AcceptedBuildRecordSha256,
    [Parameter(Mandatory)][string]$ModelPath,
    [Parameter(Mandatory)][string]$RuntimeInputs,
    [Parameter(Mandatory)][string]$PythonExecutable
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$taskRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$taskGitHead = & git -c "safe.directory=$taskRoot" -C $taskRoot rev-parse HEAD
if ($LASTEXITCODE -ne 0 -or $taskGitHead -cnotmatch '^[0-9a-f]{40}$') { throw 'Cannot record the candidate source revision.' }
$taskPython = (Resolve-Path -LiteralPath $PythonExecutable).Path
$taskInputs = (Resolve-Path -LiteralPath $RuntimeInputs).Path
$taskDescriptor = & (Join-Path $PSScriptRoot 'test-local-edit-native.ps1') -Mode PreparePreview `
    -AcceptedBuildRecord $AcceptedBuildRecord -AcceptedBuildRecordSha256 $AcceptedBuildRecordSha256 -ModelPath $ModelPath
if ($null -eq $taskDescriptor -or $taskDescriptor.name -cne 'LocalEditPreviewBuild.g.cs') {
    throw 'Voice Edit descriptor preparation did not complete.'
}
$taskOut = Join-Path $taskRoot ('native-v3/artifacts/voice-edit-preview/build-'+[Guid]::NewGuid().ToString('N'))
$taskApp = Join-Path $taskOut 'app'
$taskStage = Join-Path $taskOut 'runtime-stage'
New-Item -ItemType Directory -Path $taskOut | Out-Null
$taskDescriptorCopy = Join-Path $taskOut 'LocalEditPreviewBuild.g.cs'
Copy-Item -LiteralPath $taskDescriptor.path -Destination $taskDescriptorCopy
if ((Get-FileHash -LiteralPath $taskDescriptorCopy).Hash.ToLowerInvariant() -cne $taskDescriptor.sha256) {
    throw 'Prepared Voice Edit descriptor changed during copying.'
}
Copy-Item -LiteralPath (Join-Path (Split-Path $taskDescriptor.path -Parent) 'phase-summary.json') -Destination (Join-Path $taskOut 'descriptor-preparation.json')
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
    & (Join-Path $taskRoot '.tools/dotnet/dotnet.exe') @taskArguments
    if ($LASTEXITCODE -ne 0) { throw 'Voice Edit App build failed.' }
    @'
@echo off
start "" "%~dp0app\WhisperDesk.App.exe" --data-root "%~dp0preview-data"
'@ | Set-Content -LiteralPath (Join-Path $taskOut 'Launch Voice Edit preview.cmd') -Encoding ascii
    Copy-Item -LiteralPath (Join-Path $taskRoot 'native-v3/docs/VOICE_EDIT_RUNTIME_RECOVERY.md') -Destination (Join-Path $taskOut 'README.md')
    $taskSourceRows = @(Get-ChildItem -LiteralPath (Join-Path $taskRoot 'native-v3') -Recurse -File |
        Where-Object { $_.FullName -notmatch '\\(bin|obj|artifacts)\\' -and $_.Extension -in '.cs','.xaml','.csproj','.targets','.cpp','.h','.ps1' } |
        ForEach-Object { [IO.Path]::GetRelativePath($taskRoot,$_.FullName).Replace('\','/')+"`t"+$_.Length+"`t"+(Get-FileHash -LiteralPath $_.FullName).Hash.ToLowerInvariant() } | Sort-Object)
    ($taskSourceRows -join "`n")+"`n" | Set-Content -LiteralPath (Join-Path $taskOut 'source-inventory.tsv') -Encoding utf8NoBOM -NoNewline
    $taskGitStatus = @(& git -c "safe.directory=$taskRoot" -C $taskRoot status --short)
    if ($LASTEXITCODE -ne 0) { throw 'Cannot record the candidate source status.' }
    [ordered]@{
        schemaVersion=1; profile='voice-edit-engineering-preview'; createdUtc=[DateTimeOffset]::UtcNow.ToString('O')
        gitHead=$taskGitHead; gitStatus=$taskGitStatus
        acceptedBuildRecord=$AcceptedBuildRecord; acceptedBuildRecordSha256=$AcceptedBuildRecordSha256
        descriptorSha256=$taskDescriptor.sha256
        sourceInventorySha256=(Get-FileHash -LiteralPath (Join-Path $taskOut 'source-inventory.tsv')).Hash.ToLowerInvariant()
        appAssemblySha256=(Get-FileHash -LiteralPath (Join-Path $taskApp 'WhisperDesk.App.dll')).Hash.ToLowerInvariant()
        speechRuntimeManifestSha256=(Get-FileHash -LiteralPath (Join-Path $taskApp 'Runtime/speech-cpu/runtime-package.json')).Hash.ToLowerInvariant()
        machineBound=$true; selectedTextApplyUndo=$false; packaged=$false; signed=$false; liveDesktopAcceptance=$false
    } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $taskOut 'build-report.json') -Encoding utf8NoBOM
} finally {
    Pop-Location
    foreach ($taskName in $taskOldEnvironment.Keys) { [Environment]::SetEnvironmentVariable($taskName,$taskOldEnvironment[$taskName],'Process') }
}
Write-Output $taskOut
