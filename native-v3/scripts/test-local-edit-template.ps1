#Requires -PSEdition Core
#Requires -Version 7.4

[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('Compile', 'Render')]
    [string]$Mode
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$WorktreeRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$SourceRoot = Join-Path $WorktreeRoot '.tools\llama-src-v0.4.0'
$NativeSource = Join-Path $WorktreeRoot 'native-v3\src\WhisperDesk.Edit'
$Fixture = Join-Path $WorktreeRoot 'native-v3\tests\WhisperDesk.Edit.TemplateTests\qwen35-profile.json'
$BuildRoot = Join-Path $WorktreeRoot '.tools\local-edit-template-build'
$ArtifactRoot = Join-Path $WorktreeRoot 'native-v3\artifacts\local-edit-template'
$ManifestPath = Join-Path $ArtifactRoot 'accepted-build.json'
$ExpectedCommit = '5266f24da75dc449bd56cbed7addb9c8e4a6a73e'
$ExpectedTemplateSha256 = '273d8e0e683b885071fb17e08d71e5f2a5ddfb5309756181681de4f5a1822d80'
$OwnedNativeFiles = @(
    (Join-Path $NativeSource 'CMakeLists.txt'),
    (Join-Path $NativeSource 'LocalEditTemplate.h'),
    (Join-Path $NativeSource 'LocalEditTemplate.cpp'),
    (Join-Path $WorktreeRoot 'native-v3\tests\WhisperDesk.Edit.TemplateTests\main.cpp'),
    $Fixture,
    $PSCommandPath
)

