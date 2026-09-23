$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'GateFixtures.ps1')

$taskRoot = Join-Path $PSScriptRoot '..\artifacts\build-gates-fixture-tests'
[IO.Directory]::CreateDirectory($taskRoot) | Out-Null
$taskRun = Join-Path $taskRoot ([guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($taskRun) | Out-Null
$taskSource = Join-Path $taskRun 'source'
$taskDestination = Join-Path $taskRun 'corrupt-copy'
$taskEmptySource = Join-Path $taskRun 'empty-source'
$taskEmptyDestination = Join-Path $taskRun 'empty-copy'
[IO.Directory]::CreateDirectory($taskSource) | Out-Null
[IO.Directory]::CreateDirectory($taskEmptySource) | Out-Null

$taskChecks = [Collections.Generic.List[object]]::new()
function Add-FixtureCheck {
    param([string]$Name, [bool]$Passed)
    $script:taskChecks.Add([ordered]@{ name = $Name; passed = $Passed })
}
function Test-ByteArraysEqual {
    param([byte[]]$Left, [byte[]]$Right)
    if ($Left.Length -ne $Right.Length) { return $false }
    for ($taskIndex = 0; $taskIndex -lt $Left.Length; $taskIndex++) {
        if ($Left[$taskIndex] -ne $Right[$taskIndex]) { return $false }
    }
    return $true
}

$taskOriginalBytes = [byte[]](0..15)
$taskLicenseBytes = [Text.Encoding]::UTF8.GetBytes("test license`n")
$taskReceiptBytes = [Text.Encoding]::UTF8.GetBytes('{"fixture":true,"version":"test"}')
[IO.File]::WriteAllBytes((Join-Path $taskSource 'harper-ls.exe'), $taskOriginalBytes)
[IO.File]::WriteAllBytes((Join-Path $taskSource 'harper-ls-LICENSE.txt'), $taskLicenseBytes)
[IO.File]::WriteAllBytes((Join-Path $taskSource 'harper-ls-receipt.json'), $taskReceiptBytes)
[IO.File]::WriteAllBytes((Join-Path $taskEmptySource 'harper-ls.exe'), [byte[]]@())
[IO.File]::WriteAllBytes((Join-Path $taskEmptySource 'harper-ls-LICENSE.txt'), $taskLicenseBytes)
[IO.File]::WriteAllBytes((Join-Path $taskEmptySource 'harper-ls-receipt.json'), $taskReceiptBytes)

$taskOriginalBefore = [IO.File]::ReadAllBytes((Join-Path $taskSource 'harper-ls.exe'))
New-CorruptHarperFixture -Source $taskSource -Destination $taskDestination
$taskOriginalAfter = [IO.File]::ReadAllBytes((Join-Path $taskSource 'harper-ls.exe'))
$taskCorruptBytes = [IO.File]::ReadAllBytes((Join-Path $taskDestination 'harper-ls.exe'))
Add-FixtureCheck 'source executable remains byte-identical' (Test-ByteArraysEqual $taskOriginalBefore $taskOriginalAfter)
Add-FixtureCheck 'corrupt copy retains original length' ($taskCorruptBytes.Length -eq $taskOriginalBefore.Length)
$taskOnlyFirstByteChanged = $taskCorruptBytes.Length -eq $taskOriginalBefore.Length -and $taskCorruptBytes[0] -eq [byte]($taskOriginalBefore[0] -bxor 255)
for ($taskIndex = 1; $taskIndex -lt $taskOriginalBefore.Length; $taskIndex++) {
    if ($taskCorruptBytes[$taskIndex] -ne $taskOriginalBefore[$taskIndex]) { $taskOnlyFirstByteChanged = $false }
}
Add-FixtureCheck 'only first copied executable byte is XOR 255' $taskOnlyFirstByteChanged
Add-FixtureCheck 'license copy remains byte-identical' (Test-ByteArraysEqual $taskLicenseBytes ([IO.File]::ReadAllBytes((Join-Path $taskDestination 'harper-ls-LICENSE.txt'))))
Add-FixtureCheck 'receipt copy remains byte-identical' (Test-ByteArraysEqual $taskReceiptBytes ([IO.File]::ReadAllBytes((Join-Path $taskDestination 'harper-ls-receipt.json'))))

$taskExistingRejected = $false
try { New-CorruptHarperFixture -Source $taskSource -Destination $taskDestination }
catch { $taskExistingRejected = $_.Exception.Message -eq 'Corruption fixture destination already exists.' }
Add-FixtureCheck 'existing destination is rejected' $taskExistingRejected
Add-FixtureCheck 'existing destination executable stays unchanged' (Test-ByteArraysEqual $taskCorruptBytes ([IO.File]::ReadAllBytes((Join-Path $taskDestination 'harper-ls.exe'))))

$taskEmptyRejected = $false
try { New-CorruptHarperFixture -Source $taskEmptySource -Destination $taskEmptyDestination }
catch { $taskEmptyRejected = $_.Exception.Message -eq 'Cannot corrupt an empty executable.' }
Add-FixtureCheck 'empty executable is rejected' $taskEmptyRejected
$taskEmptySourceLength = (Get-Item -LiteralPath (Join-Path $taskEmptySource 'harper-ls.exe')).Length
Add-FixtureCheck 'empty source executable remains empty' ($taskEmptySourceLength -eq 0)

$taskFailed = @($taskChecks | Where-Object { -not $_.passed })
$taskResult = [ordered]@{
    schema = 'whisperdesk-build-gate-fixture-tests-v1'
    checkCount = $taskChecks.Count
    passedCount = $taskChecks.Count - $taskFailed.Count
    failedCount = $taskFailed.Count
    checks = @($taskChecks)
}
$taskJsonPath = Join-Path $taskRun 'results.json'
[IO.File]::WriteAllText($taskJsonPath, ($taskResult | ConvertTo-Json -Depth 4))
$taskResult | ConvertTo-Json -Depth 4
if ($taskFailed.Count -gt 0) { throw "Gate fixture checks failed; results saved at $taskJsonPath" }
