param([Parameter(Mandatory)][string]$BuildDirectory, [ValidateRange(-1,32)][int]$Device=-1, [ValidateRange(10,1800)][int]$TimeoutSeconds=300, [switch]$UnicodeModelPath)
$ErrorActionPreference = 'Stop'
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$build = (Resolve-Path -LiteralPath $BuildDirectory).Path
$speechRoot = (Resolve-Path -LiteralPath (Join-Path $root 'native-v3\artifacts\speech')).Path
if (-not $build.StartsWith($speechRoot + '\',[StringComparison]::OrdinalIgnoreCase)) { throw 'Build must be inside the checkout speech artifacts.' }
$run = Join-Path $speechRoot ('run-' + [Guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $run
$empty = Join-Path $run 'empty-working-directory'
$null = New-Item -ItemType Directory -Path $empty
$model = Join-Path $root '.tools\models\nemotron-speech-streaming-en-0.6b.q8_0.gguf'
if ($UnicodeModelPath) {
    # A hard link to the approved downloaded model; no user data and no copy.
    $unicode = Join-Path $run '模型-é.gguf'
    $null = New-Item -ItemType HardLink -Path $unicode -Target $model
    $model = $unicode
}
function Invoke-Owned([string]$Executable, [string[]]$Arguments, [string]$Label, [int]$ExpectedExit=0) {
    $info = [Diagnostics.ProcessStartInfo]::new()
    $info.FileName=$Executable; $info.WorkingDirectory=$empty; $info.UseShellExecute=$false
    $info.CreateNoWindow=$true; $info.RedirectStandardOutput=$true; $info.RedirectStandardError=$true
    $info.Environment['PATH'] = Join-Path $env:SystemRoot 'System32'
    foreach($argument in $Arguments) { $info.ArgumentList.Add($argument) }
    $process=[Diagnostics.Process]::new(); $process.StartInfo=$info
    $started=$false
    try {
        if(-not $process.Start()) { throw 'Owned speech process did not start.' }
        $started=$true
        $stdout=$process.StandardOutput.ReadToEndAsync(); $stderr=$process.StandardError.ReadToEndAsync()
        if(-not $process.WaitForExit($TimeoutSeconds*1000)) { $process.Kill($true); $process.WaitForExit(); throw "Owned speech $Label timed out." }
        $stdoutText=$stdout.GetAwaiter().GetResult(); $stderrText=$stderr.GetAwaiter().GetResult()
        $stdoutText | Set-Content -LiteralPath (Join-Path $run "$Label.stdout.txt") -Encoding utf8 -NoNewline
        $stderrText | Set-Content -LiteralPath (Join-Path $run "$Label.stderr.txt") -Encoding utf8 -NoNewline
        if($Label.StartsWith('smoke') -and ($stdoutText.Length -or $stderrText.Length)) { throw 'SDK output containment failed.' }
        if($process.ExitCode -ne $ExpectedExit) { throw "Owned speech $Label failed with exit $($process.ExitCode). Artifacts: $run" }
    } finally {
        if($started -and -not $process.HasExited) { $process.Kill($true); $process.WaitForExit() }
        $process.Dispose()
    }
}
Invoke-Owned (Join-Path $build 'speech-tests.exe') @() 'unit'
$report=Join-Path $run 'synthetic-results.jsonl'
$argsList=@((Join-Path $build 'runtime'), $model, 'd9a01898d2a611c8764e23a1c2f45e70bbd5a425dc4de93692ac951dd603812d', '699872960', "$Device", (Join-Path $root 'native-v3\artifacts\smoke\synthetic-dictation.wav'), $report)
foreach($kind in @('hash','size')) {
    $negative=[string[]]$argsList.Clone()
    if($kind -eq 'hash') { $negative[2]='0'*64 } else { $negative[3]='699872961' }
    $negative[6]=Join-Path $run "rejected-$kind.jsonl"
    Invoke-Owned (Join-Path $build 'speech-smoke.exe') $negative "smoke-rejected-$kind" 1
    $rejected=@(Get-Content -LiteralPath $negative[6] | ForEach-Object { $_ | ConvertFrom-Json })
    if($rejected.Count -ne 1 -or $rejected[0].event -ne 'error' -or $rejected[0].code -ne "model $kind mismatch") { throw 'Model rejection acceptance failed.' }
}
Invoke-Owned (Join-Path $build 'speech-smoke.exe') $argsList 'smoke'
$events = @(Get-Content -LiteralPath $report | ForEach-Object { $_ | ConvertFrom-Json })
if(@($events | Where-Object event -eq 'ready').Count -ne 1 -or @($events | Where-Object event -eq 'complete').Count -ne 1) { throw 'Missing warm-load/completion proof.' }
$expected='this is a local dictation test my voice stays on this computer'
foreach($id in @('synthetic-1','synthetic-2')) {
    $partials=@($events | Where-Object { $_.session -eq $id -and $_.event -eq 'partial' -and $_.before_finish -and $_.text.Length -gt 0 })
    $finals=@($events | Where-Object { $_.session -eq $id -and $_.event -eq 'final' })
    if($partials.Count -eq 0 -or $finals.Count -ne 1) { throw 'Missing genuine partial or single final.' }
    $normalized=($finals[0].text.ToLowerInvariant() -replace '[^a-z0-9 ]','' -replace '\s+',' ').Trim()
    if($normalized -ne $expected) { throw 'Synthetic final phrase mismatch.' }
    Write-Output "$id first partial: $($partials[0].feed_samples) samples, $($partials[0].elapsed_ms) ms; final: $($finals[0].elapsed_ms) ms"
}
Write-Output "PASS synthetic warm streaming. Artifacts: $run"
