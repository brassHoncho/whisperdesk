param([switch]$RunTests)
$ErrorActionPreference = 'Stop'
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
$vs = & $vswhere -latest -version '[18.0,19.0)' -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $vs) { throw 'Visual Studio 18 x64 C++ build tools are required.' }
$out = Join-Path $root ('native-v3/artifacts/insertion-preview/build-' + [Guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $out
$old = @{}
Get-ChildItem Env: | ForEach-Object { $old[$_.Name] = $_.Value }
Push-Location $out
try {
    Import-Module (Join-Path $vs 'Common7/Tools/Microsoft.VisualStudio.DevShell.dll')
    Enter-VsDevShell -VsInstallPath $vs -SkipAutomaticLocation -DevCmdArguments '-arch=x64 -host_arch=x64' | Out-Null
    $src = Join-Path $root 'native-v3/src/WhisperDesk.Insertion'
    $tests = Join-Path $root 'native-v3/tests'
    $common = @('/nologo','/std:c++20','/EHsc','/utf-8','/W4','/WX','/O2','/MT','/DUNICODE','/D_UNICODE',"/I$src")
    $libraries = @('user32.lib','advapi32.lib','ole32.lib','oleaut32.lib','uiautomationcore.lib','imm32.lib','bcrypt.lib','uuid.lib')
    & cl @common '/DWHISPERDESK_INSERTION_ENGINEERING_PREVIEW' (Join-Path $src 'host.cpp') (Join-Path $src 'classic_edit.cpp') (Join-Path $src 'insertion_context.cpp') '/Fe:insertion-preview-host.exe' /link @libraries "/MANIFESTINPUT:$src/insertion.manifest" /MANIFEST:EMBED
    if ($LASTEXITCODE -ne 0) { throw 'Preview host compilation failed.' }
    & cl @common (Join-Path $src 'preview_target.cpp') '/Fe:insertion-preview-target.exe' /link user32.lib gdi32.lib "/MANIFESTINPUT:$src/insertion.manifest" /MANIFEST:EMBED
    if ($LASTEXITCODE -ne 0) { throw 'Controlled target compilation failed.' }
    & cl @common (Join-Path $tests 'insertion_preview_binding_tests.cpp') '/Fe:insertion-preview-binding-tests.exe'
    if ($LASTEXITCODE -ne 0) { throw 'Preview binding tests compilation failed.' }
    if ($RunTests) {
        & (Join-Path $out 'insertion-preview-binding-tests.exe')
        if ($LASTEXITCODE -ne 0) { throw 'Pure preview binding tests failed.' }
    }
    $compiler = Get-Item -LiteralPath (Get-Command cl.exe).Source
    $files = @(
        @{ role='host'; name='insertion-preview-host.exe' },
        @{ role='target'; name='insertion-preview-target.exe' }
    ) | ForEach-Object {
        $item = Get-Item -LiteralPath (Join-Path $out $_.name)
        [ordered]@{ role=$_.role; name=$_.name; bytes=$item.Length; sha256=(Get-FileHash -LiteralPath $item.FullName -Algorithm SHA256).Hash.ToLowerInvariant() }
    }
    $sources = @(Get-ChildItem -LiteralPath $src -File | Where-Object { $_.Extension -in '.cpp','.hpp','.manifest' } | Sort-Object Name | ForEach-Object {
        [ordered]@{ name=$_.Name; sha256=(Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant() }
    })
    [ordered]@{
        schemaVersion=1; profile='insertion-engineering-preview'; architecture='x64';
        files=@($files);
        compiler=[ordered]@{version=$compiler.VersionInfo.FileVersion; sha256=(Get-FileHash -LiteralPath $compiler.FullName -Algorithm SHA256).Hash.ToLowerInvariant()};
        flags=@($common | Where-Object { $_ -notlike '/I*' }) + @('/DWHISPERDESK_INSERTION_ENGINEERING_PREVIEW (host only)');
        sources=$sources
    } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $out 'preview-inputs.json') -Encoding utf8
} finally {
    Pop-Location
    Get-ChildItem Env: | Where-Object { -not $old.ContainsKey($_.Name) } | ForEach-Object { [Environment]::SetEnvironmentVariable($_.Name, $null, 'Process') }
    foreach ($key in $old.Keys) { [Environment]::SetEnvironmentVariable($key, $old[$key], 'Process') }
}
Write-Output $out
Write-Output 'Engineering preview artifacts only; no desktop target or real insertion was launched.'