function Get-Sha256([string]$Path) {
    (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Assert-ContainedPath([string]$Path, [string]$Container) {
    $resolvedPath = [IO.Path]::GetFullPath($Path)
    $resolvedContainer = [IO.Path]::GetFullPath($Container).TrimEnd('\') + '\'
    if (-not $resolvedPath.StartsWith($resolvedContainer, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Task12c path escaped its owned container."
    }
}

function Get-SourceIdentity {
    if (-not (Test-Path -LiteralPath $SourceRoot -PathType Container)) {
        throw "Pinned source directory is missing: $SourceRoot"
    }
    $required = @(
        'common\jinja\lexer.cpp', 'common\jinja\parser.cpp', 'common\jinja\runtime.cpp',
        'common\jinja\value.cpp', 'common\jinja\string.cpp', 'common\unicode.cpp',
        'common\json.cpp', 'common\json.h', 'ggml\include\ggml.h', 'vendor\nlohmann\json.hpp'
    )
    foreach ($relative in $required) {
        if (-not (Test-Path -LiteralPath (Join-Path $SourceRoot $relative) -PathType Leaf)) {
            throw "Pinned source input is missing: $relative"
        }
    }
    $commit = (& git.exe -C $SourceRoot rev-parse HEAD 2>&1 | Out-String).Trim()
    if ($LASTEXITCODE -ne 0 -or $commit -ne $ExpectedCommit) {
        throw "Pinned source commit mismatch: $commit"
    }
    $status = (& git.exe -C $SourceRoot status --porcelain --untracked-files=all 2>&1 | Out-String).Trim()
    if ($LASTEXITCODE -ne 0 -or $status.Length -ne 0) {
        throw "Pinned source is not clean."
    }
    [ordered]@{ path = $SourceRoot; commit = $commit; clean = $true }
}

function Import-X64MsvcEnvironment {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (-not (Test-Path -LiteralPath $vswhere -PathType Leaf)) {
        throw 'vswhere.exe is unavailable.'
    }
    $installation = (& $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath | Select-Object -First 1)
    if ([string]::IsNullOrWhiteSpace($installation)) {
        throw 'An x64 MSVC installation is unavailable.'
    }
    $vsDevCmd = Join-Path $installation 'Common7\Tools\VsDevCmd.bat'
    if (-not (Test-Path -LiteralPath $vsDevCmd -PathType Leaf)) {
        throw 'VsDevCmd.bat is unavailable.'
    }
    $environmentLines = & $env:ComSpec /d /s /c "`"$vsDevCmd`" -no_logo -arch=x64 -host_arch=x64 >nul && set"
    if ($LASTEXITCODE -ne 0) {
        throw 'The x64 MSVC environment could not be initialized.'
    }
    foreach ($line in $environmentLines) {
        $separator = $line.IndexOf('=')
        if ($separator -gt 0) {
            [Environment]::SetEnvironmentVariable($line.Substring(0, $separator), $line.Substring($separator + 1), 'Process')
        }
    }
    [ordered]@{ installation = $installation; developerCommand = $vsDevCmd }
}

function Invoke-BoundedTool([string]$FilePath, [string[]]$Arguments, [int]$TimeoutSeconds,
    [string]$StdoutPath, [string]$StderrPath, [string]$Label) {
    $info = [Diagnostics.ProcessStartInfo]::new()
    $info.FileName = $FilePath
    $info.WorkingDirectory = $WorktreeRoot
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    foreach ($argument in $Arguments) { [void]$info.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::Start($info)
    $stdout = $process.StandardOutput.ReadToEndAsync()
    $stderr = $process.StandardError.ReadToEndAsync()
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $timedOut = $false
    $killAttempted = $false
    $observationError = $false
    $rootExited = $false
    $rootStateKnown = $true
    $deadlineMilliseconds = [long]$TimeoutSeconds * 1000
    $nextProgressMilliseconds = 45000L
    while ($true) {
        try { $rootExited = $process.HasExited; $rootStateKnown = $true }
        catch { $rootExited = $false; $rootStateKnown = $false; $observationError = $true }
        if ($rootStateKnown -and $rootExited -and $stdout.IsCompleted -and $stderr.IsCompleted) { break }
        $remaining = $deadlineMilliseconds - $watch.ElapsedMilliseconds
        if ($remaining -le 0) { break }
        if ($watch.ElapsedMilliseconds -ge $nextProgressMilliseconds) {
            Write-Host "TASK12C_${Label}_PROGRESS elapsedSeconds=$([int]$watch.Elapsed.TotalSeconds)"
            $nextProgressMilliseconds += 45000
        }
        $waitMilliseconds = [int][Math]::Min(45000L, [Math]::Max(1L, $remaining))
        if ($rootStateKnown -and -not $rootExited) {
            try { [void]$process.WaitForExit($waitMilliseconds) }
            catch { $rootStateKnown = $false; $observationError = $true }
        } else {
            Start-Sleep -Milliseconds ([Math]::Min(50, $waitMilliseconds))
        }
    }
    if (-not ($rootExited -and $stdout.IsCompleted -and $stderr.IsCompleted)) {
        $timedOut = $true
        try { $rootExited = $process.HasExited; $rootStateKnown = $true }
        catch { $rootExited = $false; $rootStateKnown = $false; $observationError = $true }
        if ($rootStateKnown -and -not $rootExited -and -not $killAttempted) {
            $killAttempted = $true
            try { $process.Kill($true) }
            catch { $observationError = $true }
        }
        $observationDeadline = $watch.ElapsedMilliseconds + 5000L
        while ($watch.ElapsedMilliseconds -lt $observationDeadline) {
            try { $rootExited = $process.HasExited; $rootStateKnown = $true }
            catch { $rootExited = $false; $rootStateKnown = $false; $observationError = $true }
            if ($rootStateKnown -and $rootExited -and $stdout.IsCompleted -and $stderr.IsCompleted) { break }
            $remaining = $observationDeadline - $watch.ElapsedMilliseconds
            if ($rootStateKnown -and -not $rootExited) {
                try { [void]$process.WaitForExit([int][Math]::Min(50L, [Math]::Max(1L, $remaining))) }
                catch { $rootStateKnown = $false; $observationError = $true }
            } else {
                Start-Sleep -Milliseconds ([int][Math]::Min(50L, [Math]::Max(1L, $remaining)))
            }
        }
    }
    $stdoutSettled = $stdout.Status -eq [Threading.Tasks.TaskStatus]::RanToCompletion
    $stderrSettled = $stderr.Status -eq [Threading.Tasks.TaskStatus]::RanToCompletion
    $outputSettled = $stdoutSettled -and $stderrSettled
    $cleanupObserved = $rootStateKnown -and $rootExited -and $outputSettled -and -not $observationError
    $stdoutText = ''
    $stderrText = ''
    if ($stdoutSettled) {
        try { $stdoutText = $stdout.GetAwaiter().GetResult() }
        catch { $stdoutSettled = $false; $outputSettled = $false; $cleanupObserved = $false; $observationError = $true }
    }
    if ($stderrSettled) {
        try { $stderrText = $stderr.GetAwaiter().GetResult() }
        catch { $stderrSettled = $false; $outputSettled = $false; $cleanupObserved = $false; $observationError = $true }
    }
    $exitCode = $null
    if ($rootStateKnown -and $rootExited) {
        try { $exitCode = $process.ExitCode }
        catch { $cleanupObserved = $false; $observationError = $true }
    }
    $elapsedSeconds = [Math]::Round($watch.Elapsed.TotalSeconds, 3)
    if ($rootStateKnown -and $rootExited -and $stdout.IsCompleted -and $stderr.IsCompleted) {
        try { $stdout.Dispose() } catch { $cleanupObserved = $false; $observationError = $true }
        try { $stderr.Dispose() } catch { $cleanupObserved = $false; $observationError = $true }
        try { $process.Dispose() } catch { $cleanupObserved = $false; $observationError = $true }
    }
    [IO.File]::WriteAllText($StdoutPath, $stdoutText, [Text.UTF8Encoding]::new($false))
    [IO.File]::WriteAllText($StderrPath, $stderrText, [Text.UTF8Encoding]::new($false))
    [pscustomobject]@{
        ExitCode = $exitCode
        TimedOut = $timedOut
        KillAttempted = $killAttempted
        RootExitObserved = $rootStateKnown -and $rootExited
        CleanupObserved = $cleanupObserved
        OutputSettled = $outputSettled
        ObservationError = $observationError
        ElapsedSeconds = $elapsedSeconds
    }
}

function Get-FileIdentityMap([string[]]$Paths) {
    $result = [ordered]@{}
    foreach ($path in $Paths) {
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Task12c owned file is missing: $path" }
        $relative = [IO.Path]::GetRelativePath($WorktreeRoot, $path).Replace('\', '/')
        $result[$relative] = [ordered]@{ bytes = (Get-Item -LiteralPath $path).Length; sha256 = Get-Sha256 $path }
    }
    $result
}

function Invoke-Compile {
    $sourceIdentity = Get-SourceIdentity
    foreach ($path in @($BuildRoot, $ArtifactRoot)) {
        Assert-ContainedPath $path $WorktreeRoot
        [void](New-Item -ItemType Directory -Force -Path $path)
    }
    $msvc = Import-X64MsvcEnvironment
    $cmake = (Get-Command cmake.exe -ErrorAction Stop).Source
    $cl = (Get-Command cl.exe -ErrorAction Stop).Source
    $nmake = (Get-Command nmake.exe -ErrorAction Stop).Source
    $versionLog = Join-Path $ArtifactRoot 'tool-versions.txt'
    $versionLines = @(
        "cmake=$cmake", (& $cmake --version | Select-Object -First 1),
        "cl=$cl", (& $cl /Bv 2>&1 | Out-String).Trim(),
        "nmake=$nmake", (& $nmake /? 2>&1 | Select-Object -First 2 | Out-String).Trim()
    )
    [IO.File]::WriteAllLines($versionLog, $versionLines, [Text.UTF8Encoding]::new($false))

    $lockedOff = @(
        'GGML_BACKEND_DL','GGML_CPU','GGML_OPENMP','GGML_OPENMP_FETCH','GGML_CPU_KLEIDIAI',
        'GGML_CCACHE','GGML_NATIVE','GGML_LTO','GGML_ACCELERATE','GGML_BLAS','GGML_LLAMAFILE',
        'GGML_CANN','GGML_CUDA','GGML_ET','GGML_HIP','GGML_METAL','GGML_MUSA','GGML_RPC',
        'GGML_VIRTGPU','GGML_VIRTGPU_BACKEND','GGML_SYCL','GGML_VULKAN','GGML_WEBGPU',
        'GGML_ZDNN','GGML_OPENCL','GGML_HEXAGON','GGML_ZENDNN','GGML_OPENVINO',
        'GGML_BUILD_TESTS','GGML_BUILD_EXAMPLES'
    )
    $configureArguments = @('-S', $NativeSource, '-B', $BuildRoot, '-G', 'NMake Makefiles',
        '-DCMAKE_BUILD_TYPE=Release', "-DLLAMA_SOURCE_DIR=$SourceRoot", '-DBUILD_SHARED_LIBS=OFF',
        '-DFETCHCONTENT_FULLY_DISCONNECTED=ON') + ($lockedOff | ForEach-Object { "-D$_=OFF" })
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $configureOut = Join-Path $ArtifactRoot 'configure.stdout.log'
    $configureErr = Join-Path $ArtifactRoot 'configure.stderr.log'
    $configure = Invoke-BoundedTool $cmake $configureArguments 600 $configureOut $configureErr 'CONFIGURE'
    Get-Content -Raw $configureOut
    Get-Content -Raw $configureErr
    if ($configure.TimedOut -or -not $configure.CleanupObserved -or $configure.ExitCode -ne 0) {
        throw "Task12c configure failed: exit=$($configure.ExitCode) timeout=$($configure.TimedOut) killAttempted=$($configure.KillAttempted) rootExitObserved=$($configure.RootExitObserved) outputSettled=$($configure.OutputSettled) observationError=$($configure.ObservationError) cleanupObserved=$($configure.CleanupObserved)"
    }

    $remaining = [Math]::Floor(600 - $watch.Elapsed.TotalSeconds)
    if ($remaining -le 0) { throw 'Task12c configure consumed the compile budget.' }
    $buildOut = Join-Path $ArtifactRoot 'build.stdout.log'
    $buildErr = Join-Path $ArtifactRoot 'build.stderr.log'
    $build = Invoke-BoundedTool $cmake @('--build', $BuildRoot, '--target', 'WhisperDesk.Edit.TemplateTests', '--verbose') $remaining $buildOut $buildErr 'BUILD'
    Get-Content -Raw $buildOut
    Get-Content -Raw $buildErr
    if ($build.TimedOut -or -not $build.CleanupObserved -or $build.ExitCode -ne 0) {
        throw "Task12c build failed: exit=$($build.ExitCode) timeout=$($build.TimedOut) killAttempted=$($build.KillAttempted) rootExitObserved=$($build.RootExitObserved) outputSettled=$($build.OutputSettled) observationError=$($build.ObservationError) cleanupObserved=$($build.CleanupObserved)"
    }

    $executable = Join-Path $BuildRoot 'WhisperDesk.Edit.TemplateTests.exe'
    if (-not (Test-Path -LiteralPath $executable -PathType Leaf)) { throw 'Task12c fixture executable was not produced.' }
    $buildOutputs = [ordered]@{}
    Get-ChildItem -LiteralPath $BuildRoot -Recurse -File | Where-Object Extension -in '.exe', '.lib' | Sort-Object FullName | ForEach-Object {
        $relative = [IO.Path]::GetRelativePath($BuildRoot, $_.FullName).Replace('\', '/')
        $buildOutputs[$relative] = [ordered]@{ bytes = $_.Length; sha256 = Get-Sha256 $_.FullName }
    }
    $manifest = [ordered]@{
        schema = 'task-12c-accepted-build-v1'
        source = $sourceIdentity
        toolchain = [ordered]@{ visualStudio = $msvc; versionsSha256 = Get-Sha256 $versionLog }
        options = [ordered]@{ generator = 'NMake Makefiles'; buildType = 'Release'; runtime = 'MultiThreaded'; lockedOff = $lockedOff }
        runner = [ordered]@{
            configure = [ordered]@{ exitCode = $configure.ExitCode; timedOut = $configure.TimedOut; killAttempted = $configure.KillAttempted; rootExitObserved = $configure.RootExitObserved; outputSettled = $configure.OutputSettled; observationError = $configure.ObservationError; cleanupObserved = $configure.CleanupObserved; elapsedSeconds = $configure.ElapsedSeconds }
            build = [ordered]@{ exitCode = $build.ExitCode; timedOut = $build.TimedOut; killAttempted = $build.KillAttempted; rootExitObserved = $build.RootExitObserved; outputSettled = $build.OutputSettled; observationError = $build.ObservationError; cleanupObserved = $build.CleanupObserved; elapsedSeconds = $build.ElapsedSeconds }
        }
        inputs = Get-FileIdentityMap $OwnedNativeFiles
        template = [ordered]@{ bytes = 7755; sha256 = $ExpectedTemplateSha256 }
        executable = [ordered]@{ path = $executable; bytes = (Get-Item -LiteralPath $executable).Length; sha256 = Get-Sha256 $executable }
        outputs = $buildOutputs
        logs = [ordered]@{
            configureStdout = Get-Sha256 $configureOut; configureStderr = Get-Sha256 $configureErr
            buildStdout = Get-Sha256 $buildOut; buildStderr = Get-Sha256 $buildErr
        }
        elapsedSeconds = [Math]::Round($watch.Elapsed.TotalSeconds, 3)
    }
    [IO.File]::WriteAllText($ManifestPath, ($manifest | ConvertTo-Json -Depth 20), [Text.UTF8Encoding]::new($false))
    Write-Output "TASK12C_COMPILE result=PASS executableSha256=$($manifest.executable.sha256) manifestSha256=$(Get-Sha256 $ManifestPath)"
}

function Invoke-BoundedFixture([string]$Executable, [string]$WorkingDirectory) {
    $process = $null; $outRead = $null; $errRead = $null; $outHash = $null; $errHash = $null
    $outBuffer = [byte[]]::new(1024); $errBuffer = [byte[]]::new(1024)
    $outKept = [Collections.Generic.List[byte]]::new(); $errKept = [Collections.Generic.List[byte]]::new()
    $outTotal = 0L; $errTotal = 0L; $outDone = $false; $errDone = $false
    $outReadError = $false; $errReadError = $false; $observationError = $false
    $rootExited = $false; $rootStateKnown = $true; $killAttempted = $false; $timedOut = $false
    $exitCode = $null; $stdoutDigest = $null; $stderrDigest = $null
    $watch = [Diagnostics.Stopwatch]::StartNew()
    try {
        $info = [Diagnostics.ProcessStartInfo]::new()
        $info.FileName = $Executable
        $info.WorkingDirectory = $WorkingDirectory
        $info.UseShellExecute = $false
        $info.CreateNoWindow = $true
        $info.RedirectStandardOutput = $true
        $info.RedirectStandardError = $true
        $info.Environment.Clear()
        $taskHome = Join-Path $ArtifactRoot 'home'
        $taskTemp = Join-Path $ArtifactRoot 'temp'
        [void](New-Item -ItemType Directory -Force -Path $taskHome, $taskTemp)
        foreach ($entry in ([ordered]@{
            SystemRoot=$env:SystemRoot; windir=$env:windir; ComSpec=$env:ComSpec; SystemDrive=$env:SystemDrive
            TEMP=$taskTemp; TMP=$taskTemp; USERPROFILE=$taskHome; HOME=$taskHome
            APPDATA=(Join-Path $taskHome 'AppData\Roaming'); LOCALAPPDATA=(Join-Path $taskHome 'AppData\Local')
        }).GetEnumerator()) { $info.Environment[$entry.Key] = $entry.Value }

        $outHash = [Security.Cryptography.IncrementalHash]::CreateHash([Security.Cryptography.HashAlgorithmName]::SHA256)
        $errHash = [Security.Cryptography.IncrementalHash]::CreateHash([Security.Cryptography.HashAlgorithmName]::SHA256)
        $process = [Diagnostics.Process]::Start($info)
        $outRead = $process.StandardOutput.BaseStream.ReadAsync($outBuffer, 0, $outBuffer.Length)
        $errRead = $process.StandardError.BaseStream.ReadAsync($errBuffer, 0, $errBuffer.Length)
        $observationDeadline = $null
        while ($true) {
            if (-not $outDone -and $null -ne $outRead -and $outRead.IsCompleted) {
                try {
                    $count = $outRead.GetAwaiter().GetResult()
                    if ($count -eq 0) { $outDone = $true } else {
                        try { $outHash.AppendData($outBuffer, 0, $count) } catch { $observationError = $true }
                        $outTotal += $count
                        $keep = [Math]::Min($count, 8192 - $outKept.Count)
                        for ($index = 0; $index -lt $keep; $index++) { $outKept.Add($outBuffer[$index]) }
                        try { $outRead = $process.StandardOutput.BaseStream.ReadAsync($outBuffer, 0, $outBuffer.Length) }
                        catch { $outReadError = $true; $outDone = $true; $observationError = $true }
                    }
                } catch { $outReadError = $true; $outDone = $true; $observationError = $true }
            }
            if (-not $errDone -and $null -ne $errRead -and $errRead.IsCompleted) {
                try {
                    $count = $errRead.GetAwaiter().GetResult()
                    if ($count -eq 0) { $errDone = $true } else {
                        try { $errHash.AppendData($errBuffer, 0, $count) } catch { $observationError = $true }
                        $errTotal += $count
                        $keep = [Math]::Min($count, 8192 - $errKept.Count)
                        for ($index = 0; $index -lt $keep; $index++) { $errKept.Add($errBuffer[$index]) }
                        try { $errRead = $process.StandardError.BaseStream.ReadAsync($errBuffer, 0, $errBuffer.Length) }
                        catch { $errReadError = $true; $errDone = $true; $observationError = $true }
                    }
                } catch { $errReadError = $true; $errDone = $true; $observationError = $true }
            }
            try { $rootExited = $process.HasExited; $rootStateKnown = $true }
            catch { $rootExited = $false; $rootStateKnown = $false; $observationError = $true }
            if ($rootStateKnown -and $rootExited -and $outDone -and $errDone) { break }
            if ($null -eq $observationDeadline -and $watch.ElapsedMilliseconds -ge 15000) {
                $timedOut = $true
                try { $rootExited = $process.HasExited; $rootStateKnown = $true }
                catch { $rootExited = $false; $rootStateKnown = $false; $observationError = $true }
                if ($rootStateKnown -and -not $rootExited -and -not $killAttempted) {
                    $killAttempted = $true
                    try { $process.Kill($true) } catch { $observationError = $true }
                }
                $observationDeadline = $watch.ElapsedMilliseconds + 5000L
            }
            if ($null -ne $observationDeadline -and $watch.ElapsedMilliseconds -ge $observationDeadline) { break }
            Start-Sleep -Milliseconds 10
        }
        if ($rootStateKnown -and $rootExited) {
            try { $exitCode = $process.ExitCode } catch { $observationError = $true }
        }
    } catch {
        $observationError = $true
        if ($null -ne $process) {
            try { $rootExited = $process.HasExited; $rootStateKnown = $true }
            catch { $rootExited = $false; $rootStateKnown = $false }
            if ($rootStateKnown -and -not $rootExited -and -not $killAttempted) {
                $killAttempted = $true
                try { $process.Kill($true) } catch { }
            }
            $remainingObservation = [Math]::Max(0L, 20000L - $watch.ElapsedMilliseconds)
            $observationDeadline = $watch.ElapsedMilliseconds + [Math]::Min(5000L, $remainingObservation)
            $readsTerminal = ($null -eq $outRead -or $outRead.IsCompleted) -and ($null -eq $errRead -or $errRead.IsCompleted)
            while (-not ($rootStateKnown -and $rootExited -and $readsTerminal) -and
                    $watch.ElapsedMilliseconds -lt $observationDeadline) {
                try { $rootExited = $process.HasExited; $rootStateKnown = $true }
                catch { $rootExited = $false; $rootStateKnown = $false }
                $readsTerminal = ($null -eq $outRead -or $outRead.IsCompleted) -and ($null -eq $errRead -or $errRead.IsCompleted)
                if (-not ($rootStateKnown -and $rootExited -and $readsTerminal)) { Start-Sleep -Milliseconds 10 }
            }
            if ($rootStateKnown -and $rootExited) { try { $exitCode = $process.ExitCode } catch { } }
        }
    } finally {
        if ($null -ne $outHash) {
            try { $stdoutDigest = [Convert]::ToHexString($outHash.GetHashAndReset()).ToLowerInvariant() }
            catch { $observationError = $true }
            try { $outHash.Dispose() } catch { $observationError = $true }
        }
        if ($null -ne $errHash) {
            try { $stderrDigest = [Convert]::ToHexString($errHash.GetHashAndReset()).ToLowerInvariant() }
            catch { $observationError = $true }
            try { $errHash.Dispose() } catch { $observationError = $true }
        }
        $readsTerminal = ($null -eq $outRead -or $outRead.IsCompleted) -and ($null -eq $errRead -or $errRead.IsCompleted)
        if ($null -ne $process -and $rootStateKnown -and $rootExited -and $readsTerminal) {
            if ($null -ne $outRead -and $outRead.IsCompleted) {
                try { $outRead.Dispose() } catch { $observationError = $true }
            }
            if ($null -ne $errRead -and $errRead.IsCompleted) {
                try { $errRead.Dispose() } catch { $observationError = $true }
            }
            try { $process.Dispose() } catch { $observationError = $true }
        }
    }
    $outputSettled = $outDone -and $errDone -and -not $outReadError -and -not $errReadError
    $cleanupObserved = $rootStateKnown -and $rootExited -and $outputSettled -and -not $observationError
    $stdoutBytes = $outKept.ToArray(); $stderrBytes = $errKept.ToArray()
    try { $stdoutText = if ($outTotal -le 8192) { [Text.UTF8Encoding]::new($false, $true).GetString($stdoutBytes) } else { $null } }
    catch { $stdoutText = $null; $observationError = $true; $cleanupObserved = $false }
    try { $stderrText = if ($errTotal -le 8192) { [Text.UTF8Encoding]::new($false, $true).GetString($stderrBytes) } else { $null } }
    catch { $stderrText = $null; $observationError = $true; $cleanupObserved = $false }
    [pscustomobject]@{
        ExitCode = $exitCode
        TimedOut = $timedOut
        KillAttempted = $killAttempted
        RootExitObserved = $rootStateKnown -and $rootExited
        CleanupObserved = $cleanupObserved
        OutputSettled = $outputSettled
        ObservationError = $observationError
        StdoutBytes = $outTotal; StderrBytes = $errTotal
        StdoutSha256 = $stdoutDigest; StderrSha256 = $stderrDigest
        Stdout = $stdoutText; Stderr = $stderrText
    }
}

function Invoke-Render {
    $sourceIdentity = Get-SourceIdentity
    if (-not (Test-Path -LiteralPath $ManifestPath -PathType Leaf)) { throw 'No accepted Task12c compile manifest exists.' }
    $manifest = Get-Content -Raw -LiteralPath $ManifestPath | ConvertFrom-Json -Depth 20
    if ($manifest.schema -ne 'task-12c-accepted-build-v1' -or $manifest.source.commit -ne $sourceIdentity.commit) {
        throw 'Accepted Task12c source identity does not match.'
    }
    $sourcePathProperty = $manifest.source.PSObject.Properties['path']
    if ($null -eq $sourcePathProperty -or -not ($sourcePathProperty.Value -is [string]) -or
        [string]::IsNullOrWhiteSpace([string]$sourcePathProperty.Value)) {
        throw 'Accepted Task12c source path is missing.'
    }
    try {
        $recordedSource = [IO.Path]::TrimEndingDirectorySeparator(
            [IO.Path]::GetFullPath([string]$sourcePathProperty.Value))
        $expectedSource = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($SourceRoot))
    } catch {
        throw 'Accepted Task12c source path is malformed.'
    }
    if (-not [string]::Equals($recordedSource, $expectedSource, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Accepted Task12c source path does not match.'
    }
    $currentInputs = Get-FileIdentityMap $OwnedNativeFiles
    foreach ($property in $currentInputs.GetEnumerator()) {
        $accepted = $manifest.inputs.($property.Key)
        if ($null -eq $accepted -or $accepted.sha256 -ne $property.Value.sha256 -or $accepted.bytes -ne $property.Value.bytes) {
            throw "Accepted Task12c input identity does not match: $($property.Key)"
        }
    }
    $executablePathProperty = $manifest.executable.PSObject.Properties['path']
    if ($null -eq $executablePathProperty -or -not ($executablePathProperty.Value -is [string]) -or
        [string]::IsNullOrWhiteSpace([string]$executablePathProperty.Value)) {
        throw 'Accepted Task12c executable path is missing.'
    }
    try {
        $recordedExecutable = [IO.Path]::GetFullPath([string]$executablePathProperty.Value)
        $executable = [IO.Path]::GetFullPath((Join-Path $BuildRoot 'WhisperDesk.Edit.TemplateTests.exe'))
    } catch {
        throw 'Accepted Task12c executable path is malformed.'
    }
    if (-not [string]::Equals($recordedExecutable, $executable, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Accepted Task12c executable path does not match.'
    }
    if (-not (Test-Path -LiteralPath $executable -PathType Leaf) -or
        (Get-Sha256 $executable) -ne $manifest.executable.sha256 -or
        (Get-Item -LiteralPath $executable).Length -ne $manifest.executable.bytes) {
        throw 'Accepted Task12c executable identity does not match.'
    }
    $runDirectory = Join-Path $ArtifactRoot 'run'
    Assert-ContainedPath $runDirectory $ArtifactRoot
    [void](New-Item -ItemType Directory -Force -Path $runDirectory)
    $result = Invoke-BoundedFixture $executable $runDirectory
    $summaryResult = $null; $summaryTotal = $null; $summaryFailed = $null
    $summaryIds = [Collections.Generic.List[int]]::new()
    $finiteSummary = $null
    $summaryMatch = [regex]::Match(
        [string]$result.Stdout,
        '\ATASK12C_TEMPLATE_TESTS result=(PASS|FAIL) total=([0-9]{1,3}) failed=([0-9]{1,3})(?: ids=([0-9]{1,3}(?:,[0-9]{1,3})*))?\r?\n\z',
        [Text.RegularExpressions.RegexOptions]::CultureInvariant)
    $finiteOutput = $summaryMatch.Success
    if ($finiteOutput) {
        $parsedTotal = 0; $parsedFailed = 0
        $finiteOutput = [int]::TryParse($summaryMatch.Groups[2].Value, [ref]$parsedTotal) -and
            [int]::TryParse($summaryMatch.Groups[3].Value, [ref]$parsedFailed) -and
            $parsedTotal -gt 0 -and $parsedFailed -ge 0 -and $parsedFailed -le $parsedTotal
        if ($finiteOutput -and $summaryMatch.Groups[4].Success) {
            foreach ($idText in $summaryMatch.Groups[4].Value.Split(',')) {
                $parsedId = 0
                if (-not [int]::TryParse($idText, [ref]$parsedId) -or $parsedId -lt 1 -or
                    $parsedId -gt $parsedTotal -or $summaryIds.Contains($parsedId)) {
                    $finiteOutput = $false
                    break
                }
                $summaryIds.Add($parsedId)
            }
        }
        $summaryResult = $summaryMatch.Groups[1].Value
        $finiteOutput = $finiteOutput -and
            (($summaryResult -eq 'PASS' -and $parsedFailed -eq 0 -and $summaryIds.Count -eq 0 -and
                    -not $summaryMatch.Groups[4].Success) -or
                ($summaryResult -eq 'FAIL' -and $parsedFailed -gt 0 -and
                    $summaryIds.Count -eq $parsedFailed))
        if ($finiteOutput) {
            $summaryTotal = $parsedTotal
            $summaryFailed = $parsedFailed
            $finiteSummary = "TASK12C_TEMPLATE_TESTS result=$summaryResult total=$summaryTotal failed=$summaryFailed"
            if ($summaryIds.Count -gt 0) { $finiteSummary += " ids=$($summaryIds -join ',')" }
        } else {
            $summaryResult = $null; $summaryIds.Clear()
        }
    }
    $evidence = [ordered]@{
        schema='task-12c-render-evidence-v1'; executableSha256=$manifest.executable.sha256
        exitCode=$result.ExitCode; timedOut=$result.TimedOut; killAttempted=$result.KillAttempted
        rootExitObserved=$result.RootExitObserved; outputSettled=$result.OutputSettled
        observationError=$result.ObservationError; cleanupObserved=$result.CleanupObserved
        stdoutBytes=$result.StdoutBytes; stdoutSha256=$result.StdoutSha256
        stderrBytes=$result.StderrBytes; stderrSha256=$result.StderrSha256; finiteOutput=$finiteOutput
        fixtureResult=$summaryResult; total=$summaryTotal; failed=$summaryFailed; ids=@($summaryIds)
    }
    $renderEvidence = Join-Path $ArtifactRoot 'render-evidence.json'
    [IO.File]::WriteAllText($renderEvidence, ($evidence | ConvertTo-Json -Depth 10), [Text.UTF8Encoding]::new($false))
    if ($finiteOutput) { Write-Output $finiteSummary }
    if ($result.TimedOut -or -not $result.CleanupObserved -or $result.ExitCode -ne 0 -or
        -not $finiteOutput -or $result.StderrBytes -ne 0) {
        throw "Task12c render failed: exit=$($result.ExitCode) timeout=$($result.TimedOut) cleanupObserved=$($result.CleanupObserved) finiteOutput=$finiteOutput"
    }
    Write-Output "TASK12C_RENDER result=PASS evidenceSha256=$(Get-Sha256 $renderEvidence)"
}

$savedEnvironment = [Environment]::GetEnvironmentVariables('Process')
try {
    if ($Mode -eq 'Compile') { Invoke-Compile } else { Invoke-Render }
} finally {
    foreach ($key in [Environment]::GetEnvironmentVariables('Process').Keys) {
        [Environment]::SetEnvironmentVariable([string]$key, $null, 'Process')
    }
    foreach ($entry in $savedEnvironment.GetEnumerator()) {
        [Environment]::SetEnvironmentVariable([string]$entry.Key, [string]$entry.Value, 'Process')
    }
}
