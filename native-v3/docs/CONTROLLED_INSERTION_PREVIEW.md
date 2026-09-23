# Controlled insertion engineering preview

This separate unpackaged build connects the native insertion pipeline to one owned classic Windows Edit field. It is a development checkpoint, not support for third-party applications or a release candidate. The ordinary app and MSIX builds keep production insertion disabled.

## Launch and first use

1. Open `Launch controlled insertion preview.cmd`. Its explicit engineering flag and isolated `preview-data` folder are required. Do not point it at existing WhisperDesk or legacy data.
2. Configure the microphone and local model using **Set up dictation**. If this bundle includes `preview-data/Models`, choose its model. Otherwise select your verified Nemotron model. The CPU speech runtime is bundled.
3. Clear **Enable grammar for automatic insertion**, then select **Save grammar settings**. An absent setting is insufficient. The unprepared grammar dependency cannot be used in this preview.
4. Select **Start controlled insertion target**. The app verifies the two engineering executables, launches a separate test editor, authenticates its identity, and starts the helper. This action does not focus the field.
5. Focus the test editor's single-line field yourself. Use the configured global recording shortcut, speak a harmless test sentence, then stop using that shortcut. The main window's Record button does not authorize insertion.
6. Inspect the editor and the app's insertion result. History and Copy preserve the original final transcript. A refusal or unconfirmed outcome is not proof that text was delivered; do not repeat automatically.

Closing the target cancels pending insertion. Starting another target requires another explicit click. Closing WhisperDesk stops its owned helper and target. The preview never selects another application, restores focus, changes the clipboard for insertion, or retries a dispatch.

## Manual acceptance checklist — pending

Record the observed result, Windows version, keyboard layout, and whether the action completed. Avoid private transcript text in engineering logs.

- Normal shortcut dictation into the focused empty controlled field: one insertion, original History/Copy unchanged, honest confirmation status.
- Existing text at a collapsed caret: boundary spacing respects saved cleanup preferences; a selection or unsupported state refuses.
- Focus another window before completion: no insertion into either a replacement target or the new foreground window.
- Close the target during capture, transcription, and preflight: pending insertion cancels; a fresh explicitly launched target works independently.
- Enable grammar during a recording: the engineering attempt is cancelled; new insertion requires saved Off again.
- Close WhisperDesk while the target/helper is active: no orphaned owned processes.
- Unicode sentence, shortcut hold/release, and microphone cancellation: no duplicate dispatch or clipboard change.

These live checks have not been performed by the build script or automated unit tests. Existing classic Edit/UIA safety checks remain strict and may refuse the target on an unverified Windows/provider configuration. A refusal must be investigated without weakening the target identity or focus checks.

## Rebuild

Run `native-v3/scripts/build-insertion-preview.ps1 -RunTests` first, then pass its directory to `native-v3/scripts/build-controlled-insertion-preview.ps1` with `-NativePreviewDirectory`, `-RuntimeInputs` (the reviewed speech input JSON), and `-PythonExecutable`. The script builds a fresh Release x64 app, stages verified speech assets, copies only the two hash-checked preview executables, and records source/artifact hashes. Model weights and user data are not copied by the build script.

The App requires `WhisperDeskInsertionEngineeringPreview=true` at compile time and rejects preview activation in ordinary builds. Engineering builds are rejected for MSIX packaging; package audits reject preview executable paths. No signing, installation, publication, or third-party target activation occurs.
