# Existing-feature PRD alignment — September 21, 2026

User direction: repair existing features that conflict with the PRD before new features or test development. Luna implemented; Sol reviewed. The [PRD](OVERHAUL.md) remains authoritative and the [audit](UX_AUDIT_2026_09_21.md) records the observed baseline.

Status: the existing-feature repairs below are implemented and reviewed; further inspection continues. This is not full PRD or release acceptance. Earlier guide/recovery/model-admission checks updated existing assertions. The September 22 candidate adds bare function-key assignment, recording cues and native JSON restore with bounded verification. User-session acceptance remains open. Earlier user data and draft shortcut were preserved during prior checks. Unrelated Voice Edit work is excluded.

## September 22 current candidate checkpoint

Newly assembled candidate `artifacts/ux-readiness/build-f4b8e64ee72d4eb1ab2a937e6ec8b557` includes the Settings/model plain-language copy commits `48ce3b7` and `c22ad54`. Its bounded build and candidate closure passed in `artifacts/utility-verification/aed634ffcf264095b30ce27ded40bfc9`: build exit 0, zero warnings/errors; closure passed, with process cleanup confirmed. This is an assembled candidate only; the receipt records `desktopExecuted: false`, and there is no evidence it was launched.

The previous candidate `artifacts/ux-readiness/build-4a8eae4c9c1348eeab131081098e1262` remains running as `STUDIOPRO\brass`, session 1, PID 44368, using the preserved F9 toggle/model data from `build-799044ec78494532b75e167d45da6cf9`. It passed bounded build and candidate closure (`artifacts/utility-verification/0b6305aab4ad4467be78045f6d7d5bdb`). The prior sound-cue candidate PID 31024 is closed. A separate shared app/model copy and launcher are at `C:\Users\Public\Documents\WhisperDesk-Test-4a8eae4c`; there is no evidence the user launched that copy.

The user has confirmed F9 records and transcribes, but the exact account and executable used were not verified. In the Codex chat composer, WhisperDesk refused insertion and saved the text; the exact refusal stage is still unknown. A Notepad control test is pending. The insertion diagnostic remains in-memory and enum-only through the existing explicitly confirmed safe export (`e57e2f8`); no transcript or target identity is logged. Core encoding/status checks (32 passed), Windows flow checks (598 passed), and bounded build for that previous candidate remain historical evidence. The start/stop WAV cues are packaged but playback has not been confirmed by the user. Native JSON restore passed bounded build/core checks, while its live Settings journey remains unverified. Insertion/Notepad, cue playback, and live restore acceptance remain open. These checks do not establish physical-microphone performance or insertion into all external fields.

## Earlier September 22 candidate checkpoint (historical)

Candidate `artifacts/ux-readiness/build-799044ec78494532b75e167d45da6cf9` included guarded first-run local model/runtime bootstrap and bare function-key shortcuts. It ran as `STUDIOPRO\brass` session 1, PID 48188; that process is now closed. At that time the user had not yet reported live F9 use. A fresh database auto-selected the verified model, built-in runtime and a microphone. The output-mode key was absent; application code defaulted to insert-supported mode.

Bare F1–F11 and F13–F24 assignment was implemented. F9 parser/settings and fake-native toggle/hold tests passed, as did bounded ShortcutTests; Sol reviewed the source. Bounded build completed with zero warnings or errors and candidate closure passed. The immediate predecessor `build-3655b99a659d4f71b78a0604f9bc7ada` passed synthetic-audio RecorderSmoke with a peak near 3,861 MiB under the 4 GiB cap; it was not rerun for the F9-only revision. A shared app/model copy was prepared at `C:\Users\Public\Documents\WhisperDesk-Test-799044ec`; copied executable/model SHA values matched that candidate. The shortcut saved settings, recordings and transcripts under the launching account's private `%LOCALAPPDATA%\WhisperDesk\F9-test-799044ec`; no database was copied into Public Documents. Those checks did not prove live F9 use, physical-microphone behavior or external-field paste.
## September 22 follow-up repairs

### Minimal dictation correction (built; live acceptance pending)

The user's latest screenshots supersede the previous blanket retained-audio gate.
The acceptance target is press the recording key, speak, release, and automatically
insert in the original field. No ordinary recording requires Review or Discard.
Verified empty audio is cleaned after teardown; recoverable failed audio is kept
durably in the background. Only unresolved storage/ownership failures may prevent
a new capture. Pending background recordings must not open Settings at startup.
Model hashes, paths and engine proof belong in Advanced. Shortcut readiness must
reflect the effective saved binding, microphone/model readiness and automatic paste
availability. Existing checks and a fresh candidate are required after code review;
the earlier receipts below predate this correction.

