# Automatic dictation delivery

## Current acceptance checkpoint, September 22

The current candidate is `build-4a8eae4c9c1348eeab131081098e1262`. Its bounded
build and package closure passed in
`artifacts/utility-verification/0b6305aab4ad4467be78045f6d7d5bdb`. It runs as
`STUDIOPRO\brass`, session 1, PID 44368, against the preserved F9 toggle/model data
from `build-799044ec78494532b75e167d45da6cf9`; the prior PID 31024 is closed.
A separate shared copy and launcher are at
`C:\Users\Public\Documents\WhisperDesk-Test-4a8eae4c`; there is no evidence the
user launched that copy.

The user confirmed F9 records and transcribes, but the Codex chat composer refused
insertion and saved the text. A Notepad control test is pending, so the failing
insertion stage and whether the issue is Codex-specific are not yet established.
The current build keeps an enum-only last-insertion result in memory and exposes it
only through the existing confirmed safe diagnostic export (`e57e2f8`); no transcript
or target identity is logged. Thirty-two focused Core checks and 598 Windows flow
checks passed before the bounded candidate build and closure.
Commit `a1db60e` adds start/stop WAV cues and `eba91ce` pins their packaging; playback
has not been confirmed in the user's session. Commit `f961f35` adds native JSON
restore; its live Settings journey is still unverified. Automatic insertion and
real microphone-to-field acceptance remain open. See the
[repair evidence](PRD_ALIGNMENT_WORKLIST.md).

