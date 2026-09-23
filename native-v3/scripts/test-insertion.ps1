param(
    [ValidateSet('Build', 'NativeTests', 'AppBuild')][string]$Mode = 'Build',
    [string]$NativeOutput
)

$ErrorActionPreference = 'Stop'
if (-not $IsWindows -or $PSVersionTable.PSVersion.Major -lt 7) {
    throw 'PowerShell 7 on Windows is required.'
}

function Test-ChildSuccess {
    param([Parameter(Mandatory)]$Result)
    return $Result.ExitCode -eq 0 -and
        -not $Result.TimedOut -and
        $Result.CleanupConfirmed -and
        -not $Result.OutputTruncated -and
        -not $Result.DescendantsTerminated -and
        [string]::IsNullOrEmpty($Result.Error)
}

function Save-ChildResult {
    param(
        [Parameter(Mandatory)][string]$Name,
        [Parameter(Mandatory)]$Result,
        [Parameter(Mandatory)][string]$RunRoot,
        [Parameter(Mandatory)][int]$TimeoutSeconds,
        [Parameter(Mandatory)][AllowEmptyCollection()][Collections.Generic.List[object]]$Results,
        [Parameter(Mandatory)][string]$Mode,
        [Parameter(Mandatory)][string]$CleanupBlock
    )

    $childRoot = Join-Path $RunRoot $Name
    [IO.Directory]::CreateDirectory($childRoot) | Out-Null
    [IO.File]::WriteAllText((Join-Path $childRoot 'stdout.log'), [string]$Result.Stdout)
    [IO.File]::WriteAllText((Join-Path $childRoot 'stderr.log'), [string]$Result.Stderr)
    $Result | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $childRoot 'process.json') -Encoding utf8

    $passed = Test-ChildSuccess -Result $Result
    $Results.Add([ordered]@{
        Name = $Name
        Passed = $passed
        TimeoutSeconds = $TimeoutSeconds
        MemoryLimitBytes = 4GB
        OutputLimitBytes = 131072
        Result = $Result
    })
    if (-not $Result.CleanupConfirmed) {
        [ordered]@{ Name = $Name; Mode = $Mode; Result = $Result } |
            ConvertTo-Json -Depth 6 |
            Set-Content -LiteralPath $CleanupBlock -Encoding utf8
    }
    Write-Output "$Name passed=$passed PID=$($Result.ProcessId) exit=$($Result.ExitCode) timeout=$($Result.TimedOut) clean=$($Result.CleanupConfirmed)"
}

function Write-RunReceipt {
    param(
        [Parameter(Mandatory)][string]$Mode,
        [Parameter(Mandatory)][string]$RunRoot,
        [Parameter(Mandatory)][AllowEmptyCollection()][Collections.Generic.List[object]]$Results,
        [string]$NativeOutput,
        [string]$AppOutput
    )
    [ordered]@{
        SchemaVersion = 1
        Mode = $Mode
        NativeOutput = $NativeOutput
        AppOutput = $AppOutput
        Results = $Results.ToArray()
    } | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $RunRoot 'results.json') -Encoding utf8
}

$repository = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$artifactRoot = Join-Path $repository 'native-v3/artifacts'
$insertionRoot = Join-Path $artifactRoot 'insertion'
$gateRoot = Join-Path $artifactRoot 'build-gates'
[IO.Directory]::CreateDirectory($gateRoot) | Out-Null

