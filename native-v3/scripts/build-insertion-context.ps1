$ErrorActionPreference = 'Stop'
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
$dependency = Join-Path $root '.tools/nlohmann-json-3.12.0'
$header = Join-Path $dependency 'json.hpp'
$license = Join-Path $dependency 'LICENSE.MIT'
if (!(Test-Path -LiteralPath $header -PathType Leaf) -or
    (Get-FileHash -Algorithm SHA256 -LiteralPath $header).Hash -ne 'AAF127C04CB31C406E5B04A63F1AE89369FCCDE6D8FA7CDDA1ED4F32DFC5DE63') {
    throw 'Pinned nlohmann json.hpp is missing or mismatched.'
}
if (!(Test-Path -LiteralPath $license -PathType Leaf) -or
    (Get-FileHash -Algorithm SHA256 -LiteralPath $license).Hash -ne '46A65CFFD1EA955132D95A8DD921640714A8D6B537D2E4E482D31145AE95B603') {
    throw 'Pinned nlohmann license is missing or mismatched.'
}
$vs = & $vswhere -latest -version '[18.0,19.0)' -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $vs) { throw 'A reviewed installed Visual Studio 18 x64 C++ toolchain is required.' }
$outParent = Join-Path $root 'native-v3/artifacts/insertion-context'
[void](New-Item -ItemType Directory -Force -Path $outParent)
$out = Join-Path $outParent ('build-' + [Guid]::NewGuid().ToString('N'))
[void](New-Item -ItemType Directory -Path $out)
$compiledInputs = @(
    (Join-Path $root 'native-v3/src/WhisperDesk.Insertion/insertion_context.hpp'),
    (Join-Path $root 'native-v3/src/WhisperDesk.Insertion/insertion_context.cpp'),
    (Join-Path $root 'native-v3/tests/insertion_context_tests.cpp'),
    (Join-Path $root 'native-v3/tests/fixtures/insertion-context-v1.json')
)
foreach ($inputPath in $compiledInputs) {
    $inputHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $inputPath).Hash
    Write-Output "compileInputHash=$inputHash path=$inputPath"
}
$old = @{}
Get-ChildItem Env: | ForEach-Object { $old[$_.Name] = $_.Value }
Push-Location $out
try {
    Import-Module (Join-Path $vs 'Common7/Tools/Microsoft.VisualStudio.DevShell.dll')
    Enter-VsDevShell -VsInstallPath $vs -SkipAutomaticLocation -DevCmdArguments '-arch=x64 -host_arch=x64' | Out-Null
    $src = Join-Path $root 'native-v3/src/WhisperDesk.Insertion'
    $tests = Join-Path $root 'native-v3/tests'
    $common = @('/nologo','/std:c++20','/EHsc','/utf-8','/W4','/WX','/O2','/MT',"/I$src","/I$dependency")
    & cl @common (Join-Path $tests 'insertion_context_tests.cpp') (Join-Path $src 'insertion_context.cpp') '/Fe:insertion-context-tests.exe'
    if ($LASTEXITCODE -ne 0) { throw 'Insertion context fixture tests build failed.' }
    Copy-Item -LiteralPath $license -Destination (Join-Path $out 'nlohmann-json-LICENSE.MIT')
} finally {
    Pop-Location
    Get-ChildItem Env: | Where-Object { -not $old.ContainsKey($_.Name) } | ForEach-Object { [Environment]::SetEnvironmentVariable($_.Name, $null, 'Process') }
    foreach ($key in $old.Keys) { [Environment]::SetEnvironmentVariable($key, $old[$key], 'Process') }
}
Write-Output $out