The previous candidate is `build-5281d0ca0b364519954ae60a90f1c7df`. It adds reviewed
repairs for visible palette Apply outcomes, retained-audio model repair, recovery
status and vocabulary layout. Its build/pristine closure and 382 existing checks
passed. Desktop inspection was interrupted by user Escape; the disposable process
was then stopped with confirmed cleanup. No live Apply/microphone pass follows.
See the [current repair evidence](PRD_ALIGNMENT_WORKLIST.md#september-22-follow-up-repairs).
Computer Use remains stopped. The interrupted startup observation is inconclusive;
source review found no automatic navigation/expansion defect. First-use acceptance
remains open.

The latest user screenshots confirm the failed-recording Review/Discard barrier,
excessive model proof details and unclear shortcut readiness. The current correction
removes that ordinary review gate, preserves recoverable failed audio in the
background, and requires shortcut readiness to include automatic paste availability.
The PRD now makes these conditions part of the minimum accepted dictation loop.
The prior candidate and receipts cover implementation checks for this correction,
not live microphone or external-field acceptance. The later current candidate checkpoint above supersedes that historical status.

The preceding repaired candidate was `build-a4860ad0f8d74d5ba435918902f443d3`, built from
the production changes committed in `56f50f2`. The [PRD alignment record](PRD_ALIGNMENT_WORKLIST.md)
contains its build, existing-suite and desktop evidence. The original user instance
`build-25476cf8ee10468da762e10700251d91` remains separate and was not replaced.

The existing RecorderSmoke check passed against a486 in
`artifacts/utility-verification/34499925ed754bb2976ad77036a65c40`. The fixed synthetic
WAV produced the expected phrase from 83,840 samples, invoked the save callback
once and deleted its spool through the verified handle. The speech worker phase
finished in 5,721 ms, peaked at 3,859.1 MiB aggregate job memory and confirmed
cleanup. This is synthetic provider/coordinator evidence, not microphone capture,
SQLite persistence, real-time latency, target insertion or an 8-GB-device benchmark.

A proposed real-editor palette Apply check could not proceed: Computer Use returned
`Computer Use app approval timed out` when launching the installed Notepad entry point.
No editor field was selected or mutated. The separately bounded candidate then hit
its 900-second deadline; receipt
`artifacts/utility-verification/fb94b0fcfe834f4ca04bb1663a90a4e1` records timeout,
119.9 MiB peak and confirmed owned-process cleanup. This is an incomplete desktop
check, not a pass. Genuine speech still requires the user's participation; no new
test-only phrase-injection or microphone-bypass path was added to the app.

Source review confirmed that both automatic adapter paths require every left/right
Ctrl, Alt, Shift and Windows key, plus the configured invocation key, to be released
at dispatch (`classic_edit.cpp`, classic and UIA dispatch probes). The App passes the
non-modifier key as an additional fence; that does not omit modifier protection.
Physical release behavior and actual OS UIA-provider compatibility remain live gates.

The memory review distinguishes worker cleanup from normal model residency.
`RecorderProviderCache` reuses the provider for an unchanged configuration, and
`NativeStreamingProvider` retains its connected speech host after a successful
`finished` reply. The native host retains the loaded engine for subsequent
sessions. Configuration replacement and app retirement dispose the provider;
closing Settings alone does not. This is intentional reuse, not evidence of a
new leaked worker per recording. The smoke job's 3,859.1 MiB peak does not measure
the resident app after dictation, and the earlier 138 MiB desktop observation was
before model loading. Warm/cold model memory and sustained session behavior remain
unmeasured acceptance work under the PRD; neither low idle memory nor absence of
all lifetime defects is established by these checks.

## Implemented checkpoint, September 21

The ordinary helper now negotiates an explicit `0x7f` automatic-field profile.
It chooses its adapter before capture: classic single-line Edit controls retain
target-addressed insertion; focused editable UIA Edit/Document elements use one
Unicode batch. Refusal or an attempted mutation never falls through to another
delivery method. The modern adapter retains the foreground process and independent
UIA provider process, runtime ID, focused element and collapsed range, rechecks
writability/protection/composition/context, and requires released invocation keys.
Shared bounded range readers are used by both profiles. Post-insertion reads ask
for one extra UTF-16 unit so a longer span cannot be accepted as an exact prefix.
Document writability uses explicit ValuePattern or range read-only evidence; an
explicitly read-only range vetoes a writable container. See Microsoft's
[text read-only attribute documentation](https://learn.microsoft.com/en-us/dotnet/api/system.windows.automation.textpattern.isreadonlyattribute).

Missing output settings now enable automatic delivery. Explicit manual Copy is
preserved, and unrecognized values remain Copy-only. Production factory admission
and protocol negotiation changed together. Delivery status is bound to recording,
attempt and operation identity; old completions and new retry attempts cannot
reuse it. The indicator shows pending/inserted/refused/unconfirmed/manual-Copy
outcomes without review actions, with finite dismissal after History is saved.
Actual recording/recovery failures still offer Details. Shortcut press-to-assign
and setup readiness were implemented earlier in `0d8641b`.

Verification:

- Native helper `artifacts/insertion/build-42bc11032a334120bd854262c73056d0`:
  317,440 bytes; SHA-256 `B548FDCC24310E3038210548DD2B02E81A8C459F0058D09CA11E737120ECC2A6`.
  Core, MSBuild and candidate-closure pins match those bytes.
- Native compile: `insertion-verification/4bfe443f6d8348e39826ff0bb247d265`.
  All three native test executables passed in `6babbc4d785746e28a3c917f2dd16c08`.
- 143 managed insertion/settings tests passed in
  `utility-verification/86f00d08d44b46f386cef922fdcdcc93` (195.7 MiB peak).
  Two Windows directory-lock cases first encountered sandbox access denial;
  the same bounded suite passed outside that filesystem restriction.
- 114 palette/app-flow/indicator tests passed in
  `utility-verification/1d0e9de1c7a04d43afdf6ac9fe096a02` (348.1 MiB peak).
- All eight insertion packaging-gate cases passed in
  `build-gates/60df30660c254709b3d94739aa273a86`, with 60-second per-case
  deadlines and confirmed process cleanup.
- Separate unlaunched utility candidate:
  `artifacts/ux-readiness/build-f1204105d3764cab80a1a719c15c06f9`.
  Build/closure receipt `utility-verification/fdf5cc9b24204d44ab5c160d26bc260a`;
  zero warnings/errors, 403.7/13.6 MiB peaks, confirmed cleanup.

These checks did not establish actual browser/editor insertion compatibility or
complete microphone-to-text acceptance. At the time, that candidate was separate
from the user's running app and preserved its recording/draft settings. The current
candidate and live test status are recorded in the checkpoint at the top of this
document.

September 21, 2026. User acceptance exposed a mismatch between the delivered
preview and the intended product: transcription should automatically appear in
the text field being used, without routine review. This requirement supersedes
the earlier Copy-first product decision. Source analysis by Astra establishes the
next implementation direction below; it does not claim that delivery is complete.

## Intended behavior

- Capture the intended text field when the recording shortcut begins.
- Finish speech recognition on release or the configured stop action.
- Deliver the final text once to that same field without opening Settings or asking
  for transcript approval. Keep the original text in History.
- If the field has changed or delivery cannot be confirmed, preserve the text and
  explain the outcome. Do not steal focus, overwrite another field, or repeat an
  attempted insertion. Recovery after a failure is distinct from routine review.

Automatic delivery should be the default for unconfigured installations. Preserve
an explicitly saved manual-Copy preference. Unknown/corrupt values must not silently
enable external mutation. Update the output policy and factory admission together
with the adapter, including their tests; changing a default constant alone does not
establish a working modern-app path.

## Historical implementation plan — implemented in bcc57a8

Keep target-addressed `EM_REPLACESEL` for validated classic Edit controls. Add a
capability-negotiated modern UI Automation adapter in the native insertion helper:

1. Capture the focused editable element, retained process identity, UIA element
   identity and a supported collapsed text selection. Establish editability,
   password/protection and integrity evidence before obtaining bounded context.
2. Revalidate that same field, focus and caret immediately before delivery.
   Editable documents may expose supported text evidence without ValuePattern;
   do not classify every Document as writable or require ValuePattern universally.
3. Submit one bounded Unicode input batch using the existing accepted-event count
   and one-use operation semantics. This delivers text without replacing the
   system clipboard or a whole field. A field cannot be made atomic with desktop
   input; report partial/unobserved submission as uncertain and never retry it.
4. Route capability-qualified modern fields explicitly through the host/session,
   Core adapter settings and production factory. Do not route failed classic
   mutation through another delivery method. Preserve old protocol negotiation
   and rebuild/re-pin the helper from its actual new source and artifact identity.
5. Project the exact recording/delivery result into the transient indicator:
   inserted, saved for manual Copy, unable to insert, insertion unconfirmed, or
   unable to save. Do not dismiss on ASR completion while delivery is pending.

Primary targets are `WhisperDesk.Insertion/classic_edit.*`, new `uia_editable.*`,
native host/session capability routing, managed Windows insertion settings,
`GrammarInsertionAppFlow`, output settings and recorder-indicator presentation.
At the time of this plan, the Unicode input primitive alone was insufficient:
capture and validation still required a classic single-line Edit profile. The
modern automatic adapter described in the implemented checkpoint supersedes that
source limitation; actual browser/editor acceptance remains unverified.

## User report and diagnostic limits

The user's September 22 screenshots establish that failed-recording recovery was
offering Review recording and Discard before another attempt. Source has separate branches for retained-audio/save recovery,
manual Copy and unsupported insertion. Normal `SaveFinalAsync` saves automatically;
insertion is offered on final-text publication, not gated on History review.
Do not describe all three branches as a single routine confirmation requirement.

The original user candidate remains `build-25476cf8ee10468da762e10700251d91`; it is
not accepted for ordinary automatic dictation. Preserve its test data. Shortcut,
setup and existing-feature repairs are now committed in `56f50f2`, with the separate
candidate identified above; those repairs do not establish automatic delivery parity.

## Acceptance still required

Native contract checks must cover captured-field identity, caret/focus changes,
read-only/password/elevated targets, cancellation, held modifiers and partial
submission without retry. Exercise the complete shortcut → microphone → final →
delivery path in actual browser/editor text fields before advertising application
support. Owned test providers and successful compilation are necessary but do not
replace real destination acceptance.
