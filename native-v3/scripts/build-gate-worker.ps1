param([Parameter(Mandatory)][string]$Configuration)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
try {
    if ((Get-Item -LiteralPath $Configuration).Length -gt 32768) { throw 'Oversized gate configuration.' }
    $config = Get-Content -LiteralPath $Configuration -Raw | ConvertFrom-Json
    $repository = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
    $env:DOTNET_CLI_HOME = Join-Path $repository '.tools/dotnet-home'
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
    $env:MSBUILDDISABLENODEREUSE = '1'
    $env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'
    $env:TEMP = $config.WorkDirectory
    $env:TMP = $config.WorkDirectory
    $properties = @('-p:WindowsPackageType=None')
    $expected = $null
    if ($config.Suite -eq 'Grammar') {
        $target = 'ValidateWhisperDeskGrammarCandidate'
        $stage = $config.GrammarStage
        $valid = @('-p:WhisperDeskGrammarEngineeringPreview=true', '-p:WhisperDeskInsertionEngineeringPreview=true', "-p:WhisperDeskGrammarRuntimeStage=$stage")
        switch ($config.Case) {
            'ordinary' { }
            'prepared' { $properties += $valid }
            'missing-stage' { $properties += $valid[0..1]; $expected = 'requires an absolute verified grammar runtime stage' }
            'missing-insertion-capability' { $properties += @($valid[0], $valid[2]); $expected = 'requires the unpackaged controlled insertion build' }
            'packaged' { $properties += $valid + @('-p:WindowsPackageType=MSIX'); $expected = 'requires the unpackaged controlled insertion build' }
            'stage-without-grammar' { $properties += $valid[2]; $expected = 'only accepted by the explicit grammar engineering candidate' }
            'raw-symbol' { $properties += '-p:DefineConstants=WHISPERDESK_GRAMMAR_ENGINEERING_PREVIEW'; $expected = 'Use the explicit WhisperDeskGrammarEngineeringPreview property' }
            'invalid-boolean' { $properties += '-p:WhisperDeskGrammarEngineeringPreview=invalid'; $expected = 'must be true or false' }
            { $_ -in @('corrupt-license', 'truncated-license', 'malformed-receipt', 'false-closure-receipt', 'prepared-output', 'corrupt-output-license', 'corrupt-output-receipt') } {
                $copy = Join-Path $config.WorkDirectory 'metadata-fixture'
                $isOutput = $config.Case -in @('prepared-output', 'corrupt-output-license', 'corrupt-output-receipt')
                $fixtureStage = if ($isOutput) { Join-Path $copy 'Runtime/grammar' } else { $copy }
                [IO.Directory]::CreateDirectory($fixtureStage) | Out-Null
                foreach ($name in @('harper-ls.exe', 'harper-ls-LICENSE.txt', 'harper-ls-receipt.json')) {
                    [IO.File]::Copy((Join-Path $stage $name), (Join-Path $fixtureStage $name), $false)
                }
                $licensePath = Join-Path $fixtureStage 'harper-ls-LICENSE.txt'
                if ($config.Case -eq 'truncated-license') {
                    [IO.File]::WriteAllText($licensePath, "Apache License`nVersion 2.0`n")
                } elseif ($config.Case -in @('corrupt-license', 'corrupt-output-license')) {
                    $stream = [IO.File]::Open($licensePath, 'Open', 'ReadWrite', 'None')
                    try { $stream.Position = $stream.Length - 1; $value = $stream.ReadByte(); $stream.Position--; $stream.WriteByte($value -bxor 1) }
                    finally { $stream.Dispose() }
                }
                $receiptPath = Join-Path $fixtureStage 'harper-ls-receipt.json'
                if ($config.Case -in @('malformed-receipt', 'corrupt-output-receipt')) {
                    [IO.File]::WriteAllText($receiptPath, '{malformed')
                } elseif ($config.Case -eq 'false-closure-receipt') {
                    if ((Get-Item -LiteralPath $receiptPath).Length -gt 8192) { throw 'Oversized grammar receipt fixture.' }
                    $receipt = Get-Content -LiteralPath $receiptPath -Raw | ConvertFrom-Json
                    $receipt.notice_closure = 'complete'
                    $receipt.distribution_ready = $true
                    $receipt | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $receiptPath -Encoding utf8
                }
                if ($isOutput) {
                    $target = 'ValidateWhisperDeskGrammarCandidateOutput'
                    $properties += $valid + @("-p:TargetDir=$($copy + [IO.Path]::DirectorySeparatorChar)")
                    if ($config.Case -eq 'corrupt-output-license') { $expected = 'The copied grammar license does not match the pinned Harper license.' }
                    if ($config.Case -eq 'corrupt-output-receipt') { $expected = 'The copied grammar receipt does not match the canonical Harper artifact receipt.' }
                } else {
                    $properties += @($valid[0], $valid[1], "-p:WhisperDeskGrammarRuntimeStage=$fixtureStage")
                    $expected = if ($config.Case -in @('malformed-receipt', 'false-closure-receipt')) { 'The grammar candidate receipt does not match the canonical Harper artifact receipt.' }
                        else { 'The grammar candidate license does not match the pinned Harper license.' }
                }
            }
            'corrupt-executable' {
                $original = Join-Path $stage 'harper-ls.exe'
                $pinned = '2757AFD872A1572962659AAB2762CC55FB075DDE97D5FC59960111D01F1D2038'
                # Streaming hashes and a one-byte FileStream write: never enumerate binary bytes.
                if ((Get-FileHash -LiteralPath $original -Algorithm SHA256).Hash -ne $pinned) { throw 'Original Harper executable is not pinned.' }
                . (Join-Path $PSScriptRoot 'GateFixtures.ps1')
                $copy = Join-Path $config.WorkDirectory 'corrupt-harper'
                New-CorruptHarperFixture -Source $stage -Destination $copy
                if ((Get-FileHash -LiteralPath $original -Algorithm SHA256).Hash -ne $pinned) { throw 'Original Harper executable changed.' }
                if ((Get-Item -LiteralPath (Join-Path $copy 'harper-ls.exe')).Length -ne (Get-Item -LiteralPath $original).Length) { throw 'Corruption changed fixture size.' }
                $properties += @($valid[0], $valid[1], "-p:WhisperDeskGrammarRuntimeStage=$copy")
                $expected = 'The grammar candidate executable does not match the pinned Harper artifact.'
            }
            default { throw 'Unknown grammar case.' }
        }
    } elseif ($config.Suite -eq 'VoiceEdit') {
        $target = 'ValidateWhisperDeskVoiceEditPreview'
        $descriptor = $config.Descriptor
        $valid = @('-p:WhisperDeskVoiceEditEngineeringPreview=true', "-p:WhisperDeskVoiceEditDescriptor=$descriptor", "-p:WhisperDeskVoiceEditDescriptorSha256=$($config.DescriptorSha256)")
        switch ($config.Case) {
            'ordinary' { }
            'prepared' { $properties += $valid }
            'missing-descriptor' { $properties += $valid[0]; $expected = 'absolute prepared descriptor' }
            'wrong-hash' { $properties += @($valid[0], $valid[1], ('-p:WhisperDeskVoiceEditDescriptorSha256=' + ('0' * 64))); $expected = 'does not match its recorded hash' }
            'no-capability' { $properties += $valid[1]; $expected = 'requires the explicit engineering preview capability' }
            'raw-symbol' { $properties += '-p:DefineConstants=WHISPERDESK_VOICE_EDIT_ENGINEERING_PREVIEW'; $expected = 'explicit WhisperDeskVoiceEditEngineeringPreview' }
            'invalid-boolean' { $properties += '-p:WhisperDeskVoiceEditEngineeringPreview=yes'; $expected = 'must be true or false' }
            'packaged' { $properties += $valid + @('-p:WindowsPackageType=MSIX'); $expected = 'must be unpackaged' }
            default { throw 'Unknown Voice Edit case.' }
        }
    } elseif ($config.Suite -eq 'Insertion') {
        $target = 'ValidateWhisperDeskInsertionRuntime'
        $stage = $config.InsertionStage
        switch ($config.Case) {
            'ordinary' { }
            'prepared' { $properties += "-p:WhisperDeskInsertionRuntimeStage=$stage" }
            'missing-helper' {
                $empty = Join-Path $config.WorkDirectory 'missing-helper'
                [IO.Directory]::CreateDirectory($empty) | Out-Null
                $properties += "-p:WhisperDeskInsertionRuntimeStage=$empty"
                $expected = 'The pinned insertion executable is missing from the supplied stage.'
            }
            'relative-stage' {
                $properties += '-p:WhisperDeskInsertionRuntimeStage=relative-stage'
                $expected = 'Insertion runtime staging requires an absolute directory.'
            }
            'wrong-hash' {
                $original = Join-Path $stage 'insertion-host.exe'
                $copy = Join-Path $config.WorkDirectory 'wrong-hash'
                [IO.Directory]::CreateDirectory($copy) | Out-Null
                $destination = Join-Path $copy 'insertion-host.exe'
                Copy-Item -LiteralPath $original -Destination $destination
                $stream = [IO.File]::Open($destination, 'Open', 'ReadWrite', 'None')
                try { $value = $stream.ReadByte(); $stream.Position = 0; $stream.WriteByte($value -bxor 1) }
                finally { $stream.Dispose() }
                $properties += "-p:WhisperDeskInsertionRuntimeStage=$copy"
                $expected = 'The insertion executable does not match the reviewed native build.'
            }
            'packaged' {
                $properties += @("-p:WhisperDeskInsertionRuntimeStage=$stage", '-p:WindowsPackageType=MSIX')
                $expected = 'Insertion runtime acceptance candidates are unpackaged until native acceptance and release gates pass.'
            }
            'mixed-preview' {
                $properties += @("-p:WhisperDeskInsertionRuntimeStage=$stage", '-p:WhisperDeskInsertionEngineeringPreview=true')
                $expected = 'Use a separate fresh output for the ordinary insertion candidate and controlled engineering previews.'
            }
            'stale-output' {
                $target = 'RejectStaleWhisperDeskInsertionRuntime'
                $targetDir = Join-Path $config.WorkDirectory 'output'
                [IO.Directory]::CreateDirectory((Join-Path $targetDir 'Runtime/insertion')) | Out-Null
                $properties += "-p:TargetDir=$($targetDir + [IO.Path]::DirectorySeparatorChar)"
                $expected = 'This output contains a previous insertion runtime. Use a fresh output directory or the explicit verified stage.'
            }
            default { throw 'Unknown Insertion case.' }
        }
    } else { throw 'Unknown gate suite.' }
    $matched = $false
    $unexpectedError = $false
    $expectedSource = if ($config.Suite -eq 'Grammar') { 'WhisperDesk.App.csproj' }
        elseif ($config.Suite -eq 'VoiceEdit') { 'VoiceEditPreview.targets' }
        else { 'InsertionRuntime.targets' }
    $arguments = @('msbuild', (Join-Path $repository 'native-v3/src/WhisperDesk.App/WhisperDesk.App.csproj'), "-t:$target", '-m:1', '-nr:false', '-v:minimal', '-p:UseSharedCompilation=false') + $properties
    & (Join-Path $repository '.tools/dotnet/dotnet.exe') @arguments 2>&1 | ForEach-Object {
        $line = [string]$_
        if ($line -match '(?i):\s*error(?:\s+[A-Z]+[0-9]+)?\s*:') {
            if ($null -ne $expected -and $line.Contains($expected) -and
                $line -match ([regex]::Escape($expectedSource) + '\([0-9]+,[0-9]+\):\s*error')) {
                $matched = $true
            } else { $unexpectedError = $true }
        }
        [Console]::WriteLine($line)
    }
    $nativeExit = $LASTEXITCODE
    $passed = if ($null -eq $expected) { $nativeExit -eq 0 -and -not $unexpectedError } else { $nativeExit -eq 1 -and $matched -and -not $unexpectedError }
    [Console]::WriteLine(("Gate {0}/{1}: passed={2}, MSBuild exit={3}" -f $config.Suite, $config.Case, $passed, $nativeExit))
    if (-not $passed) { exit 1 }
    exit 0
} catch {
    [Console]::Error.WriteLine($_.Exception.Message)
    exit 2
}