Luna implemented and Sol approved the correction. Candidate:
`artifacts/ux-readiness/build-4d44fe913e494f12a7c3fe76b0efa2d4`.
Verified empty captures clear after teardown. Complete readable unsaved failures
are parked only after durable Pending registration and exact recording/file/sample
identity checks. A five-second registration cancellation deadline preserves owned
audio on failure. The committed handoff serializes late Cancel and shutdown; saved
transcript cleanup and uncertain/incomplete artifacts remain exceptional storage
attention, never transcript approval. The normal indicator gives a three-second
plain no-speech/failure/permission outcome. Startup ignores optional recovery items.
Model proof moved to Advanced. Shortcuts explain lone Right Ctrl assignment,
effective binding, pause state, recording readiness and automatic-paste readiness;
unavailable automatic output opens its repair settings at configured startup.

Existing checks were adapted after implementation; no new test cases were added:

| Check | Result | Receipt relative to native-v3/ |
|---|---|---|
| Final recorder/readiness | 194 passed; 210.6 MiB peak | artifacts/resident-session/coretests-aa815fadb8974fb69715d1b6a9554279/settings-ux.trx |
| Windows app/input flows | 596 passed; 371 MiB peak | artifacts/resident-session/tests-32286c00a273445d882872995029281f/resident-session.trx |
| Final indicator/insertion subset (included in Windows count) | 114 passed; 355.8 MiB peak | artifacts/utility-verification/112d7a1596c74079ad9f917a2b48da63/palette.trx |
| Deterministic recovery/VAD integration | 45 passed; 244.8 MiB peak | artifacts/utility-verification/f83caed5d99f4dada8be2ee81f8fe130/recovery.trx |
| Build and pristine package closure | Passed; 448.7/13.3 MiB peak | artifacts/utility-verification/65c2474794654b0a847dd91a3f80c6e0/ |

All selected checks had zero failures/skips and confirmed process cleanup. The
deterministic recovery selection excludes the separate real-private-host test:
its hardcoded pre-reset manifest path is absent. An initial broader run exposed
that missing fixture and two stale fixture/behavior assertions; this is not a real
private-host VAD acceptance claim. No live microphone/target/UI inspection was run
for that earlier candidate. That earlier candidate ran in session 1 while the user viewed session 4; visible acceptance for it remained open. The optional
on-page/tray recording test still saves for Copy because those actions do not carry
original external-field authority; automatic dictation uses the recording shortcut.

Previous candidate: `artifacts/ux-readiness/build-5281d0ca0b364519954ae60a90f1c7df`.
Luna implemented and Sol reviewed four additional existing-feature defects:

- Palette Apply hid its own result. It now reports confirmed, refused, unconfirmed or cleanup-attention outcomes through the existing nonactivating indicator after the helper retirement attempt settles. Success lasts three seconds; other outcomes last ten. Recorder/preparation/recovery attention takes priority. Generation-bound cancellation prevents stale dismissal and shutdown updates; no new retry or focus activation was added.
- Idle retained audio blocked model verification/download/import/selection. Model repair now waits for settled recorder completion and excludes active preparation/recovery/data/model work, while permitting retained audio alone. Retry retains its immutable original request; the change configures future recordings. Data import/export still separately blocks retained audio.
- Refused or faulted retained-audio discard left progress text displayed indefinitely. Both paths now show conservative terminal guidance without claiming deletion; retry exceptions have separate wording.
- Fixed-width vocabulary rows pushed action buttons out of constrained layouts. Labels now wrap above Edit/Delete, and the profile selector stretches with the available width.

Existing bounded verification, run serially with confirmed process cleanup:

| Check | Result | Receipt (relative to native-v3/) |
|---|---|---|
| Model/readiness | 74 passed, 0 failed/skipped; 536.4 MiB peak | artifacts/utility-verification/a5cfd88476f94e0b910222befaaf36d2/model-ux.trx |
| Recorder/recovery | 194 passed, 0 failed/skipped; 209.6 MiB peak | artifacts/resident-session/coretests-7c9260b4c60b4e029b0cba6c65157b35/settings-ux.trx |
| Palette/insertion/indicator/exit | 114 passed, 0 failed/skipped; 363.3 MiB peak | artifacts/utility-verification/516efc291e3c437b8315c765e5296c1c/palette.trx |
| Candidate build and pristine closure | Passed; 0 warnings/errors; 409.2/13.4 MiB peak | artifacts/utility-verification/e50f8a2445294d1fb09a946941f5fff1/ |
| Desktop inspection | Interrupted by user Escape; test process then stopped, exit -1; cleanup confirmed; 238.3 MiB peak | artifacts/utility-verification/23c06ef72daf40788caf9cf53c4a6146/ |

