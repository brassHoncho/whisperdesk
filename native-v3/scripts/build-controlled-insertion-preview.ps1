param(
    [Parameter(Mandatory)][string]$NativePreviewDirectory,
    [Parameter(Mandatory)][string]$RuntimeInputs,
    [Parameter(Mandatory)][string]$PythonExecutable,
    [string]$GrammarRuntimeStage
)
$ErrorActionPreference = 'Stop'
$taskRoot = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$taskNative = (Resolve-Path -LiteralPath $NativePreviewDirectory).Path
$taskInputs = (Resolve-Path -LiteralPath $RuntimeInputs).Path
$taskPython = (Resolve-Path -LiteralPath $PythonExecutable).Path
$taskGrammarInput = $null
$taskGrammarInputReceiptHash = $null
$taskGrammarInputReceipt = $null
if (-not [string]::IsNullOrWhiteSpace($GrammarRuntimeStage)) {
    if (-not [IO.Path]::IsPathRooted($GrammarRuntimeStage)) { throw 'GrammarRuntimeStage must be an absolute path.' }
    $taskGrammarInput = (Resolve-Path -LiteralPath $GrammarRuntimeStage).Path
    if (-not (Test-Path -LiteralPath $taskGrammarInput -PathType Container)) { throw 'GrammarRuntimeStage must be an existing directory.' }
    foreach ($taskGrammarName in @('harper-ls.exe','harper-ls-LICENSE.txt','harper-ls-receipt.json')) {
        if (-not (Test-Path -LiteralPath (Join-Path $taskGrammarInput $taskGrammarName) -PathType Leaf)) {
            throw "GrammarRuntimeStage is missing $taskGrammarName."
        }
    }
    $taskGrammarInputReceiptPath = Join-Path $taskGrammarInput 'harper-ls-receipt.json'
    $taskGrammarInputReceipt = Get-Content -LiteralPath $taskGrammarInputReceiptPath -Raw | ConvertFrom-Json
    if ($taskGrammarInputReceipt.schema_version -ne 1 -or $taskGrammarInputReceipt.artifact -cne 'harper-ls' -or
        $taskGrammarInputReceipt.version -cne '2.6.0' -or
        $taskGrammarInputReceipt.executable.name -cne 'harper-ls.exe' -or
        $taskGrammarInputReceipt.executable.bytes -ne 58918400 -or
        $taskGrammarInputReceipt.executable.sha256 -cne '2757AFD872A1572962659AAB2762CC55FB075DDE97D5FC59960111D01F1D2038' -or
        $taskGrammarInputReceipt.license.name -cne 'harper-ls-LICENSE.txt' -or
        [string]::IsNullOrWhiteSpace($taskGrammarInputReceipt.source_artifact_archive)) { throw 'Invalid grammar input provenance receipt.' }
    foreach ($taskGrammarRecord in @($taskGrammarInputReceipt.executable, $taskGrammarInputReceipt.license)) {
        $taskGrammarFile = Get-Item -LiteralPath (Join-Path $taskGrammarInput $taskGrammarRecord.name)
        if ($taskGrammarFile.Length -ne $taskGrammarRecord.bytes -or
            (Get-FileHash -LiteralPath $taskGrammarFile.FullName -Algorithm SHA256).Hash -cne $taskGrammarRecord.sha256) {
            throw 'Grammar input provenance does not match the supplied files.'
        }
    }
    $taskGrammarInputReceiptHash = (Get-FileHash -LiteralPath $taskGrammarInputReceiptPath -Algorithm SHA256).Hash
}
$taskDotnet = Join-Path $taskRoot '.tools/dotnet/dotnet.exe'
$taskManifest = Join-Path $taskNative 'preview-inputs.json'
$taskRecord = Get-Content -LiteralPath $taskManifest -Raw | ConvertFrom-Json
if ($taskRecord.schemaVersion -ne 1 -or $taskRecord.profile -ne 'insertion-engineering-preview' -or
    $taskRecord.architecture -ne 'x64' -or @($taskRecord.files).Count -ne 2) { throw 'Invalid native preview manifest.' }
