param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
    [ValidateSet('base', 'speech-cpu-v1')][string]$RuntimeProfile = 'base',
    [string]$RuntimeInputs,
    [string]$PythonExecutable
)
$ErrorActionPreference = 'Stop'
$taskRoot = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
function Get-PackageSourceInventory {
    $taskSources = @(& git -c "safe.directory=$taskRoot" -C $taskRoot ls-files --cached --others --exclude-standard -- native-v3/src native-v3/build native-v3/scripts native-v3/tools native-v3/third-party/models/nemotron-en-0.6b-q8)
    if ($LASTEXITCODE -ne 0) { throw 'Cannot inventory package build inputs.' }
    $taskRows = foreach ($taskRelative in ($taskSources | Sort-Object -Unique)) {
        $taskPath = Join-Path $taskRoot $taskRelative
        if (-not (Test-Path -LiteralPath $taskPath -PathType Leaf)) { throw "Inventoried source is missing: $taskRelative" }
        $taskInfo = Get-Item -LiteralPath $taskPath
        $taskHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $taskPath).Hash.ToLowerInvariant()
        "$taskRelative`t$($taskInfo.Length)`t$taskHash"
    }
    return (($taskRows | Sort-Object) -join "`n") + "`n"
}
$taskDotnet = Join-Path $taskRoot '.tools\dotnet\dotnet.exe'
if (-not (Test-Path -LiteralPath $taskDotnet)) { throw 'Run bootstrap.ps1 first.' }
$taskResolvedInputs = $null
$taskPython = 'py'
$taskPythonArguments = @('-3.11')
if (-not [string]::IsNullOrWhiteSpace($PythonExecutable)) {
    $taskPython = (Resolve-Path -LiteralPath $PythonExecutable).Path
    $taskPythonArguments = @()
}
if ($RuntimeProfile -eq 'speech-cpu-v1') {
    if ([string]::IsNullOrWhiteSpace($RuntimeInputs)) { throw 'speech-cpu-v1 requires -RuntimeInputs.' }
    $taskResolvedInputs = (Resolve-Path -LiteralPath $RuntimeInputs).Path
} elseif (-not [string]::IsNullOrWhiteSpace($RuntimeInputs)) {
    throw 'The base profile does not accept -RuntimeInputs.'
}
$taskOutput = Join-Path $taskRoot ('native-v3\artifacts\packages\preview-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $taskOutput | Out-Null
$taskRuntimeStage = $null
$taskPreviousEnvironment = @{}
foreach ($taskName in @('DOTNET_CLI_HOME', 'DOTNET_CLI_TELEMETRY_OPTOUT', 'DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE', 'DOTNET_GENERATE_ASPNET_CERTIFICATE')) {
    $taskPreviousEnvironment[$taskName] = [Environment]::GetEnvironmentVariable($taskName, 'Process')
}
Push-Location $taskRoot
try {
    $env:DOTNET_CLI_HOME = Join-Path $taskRoot '.tools\task-10a-dotnet-home'
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = 'true'
    $env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
    $taskGitHead = & git -c "safe.directory=$taskRoot" -C $taskRoot rev-parse HEAD
    if ($LASTEXITCODE -ne 0) { throw 'Cannot record package source revision.' }
    $taskGitStatus = @(& git -c "safe.directory=$taskRoot" -C $taskRoot status --short)
    if ($LASTEXITCODE -ne 0) { throw 'Cannot record package source status.' }
    $taskSourceText = Get-PackageSourceInventory
    if ($RuntimeProfile -eq 'speech-cpu-v1') {
        $taskRuntimeStage = Join-Path $taskOutput 'runtime-stage'
        & $taskPython @taskPythonArguments native-v3/tools/stage_native_runtime.py --workspace-root $taskRoot --inputs $taskResolvedInputs --output $taskRuntimeStage
        if ($LASTEXITCODE -ne 0) { throw 'Native runtime staging failed; partial output is retained for inspection.' }
    }
    $taskSymbolArguments = @()
    $taskVsWhere = Join-Path ([Environment]::GetEnvironmentVariable('ProgramFiles(x86)')) 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (Test-Path -LiteralPath $taskVsWhere) {
        $taskSymbolTool = & $taskVsWhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -find 'VC\Tools\MSVC\**\bin\Hostx64\x64\mspdbcmf.exe' | Select-Object -First 1
        if ($taskSymbolTool -and (Test-Path -LiteralPath $taskSymbolTool)) {
            $taskSymbolArguments += "-p:MsPdbCmfExeFullpath=$taskSymbolTool"
        }
    }
    $taskBuildArguments = @(
        'build', 'native-v3/src/WhisperDesk.App/WhisperDesk.App.csproj',
        '-c', $Configuration, '-p:Platform=x64', '-p:WindowsPackageType=MSIX',
        '-p:GenerateAppxPackageOnBuild=true', '-p:AppxPackageSigningEnabled=false',
        '-p:AppxBundle=Never', '-p:UapAppxPackageBuildMode=SideloadOnly',
        "-p:AppxPackageDir=$taskOutput\", "-p:WhisperDeskRuntimeProfile=$RuntimeProfile",
        '--no-restore', '-v:minimal'
    )
    if ($taskRuntimeStage) { $taskBuildArguments += "-p:WhisperDeskRuntimeStage=$taskRuntimeStage" }
    $taskBuildArguments += $taskSymbolArguments
    & $taskDotnet @taskBuildArguments
    if ($LASTEXITCODE -ne 0) { throw 'Preview MSIX build failed.' }
    $taskPackages = @(Get-ChildItem -LiteralPath $taskOutput -Recurse -File -Filter '*.msix')
    if ($taskPackages.Count -ne 1) { throw "Expected one preview MSIX; found $($taskPackages.Count)." }
    $taskExtracted = Join-Path $taskOutput 'audited-contents'
    [System.IO.Compression.ZipFile]::ExtractToDirectory($taskPackages[0].FullName, $taskExtracted)
    $taskAuditArguments = @('native-v3/tools/audit_package.py', $taskExtracted, '--profile', $RuntimeProfile)
    if ($taskResolvedInputs) { $taskAuditArguments += @('--inputs', $taskResolvedInputs) }
    $taskAuditJson = (& $taskPython @taskPythonArguments @taskAuditArguments) -join "`n"
    $taskAuditExitCode = $LASTEXITCODE
    [IO.File]::WriteAllText((Join-Path $taskOutput 'package-audit.json'), $taskAuditJson + "`n", [Text.UTF8Encoding]::new($false))
    Write-Output $taskAuditJson
    if ($taskAuditExitCode -ne 0) { throw 'Package input audit failed; do not distribute this package.' }
    $taskAudit = $taskAuditJson | ConvertFrom-Json
    if ($taskSourceText -cne (Get-PackageSourceInventory)) { throw 'Package source inputs changed during the build; no accepted receipt will be written.' }
    $taskSourceBytes = [Text.Encoding]::UTF8.GetBytes($taskSourceText)
    $taskSourceHasher = [Security.Cryptography.SHA256]::Create()
    $taskSourceDigest = ([BitConverter]::ToString($taskSourceHasher.ComputeHash($taskSourceBytes))).Replace('-', '').ToLowerInvariant()
    $taskPackageHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $taskPackages[0].FullName).Hash.ToLowerInvariant()
    $taskReceipt = [ordered]@{
        schema_version = 2
        created_utc = [DateTime]::UtcNow.ToString('o')
        configuration = $Configuration
        runtime_profile = $RuntimeProfile
        git_head = $taskGitHead
        git_status = $taskGitStatus
        source_inventory_file = 'source-inventory.tsv'
        source_inventory_files = @($taskSourceText.TrimEnd("`n") -split "`n").Count
        source_inventory_sha256 = $taskSourceDigest
        source_inventory_scope = 'Git-visible native-v3 src, build, scripts, tools and pinned model notice inputs, including untracked files; checked before and after build'
        runtime_inputs_sha256 = if ($taskResolvedInputs) { (Get-FileHash -Algorithm SHA256 -LiteralPath $taskResolvedInputs).Hash.ToLowerInvariant() } else { $null }
        runtime_manifest_sha256 = if ($taskRuntimeStage) { (Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $taskRuntimeStage 'Runtime\speech-cpu\runtime-package.json')).Hash.ToLowerInvariant() } else { $null }
        msix_file = $taskPackages[0].Name
        msix_bytes = $taskPackages[0].Length
        msix_sha256 = $taskPackageHash
        model_notice_manifest_sha256 = $taskAudit.model_notices.manifest_sha256
        model_notice_files = $taskAudit.model_notices.file_count
        package_audit_sha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $taskOutput 'package-audit.json')).Hash.ToLowerInvariant()
        signed = $false
        installed = $false
    }
    [IO.File]::WriteAllBytes((Join-Path $taskOutput 'source-inventory.tsv'), $taskSourceBytes)
    [IO.File]::WriteAllText((Join-Path $taskOutput 'package-build-report.json'), ($taskReceipt | ConvertTo-Json -Depth 5) + "`n", [Text.UTF8Encoding]::new($false))
    Write-Host "Unsigned development MSIX: $($taskPackages[0].FullName)"
    Write-Host "Package build receipt: $(Join-Path $taskOutput 'package-build-report.json')"
    Write-Host 'Not installed, signed, certified, or submitted. Development identity is not a Store identity.'
} finally {
    Pop-Location
    foreach ($taskName in $taskPreviousEnvironment.Keys) {
        [Environment]::SetEnvironmentVariable($taskName, $taskPreviousEnvironment[$taskName], 'Process')
    }
}
