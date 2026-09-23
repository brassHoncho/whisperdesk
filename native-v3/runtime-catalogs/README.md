# VAD runtime catalogs

This directory contains the independently reviewed, deliberately admitted engineering-preview VAD catalog pair. Admission permits only the exact Debug engineering profile described below; it does not provide public composition, native Host launch, App wiring, packaging, redistribution, production approval, or Store claims.

## Selected current `vad-dev-preview-v1` input

- Delivery channel: `engineering-preview`
- Reviewed source acceptance: `d78e019172247a50378ea27193e2250d031f6572`
- Build base: `d78e019172247a50378ea27193e2250d031f6572`
- Independent review SHA256: `8defe293bf80ab5b374ea13396224e212e5c6546922a251194525dae06aee783`
- Manifest SHA256: `248a8292fa335d1d349187dd6a379b72ae42bbc4facc7d0239a72934113356a0` (`38626` bytes, `207` entries, `101244952` payload bytes)
- Approval SHA256: `43fb68160edd323f812d5e1bac9862d10b73b6c50c4029c7708205883664582b` (`1119` bytes)
- Provenance evidence: `.superpowers/sdd/OVERHAUL/task-16e3p2c1-provenance.md`, SHA256 `52fcb6e9a99687c79a7a6f2eb89f3726c8ede9cae5b06b9bcd2044cd319eb9da`
- Recipe: `task-16e3p2c1-publish-stage-v1`
- SDK: `10.0.401`
- Compiler fingerprint: `89c788f615634094cc441593d167d9fba9a9f049a5d1ddea87d4fde222d6f42c`
- Runtime/package versions: .NET runtime `10.0.12`, ONNX Runtime `1.30.0`, System.Numerics.Tensors `9.0.0`

The selected manifest, approval envelope, provenance, and compiler identity were independently accepted for this engineering admission. Builds do not create, promote, overwrite, or refresh any of those bytes or pins.

## Historical catalog lineage

Before this deliberate refresh, the same profile referred to the historical Task 16c pair: manifest `6656067ba392e8804b2c544d6884d665170f6571f915b90b9d47a6e39ab4a8ed` (`38626` bytes, `207` entries, `101242904` payload bytes), approval `8580c72dfdefb98b8e1e25ca2ba9da5521b3982dfc406e0ef9421d2df0d56f46`, source acceptance `d47a81eebc6fb1ca5f62ad481bcdf574c395f393`, build base `89ba07f6ca011b816ff852c0257ae04b6fa2a7b6`, and review `5557ab39455c5186fcbabb87e54dbce45bb30211eb4699f40d98ceb205c6945e`. Its SDK version and compiler fingerprint were not recorded and remained `null`. That historical identity and evidence remain preserved in Git and the task baseline; they are not rewritten as evidence for the current pair.

The following invocations are the recorded historical Task 16c candidate build, not the recipe for the selected current pair. The workspace prefix may be changed only when clearly labelled as path normalization:

```text
.tools/dotnet/dotnet.exe publish native-v3/src/WhisperDesk.VadHost/WhisperDesk.VadHost.csproj --artifacts-path .tools/task-16c-artifacts --no-restore -c Release -o .tools/task-16c-publish -m:1
.tools/dotnet/dotnet.exe publish native-v3/tests/WhisperDesk.VadHost.Tests/Helper/WhisperDesk.VadHost.TestHelper.csproj --artifacts-path .tools/task-16c-artifacts --no-restore -c Release -o .tools/task-16c-helper-publish -m:1
C:\Python314\python.exe native-v3/tools/stage_vad_runtime.py --publish .tools/task-16c-publish --task-root .tools/task-16c-stage-final --output .tools/task-16c-stage-final/accepted
```

`stage_vad_runtime.py` remains a candidate generator only. It writes a new/empty task root and never updates this directory or any compiled pin. A separate independent review and deliberate source decision must select exact candidate bytes.

The profile is selected only with `WhisperDeskVadCatalogProfile=vad-dev-preview-v1` in a Debug Core build. Empty, absent, or `none` embeds no catalog; Release cannot select the preview profile. This initial gate is not an App or package profile mapping.

## Limitations and future composition

The selected current closure is engineering-only. VC redistribution and release admission remain pending, and no public or production approval follows from embedding the pair. A later trusted application-base composition unit may map `sourceLayout` to the exact child `WhisperDesk.VadPreview`, containing `manifest.json` and `Runtime/Vad/...`. This catalog unit neither locates that directory nor grants permission to inspect, copy, validate, or launch it.
