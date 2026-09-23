param([Parameter(Mandatory)][string]$BridgeDirectory,[Parameter(Mandatory)][string]$RuntimeDirectory,[switch]$RealCpu)
$ErrorActionPreference='Stop'
$root=Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$bridge=(Resolve-Path -LiteralPath $BridgeDirectory).Path
$runtime=(Resolve-Path -LiteralPath $RuntimeDirectory).Path
$run=Join-Path $root ('native-v3/artifacts/speech/bridge-run-'+[Guid]::NewGuid().ToString('N'))
$null=New-Item -ItemType Directory -Path $run
$dotnet=Join-Path $root '.tools/dotnet/dotnet.exe'
$harness=Join-Path $root 'native-v3/tests/WhisperDesk.BridgeSmoke/bin/Debug/net10.0/WhisperDesk.BridgeSmoke.dll'
$modes=if($RealCpu){@('real')}else{@('duplicate-final','slow','connect','greeting','load','decode','crash','stale','correlation','offset','dispose','restart')}
foreach($mode in $modes){
    $fixture=Join-Path $run $mode;$null=New-Item -ItemType Directory -Path $fixture
    $mode | Set-Content -LiteralPath (Join-Path $fixture 'mode') -NoNewline
    $hostPath=Join-Path $bridge $(if($RealCpu){'speech-host.exe'}else{'fake-speech-host.exe'})
    $runtimePath=if($RealCpu){$runtime}else{$fixture}
    $info=[Diagnostics.ProcessStartInfo]::new();$info.FileName=$dotnet;$info.WorkingDirectory=$fixture;$info.UseShellExecute=$false;$info.CreateNoWindow=$true;$info.RedirectStandardOutput=$true;$info.RedirectStandardError=$true
    foreach($argument in @($harness,$hostPath,$runtimePath,(Join-Path $root '.tools/models/nemotron-speech-streaming-en-0.6b.q8_0.gguf'),(Join-Path $root 'native-v3/artifacts/smoke/synthetic-dictation.wav'),(Join-Path $fixture 'results.jsonl'),$mode)){$info.ArgumentList.Add($argument)}
    $process=[Diagnostics.Process]::new();$process.StartInfo=$info;$started=$false
    try{
        if(-not $process.Start()){throw 'Bridge harness failed to start.'};$started=$true
        $stdout=$process.StandardOutput.ReadToEndAsync();$stderr=$process.StandardError.ReadToEndAsync()
        $limit=if($RealCpu){300000}else{20000}
        if(-not $process.WaitForExit($limit)){throw 'Bridge harness exceeded its deadline.'}
        $out=$stdout.GetAwaiter().GetResult();$err=$stderr.GetAwaiter().GetResult()
        [IO.File]::WriteAllText((Join-Path $fixture 'stdout.txt'),$out);[IO.File]::WriteAllText((Join-Path $fixture 'stderr.txt'),$err)
        Write-Output $out.TrimEnd()
        if($process.ExitCode -ne 0 -or $err.Length){throw "Bridge $mode failed: $err Artifacts: $run"}
    }finally{
        if($started -and -not $process.HasExited){$process.Kill($true);$process.WaitForExit(5000)|Out-Null};$process.Dispose()
    }
}
Write-Output "PASS bridge acceptance. Artifacts: $run"
