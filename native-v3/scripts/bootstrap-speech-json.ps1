$ErrorActionPreference = 'Stop'
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$cache = Join-Path $root '.tools/nlohmann-json-3.12.0'
$digest = 'aaf127c04cb31c406e5b04a63f1ae89369fccde6d8fa7cdda1ed4f32dfc5de63'
$commit = '55f93686c01528224f448c19128836e7df245f72'
$null = New-Item -ItemType Directory -Path $cache -Force
$header = Join-Path $cache 'json.hpp'
if (-not (Test-Path -LiteralPath $header)) {
    Invoke-WebRequest -Uri "https://raw.githubusercontent.com/nlohmann/json/$commit/single_include/nlohmann/json.hpp" -OutFile $header
}
if ((Get-FileHash -LiteralPath $header -Algorithm SHA256).Hash.ToLowerInvariant() -ne $digest) { throw 'Conflicting JSON header; refusing cache.' }
$license = Join-Path $cache 'LICENSE.MIT'
if (-not (Test-Path -LiteralPath $license)) {
    Invoke-WebRequest -Uri "https://raw.githubusercontent.com/nlohmann/json/$commit/LICENSE.MIT" -OutFile $license
}
if ((Get-FileHash -LiteralPath $license -Algorithm SHA256).Hash.ToLowerInvariant() -ne '46a65cffd1ea955132d95a8dd921640714a8d6b537d2e4e482d31145ae95b603') { throw 'Conflicting pinned JSON license; refusing cache.' }
Write-Output "Verified nlohmann/json v3.12.0 $digest in $cache"
