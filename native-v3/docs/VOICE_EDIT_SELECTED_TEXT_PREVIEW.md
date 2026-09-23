# Selected-text Voice Edit engineering preview

This candidate connects the local Qwen edit model to a temporary native Windows
editor owned by WhisperDesk. Capture a selected passage, generate a preview,
explicitly Apply once, and optionally Undo once. Copy preview remains available.
The ordinary build and the previously delivered manual-test pack are unchanged.

This is an unpackaged, unsigned engineering candidate. It supports its own
temporary editor only. Selection in Notepad, Word, browsers, and other destinations
is still future implementation and acceptance work. Instructions are currently
typed; recording a spoken edit instruction is also unfinished.

## Try the candidate

Use the candidate's `Launch Voice Edit preview.cmd`. Close other WhisperDesk
instances first to avoid shortcut conflicts. This launcher uses a separate
`preview-data` directory. Do not replace the existing user-test launchers.

1. After startup, open **Dictate**, then **Local edit preview (development)**.
2. Choose **Start temporary editor**. Type or paste disposable text into that
   window, for example `Before. The meeting are at noon. After.` Select only
   `The meeting are at noon.` and return to the WhisperDesk dialog.
3. Choose **Capture selection**. Confirm the read-only captured source matches
   exactly. Enter `Correct the grammar.` and choose **Generate preview**.
4. Check the candidate before choosing **Apply once**. The selected passage
   should change to `The meeting is at noon.` and both surrounding sentences
   should remain intact. A second Apply is unavailable.
5. Without touching the editor, choose **Undo once**. The original passage should
   return, with the surrounding text preserved. A second Undo is unavailable.
6. Capture and generate again. Change the selected text or selection in the
   editor before Apply. Apply should report a stale selection and leave the
   document unchanged by WhisperDesk. Even changing text/selection back to its
   original state must invalidate the captured edit.
7. Confirm that changing the instruction clears the candidate. Cancel clears
   the preview and revokes the edit; another edit needs a fresh capture.
8. Close the temporary editor during generation. Copy of a successful candidate
   may remain available, but Apply and Undo must not operate on another window.

The temporary editor does not save documents. Copy text you want to keep before
closing the preview: closing it also closes its owned editor. A new capture
discards the previous Undo. There is no automatic focus restoration or insertion
into other applications. If the app cannot confirm an Apply or Undo result,
inspect the editor before doing anything else; the app disables further edits on
that connection and never retries an uncertain mutation.

Record PASS/FAIL/BLOCKED with the step, exact visible message, and whether text
outside the selection changed. No desktop automation has been used to execute
these steps; live window, focus, DPI, keyboard and accessibility checks remain
pending. Headless verification exercises the real protocol and transaction engine
without creating a window; it does not prove native control behavior.

## Build and evidence

Build the target with `native-v3/scripts/build-voice-edit-target.ps1 -RunTests`.
It emits a unique build directory and `voice-edit-target-inputs.json` containing
the target size/hash, native source hashes, compiler identity, protocol version,
and native contract-test execution flag. Record the JSON file's SHA-256.

Supply that absolute JSON path as `-TargetBuildRecord` and its independently
recorded hash as `-TargetBuildRecordSha256` to
`native-v3/scripts/build-voice-edit-preview.ps1`, together with the existing
model-runtime arguments documented in `VOICE_EDIT_RUNTIME_RECOVERY.md`.
The candidate includes an app-relative target executable and compiled size/hash
constants. Target input verification and the explicit
`WhisperDeskVoiceEditTargetEngineeringPreview=true` capability are required;
ordinary and packaged builds cannot enable it implicitly.

The target uses an authenticated current-user private pipe and verifies its
parent process. The managed client validates the child PID, creation time and
protocol greeting. Commands use strict bounded binary frames and monotonic
sequences. Capture returns a one-use token bound to the full bounded document,
selection and revision. Apply compares and mutates on the target UI thread,
observes the result, and returns a separate one-use Undo token. Text and selection
changes revoke authority, including changes that return to an earlier state.

The App flow owns the target, its held artifact, the captured selection and the
candidate identity. It rejects overlapping target operations, joins late startup
and mutation completion during close, and preserves an uncertain mutation result
instead of relabeling it as cancellation. This channel is independent of the
existing ordinary dictation insertion pipeline.

Verification covers native contract checks; strict managed wire tests; actual
owned headless capture/Apply/Undo including lost replies, Unicode and stale
selection; App flow identity/close races; and the App flow using the actual pinned
Qwen model and actual headless target. Build receipts and TRX files live under
`native-v3/artifacts/voice-edit-target` and the unique candidate directory.

Remaining work includes live native window acceptance, general destination
selection/replacement, spoken instructions, model/runtime notice closure,
performance and long-run corpus checks, production model delivery, and signed
packaging. Passing this cooperative-editor slice does not complete those gates.
