param([switch]$TestsOnly)
$ErrorActionPreference = 'Stop'
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
$vs = & $vswhere -latest -version '[18.0,19.0)' -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $vs) { throw 'A reviewed installed Visual Studio 18 x64 C++ toolchain is required.' }
$out = Join-Path $root ('native-v3/artifacts/insertion/build-' + [Guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $out
$old = @{}
Get-ChildItem Env: | ForEach-Object { $old[$_.Name] = $_.Value }
Push-Location $out
$compilerLease = $null
try {
    # VsDevCmd otherwise starts a detached PowerShell telemetry sender. Keep the
    # owned build job finite; the prior process environment is restored below.
    $env:VSCMD_SKIP_SENDTELEMETRY = '1'
    Import-Module (Join-Path $vs 'Common7/Tools/Microsoft.VisualStudio.DevShell.dll')
    Enter-VsDevShell -VsInstallPath $vs -SkipAutomaticLocation -DevCmdArguments '-arch=x64 -host_arch=x64' | Out-Null
    . (Join-Path $PSScriptRoot 'CompilerToolchain.ps1')
    $compilerPath = (Get-Command cl.exe -CommandType Application -ErrorAction Stop).Source
    $expectedCompiler = [IO.Path]::GetFullPath((Join-Path $env:VCToolsInstallDir 'bin/Hostx64/x64/cl.exe'))
    $selectedVsRoot = [IO.Path]::GetFullPath($vs).TrimEnd('\') + '\'
    if (-not [string]::Equals([IO.Path]::GetFullPath($compilerPath), $expectedCompiler, [StringComparison]::OrdinalIgnoreCase) -or
        -not $expectedCompiler.StartsWith($selectedVsRoot, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'The active compiler does not belong to the selected installed x64 toolchain.'
    }
    $compilerLease = Open-CompilerToolchain -CompilerPath $expectedCompiler
    $src = Join-Path $root 'native-v3/src/WhisperDesk.Insertion'
    $tests = Join-Path $root 'native-v3/tests'
    $json = Join-Path $root '.tools/nlohmann-json-3.12.0'
    $jsonHeader = Join-Path $json 'json.hpp'
    $jsonLicense = Join-Path $json 'LICENSE.MIT'
    $fixture = Join-Path $tests 'fixtures/insertion-wire-v2.json'
    if (!(Test-Path -LiteralPath $jsonHeader) -or (Get-FileHash -LiteralPath $jsonHeader).Hash -ne 'AAF127C04CB31C406E5B04A63F1AE89369FCCDE6D8FA7CDDA1ED4F32DFC5DE63') { throw 'Pinned native JSON header is absent or mismatched.' }
    if (!(Test-Path -LiteralPath $jsonLicense) -or (Get-FileHash -LiteralPath $jsonLicense).Hash -ne '46A65CFFD1EA955132D95A8DD921640714A8D6B537D2E4E482D31145AE95B603') { throw 'Pinned native JSON notice is absent or mismatched.' }
    if (!(Test-Path -LiteralPath $fixture)) { throw 'Shared v2 wire fixture is absent.' }
    Copy-Item -LiteralPath $jsonLicense -Destination (Join-Path $out 'nlohmann-json-LICENSE.MIT')
    $common = @('/nologo','/std:c++20','/EHsc','/utf-8','/W4','/WX','/O2','/MT','/DUNICODE','/D_UNICODE',"/I$src","/I$json")
    $libraries = @('user32.lib','advapi32.lib','ole32.lib','oleaut32.lib','uiautomationcore.lib','imm32.lib','bcrypt.lib','uuid.lib')

    Invoke-OwnedCompiler -Lease $compilerLease -WorkingDirectory $out -ReceiptPath (Join-Path $out 'compiler-wire.json') -CompilerArguments ($common + @((Join-Path $tests 'insertion_wire_tests.cpp'), (Join-Path $src 'insertion_context.cpp'), '/Fe:insertion-wire-tests.exe', '/link', 'bcrypt.lib'))
    Invoke-OwnedCompiler -Lease $compilerLease -WorkingDirectory $out -ReceiptPath (Join-Path $out 'compiler-session.json') -CompilerArguments ($common + @((Join-Path $tests 'insertion_session_tests.cpp'), (Join-Path $src 'classic_edit.cpp'), (Join-Path $src 'insertion_context.cpp'), '/Fe:insertion-session-tests.exe', '/link') + $libraries)
    Invoke-OwnedCompiler -Lease $compilerLease -WorkingDirectory $out -ReceiptPath (Join-Path $out 'compiler-synthetic.json') -CompilerArguments ($common + @('/DWHISPERDESK_INSERTION_SYNTHETIC_TESTS', (Join-Path $tests 'insertion_session_tests.cpp'), (Join-Path $src 'classic_edit.cpp'), (Join-Path $src 'insertion_context.cpp'), '/Fe:insertion-session-synthetic-tests.exe', '/link') + $libraries)
    Invoke-OwnedCompiler -Lease $compilerLease -WorkingDirectory $out -ReceiptPath (Join-Path $out 'compiler-fake-peer.json') -CompilerArguments ($common + @((Join-Path $tests 'fake_insertion_host.cpp'), (Join-Path $src 'insertion_context.cpp'), '/Fe:fake-insertion-host.exe', '/link', 'bcrypt.lib'))
    if (-not $TestsOnly) {
        Invoke-OwnedCompiler -Lease $compilerLease -WorkingDirectory $out -ReceiptPath (Join-Path $out 'compiler-host.json') -CompilerArguments ($common + @((Join-Path $src 'host.cpp'), (Join-Path $src 'classic_edit.cpp'), (Join-Path $src 'insertion_context.cpp'), '/Fe:insertion-host.exe', '/link') + $libraries + @("/MANIFESTINPUT:$src/insertion.manifest", '/MANIFEST:EMBED'))
    }
} finally {
    if ($null -ne $compilerLease) { $compilerLease.Dispose() }
    Pop-Location
    Get-ChildItem Env: | Where-Object { -not $old.ContainsKey($_.Name) } | ForEach-Object { [Environment]::SetEnvironmentVariable($_.Name, $null, 'Process') }
    foreach ($key in $old.Keys) { [Environment]::SetEnvironmentVariable($key, $old[$key], 'Process') }
}
Write-Output $out
Write-Output "compiledSourceHash.insertion_context_cpp=$((Get-FileHash -LiteralPath (Join-Path $src 'insertion_context.cpp')).Hash)"
Write-Output "compiledSourceHash.classic_edit_cpp=$((Get-FileHash -LiteralPath (Join-Path $src 'classic_edit.cpp')).Hash)"
Write-Output "compiledSourceHash.host_cpp=$((Get-FileHash -LiteralPath (Join-Path $src 'host.cpp')).Hash)"
Write-Output "compiledFixtureHash.insertion_wire_v2=$((Get-FileHash -LiteralPath $fixture).Hash)"
