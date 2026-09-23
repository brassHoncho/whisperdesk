# Voice Edit runtime recovery

The Voice Edit native helper is pinned to llama.cpp commit
`5266f24da75dc449bd56cbed7addb9c8e4a6a73e` from
`https://github.com/ggml-org/llama.cpp.git`. The recovered checkout is
`.tools/llama-src-v0.4.0`, detached at that commit with clean Git status. The
renderer fixture pin is
`0e609257ee466e798e94679721e68a3093794e7fd356110f00d43cbb2eda93e6`.

The recovered Qwen model is `.tools/models/Qwen3.5-2B-Q4_K_M.gguf`: 1,270,808,448
bytes and SHA-256
`516a5ce4d26131c7e8278b57fa3ee877ca85c98a8a2bbe8ff0fd52aa8cc4322b`. The
archive model directory has no adjacent Qwen license or model-card file. The
llama.cpp tree contains its root MIT license and vendor license files; the
complete transitive notice closure remains unfinished release-readiness work.

If Git reports an ownership warning, use a process-scoped safe-directory
exception and do not change global Git configuration:

```powershell
$WorktreeRoot = (Get-Location).Path
$SourceRoot = Join-Path $WorktreeRoot '.tools/llama-src-v0.4.0'
$env:GIT_CONFIG_COUNT = '1'
$env:GIT_CONFIG_KEY_0 = 'safe.directory'
$env:GIT_CONFIG_VALUE_0 = [IO.Path]::GetFullPath($SourceRoot)
```

`test-local-edit-native.ps1` uses explicit phases. `Setup` returns a private
runtime setup record and SHA-256, including its approved physical root and
security attributes. `Compile` consumes those values, builds the pinned native
targets plus managed tests, and returns an accepted build record and SHA-256.
Pass the accepted build record and its hash to `Managed`, `Native`, `SyntheticSmoke`,
`Synthetic`, and `RealModel`. `ModelPath` is accepted only by `RealModel` and
`PreparePreview`, and must be an absolute path to the pinned model.

```powershell
$WorktreeRoot = (Get-Location).Path
$Script = Join-Path $WorktreeRoot 'native-v3/scripts/test-local-edit-native.ps1'
$null = & $Script -Mode Setup
$Setup = '<private-runtime-setup-record-path-from-Setup>'
$SetupSha = '<private-runtime-setup-record-sha256-from-Setup>'
$null = & $Script -Mode Compile -PrivateRuntimeSetupRecord $Setup -PrivateRuntimeSetupRecordSha256 $SetupSha
$Record = '<accepted-build-record-path-from-Compile>'
$RecordSha = '<accepted-build-record-sha256-from-Compile>'
& $Script -Mode Managed -AcceptedBuildRecord $Record -AcceptedBuildRecordSha256 $RecordSha
& $Script -Mode Native -AcceptedBuildRecord $Record -AcceptedBuildRecordSha256 $RecordSha
& $Script -Mode SyntheticSmoke -AcceptedBuildRecord $Record -AcceptedBuildRecordSha256 $RecordSha
& $Script -Mode Synthetic -AcceptedBuildRecord $Record -AcceptedBuildRecordSha256 $RecordSha
& $Script -Mode RealModel -AcceptedBuildRecord $Record -AcceptedBuildRecordSha256 $RecordSha -ModelPath ([IO.Path]::GetFullPath((Join-Path $WorktreeRoot '.tools/models/Qwen3.5-2B-Q4_K_M.gguf')))
```

`build-voice-edit-preview.ps1` is the candidate wrapper. It requires
`-AcceptedBuildRecord`, `-AcceptedBuildRecordSha256`, `-ModelPath`,
`-RuntimeInputs`, and `-PythonExecutable`. It runs `PreparePreview`, copies the
typed descriptor into a fresh candidate directory, verifies its supplied hash,
and builds with `WhisperDeskVoiceEditEngineeringPreview=true`,
`WindowsPackageType=None`, `WhisperDeskVoiceEditDescriptor`, and
`WhisperDeskVoiceEditDescriptorSha256`. The typed descriptor carries the
validated private physical root identity and model path; the App performs no
ambient runtime or model discovery and no old machine-specific constants are
compiled into Core.

Verified so far are the eight native groups, 152 managed tests, 38 synthetic
tests plus one synthetic smoke test, 72 Core composition/session tests, and one
fixed-Qwen CPU grammar case. The illustrative fixed grammar case took about
29 seconds on CPU; that is an observation, not a performance acceptance.
The actual public composition/session smoke passed the golden correction,
invalidation, immediate cancellation, close/reject, and disposal checks. The
Windows suite has 366 passing tests, and all 18 Voice Edit App flow tests pass.
Two valid build configurations and six invalid capability/descriptor combinations
were checked. The Release candidate built with zero warnings and errors but has
not been launched.

For a manual source check, launch the fresh candidate’s `Launch Voice Edit
preview.cmd` with its disposable data root. After startup completes, go to
**Dictate** and choose **Local edit preview (development)** (automation name:
**Open local edit development preview**). Enter harmless text in **Source text**,
enter an instruction in **Edit instruction**, and select **Generate preview**.
Confirm that a candidate appears only after generation settles; changing either
input invalidates it, and **Cancel** clears it. **Copy preview** is an explicit
clipboard action. Do not expect selected-text Apply/Undo or insertion into
another application; that workflow remains outside this preview.

The old machine composition has been replaced. Selected-text authority, Apply/Undo,
Qwen licensing evidence and complete llama.cpp/ggml transitive notices remain
unfinished. Active
user-test binaries and existing test builds remain unchanged; do not copy this
new candidate into an old package. The candidate is an unpackaged engineering
preview and has not passed launch, clipboard, or full Windows desktop
acceptance.
