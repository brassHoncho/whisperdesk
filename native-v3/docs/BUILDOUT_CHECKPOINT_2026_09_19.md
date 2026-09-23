# Buildout checkpoint: UX now takes priority

The user attempted the frozen manual tests and could not discover how to record
or determine whether a model was already downloaded. The next work is the
`UX_IMPROVEMENT_PLAN.md` readiness and Dictate redesign. Do not overwrite the
delivered `ecfa5ed` test pack. Do not resume additional Voice Edit features ahead
of the ordinary recording UX. The full native buildout goal remains active.

The first UX implementation and evidence are now recorded in
`UX_IMPLEMENTATION_PROGRESS_2026_09_19.md`. Read it before resuming work: fixed-path
model discovery, verified import via a file picker and structured microphone
permission recovery are now implemented. Actual native picker, permission,
recording and usability acceptance remain open. The latest separate candidate
and focused three-task check are recorded there; all earlier packs are preserved.

## Preserved selected-text work

At baseline `cb998329b5e5f1cb79ef89e56774445338f005b6`, uncommitted work adds:

- `WhisperDesk.VoiceEditTarget`: separate native cooperative editor, authenticated
  private pipe, bounded capture, one-use Apply/Undo and revision invalidation.
- Core target wire/client and explicit pinned artifact lease.
- Optional target owner in the existing App preview flow and temporary-editor
  controls in the explicitly enabled engineering App.
- Optional target build capability, descriptor and candidate staging.
- Native contract, wire, actual owned headless channel, real-model and App flow
  lifecycle verification. No native window or desktop input was used in testing.

Native build:
`native-v3/artifacts/voice-edit-target/build-505024a672b44f4c9ae92ede63d54d2a`

Target executable: 162304 bytes, SHA-256
`ab36e6a8d58d303f9193310daa32c908268b9f3dfeac309a31f19b1b36b1a40d`.
Native contract executable reported 47 checks.

TRX evidence under `native-v3/artifacts/voice-edit-target`:

- `verification-channel/target-channel.trx`: 18 passed; real-model test explicitly
  skipped for that invocation. Includes five actual headless target scenarios and
  13 wire tests.
- `verification-model/target-real-model.trx`: one actual Qwen selection/preview/
  Apply/Undo test passed in approximately 28 seconds.
- `verification-model/app-real-model.trx`: 23 passed, including nine App target
  flow cases, 13 wire tests and the actual App flow with real Qwen and the actual
  headless target. Approximately 29 seconds.
- `verification-flow/existing-flow.trx`: all 18 existing preview flow tests passed.

Sol reviewed the target/client and App flow; Astra reviewed the design. These
reviews and headless passes do not establish native UI acceptance.

## Candidate build is unfinished

The requested separate selected-text candidate build exited before App compilation
in `test-local-edit-native.ps1` with:

`Task12d current source input differs: native-v3/tests/WhisperDesk.Core.Tests/WhisperDesk.Core.Tests.csproj`

The new App flow link changed a recorded source input. Before building this
candidate, regenerate the accepted native-model build through its supported
Compile/verification process. Do not edit the old record hash or weaken its
source-input validation to bypass this failure. The old accepted record remains
the one used for the completed model verification above.

`InitializeVoiceEditPreview` now uses the named `DictateContentHost` introduced by
the UX layout, correcting its former direct-child StackPanel assumption. Native
UI acceptance is still required; no claim is made that the new preview controls
have been exercised in a built native window.

The former manual-source candidate remains preserved at
`native-v3/artifacts/voice-edit-preview/build-bc33f9fe6d2e46c7bc41f69db1fb73a2`.
The selected-text candidate has not been delivered or launched. General
third-party selection, spoken edit instructions, native window acceptance,
notice closure and release gates remain unfinished.