The existing model policy case for idle retained audio moved from the blocked theory data to the existing allowed-case assertion. No new test case was introduced. The 382 passing checks cover existing contracts; they do not exercise the new App HUD timer on a real target.

Before the UI stop, a disposable vocabulary entry saved successfully and its long text wrapped above visible Edit/Delete buttons at the initial window size. A narrower-window check was not completed, so this is not scale/accessibility acceptance. No microphone or external-field Apply was used. The interrupted desktop observation showed Audio with Voice detection expanded. Source review found the intended Setup help routing and no automatic expansion; user interaction and the profile state make this inconclusive. First-use acceptance remains open. The desktop receipt is an interrupted run, not a passing end-to-end check. Computer Use remains stopped.

## Requirement inventory

| Requirement | Existing-feature disposition | Evidence / remaining acceptance |
|---|---|---|
| UX-01 | Existing resident tray lifetime, quiet configured startup and conventional command menu retained; no source conflict found in this pass. | Existing Windows lifecycle checks pass. Complete live tray/hide/reopen journey remains open. |
| UX-02 | Existing nonactivating capture/processing/delivery indicator retained. Blank final now follows no-speech recovery rather than successful delivery. Brief rising/falling WAV cues are packaged and play once on observed Recording and Transcribing transitions. | Bounded app build includes both cue files. Actual audio playback in the user's session, focus and dismissal remain open. |
| UX-03 | Existing automatic output default and original-target delivery retained. Explicit manual Copy is preserved. Setup checks automatic-output availability and only completes after confirmed delivery for the exact recording/attempt. | User confirmed F9 dictation saved text but the Codex chat composer refused insertion before dispatch. Notepad control and specific adapter refusal stage remain open. No uncertain automatic retry introduced. |
| UX-04 | A guarded first-run path now checks and selects an existing verified local model with the bundled runtime, without replacing custom settings or downloading a model. A fresh candidate database saved the model, runtime and microphone automatically. The earlier fresh-profile observation that opened Audio remains historical; the new window could not be observed from the user's session. Local History save alone cannot complete setup. | Model UX checks and the fresh database state pass. Visible first-run flow, complete first sentence and the three-minute target remain unmeasured. |
| UX-05 | Microphone refresh/selection and runtime preferences can be repaired for the next attempt while failed audio remains retained. | Recorder/ownership checks and Sol review; live failed-microphone repair still needs acceptance. |
| UX-06 | Saved/effective key, draft, hold/toggle and conflict feedback are distinct. Failed saves keep the working binding. Post-save adapter errors report insertion attention without falsely reporting a failed key save. Initialization is guarded. Bare F1–F11 and F13–F24 assignment is implemented and bounded-verified; the user confirmed F9 starts dictation. | F9 parser/settings and fake-native toggle/hold tests plus bounded ShortcutTests passed; Sol reviewed source. Persistence across restart and physical-key/cancellation acceptance for Right Ctrl remain open. |
| UX-07 | Current versus earlier recordings are labeled explicitly. Retained audio no longer locks unrelated shortcut/output/input repair. Captured attempt configuration stays immutable. The September 22 requirement supersedes the blanket retained-audio gate: settled recoverable failures must be preserved in the background without requiring review before new capture. | Existing recovery/ownership/app checks and Sol review. User's retained recording was not used as a destructive fixture. |
| UX-08 | Whitespace finals cannot publish or save a successful transcript or enter insertion. Recovery remains available. History/snippet placeholders and Copy/Apply guards reject unusable text without deleting existing rows or clearing the clipboard. | Existing suites pass; blank-final path and retry ownership reviewed by Sol. Baseline blank-looking rows' specific origin remains unverified. |
| UX-09 | Palette filters whitespace before SQL LIMIT, resolves current text for actions and explains empty/no-match states. | Live saved snippet is readable in row/preview, no-match disables actions, Escape dismisses. External-field Apply and actual clipboard write were not exercised in this pass. |
| UX-10 | Settings navigation is grouped, repair links reach correct destinations, obsolete snippet draft action is removed, cleanup/grammar details are collapsed and appearance applies/saves immediately. | Live settings, key assignment, snippet creation, appearance and navigation inspection. |
| UX-11 | Neutral Windows/light/dark foundation retained. Owned dialogs inherit the active page theme. Snippet overlap and idle Privacy footer obstruction are repaired. | Actual light and dark screenshots; final dark dialog and footer checked. High contrast, Narrator and 100/125/150/200% scale matrix remain open. |
| UX-12 | Privacy leads with processing/storage/deletion facts; technical status and diagnostic export are collapsed. Idle cancel/footer controls disappear; active, failed and unknown-outcome actions remain available. | Live idle presentation plus existing retention/diagnostic flow checks and review. No privacy permission or retention choice changed during UI verification. |
| UX-13 | Native JSON restore now has a bounded private snapshot, explicit category confirmation, a native database backup, transaction merge, conflict handling and safe-setting opt-in with recording paused until restart. Export remains described as a private data copy. | Eight bounded core restore tests pass and the app builds cleanly. UI restore/restart journey, larger representative data and externally observed backup recovery still need acceptance. |

