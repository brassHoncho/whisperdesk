#Requires -PSEdition Core
#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$RuntimeInputs,
    [Parameter(Mandatory)][string]$PythonExecutable,
    [Parameter(Mandatory)][string]$ExistingModel,
    [string]$InsertionStage
)
# Worker only. The outer test-ux-preview.ps1 owns the global lock and bounded job.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$taskRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$taskOutput = Join-Path $taskRoot ('native-v3/artifacts/ux-readiness/build-'+[Guid]::NewGuid().ToString('N'))
$taskApp = Join-Path $taskOutput 'app'
$taskStage = Join-Path $taskOutput 'runtime-stage'
$taskModelName = 'nemotron-speech-streaming-en-0.6b.q8_0.gguf'
$taskModelBytes = 699872960L
$taskModelSha = 'd9a01898d2a611c8764e23a1c2f45e70bbd5a425dc4de93692ac951dd603812d'
$taskModel = (Resolve-Path -LiteralPath $ExistingModel).Path
$taskInputs = (Resolve-Path -LiteralPath $RuntimeInputs).Path
$taskPython = (Resolve-Path -LiteralPath $PythonExecutable).Path
$taskInsertionStage = $null
$taskInsertionHelper = $null
if (-not [string]::IsNullOrWhiteSpace($InsertionStage)) {
    if (-not [IO.Path]::IsPathFullyQualified($InsertionStage) -or -not (Test-Path -LiteralPath $InsertionStage -PathType Container)) {
        throw 'InsertionStage must be an absolute existing directory.'
    }
    $taskInsertionStage = [IO.Path]::GetFullPath($InsertionStage)
    $taskInsertionHelper = Join-Path $taskInsertionStage 'insertion-host.exe'
    if (-not (Test-Path -LiteralPath $taskInsertionHelper -PathType Leaf)) { throw 'InsertionStage is missing insertion-host.exe.' }
}
$taskSource = [IO.FileStream]::new($taskModel,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
$taskInputsLease = $null
$taskEnvironment = @{}
foreach ($taskName in @('DOTNET_CLI_HOME','NUGET_PACKAGES','DOTNET_CLI_TELEMETRY_OPTOUT',
    'DOTNET_SKIP_FIRST_TIME_EXPERIENCE','MSBUILDDISABLENODEREUSE','DOTNET_CLI_USE_MSBUILD_SERVER')) {
    $taskEnvironment[$taskName] = [Environment]::GetEnvironmentVariable($taskName,'Process')
}
Push-Location $taskRoot
try {
    $taskInputsLease = [IO.FileStream]::new($taskInputs,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
    if ($taskInputsLease.Length -le 0 -or $taskInputsLease.Length -gt 128KB) { throw 'RuntimeInputs exceeds its 128 KiB verification bound.' }
    $taskInputsSha = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($taskInputsLease)).ToLowerInvariant()
    if ($taskSource.Length -ne $taskModelBytes -or
        [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($taskSource)).ToLowerInvariant() -cne $taskModelSha) {
        throw 'The supplied local speech model does not match the supported catalog model.'
    }
    New-Item -ItemType Directory -Path $taskOutput | Out-Null
    $taskModelNotices = Join-Path $taskOutput 'preview-data/Models/nemotron-en-0.6b-q8-notices'
    & $taskPython native-v3/tools/stage_model_notices.py `
        --source native-v3/third-party/models/nemotron-en-0.6b-q8 --output $taskModelNotices `
        --model-bytes $taskModelBytes --model-sha256 $taskModelSha
    if ($LASTEXITCODE -ne 0) { throw 'The supported speech model notice bundle could not be verified and staged.' }
    $env:DOTNET_CLI_HOME = Join-Path $taskRoot '.tools/dotnet-home'
    $env:NUGET_PACKAGES = Join-Path $taskRoot '.tools/nuget'
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
    $env:MSBUILDDISABLENODEREUSE = '1'
    $env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'
    & $taskPython native-v3/tools/stage_native_runtime.py --workspace-root $taskRoot --inputs $taskInputs --output $taskStage
    if ($LASTEXITCODE -ne 0) { throw 'UX preview speech runtime staging failed.' }
    $taskBuildArguments = @('build','native-v3/src/WhisperDesk.App/WhisperDesk.App.csproj','--no-restore',
        '-c','Release','-p:Platform=x64','-p:WindowsPackageType=None','-p:WhisperDeskRuntimeProfile=speech-cpu-v1',
        "-p:WhisperDeskRuntimeStage=$taskStage",'--output',"$taskApp\",'-v:minimal','-m:1','-nr:false','-p:UseSharedCompilation=false')
    if ($null -ne $taskInsertionStage) { $taskBuildArguments += "-p:WhisperDeskInsertionRuntimeStage=$taskInsertionStage" }
    & (Join-Path $taskRoot '.tools/dotnet/dotnet.exe') @taskBuildArguments
    if ($LASTEXITCODE -ne 0) { throw 'UX preview App build failed.' }
    $taskModels = Join-Path $taskOutput 'preview-data/Models'
    New-Item -ItemType Directory -Path $taskModels -Force | Out-Null
    $taskModelCopy = Join-Path $taskModels $taskModelName
    $taskSource.Position = 0
    $taskDestination = [IO.FileStream]::new($taskModelCopy,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
    try { $taskSource.CopyTo($taskDestination) } finally { $taskDestination.Dispose() }
    if ((Get-FileHash -LiteralPath $taskModelCopy).Hash.ToLowerInvariant() -cne $taskModelSha) { throw 'Copied model verification failed.' }
    @'
@echo off
start "" "%~dp0app\WhisperDesk.App.exe" --data-root "%~dp0preview-data"
'@ | Set-Content -LiteralPath (Join-Path $taskOutput 'Launch WhisperDesk UX preview.cmd') -Encoding ascii
    Copy-Item -LiteralPath (Join-Path $taskRoot 'native-v3/docs/UX_IMPROVEMENT_PLAN.md') -Destination (Join-Path $taskOutput 'UX-plan.md')
    $taskFiles = @(& git -c "safe.directory=$taskRoot" ls-files --cached --others --exclude-standard -- `
        native-v3/src/WhisperDesk.App native-v3/src/WhisperDesk.Core native-v3/src/WhisperDesk.Windows `
        native-v3/src/WhisperDesk.VadProtocol native-v3/build native-v3/scripts native-v3/tools native-v3/packaging `
        'native-v3/*.props' 'native-v3/*.targets')
    if ($LASTEXITCODE -ne 0 -or $taskFiles.Count -gt 4096) { throw 'Cannot create the bounded source inventory.' }
    $taskInventory = @($taskFiles | Sort-Object -Unique | ForEach-Object {
            $taskFile = Join-Path $taskRoot $_
            if (-not (Test-Path -LiteralPath $taskFile -PathType Leaf)) { throw "Inventory file is missing: $_" }
            $taskItem = Get-Item -LiteralPath $taskFile
            $_.Replace('\','/')+"`t"+$taskItem.Length+"`t"+(Get-FileHash -LiteralPath $taskFile).Hash.ToLowerInvariant()
        })
    ($taskInventory -join "`n")+"`n" | Set-Content -LiteralPath (Join-Path $taskOutput 'source-inventory.tsv') -Encoding utf8NoBOM -NoNewline
    $taskHead = & git -c "safe.directory=$taskRoot" rev-parse HEAD
    if ($LASTEXITCODE -ne 0) { throw 'Cannot record source revision.' }
    $taskStatus = @(& git -c "safe.directory=$taskRoot" status --short)
    if ($LASTEXITCODE -ne 0) { throw 'Cannot record source status.' }
    [ordered]@{
        schemaVersion=1; profile=if ($null -ne $taskInsertionStage) { 'resident-utility-acceptance' } else { 'ordinary-recording-ux-preview' }; gitHead=$taskHead; gitStatus=$taskStatus
        appAssemblySha256=(Get-FileHash -LiteralPath (Join-Path $taskApp 'WhisperDesk.App.dll')).Hash.ToLowerInvariant()
        sourceInventorySha256=(Get-FileHash -LiteralPath (Join-Path $taskOutput 'source-inventory.tsv')).Hash.ToLowerInvariant()
        runtimeInputSha256=$taskInputsSha
        suppliedModelBytes=$taskModelBytes; suppliedModelSha256=$taskModelSha; suppliedModelRelativePath="preview-data/Models/$taskModelName"
        modelNoticesRelativePath='preview-data/Models/nemotron-en-0.6b-q8-notices'
        modelNoticeManifestSha256=(Get-FileHash -LiteralPath (Join-Path $taskModelNotices 'manifest.json')).Hash.ToLowerInvariant()
        speechRuntimeManifestSha256=(Get-FileHash -LiteralPath (Join-Path $taskApp 'Runtime/speech-cpu/runtime-package.json')).Hash.ToLowerInvariant()
        firstRunSettingsUnchanged=$true
        separateData=$true; modelDownloadedByBuild=$false; desktopExecuted=$false; voiceEditEnabled=$false; insertionEngineeringEnabled=$false
        signed=$false; packaged=$false; createdUtc=[DateTimeOffset]::UtcNow.ToString('O')
        insertionRuntime=if ($null -ne $taskInsertionStage) { [ordered]@{
            sourceDirectory=$taskInsertionStage
            bytes=(Get-Item -LiteralPath $taskInsertionHelper).Length
            sha256=(Get-FileHash -LiteralPath $taskInsertionHelper).Hash.ToLowerInvariant()
        } } else { $null }
    } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $taskOutput 'build-report.json') -Encoding utf8NoBOM
    Write-Output $taskOutput
} finally {
    $taskSource.Dispose()
    if ($null -ne $taskInputsLease) { $taskInputsLease.Dispose() }
    Pop-Location
    foreach ($taskName in $taskEnvironment.Keys) { [Environment]::SetEnvironmentVariable($taskName,$taskEnvironment[$taskName],'Process') }
}
