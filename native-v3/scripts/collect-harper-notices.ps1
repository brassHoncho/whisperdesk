param(
    [ValidateSet('Collect','Tests')][string]$Mode = 'Collect',
    [Parameter(Mandatory)][string]$PythonExecutable,
    [string]$Source,
    [string]$Metadata,
    [string]$Tree,
    [string]$CargoHome
)
$ErrorActionPreference = 'Stop'
if (-not $IsWindows -or $PSVersionTable.PSVersion.Major -lt 7) { throw 'PowerShell 7 on Windows is required.' }
if (-not [IO.Path]::IsPathFullyQualified($PythonExecutable) -or -not (Test-Path -LiteralPath $PythonExecutable -PathType Leaf)) { throw 'Provide an existing absolute Python executable path.' }
$repository = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$gateRoot = Join-Path $repository 'native-v3/artifacts/build-gates'
[IO.Directory]::CreateDirectory($gateRoot) | Out-Null
$lock = [IO.File]::Open((Join-Path $gateRoot 'runner.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
try {
    $blocker = Join-Path $gateRoot 'cleanup-unconfirmed.json'
    if (Test-Path -LiteralPath $blocker) { throw 'A previous process has unconfirmed cleanup.' }
    Add-Type -Path (Join-Path $PSScriptRoot 'BoundedGateProcess.cs')
    $run = Join-Path $repository ('native-v3/artifacts/grammar-notices/run-' + [guid]::NewGuid().ToString('N'))
    [IO.Directory]::CreateDirectory($run) | Out-Null
    $output = Join-Path $run 'bundle'
    if ($Mode -eq 'Tests') {
        $arguments = @('-m','unittest','discover','-s','native-v3/tests','-p','test_collect_harper_notices.py','-v')
    } else {
        foreach ($path in @($Source,$Metadata,$Tree,$CargoHome)) {
            if ([string]::IsNullOrWhiteSpace($path) -or -not [IO.Path]::IsPathFullyQualified($path)) { throw 'Provide absolute source, metadata, tree and Cargo home paths.' }
        }
        $arguments = @('native-v3/tools/collect_harper_notices.py','--source',$Source,'--metadata',$Metadata,'--tree',$Tree,'--cargo-home',$CargoHome,'--output',$output)
    }
    [ordered]@{Mode=$Mode;Python=$PythonExecutable;Arguments=$arguments} | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $run 'command.json')
    Write-Output "HARPER_NOTICE_RUN=$run"
    $result = [BoundedGateProcess]::Run($PythonExecutable, $arguments, $repository, 180, 512MB, 131072)
    [IO.File]::WriteAllText((Join-Path $run 'stdout.log'), $result.Stdout)
    [IO.File]::WriteAllText((Join-Path $run 'stderr.log'), $result.Stderr)
    $result | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $run 'process.json')
    if (-not $result.CleanupConfirmed) { $result | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $blocker }
    Write-Output $result.Stdout
    Write-Output $result.Stderr
    Write-Output "Exit=$($result.ExitCode) peakMiB=$([Math]::Round($result.PeakJobMemoryBytes/1MB,1)) clean=$($result.CleanupConfirmed)"
    if ($result.ExitCode -ne 0 -or $result.TimedOut -or -not $result.CleanupConfirmed -or $result.OutputTruncated -or $result.DescendantsTerminated -or $result.Error) { throw "Notice $Mode failed. Inspect $run before retrying." }
    if ($Mode -eq 'Collect') { Write-Output "NOTICE_BUNDLE=$output (pending review; not cleared for distribution)" }
} finally { $lock.Dispose() }