Secondary Voice Edit expansion, cloud providers, wake word and new test-suite development remain paused. Full ordinary dictation and accessibility acceptance precede another broad user-test invitation.

## September 21 verification receipts

All paths below are relative to native-v3/. Checks ran serially using existing bounded launchers and the shared runner lock. Every returned process tree reached confirmed cleanup.

| Check | Result | Receipt |
|---|---|---|
| Targeted Core: guide, readiness, recorder, recovery, ownership, microphone, settings | 194 passed, 0 failed, 0 skipped; peak 468.7 MiB | artifacts/resident-session/coretests-ebb0bf668d6644a9925164e0ff55b465/settings-ux.trx |
| Windows suite | 596 passed, 0 failed, 0 skipped; peak 362.4 MiB | artifacts/resident-session/tests-bc95ad27d7eb46ec9f605b1bc6dbfbd7/resident-session.trx |
| Final candidate build and package closure | Passed; 0 warnings, 0 errors; build peak 409.2 MiB | artifacts/utility-verification/7e769ef134994eb2812a05ab03aef5c5/ |
| Initial disposable desktop inspection | Normal exit; peak 154.9 MiB | artifacts/utility-verification/70b0977e2ab248c1b9facab67a57f4f2/ |
| Final visual correction / saved-state launch inspection | Normal exit; peak 138 MiB | artifacts/utility-verification/d318bc2e5b10425180534574b7d82c87/ |

September 21 candidate: artifacts/ux-readiness/build-a4860ad0f8d74d5ba435918902f443d3. It contains the reviewed insertion helper and local model. Closure was verified before desktop launch. That final desktop profile used a copy of the previously closed disposable test database to check persisted theme, shortcut and sample snippet; this is engineering verification, not a native restore feature. No normal user database was copied or modified.

The first Core run under the restricted sandbox failed capture-directory ancestor validation and reached the 180-second deadline. Its entire worker tree was cleaned up, with peak 483 MiB (coretests-6cec051b8a234c9d996c3ed4136f7359). Sol traced the issue to the restricted execution identity, not recorder logic. Repeating the same bounded runner under the ordinary Windows user resolved the capture failures without weakening production path checks. Subsequent failures were stale guide/recovery copy expectations; those existing assertions were corrected. No run exceeded its process limits or left a worker running.

The final build followed the last production edits. Final UI inspection confirmed the additional visual repairs. Existing checks do not prove usable end-to-end dictation, full accessibility or Store readiness.

September 22 continuation: the existing synthetic RecorderSmoke check passed on this final candidate (83,840 samples, expected phrase, one save callback, spool cleanup; 3,859.1 MiB peak and confirmed process cleanup). A real-editor Apply check was interrupted by Computer Use editor-launch approval timing out; the disposable candidate reached its bounded deadline and was fully cleaned up. No real-field or microphone pass is claimed. Exact receipts and the reviewed modifier-release guards are recorded in [automatic delivery](AUTOMATIC_DICTATION_DELIVERY.md#current-acceptance-checkpoint-september-22).

## Desktop evidence

Screenshots contain only the disposable sample profile. The initial candidate was build-449149c6a155499d991e57eafbabfe6f; final screenshots use build-a4860ad0f8d74d5ba435918902f443d3 where indicated.

- [Snippet creation and readable saved text](prd-alignment-evidence/snippets-light.jpg) — initial candidate.
- [Immediate dark appearance](prd-alignment-evidence/appearance-dark.jpg) — initial candidate.
- [Readable on-demand palette](prd-alignment-evidence/palette-snippet-dark.jpg) — initial candidate.
- [Persisted effective shortcut](prd-alignment-evidence/shortcuts-persisted-dark.jpg) — final candidate.
- [Privacy without idle footer](prd-alignment-evidence/privacy-dark.jpg) — final candidate.
- [Shortcut dialog follows dark theme](prd-alignment-evidence/shortcut-dialog-dark.jpg) — final candidate.

Before-fix screenshots of the footer and dialog remain beside these images as evidence for the corrections. The original user candidate build-25476cf8ee10468da762e10700251d91 was still present after both disposable instances exited.