$lock = [IO.File]::Open((Join-Path $gateRoot 'runner.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
try {
    $cleanupBlock = Join-Path $gateRoot 'cleanup-unconfirmed.json'
    if (Test-Path -LiteralPath $cleanupBlock) {
        throw "Previous worker cleanup is unconfirmed. Inspect $cleanupBlock before another run."
    }

    $nativeTestRoot = $null
    if ($Mode -in @('NativeTests', 'AppBuild')) {
        if ([string]::IsNullOrWhiteSpace($NativeOutput) -or -not [IO.Path]::IsPathFullyQualified($NativeOutput)) {
            throw "$Mode requires an absolute -NativeOutput path."
        }

        $insertionRootFull = [IO.Path]::GetFullPath($insertionRoot).TrimEnd([IO.Path]::DirectorySeparatorChar)
        $nativeTestRoot = [IO.Path]::GetFullPath($NativeOutput).TrimEnd([IO.Path]::DirectorySeparatorChar)
        $nativeParent = [IO.Path]::GetDirectoryName($nativeTestRoot)
        $nativeLeaf = [IO.Path]::GetFileName($nativeTestRoot)
        if (-not [string]::Equals($nativeParent, $insertionRootFull, [StringComparison]::OrdinalIgnoreCase) -or
            $nativeLeaf -notmatch '^build-[0-9a-fA-F]{32}$') {
            throw 'NativeOutput must be a direct build-* directory within native-v3/artifacts/insertion.'
        }
        foreach ($trustedDirectory in @($artifactRoot, $insertionRoot)) {
            if (-not (Test-Path -LiteralPath $trustedDirectory -PathType Container)) {
                throw 'The native artifact directory is missing.'
            }
            $trustedItem = Get-Item -LiteralPath $trustedDirectory -Force
            if (($trustedItem.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw 'Native artifact directories cannot be reparse points.'
            }
        }
        if (-not (Test-Path -LiteralPath $nativeTestRoot -PathType Container)) {
            throw 'NativeOutput must be an existing build directory.'
        }
        $nativeItem = Get-Item -LiteralPath $nativeTestRoot -Force
        if (($nativeItem.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw 'NativeOutput cannot be a reparse point.'
        }
    } elseif (-not [string]::IsNullOrWhiteSpace($NativeOutput)) {
        throw '-NativeOutput is only valid in NativeTests or AppBuild mode.'
    }

    $blocker = Join-Path $PSScriptRoot 'BoundedGateProcess.cs'
    if (-not ('BoundedGateProcess' -as [type])) { Add-Type -Path $blocker }

    $runRoot = Join-Path $artifactRoot ('insertion-verification/' + [Guid]::NewGuid().ToString('N'))
    [IO.Directory]::CreateDirectory($runRoot) | Out-Null
    Write-Output "INSERTION_VERIFY_RUN=$runRoot (4GiB aggregate commit limit)"
    $results = [Collections.Generic.List[object]]::new()
    $powerShellExe = Join-Path $PSHOME 'pwsh.exe'
    if ($Mode -eq 'AppBuild') {
        $dotnet = Join-Path $repository '.tools/dotnet/dotnet.exe'
        if (-not (Test-Path -LiteralPath $dotnet -PathType Leaf)) { throw 'Repository-local .tools/dotnet/dotnet.exe is required.' }
        $appOutput = Join-Path $runRoot 'app'
        [IO.Directory]::CreateDirectory($appOutput) | Out-Null
        $appOutputWithSeparator = $appOutput.TrimEnd([char[]]@([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)) + [IO.Path]::DirectorySeparatorChar
        $appTemp = Join-Path $repository ('.tools/tmp/' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
        [IO.Directory]::CreateDirectory($appTemp) | Out-Null
        [IO.File]::WriteAllText((Join-Path $runRoot 'fixture-root.txt'), $appTemp + [Environment]::NewLine)

        $environmentNames = @(
            'DOTNET_CLI_HOME', 'NUGET_PACKAGES', 'DOTNET_CLI_TELEMETRY_OPTOUT',
            'DOTNET_SKIP_FIRST_TIME_EXPERIENCE', 'MSBUILDDISABLENODEREUSE',
            'DOTNET_CLI_USE_MSBUILD_SERVER', 'TEMP', 'TMP'
        )
        $previousEnvironment = @{}
        foreach ($name in $environmentNames) { $previousEnvironment[$name] = [Environment]::GetEnvironmentVariable($name, 'Process') }
        try {
            $env:DOTNET_CLI_HOME = Join-Path $repository '.tools/dotnet-home'
            $env:NUGET_PACKAGES = Join-Path $repository '.tools/nuget'
            $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
            $env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
            $env:MSBUILDDISABLENODEREUSE = '1'
            $env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'
            $env:TEMP = $appTemp
            $env:TMP = $env:TEMP

            $buildArguments = @(
                'build', 'native-v3/src/WhisperDesk.App/WhisperDesk.App.csproj',
                '-c', 'Release', '--no-restore', '-m:1', '-nr:false',
                '-p:Platform=x64', '-p:WindowsPackageType=None',
                '-p:UseSharedCompilation=false', '-p:WhisperDeskRuntimeProfile=base',
                "-p:WhisperDeskInsertionRuntimeStage=$nativeTestRoot",
                '--output', $appOutputWithSeparator, '-v:minimal'
            )
            $result = [BoundedGateProcess]::Run($dotnet, [string[]]$buildArguments, $repository, 180, 4GB, 131072)
        } finally {
            foreach ($name in $environmentNames) { [Environment]::SetEnvironmentVariable($name, $previousEnvironment[$name], 'Process') }
        }

        Save-ChildResult -Name 'app-build' -Result $result -RunRoot $runRoot -TimeoutSeconds 180 -Results $results -Mode $Mode -CleanupBlock $cleanupBlock
        if (-not (Test-ChildSuccess -Result $result)) {
            Write-RunReceipt -Mode $Mode -RunRoot $runRoot -Results $results -NativeOutput $nativeTestRoot -AppOutput $appOutput
            throw "Insertion App build failed. See $runRoot"
        }
        Write-RunReceipt -Mode $Mode -RunRoot $runRoot -Results $results -NativeOutput $nativeTestRoot -AppOutput $appOutput
        Write-Output "Insertion App build passed. AppOutput=$appOutput Evidence=$runRoot"
        return
    }

    if ($Mode -eq 'Build') {
        $buildScript = Join-Path $PSScriptRoot 'build-insertion.ps1'
        $result = [BoundedGateProcess]::Run(
            $powerShellExe,
            @('-NoLogo', '-NoProfile', '-NonInteractive', '-File', $buildScript),
            $repository,
            180,
            4GB,
            131072)

        Save-ChildResult -Name 'build' -Result $result -RunRoot $runRoot -TimeoutSeconds 180 -Results $results -Mode $Mode -CleanupBlock $cleanupBlock
        $builtOutput = $null
        if ($result.Stdout) {
            foreach ($line in ($result.Stdout -split "`r?`n")) {
                $candidate = $line.Trim()
                if ([string]::IsNullOrEmpty($candidate)) { continue }
                if (-not [IO.Path]::IsPathFullyQualified($candidate)) { continue }
                $candidateFull = [IO.Path]::GetFullPath($candidate).TrimEnd([IO.Path]::DirectorySeparatorChar)
                $candidateParent = [IO.Path]::GetDirectoryName($candidateFull)
                $candidateLeaf = [IO.Path]::GetFileName($candidateFull)
                if ([string]::Equals($candidateParent, [IO.Path]::GetFullPath($insertionRoot).TrimEnd([IO.Path]::DirectorySeparatorChar), [StringComparison]::OrdinalIgnoreCase) -and
                    $candidateLeaf -match '^build-[0-9a-fA-F]{32}$' -and
                    (Test-Path -LiteralPath $candidateFull -PathType Container)) {
                    $builtOutput = $candidateFull
                    break
                }
            }
        }
        if (-not (Test-ChildSuccess -Result $result) -or -not $builtOutput) {
            Write-RunReceipt -Mode $Mode -RunRoot $runRoot -Results $results -NativeOutput $builtOutput
            throw "Insertion build verification failed. See $runRoot"
        }
        Write-RunReceipt -Mode $Mode -RunRoot $runRoot -Results $results -NativeOutput $builtOutput
        Write-Output "Insertion build passed. NativeOutput=$builtOutput Evidence=$runRoot"
        return
    }

    $fixture = Join-Path $repository 'native-v3/tests/fixtures/insertion-wire-v2.json'
    $testCases = @(
        @{ Name = 'insertion-wire-tests'; Args = @($fixture) },
        @{ Name = 'insertion-session-tests'; Args = @() },
        @{ Name = 'insertion-session-synthetic-tests'; Args = @() }
    )
    foreach ($testCase in $testCases) {
        $exe = Join-Path $nativeTestRoot ($testCase.Name + '.exe')
        if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) {
            throw "Required native test executable is missing: $($testCase.Name).exe"
        }
        $result = [BoundedGateProcess]::Run($exe, [string[]]$testCase.Args, $nativeTestRoot, 60, 4GB, 131072)
        Save-ChildResult -Name $testCase.Name -Result $result -RunRoot $runRoot -TimeoutSeconds 60 -Results $results -Mode $Mode -CleanupBlock $cleanupBlock
        if (-not (Test-ChildSuccess -Result $result)) {
            Write-RunReceipt -Mode $Mode -RunRoot $runRoot -Results $results -NativeOutput $nativeTestRoot
            throw "Native insertion test failed: $($testCase.Name). See $runRoot"
        }
    }

    Write-RunReceipt -Mode $Mode -RunRoot $runRoot -Results $results -NativeOutput $nativeTestRoot
    Write-Output "All $($results.Count) native insertion tests passed. Evidence=$runRoot"
} finally {
    $lock.Dispose()
}
