param([Parameter(Mandatory)][string]$RuntimeDirectory)
$ErrorActionPreference = 'Stop'
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$runtime = (Resolve-Path -LiteralPath $RuntimeDirectory).Path
$toolsRoot = (Resolve-Path -LiteralPath (Join-Path $root '.tools')).Path
if (-not $runtime.StartsWith($toolsRoot + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Select an installed runtime inside this checkout .tools directory.' }
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$vs = & $vswhere -latest -version '[18.0,19.0)' -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $vs) { throw 'Installed VS18 C++ toolchain required; no installation will be performed.' }
$out = Join-Path $root ('native-v3\artifacts\speech\build-' + [Guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $out
$stage = Join-Path $out 'runtime'
$null = New-Item -ItemType Directory -Path $stage
$names = @('nemo_speech_asr_c.dll','nemo_speech_asr.dll','ggml.dll','ggml-base.dll','ggml-cpu.dll','msvcp140.dll','vcruntime140.dll','vcruntime140_1.dll','vcomp140.dll')
if (Test-Path -LiteralPath (Join-Path $runtime 'bin\ggml-cuda.dll')) { $names += @('ggml-cuda.dll','cublas64_13.dll') }
if (Test-Path -LiteralPath (Join-Path $runtime 'bin\ggml-vulkan.dll')) { $names += 'ggml-vulkan.dll' }
$manifest = foreach ($name in $names) {
    $source = Join-Path $runtime ('bin\' + $name)
    if (-not (Test-Path -LiteralPath $source -PathType Leaf)) { throw "Selected runtime missing required file: $name" }
    Copy-Item -LiteralPath $source -Destination (Join-Path $stage $name)
    [ordered]@{ name=$name; source=$source; sha256=(Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash.ToLowerInvariant() }
}
$notice = Join-Path $runtime 'share'
if (Test-Path -LiteralPath $notice) { Copy-Item -LiteralPath $notice -Destination (Join-Path $out 'upstream-share') -Recurse }
$manifest | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $out 'runtime-manifest.json') -Encoding utf8
$old = @{}
Get-ChildItem Env: | ForEach-Object { $old[$_.Name] = $_.Value }
Push-Location $out
try {
    Import-Module (Join-Path $vs 'Common7\Tools\Microsoft.VisualStudio.DevShell.dll')
    Enter-VsDevShell -VsInstallPath $vs -SkipAutomaticLocation -DevCmdArguments '-arch=x64 -host_arch=x64' | Out-Null
    $src = Join-Path $root 'native-v3\src\WhisperDesk.Speech'
    $common = @('/nologo','/std:c++20','/EHsc','/utf-8','/W4','/WX','/O2','/MT',"/I$runtime\include","/I$src")
    & cl @common (Join-Path $root 'native-v3\tests\speech_tests.cpp') (Join-Path $src 'speech.cpp') '/Fe:speech-tests.exe' /link bcrypt.lib
    if ($LASTEXITCODE -ne 0) { throw 'Speech unit build failed.' }
    & cl @common (Join-Path $src 'smoke.cpp') (Join-Path $src 'speech.cpp') (Join-Path $src 'runtime.cpp') '/Fe:speech-smoke.exe' /link bcrypt.lib psapi.lib "/MANIFESTINPUT:$src\speech.manifest" /MANIFEST:EMBED
    if ($LASTEXITCODE -ne 0) { throw 'Speech smoke build failed.' }
} finally {
    Pop-Location
    Get-ChildItem Env: | Where-Object { -not $old.ContainsKey($_.Name) } | ForEach-Object { [Environment]::SetEnvironmentVariable($_.Name,$null,'Process') }
    foreach ($key in $old.Keys) { [Environment]::SetEnvironmentVariable($key,$old[$key],'Process') }
}
Write-Output $out
