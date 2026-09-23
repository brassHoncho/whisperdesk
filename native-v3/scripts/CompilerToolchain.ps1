# Dot-sourced by a bounded build worker. All compiler children are launched via
# RunCompiler; this file never changes the generic gate's success criteria.
function Open-CompilerToolchain {
    param([Parameter(Mandatory)][string]$CompilerPath)
    if (-not ('CompilerToolchainLease' -as [type])) {
        if ('BoundedGateProcess' -as [type]) {
            throw 'A base-only process runner is already loaded. Use a fresh bounded compiler worker.'
        }
        Add-Type -Path @((Join-Path $PSScriptRoot 'BoundedGateProcess.cs'), (Join-Path $PSScriptRoot 'BoundedGateProcess.Toolchain.cs'))
    }
    $lease = [CompilerToolchainLease]::new($CompilerPath)
    try {
        # The retained file handles deny replacement throughout signature checks
        # and every synchronous compiler run. Never infer trust from a basename.
        foreach ($image in @($lease.CompilerPath, $lease.AuxiliaryPath)) {
            $signature = Get-AuthenticodeSignature -LiteralPath $image
            if ($signature.Status -ne 'Valid' -or $null -eq $signature.SignerCertificate -or
                $signature.SignerCertificate.Subject -notmatch '(?:^|,\s*)O=Microsoft Corporation(?:,|$)') {
                throw 'The installed compiler and auxiliary must have valid Microsoft signatures.'
            }
        }
        return $lease
    } catch {
        $lease.Dispose()
        throw
    }
}

function Invoke-OwnedCompiler {
    param(
        [Parameter(Mandatory)]$Lease,
        [Parameter(Mandatory)][string[]]$CompilerArguments,
        [Parameter(Mandatory)][string]$WorkingDirectory,
        [Parameter(Mandatory)][string]$ReceiptPath
    )
    $result = [BoundedGateProcess]::RunCompiler($Lease, $CompilerArguments, $WorkingDirectory, 60, 3GB, 16384)
    $result | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $ReceiptPath -Encoding utf8
    [Console]::Out.Write($result.Process.Stdout)
    [Console]::Error.Write($result.Process.Stderr)
    if ($result.Process.ExitCode -ne 0 -or $result.Process.TimedOut -or -not $result.Process.CleanupConfirmed -or
        $result.Process.DescendantsTerminated -or $result.Process.OutputTruncated -or
        -not [string]::IsNullOrEmpty($result.Process.Error) -or
        @($result.Auxiliaries | Where-Object { -not $_.IdentityVerified -or -not $_.ExitConfirmed }).Count -ne 0) {
        throw 'The owned compiler lifecycle failed. Inspect its bounded compiler receipt.'
    }
}
