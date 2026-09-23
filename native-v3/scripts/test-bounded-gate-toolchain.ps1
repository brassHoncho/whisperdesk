param([string]$FixtureRoot)
$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'Windows is required.' }
$repository = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$gateRoot = Join-Path $repository 'native-v3/artifacts/build-gates'
[IO.Directory]::CreateDirectory($gateRoot) | Out-Null
$lock = [IO.File]::Open((Join-Path $gateRoot 'runner.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
try {
 if (Test-Path (Join-Path $gateRoot 'cleanup-unconfirmed.json')) { throw 'Previous cleanup is unconfirmed.' }
 if (-not ('BoundedGateProcess' -as [type])) { Add-Type -Path (Join-Path $PSScriptRoot 'BoundedGateProcess.cs') }
 $runRoot = Join-Path $repository ('native-v3/artifacts/gate-toolchain-tests/' + [guid]::NewGuid().ToString('N'))
 [IO.Directory]::CreateDirectory($runRoot) | Out-Null
 if ([string]::IsNullOrWhiteSpace($FixtureRoot)) {
  $FixtureRoot=Join-Path $runRoot 'fixture'
  $fixtureBuild=[BoundedGateProcess]::Run((Join-Path $PSHOME 'pwsh.exe'),@('-NoLogo','-NoProfile','-NonInteractive','-File',(Join-Path $PSScriptRoot 'build-gate-toolchain-fixture.ps1'),'-OutputRoot',$FixtureRoot),$repository,60,4GB,131072)
  $fixtureBuild|ConvertTo-Json -Depth 10|Set-Content (Join-Path $runRoot 'fixture-build.json') -Encoding utf8
  [IO.File]::WriteAllText((Join-Path $runRoot 'fixture-build.stdout.log'),[string]$fixtureBuild.Stdout)
  [IO.File]::WriteAllText((Join-Path $runRoot 'fixture-build.stderr.log'),[string]$fixtureBuild.Stderr)
  if (-not $fixtureBuild.CleanupConfirmed) {@{Name='toolchain-fixture-build';Result=$fixtureBuild}|ConvertTo-Json -Depth 10|Set-Content (Join-Path $gateRoot 'cleanup-unconfirmed.json');throw 'Fixture build cleanup was not confirmed.'}
  if ($fixtureBuild.ExitCode -ne 0 -or $fixtureBuild.TimedOut -or $fixtureBuild.OutputTruncated -or $fixtureBuild.DescendantsTerminated -or -not [string]::IsNullOrEmpty($fixtureBuild.Error)) {throw "Fixture build failed. See $runRoot"}
 }
 $FixtureRoot=[IO.Path]::GetFullPath($FixtureRoot)
 $result=[BoundedGateProcess]::Run((Join-Path $PSHOME 'pwsh.exe'),@('-NoLogo','-NoProfile','-NonInteractive','-File',(Join-Path $PSScriptRoot 'gate-toolchain-test-worker.ps1'),'-FixtureRoot',([IO.Path]::GetFullPath($FixtureRoot)),'-EvidenceRoot',$runRoot),$repository,45,512MB,131072)
 $result|ConvertTo-Json -Depth 10|Set-Content (Join-Path $runRoot 'results.json') -Encoding utf8
 if(-not $result.CleanupConfirmed){@{Name='toolchain';Result=$result}|ConvertTo-Json -Depth 10|Set-Content (Join-Path $gateRoot 'cleanup-unconfirmed.json');throw 'Toolchain test cleanup was not confirmed.'}
 if($result.ExitCode-ne 0-or$result.TimedOut-or$result.OutputTruncated-or$result.DescendantsTerminated-or$result.Error){throw "Toolchain tests failed: $($result.Stderr)"}
 Write-Output "Toolchain runner tests passed. Evidence=$runRoot"
} finally { $lock.Dispose() }
