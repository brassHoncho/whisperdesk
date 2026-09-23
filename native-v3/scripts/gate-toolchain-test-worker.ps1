param(
 [Parameter(Mandatory)][string]$FixtureRoot,
 [Parameter(Mandatory)][string]$EvidenceRoot
)
$ErrorActionPreference = 'Stop'
Add-Type -Path @((Join-Path $PSScriptRoot 'BoundedGateProcess.cs'),(Join-Path $PSScriptRoot 'BoundedGateProcess.Toolchain.cs'))
function Check($value, $message) { if (-not $value) { throw $message } }
function Save($name, $value) {
 $value | ConvertTo-Json -Depth 10 | Set-Content (Join-Path $EvidenceRoot ($name + '.json')) -Encoding utf8
}
$root = [IO.Path]::GetFullPath($FixtureRoot)
$cl = Join-Path $root 'cl.exe'
$aux = Join-Path $root 'vctip.exe'
Check (Test-Path $cl -PathType Leaf) 'cl fixture missing';Check (Test-Path $aux -PathType Leaf) 'vctip fixture missing'
$lease=[CompilerToolchainLease]::new($cl)
try{
 Check ($lease.CompilerSha256.Length-eq 64-and$lease.AuxiliarySha256.Length-eq 64) 'lease hashes missing'
 $swapRejected=$false;try{[IO.File]::Open($aux,'Open','Write','None').Dispose()}catch{$swapRejected=$true};Check $swapRejected 'leased auxiliary was writable'
 $info=[Diagnostics.ProcessStartInfo]::new();$info.FileName=$aux;$info.UseShellExecute=$false;$info.CreateNoWindow=$true;$info.WindowStyle=[Diagnostics.ProcessWindowStyle]::Hidden;$info.ArgumentList.Add('sleep')
 $outside=[Diagnostics.Process]::Start($info);$outsideStart=$outside.StartTime.ToUniversalTime()
 try{
  $ok=[BoundedGateProcess]::RunCompiler($lease,@('spawn-aux'),$root,10,256MB,8192)
  Save 'owned-aux' $ok
  Check ($ok.Process.ExitCode -eq 0 -and $ok.Process.CleanupConfirmed -and -not $ok.Process.TimedOut -and -not $ok.Process.OutputTruncated -and -not $ok.Process.DescendantsTerminated -and [string]::IsNullOrEmpty($ok.Process.Error)) 'owned auxiliary success failed'
  Check ($ok.Auxiliaries.Count-eq 1-and$ok.Auxiliaries[0].IdentityVerified-and$ok.Auxiliaries[0].TerminationRequested-and$ok.Auxiliaries[0].ExitConfirmed) 'owned auxiliary receipt invalid'
  Check (-not $outside.HasExited -and $outside.StartTime.ToUniversalTime() -eq $outsideStart) 'same-image process outside inner job was touched'
 }finally{
  $exitConfirmed=$outside.HasExited
  if(-not $exitConfirmed){$outside.Kill();$exitConfirmed=$outside.WaitForExit(3000);Check $exitConfirmed 'outside control did not exit'}
  Save 'outside-control' @{ProcessId=$outside.Id;StartedUtc=$outsideStart;Retained=$true;ExitConfirmed=$exitConfirmed}
  $outside.Dispose()
 }
 $bad=[BoundedGateProcess]::RunCompiler($lease,@('spawn-unexpected'),$root,10,256MB,8192)
 Save 'unexpected-child' $bad
 Check ($bad.Process.CleanupConfirmed -and $bad.Process.DescendantsTerminated -and -not $bad.Process.TimedOut -and -not $bad.Process.OutputTruncated -and $bad.Process.Error.Contains('Unexpected live compiler descendant image')) 'unexpected child did not fail closed'
 $mixed=[BoundedGateProcess]::RunCompiler($lease,@('spawn-mixed'),$root,10,256MB,8192)
 Save 'mixed-children' $mixed
 Check ($mixed.Process.CleanupConfirmed -and $mixed.Process.DescendantsTerminated -and -not $mixed.Process.TimedOut -and -not $mixed.Process.OutputTruncated -and $mixed.Process.Error.Contains('Unexpected live compiler descendant image') -and $mixed.Auxiliaries.Count -eq 0) 'mixed descendants were selectively retired before full validation'
 $deadline=[BoundedGateProcess]::RunCompiler($lease,@('deadline'),$root,1,256MB,8192)
 Save 'deadline' $deadline
 Check ($deadline.Process.TimedOut-and$deadline.Process.CleanupConfirmed-and$deadline.Process.DescendantsTerminated) 'deadline did not clean owned tree'
 $plain=[BoundedGateProcess]::Run($cl,@('plain'),$root,10,256MB,8192)
 Save 'generic-plain' $plain
 Check ($plain.ExitCode-eq 0-and$plain.CleanupConfirmed-and-not$plain.DescendantsTerminated) 'generic Run changed'
 $genericChild=[BoundedGateProcess]::Run($cl,@('spawn-aux'),$root,10,256MB,8192)
 Save 'generic-child' $genericChild
 Check ($genericChild.ExitCode -eq 0 -and $genericChild.CleanupConfirmed -and $genericChild.DescendantsTerminated -and -not $genericChild.TimedOut) 'generic Run improperly adopted compiler auxiliary'
}finally{$lease.Dispose()}
