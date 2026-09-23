function New-CorruptHarperFixture {
    param([Parameter(Mandatory)][string]$Source, [Parameter(Mandatory)][string]$Destination)
    # Destination must be new. Never open an original runtime executable for writing.
    if (Test-Path -LiteralPath $Destination) { throw 'Corruption fixture destination already exists.' }
    [IO.Directory]::CreateDirectory($Destination) | Out-Null
    foreach ($name in @('harper-ls.exe', 'harper-ls-LICENSE.txt', 'harper-ls-receipt.json')) {
        [IO.File]::Copy((Join-Path $Source $name), (Join-Path $Destination $name), $false)
    }
    $stream = [IO.File]::Open((Join-Path $Destination 'harper-ls.exe'), 'Open', 'ReadWrite', 'None')
    try {
        $first = $stream.ReadByte()
        if ($first -lt 0) { throw 'Cannot corrupt an empty executable.' }
        $stream.Position = 0
        $stream.WriteByte([byte]($first -bxor 255))
        $stream.Flush($true)
    } finally { $stream.Dispose() }
}
