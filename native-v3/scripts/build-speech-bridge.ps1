param([Parameter(Mandatory)][string]$SpeechBuildDirectory, [switch]$CodecOnly)
$ErrorActionPreference='Stop'
$root=Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$stage=(Resolve-Path -LiteralPath $SpeechBuildDirectory).Path
if(-not $stage.StartsWith((Join-Path $root 'native-v3\artifacts\speech')+'\',[StringComparison]::OrdinalIgnoreCase)){throw 'Choose a reviewed local speech build stage.'}
$json=Join-Path $root '.tools/nlohmann-json-3.12.0'
if((Get-FileHash -LiteralPath (Join-Path $json 'json.hpp')).Hash.ToLowerInvariant() -ne 'aaf127c04cb31c406e5b04a63f1ae89369fccde6d8fa7cdda1ed4f32dfc5de63') {throw 'Run explicit bootstrap-speech-json.ps1.'}
if((Get-FileHash -LiteralPath (Join-Path $json 'LICENSE.MIT')).Hash.ToLowerInvariant() -ne '46a65cffd1ea955132d95a8dd921640714a8d6b537d2e4e482d31145ae95b603') {throw 'Pinned JSON license missing or conflicting.'}
$vswhere=Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
$vs=& $vswhere -latest -version '[18.0,19.0)' -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
$out=Join-Path $root ('native-v3/artifacts/speech/bridge-'+[Guid]::NewGuid().ToString('N'))
$null=New-Item -ItemType Directory -Path $out
Copy-Item -LiteralPath (Join-Path $json 'LICENSE.MIT') -Destination (Join-Path $out 'nlohmann-json-LICENSE.MIT')
Copy-Item -LiteralPath (Join-Path $root 'native-v3/third-party/nlohmann-json.md') -Destination $out
Copy-Item -LiteralPath (Join-Path $stage 'runtime-manifest.json') -Destination $out
if(Test-Path (Join-Path $stage 'upstream-share')){Copy-Item -LiteralPath (Join-Path $stage 'upstream-share') -Destination $out -Recurse}
$old=@{}; Get-ChildItem Env: | ForEach-Object {$old[$_.Name]=$_.Value}
Push-Location $out
try {
    Import-Module (Join-Path $vs 'Common7/Tools/Microsoft.VisualStudio.DevShell.dll')
    Enter-VsDevShell -VsInstallPath $vs -SkipAutomaticLocation -DevCmdArguments '-arch=x64 -host_arch=x64' | Out-Null
    $src=Join-Path $root 'native-v3/src/WhisperDesk.Speech'
    $common=@('/nologo','/std:c++20','/EHsc','/utf-8','/W4','/WX','/O2','/MT',"/I$root/.tools/nemo-cpu/include","/I$src","/I$json")
    & cl @common (Join-Path $root 'native-v3/tests/speech_wire_tests.cpp') '/Fe:speech-wire-tests.exe' /link crypt32.lib
    if($LASTEXITCODE -ne 0){throw 'Wire tests build failed.'}
    if(-not $CodecOnly) {
        & cl @common (Join-Path $root 'native-v3/tests/speech_tests.cpp') (Join-Path $src 'speech.cpp') '/Fe:speech-tests.exe' /link bcrypt.lib
        if($LASTEXITCODE -ne 0){throw 'Reviewed speech tests build failed.'}
        & cl @common (Join-Path $root 'native-v3/tests/fake_speech_host.cpp') '/Fe:fake-speech-host.exe' /link crypt32.lib
        if($LASTEXITCODE -ne 0){throw 'Fake speech peer build failed.'}
        & cl @common (Join-Path $root 'native-v3/tests/speech_host_tests.cpp') (Join-Path $src 'speech.cpp') '/Fe:speech-host-tests.exe' /link bcrypt.lib crypt32.lib
        if($LASTEXITCODE -ne 0){throw 'Speech host tests build failed.'}
        & cl @common (Join-Path $src 'host.cpp') (Join-Path $src 'speech.cpp') (Join-Path $src 'runtime.cpp') '/Fe:speech-host.exe' /link bcrypt.lib crypt32.lib "/MANIFESTINPUT:$src/speech.manifest" /MANIFEST:EMBED
        if($LASTEXITCODE -ne 0){throw 'Speech host build failed.'}
    }
} finally {
    Pop-Location
    Get-ChildItem Env: | Where-Object {-not $old.ContainsKey($_.Name)} | ForEach-Object {[Environment]::SetEnvironmentVariable($_.Name,$null,'Process')}
    foreach($key in $old.Keys){[Environment]::SetEnvironmentVariable($key,$old[$key],'Process')}
}
Write-Output $out
