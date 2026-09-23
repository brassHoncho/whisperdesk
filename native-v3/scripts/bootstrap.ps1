param([switch]$DownloadEnglishModel)
$ErrorActionPreference = 'Stop'
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$toolRoot = Join-Path $root '.tools'
New-Item -ItemType Directory -Force -Path $toolRoot | Out-Null

function Get-VerifiedFile([string]$Url, [string]$Path, [string]$Hash, [string]$Algorithm = 'SHA256') {
    if (Test-Path -LiteralPath $Path) {
        if ((Get-FileHash -LiteralPath $Path -Algorithm $Algorithm).Hash -eq $Hash) { return }
        throw "Existing file does not match expected $Algorithm hash: $Path"
    }
    $partial = "$Path.download"
    Invoke-WebRequest -Uri $Url -OutFile $partial
    if ((Get-FileHash -LiteralPath $partial -Algorithm $Algorithm).Hash -ne $Hash) {
        throw "Downloaded file failed $Algorithm verification: $partial"
    }
    Move-Item -LiteralPath $partial -Destination $Path
}

$sdkArchive = Join-Path $toolRoot 'dotnet-sdk.zip'
Get-VerifiedFile 'https://builds.dotnet.microsoft.com/dotnet/Sdk/10.0.401/dotnet-sdk-10.0.401-win-x64.zip' $sdkArchive '24b670ad3d923bfcf47df6c3b034152398b42f6dbc388e10d783aee1cfb5e5817d399fc0ae2a12cfa822a55e61d34830ccb15c50ef6efee437ab874bb7c79430' 'SHA512'
$sdkRoot = Join-Path $toolRoot 'dotnet'
if (-not (Test-Path -LiteralPath (Join-Path $sdkRoot 'dotnet.exe'))) {
    Expand-Archive -LiteralPath $sdkArchive -DestinationPath $sdkRoot
}
$taskPreviousEnvironment = @{}
foreach ($taskName in @('DOTNET_CLI_HOME', 'DOTNET_CLI_TELEMETRY_OPTOUT', 'DOTNET_GENERATE_ASPNET_CERTIFICATE')) {
    $taskPreviousEnvironment[$taskName] = [Environment]::GetEnvironmentVariable($taskName, 'Process')
}
$env:DOTNET_CLI_HOME = Join-Path $toolRoot 'dotnet-home'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
try { $sdkVersion = & (Join-Path $sdkRoot 'dotnet.exe') --version }
finally {
    foreach ($taskName in $taskPreviousEnvironment.Keys) {
        [Environment]::SetEnvironmentVariable($taskName, $taskPreviousEnvironment[$taskName], 'Process')
    }
}
if ($LASTEXITCODE -ne 0 -or $sdkVersion.Trim() -ne '10.0.401') { throw 'Unexpected local SDK version' }

$nemoArchive = Join-Path $toolRoot 'nemo-cpu.zip'
Get-VerifiedFile 'https://github.com/NVIDIA/NeMo-Speech.cpp/releases/download/v0.1.0/nemo-speech-0.1.0-windows-x86_64-cpu.zip' $nemoArchive '5e4ea81046012edcd77fd8848de8eefb5a4ba38cc26f52eb544ab184695a75d6'
$nemoRoot = Join-Path $toolRoot 'nemo-cpu'
if (-not (Test-Path -LiteralPath (Join-Path $nemoRoot 'bin\nemo-speech.exe'))) {
    Expand-Archive -LiteralPath $nemoArchive -DestinationPath $nemoRoot
}

if ($DownloadEnglishModel) {
    $modelRoot = Join-Path $toolRoot 'models'
    New-Item -ItemType Directory -Force -Path $modelRoot | Out-Null
    $modelName = 'nemotron-speech-streaming-en-0.6b.q8_0.gguf'
    Get-VerifiedFile "https://huggingface.co/nvidia/nemotron-speech-streaming-en-0.6b/resolve/ebe59e5a817142986528bbbee5dba8db7b38ed50/$modelName" (Join-Path $modelRoot $modelName) 'd9a01898d2a611c8764e23a1c2f45e70bbd5a425dc4de93692ac951dd603812d'
}
Write-Host "Build SDK and local CPU runtime ready in $toolRoot"
