param([Parameter(Mandatory)][string]$OutputRoot)

$ErrorActionPreference = 'Stop'
if (-not $IsWindows -or $PSVersionTable.PSVersion.Major -lt 7) {
    throw 'PowerShell 7 on Windows is required.'
}

$repository = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$artifactRoot = Join-Path $repository 'native-v3/artifacts'
$runsRoot = Join-Path $artifactRoot 'gate-toolchain-tests'
if (-not [IO.Path]::IsPathFullyQualified($OutputRoot)) {
    throw 'OutputRoot must be an absolute path.'
}

$runsRootFull = [IO.Path]::GetFullPath($runsRoot).TrimEnd([IO.Path]::DirectorySeparatorChar)
$outputFull = [IO.Path]::GetFullPath($OutputRoot).TrimEnd([IO.Path]::DirectorySeparatorChar)
$runDirectory = [IO.Path]::GetDirectoryName($outputFull)
$runParent = [IO.Path]::GetDirectoryName($runDirectory)
$runId = [IO.Path]::GetFileName($runDirectory)
if (-not [string]::Equals($runParent, $runsRootFull, [StringComparison]::OrdinalIgnoreCase) -or
    -not [string]::Equals([IO.Path]::GetFileName($outputFull), 'fixture', [StringComparison]::OrdinalIgnoreCase) -or
    $runId -notmatch '^[0-9a-fA-F]{32}$') {
    throw 'OutputRoot must be a new fixture directory at native-v3/artifacts/gate-toolchain-tests/<guid>/fixture.'
}
if (-not [IO.Path]::IsPathFullyQualified($outputFull)) { throw 'OutputRoot is not fully qualified.' }
if (Test-Path -LiteralPath $outputFull) { throw 'OutputRoot must not already exist.' }

foreach ($trustedDirectory in @($artifactRoot, $runsRoot, $runDirectory)) {
    if (-not (Test-Path -LiteralPath $trustedDirectory -PathType Container)) {
        throw 'The gate toolchain test parent directory is missing.'
    }
    $trustedItem = Get-Item -LiteralPath $trustedDirectory -Force
    if (($trustedItem.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw 'Gate toolchain test directories cannot be reparse points.'
    }
}

$oldEnvironment = @{}
Get-ChildItem Env: | ForEach-Object { $oldEnvironment[$_.Name] = $_.Value }
$pushedLocation = $false
$compilerLease = $null
$objectPath = Join-Path $outputFull 'gate_toolchain_fixture.obj'
try {
    [IO.Directory]::CreateDirectory($outputFull) | Out-Null
    Push-Location -LiteralPath $outputFull
    $pushedLocation = $true

    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
    if (-not (Test-Path -LiteralPath $vswhere -PathType Leaf)) { throw 'vswhere.exe is unavailable.' }
    $vs = & $vswhere -latest -version '[18.0,19.0)' -products '*' `
        -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath |
        Select-Object -First 1
    if ([string]::IsNullOrWhiteSpace($vs)) { throw 'A reviewed installed Visual Studio 18 x64 C++ toolchain is required.' }

    # VsDevCmd can otherwise start a detached telemetry sender outside the intended worker.
    $env:VSCMD_SKIP_SENDTELEMETRY = '1'
    Import-Module (Join-Path $vs 'Common7/Tools/Microsoft.VisualStudio.DevShell.dll')
    Enter-VsDevShell -VsInstallPath $vs -SkipAutomaticLocation -DevCmdArguments '-arch=x64 -host_arch=x64' | Out-Null
    . (Join-Path $PSScriptRoot 'CompilerToolchain.ps1')

    $compilerPath = (Get-Command cl.exe -CommandType Application -ErrorAction Stop).Source
    if ([string]::IsNullOrWhiteSpace($env:VCToolsInstallDir)) { throw 'The selected MSVC toolchain path is unavailable.' }
    $expectedCompiler = [IO.Path]::GetFullPath((Join-Path $env:VCToolsInstallDir 'bin/Hostx64/x64/cl.exe'))
    $selectedVsRoot = [IO.Path]::GetFullPath($vs).TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    if (-not [string]::Equals([IO.Path]::GetFullPath($compilerPath), $expectedCompiler, [StringComparison]::OrdinalIgnoreCase) -or
        -not $expectedCompiler.StartsWith($selectedVsRoot, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'The active compiler does not belong to the selected installed x64 toolchain.'
    }

    $compilerLease = Open-CompilerToolchain -CompilerPath $expectedCompiler
    $fixtureSource = Join-Path $repository 'native-v3/tests/gate_toolchain_fixture.cpp'
    if (-not (Test-Path -LiteralPath $fixtureSource -PathType Leaf)) { throw 'The native toolchain fixture source is missing.' }
    $arguments = @(
        '/nologo', '/std:c++20', '/EHsc', '/utf-8', '/W4', '/WX', '/O2', '/MT',
        '/DUNICODE', '/D_UNICODE', "/Fo:$objectPath", $fixtureSource, '/Fe:cl.exe',
        '/link', '/SUBSYSTEM:WINDOWS', '/ENTRY:wmainCRTStartup'
    )
    Invoke-OwnedCompiler -Lease $compilerLease -WorkingDirectory $outputFull `
        -ReceiptPath (Join-Path $outputFull 'compiler.json') -CompilerArguments $arguments

    $compiledFixture = Join-Path $outputFull 'cl.exe'
    $auxiliaryFixture = Join-Path $outputFull 'vctip.exe'
    if (-not (Test-Path -LiteralPath $compiledFixture -PathType Leaf)) {
        throw 'The compiler did not produce the gate toolchain fixture.'
    }
    Copy-Item -LiteralPath $compiledFixture -Destination $auxiliaryFixture -ErrorAction Stop
    Write-Output $outputFull
} finally {
    if ($null -ne $compilerLease) { $compilerLease.Dispose() }
    if (Test-Path -LiteralPath $objectPath -PathType Leaf) { [IO.File]::Delete($objectPath) }
    if ($pushedLocation) { Pop-Location }
    Get-ChildItem Env: | Where-Object { -not $oldEnvironment.ContainsKey($_.Name) } |
        ForEach-Object { [Environment]::SetEnvironmentVariable($_.Name, $null, 'Process') }
    foreach ($name in $oldEnvironment.Keys) {
        [Environment]::SetEnvironmentVariable($name, $oldEnvironment[$name], 'Process')
    }
}
