param([ValidateSet('Debug','Release')][string]$Configuration = 'Debug', [switch]$Test)
$ErrorActionPreference = 'Stop'
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$dotnet = Join-Path $root '.tools\dotnet\dotnet.exe'
if (-not (Test-Path -LiteralPath $dotnet)) { throw 'Run native-v3/scripts/bootstrap.ps1 first.' }
$taskPreviousEnvironment = @{}
foreach ($taskName in @('DOTNET_CLI_HOME', 'DOTNET_CLI_TELEMETRY_OPTOUT', 'DOTNET_GENERATE_ASPNET_CERTIFICATE')) {
    $taskPreviousEnvironment[$taskName] = [Environment]::GetEnvironmentVariable($taskName, 'Process')
}
$env:DOTNET_CLI_HOME = Join-Path $root '.tools\dotnet-home'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
Push-Location $root
try {
    & $dotnet build native-v3/src/WhisperDesk.App/WhisperDesk.App.csproj -p:Platform=x64 -c $Configuration -v:minimal
    if ($LASTEXITCODE -ne 0) { throw 'Native app build failed' }
    if ($Test) {
        & $dotnet test native-v3/tests/WhisperDesk.Core.Tests/WhisperDesk.Core.Tests.csproj -v:minimal
        if ($LASTEXITCODE -ne 0) { throw 'Native core tests failed' }
        py -3.11 -m unittest discover -s native-v3/tests -p test_benchmark.py -v
        if ($LASTEXITCODE -ne 0) { throw 'Benchmark tests failed' }
        py -3.11 -m unittest discover -s native-v3/tests -p test_package_audit.py -v
        if ($LASTEXITCODE -ne 0) { throw 'Package audit tests failed' }
        $taskMelPython = Join-Path $root '.tools\wakeword-env\Scripts\python.exe'
        if (Test-Path -LiteralPath $taskMelPython) {
            & $taskMelPython -m unittest discover -s native-v3/tests -p test_melspectrogram.py -v
        } else {
            py -3.11 -m unittest discover -s native-v3/tests -p test_melspectrogram.py -v
        }
        if ($LASTEXITCODE -ne 0) { throw 'Mel exporter tests failed' }
    }
} finally {
    Pop-Location
    foreach ($taskName in $taskPreviousEnvironment.Keys) {
        [Environment]::SetEnvironmentVariable($taskName, $taskPreviousEnvironment[$taskName], 'Process')
    }
}
