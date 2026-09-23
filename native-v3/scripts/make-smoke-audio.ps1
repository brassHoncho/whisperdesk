# Run in Windows PowerShell 5.1, which provides System.Speech.
# Synthetic local fixture for plumbing verification; not an accuracy benchmark.
param([string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
if (-not $OutputDirectory) {
    $root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
    $OutputDirectory = Join-Path $root 'native-v3\artifacts\smoke'
}
New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
Add-Type -AssemblyName System.Speech
$speaker = New-Object System.Speech.Synthesis.SpeechSynthesizer
$taskTemporary = Join-Path $OutputDirectory ([Guid]::NewGuid().ToString('N') + '.partial.wav')
try {
    $format = New-Object System.Speech.AudioFormat.SpeechAudioFormatInfo(16000, [System.Speech.AudioFormat.AudioBitsPerSample]::Sixteen, [System.Speech.AudioFormat.AudioChannel]::Mono)
    $path = Join-Path $OutputDirectory 'synthetic-dictation.wav'
    if (Test-Path -LiteralPath $path) { throw "Fixture already exists: $path" }
    $speaker.SetOutputToWaveFile($taskTemporary, $format)
    $speaker.Speak('This is a local dictation test. My voice stays on this computer.')
    $speaker.SetOutputToNull()
    [System.IO.File]::Move($taskTemporary, $path)
    Write-Output $path
} finally {
    $speaker.Dispose()
    if (Test-Path -LiteralPath $taskTemporary) { Remove-Item -LiteralPath $taskTemporary }
}