foreach ($taskPair in @(@('host','insertion-preview-host.exe'), @('target','insertion-preview-target.exe'))) {
    $taskEntries = @($taskRecord.files | Where-Object { $_.role -eq $taskPair[0] -and $_.name -eq $taskPair[1] })
    if ($taskEntries.Count -ne 1) { throw 'Invalid native preview executable entry.' }
    $taskFile = Get-Item -LiteralPath (Join-Path $taskNative $taskPair[1])
    if ($taskFile.Length -ne $taskEntries[0].bytes -or
        (Get-FileHash -LiteralPath $taskFile.FullName -Algorithm SHA256).Hash.ToLowerInvariant() -cne $taskEntries[0].sha256) {
        throw 'Native preview executable hash or size mismatch.'
    }
}
$taskOut = Join-Path $taskRoot ('native-v3/artifacts/controlled-insertion-preview/build-' + [Guid]::NewGuid().ToString('N'))
$taskApp = Join-Path $taskOut 'app'
$taskStage = Join-Path $taskOut 'runtime-stage'
$taskGrammarStage = if ($taskGrammarInput) { Join-Path $taskOut 'grammar-runtime-stage' } else { $null }
$null = New-Item -ItemType Directory -Path $taskOut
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
    if ($taskGrammarInput) {
        Copy-Item -LiteralPath $taskGrammarInputReceiptPath -Destination (Join-Path $taskOut 'grammar-input-receipt.json')
        if ((Get-FileHash -LiteralPath (Join-Path $taskOut 'grammar-input-receipt.json')).Hash -cne $taskGrammarInputReceiptHash) { throw 'Grammar input receipt changed during staging.' }
        & $taskPython native-v3/tools/stage_grammar_runtime.py --executable (Join-Path $taskGrammarInput 'harper-ls.exe') --license (Join-Path $taskGrammarInput 'harper-ls-LICENSE.txt') --output $taskGrammarStage --source-artifact-archive "Verified input stage receipt SHA-256 $taskGrammarInputReceiptHash"
        if ($LASTEXITCODE -ne 0) { throw 'Grammar runtime staging failed.' }
    }
    # WinUI concatenates OutputPath and XBF filenames; the trailing separator is required.
    $taskBuildArguments = @('build','native-v3/src/WhisperDesk.App/WhisperDesk.App.csproj','-c','Release','-p:Platform=x64','-p:WindowsPackageType=None','-p:WhisperDeskInsertionEngineeringPreview=true','-p:WhisperDeskRuntimeProfile=speech-cpu-v1',"-p:WhisperDeskRuntimeStage=$taskStage")
    if ($taskGrammarStage) {
        $taskBuildArguments += '-p:WhisperDeskGrammarEngineeringPreview=true'
        $taskBuildArguments += "-p:WhisperDeskGrammarRuntimeStage=$taskGrammarStage"
    }
    $taskBuildArguments += @('--no-restore','--output',"$taskApp\",'-v:minimal')
    & $taskDotnet @taskBuildArguments
    if ($LASTEXITCODE -ne 0) { throw 'Controlled insertion App build failed.' }
    $taskGrammarReceipt = $null
    if ($taskGrammarStage) {
        $taskGrammarReceipt = Get-Content -LiteralPath (Join-Path $taskGrammarStage 'harper-ls-receipt.json') -Raw | ConvertFrom-Json
        foreach ($taskGrammarName in @('harper-ls.exe','harper-ls-LICENSE.txt','harper-ls-receipt.json')) {
            $taskExpectedGrammar = Join-Path $taskGrammarStage $taskGrammarName
            $taskActualGrammar = Join-Path $taskApp ('Runtime/grammar/' + $taskGrammarName)
            if (-not (Test-Path -LiteralPath $taskActualGrammar -PathType Leaf) -or
                (Get-FileHash -LiteralPath $taskActualGrammar -Algorithm SHA256).Hash -cne
                (Get-FileHash -LiteralPath $taskExpectedGrammar -Algorithm SHA256).Hash) {
                throw "Grammar runtime copy verification failed for $taskGrammarName."
            }
        }
    }
    $taskDestination = Join-Path $taskApp 'Runtime/insertion-preview'
    $null = New-Item -ItemType Directory -Path $taskDestination
    foreach ($taskName in @('preview-inputs.json','insertion-preview-host.exe','insertion-preview-target.exe')) {
        Copy-Item -LiteralPath (Join-Path $taskNative $taskName) -Destination $taskDestination
        if ((Get-FileHash -LiteralPath (Join-Path $taskDestination $taskName)).Hash -ne
            (Get-FileHash -LiteralPath (Join-Path $taskNative $taskName)).Hash) { throw 'Preview copy verification failed.' }
    }
    @'
@echo off
start "" "%~dp0app\WhisperDesk.App.exe" --insertion-engineering-preview --data-root "%~dp0preview-data"
'@ | Set-Content -LiteralPath (Join-Path $taskOut 'Launch controlled insertion preview.cmd') -Encoding ascii
    $taskReadme = if ($taskGrammarStage) { 'native-v3/docs/GRAMMAR_INSERTION_PREVIEW.md' } else { 'native-v3/docs/CONTROLLED_INSERTION_PREVIEW.md' }
    Copy-Item -LiteralPath (Join-Path $taskRoot $taskReadme) -Destination (Join-Path $taskOut 'README.md')
    $taskSourceRows = @(Get-ChildItem -LiteralPath (Join-Path $taskRoot 'native-v3/src') -Recurse -File |
        Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' -and $_.Extension -in '.cs','.xaml','.csproj','.cpp','.hpp','.manifest' } |
        ForEach-Object { [IO.Path]::GetRelativePath($taskRoot, $_.FullName).Replace('\','/') + "`t" + $_.Length + "`t" + (Get-FileHash -LiteralPath $_.FullName).Hash.ToLowerInvariant() } | Sort-Object)
    ($taskSourceRows -join "`n") + "`n" | Set-Content -LiteralPath (Join-Path $taskOut 'source-inventory.tsv') -Encoding utf8NoBOM -NoNewline
    [ordered]@{
        schemaVersion=1; profile='controlled-insertion-engineering-preview'; createdUtc=[DateTime]::UtcNow.ToString('o');
        gitHead=(& git rev-parse HEAD); gitStatus=@(& git status --short);
        sourceInventorySha256=(Get-FileHash -LiteralPath (Join-Path $taskOut 'source-inventory.tsv')).Hash.ToLowerInvariant();
        nativePreviewManifestSha256=(Get-FileHash -LiteralPath (Join-Path $taskDestination 'preview-inputs.json')).Hash.ToLowerInvariant();
        speechRuntimeManifestSha256=(Get-FileHash -LiteralPath (Join-Path $taskApp 'Runtime/speech-cpu/runtime-package.json')).Hash.ToLowerInvariant();
        grammarEnabled=($null -ne $taskGrammarStage);
        grammarVersion=if ($taskGrammarReceipt) { $taskGrammarReceipt.version } else { $null };
        grammarExecutableSha256=if ($taskGrammarReceipt) { $taskGrammarReceipt.executable.sha256 } else { $null };
        grammarReceiptSha256=if ($taskGrammarStage) { (Get-FileHash -LiteralPath (Join-Path $taskGrammarStage 'harper-ls-receipt.json')).Hash.ToLowerInvariant() } else { $null };
        grammarNoticeClosure=if ($taskGrammarReceipt) { $taskGrammarReceipt.notice_closure } else { $null };
        grammarInputReceiptSha256=$taskGrammarInputReceiptHash;
        appAssemblySha256=(Get-FileHash -LiteralPath (Join-Path $taskApp 'WhisperDesk.App.dll')).Hash.ToLowerInvariant();
        packaged=$false; signed=$false; liveDesktopAcceptance=$false
    } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $taskOut 'build-report.json') -Encoding utf8
} finally {
    Pop-Location
    foreach ($taskName in $taskOldEnvironment.Keys) { [Environment]::SetEnvironmentVariable($taskName, $taskOldEnvironment[$taskName], 'Process') }
}
Write-Output $taskOut
Write-Output 'Built only. Launch the separate preview explicitly and follow README.md for desktop acceptance.'
