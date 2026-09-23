# Recording UX implementation progress

## Product direction corrected September 20, 2026

The user clarified that WhisperDesk should normally be invisible: a resident tray
utility with a small recording indicator and an on-demand clipboard palette.
The main window is for settings/configuration; the menu must be a conventional
menu. The user also rejected the current color scheme as unprofessional.

`UX_IMPROVEMENT_PLAN.md` now supersedes the main-screen structure and acceptance
tasks below. Next work separates App/session lifetime from Settings, adds tray/menu
behavior, reduces the HUD, introduces the palette, and replaces forced brown/gold
dark styling with restrained native light/dark themes. Readiness, model reuse,
permission and persistence work remains useful underneath those surfaces.

This records a plan correction only. No resident UI, palette, or new theme is
claimed implemented or visually accepted. Delivered previews remain unchanged.
The remainder of this document is prior implementation history; its test counts
do not establish acceptance of the revised UX.

The first implementation followed the September 19 version of
`UX_IMPROVEMENT_PLAN.md`. It is not a completed
native usability or accessibility acceptance result. The user's feedback about
unclear recording and model availability takes priority over further Voice Edit
features. The full buildout goal remains open.

## Implemented in the first slice

- Dictate opens for fresh and returning configurations. Start recording is near
  the state heading. Microphone selection and model status are on this screen.
- One readiness decision supplies the recording label, availability, explanation
  and applicable setup/recovery action. Stop remains available during recording
  if configuration or device state changes. Global shortcut start admission also
  uses the readiness decision, while its stop and gesture-ownership rules remain.
- A checked model in this preview's library is explicitly described as already
  downloaded. A selected custom file is described as selected on this PC, without
  claiming catalog verification. A missing library model is described in terms
  of this app's folder rather than the entire PC.
- Fresh setup offers Download and set up or Finish setup as appropriate, using
  the existing verified model and transactional runtime setup paths.
- A fresh microphone choice uses the system default or sole available device.
  A missing saved device is not silently replaced. A failed device refresh stays
  visible even when the previous selection remains in the control.
- Recording, processing, empty results and completed transcripts have distinct
  wording. Copy and View history are beside the transcript. History persistence
  is confirmed only when the session reports it. Optional provider/vocabulary
  controls are in advanced settings; inactive recovery controls are hidden.

## Verification

- 114 focused Core tests passed: readiness, microphone selection, first-use
  navigation, runtime setup/draft preservation and settings search.
  Evidence: `native-v3/artifacts/ux-readiness/verification/readiness-accepted.trx`.
- 366 Windows regression tests passed before the final pure-readiness edge-case
  and guide-label corrections. Those corrections do not change Windows adapters.
  Evidence: `native-v3/artifacts/ux-readiness/verification/windows-regression.trx`.
- The separate ordinary recording candidate uses `build-ux-preview.ps1`, the
  supported speech runtime, and a size/hash-verified copy of the existing local
  Nemotron model. It uses a separate data directory, does not download a model,
  and does not enable Voice Edit or insertion engineering features.
- Each build contains `build-report.json` and `source-inventory.tsv`, recording
  the revision, dirty source state, runtime inputs and artifact hashes. The
  frozen earlier user-test pack is preserved.

The final first-slice candidate is
`native-v3/artifacts/ux-readiness/build-0672930bbbce479792bfdc42bcbe8e08`.
The ordinary Release build passed with zero warnings and errors. Its launcher is
`Launch WhisperDesk UX preview.cmd`; it has not been launched or visually accepted.
Sol reviewed the readiness and shortcut-admission wiring. The earlier Windows
test result does not constitute an end-to-end test of the new App shortcut wiring.

## Existing-model reuse follow-up

The next slice adds fixed-path discovery and an explicit existing-file picker.
For fresh setup with a missing managed model, it checks the default app model
folder and the sibling preview-data model folder. It does not enumerate the PC,
archive, or arbitrary preview directories. A connected archive can be selected
through the picker. A discovered file is described as found on this PC, separately
from a model already copied into this app's library.

Import uses the same ownership lock as downloads. It holds the source read-only,
checks the catalog size and hash, copies into an exclusively created temporary
file, verifies that copy, and publishes without overwrite. Cancellation cleans
up only its own temporary file; original and resumable download files are kept.
Fresh setup then uses the existing activation transaction, which rereads settings
and refuses to overwrite a configuration that is no longer fresh.

`verification/model-reuse.trx` under `native-v3/artifacts/ux-readiness` records
132 passing tests, with none skipped. These include an explicit integration run
using the actual existing 699,872,960-byte catalog model, discovery/import tests,
download regressions, model setup, readiness, runtime activation and settings
preservation. The actual model was copied and reverified without network access;
this was a service test, not a native file-picker or recording acceptance test.

Astra reviewed the reuse architecture, Sol reviewed the implementation and added
import regression tests, and Luna added discovery tests. No desktop input
automation was performed.

Updated ordinary Release candidate:
`native-v3/artifacts/ux-readiness/build-e21519d8eefd4c549d75cc89d4b18a1a`.
It built with zero warnings and errors. The app's XBF resources are present in the
app output. Its launcher has not been executed. This supersedes the first-slice
candidate for future native UX acceptance, while keeping older artifacts intact.

## Microphone-permission recovery follow-up (September 20)

Windows microphone input creation now preserves a specific access-denied status
through teardown and the recorder snapshot. Unrelated device, format, provider,
and storage failures do not establish microphone permission denial. This follows
Microsoft's documented [input-node status](https://learn.microsoft.com/en-us/uwp/api/windows.media.audio.audiodevicenodecreationstatus)
and [microphone settings URI](https://learn.microsoft.com/en-us/windows/apps/develop/launch/launch-settings).

Dictate offers Open microphone settings and an explicit Try recording again.
Launching the settings page does not clear the observation, change system
permissions, or record automatically. If launch fails, the app displays the manual
Windows Settings path. Incomplete setup now gives its repair/setup button the
accent style; when recording is available, Record keeps that visual priority.

Confirmed pre-start denial with zero accepted/committed samples allows deletion
of only the verified empty owned artifact, after source/spool teardown succeeds.
Failure to delete, uncertain teardown, an unverified artifact, or any samples
keeps the existing retained-audio flow in charge. Permission help remains after
explicit discard; a new recording attempt resets the last-attempt observation.

Verification under `native-v3/artifacts/ux-readiness/verification`:

- `microphone-permission-core.trx`: 78 passed, none skipped, including denial,
  empty cleanup, failed cleanup, retained samples, teardown failures, cancellation,
  manual retry/reset, readiness and existing recorder/session regressions.
- `microphone-permission-windows.trx`: 373 passed, none skipped, including seven
  input-failure classification cases and the Windows adapter regressions.

These runs use fake microphones and actual owned spool/file handling. They do not
prove actual Windows permission toggles, Settings navigation, microphone capture,
or native visual acceptance. The first constrained Core run could not admit the
secure spool; the accepted run used normal Windows filesystem permissions and
asserted that the fake microphone source was actually entered.

Astra reviewed the denial/retry lifecycle, Sol added and reviewed recorder tests,
and Luna added Windows classification tests. No native desktop automation was used.

The latest ordinary Release candidate is
`native-v3/artifacts/ux-readiness/build-8a1f1b70683d41b6a0b4992c2125ebab`.
It built with zero warnings and errors; XBF resources are in the app directory.
App assembly SHA-256:
`acf4e82534ccd856dee393d48d4dee7ca7195513b02770fdc0c66fcb54886286`.
The task outputs contain `WhisperDesk-UX-check/Start WhisperDesk UX check.cmd`
pointing to this candidate and its separate data directory. It has not been
launched by the agent. The README asks only the three focused usability tasks;
this is a request for native acceptance evidence, not a claim that the UX passed.

## Remaining before UX acceptance

1. Exercise the actual native picker and reuse-to-setup interaction, including
   picker cancellation and an unavailable external drive. Discovery and import
   service behavior are implemented and tested; native interaction is unverified.
2. Exercise actual Windows permission denial, the Settings link, and a successful
   explicit retry after access is restored. Structured denial and recovery UI
   are implemented; native permission interaction is not yet accepted.
3. Inspect the actual native window, focus order, keyboard behavior and main
   action visibility at minimum size and 100%, 150% and 200% display scaling.
   Review state announcements and visible Copy confirmation.
4. Verify real microphone capture, Stop, processing, transcript and history using
   the built candidate. Headless tests and compilation do not establish these.
5. Complete the three-task usability acceptance from the plan: identify model
   availability, record a sentence, and copy the result without a tutorial.

No native desktop input automation was used. Do not mark this slice visually
accepted or ask for another broad regression suite before those gaps are handled.

## Recording status and Copy feedback follow-up (September 20)

Ordinary recorder rendering no longer writes a competing HUD heading or button
label before applying readiness. Readiness reconciles the actual displayed
heading, explanation and action even when its input produces the same cached
presentation. This fixes cases where a newer recorder snapshot could leave a
generic state heading over a more useful setup or recovery explanation.

The main status now exposes its current heading and explanation to accessibility
tools and raises a live-region event for a changed announcement. Pre-start,
recovery and explicit error/closing statuses use the same path. Numeric model
progress remains visible, while its announcement uses a stable setup message;
elapsed time, microphone level and partial transcripts are not announcement
inputs. Record and the setup action also expose their explanation as help text.
This follows Microsoft's guidance on
[accessible names and descriptions](https://learn.microsoft.com/en-us/windows/apps/design/accessibility/basic-accessibility-information).

Copy now reports its result beside the transcript as well as in the existing
InfoBar. Success, a busy clipboard, unavailable copying and unconfirmed clipboard
persistence retain distinct feedback. The message clears when the transcript
changes. The existing clipboard writer and its history/roaming privacy behavior
are unchanged; transcript contents are not included in the new announcement.

Luna identified label/discoverability gaps, Astra reviewed the rendering and
announcement boundary, and Sol reviewed the six App file changes. A separate
ordinary Release build passed with zero warnings/errors at
`artifacts/ux-readiness/build-daed2d199d2d4f2b9067d7c9d3cc4a69`.
Its compiled XAML, build report and source inventory are present. The existing
verified local model and notices were staged without a model download.

This is compilation and code-review evidence. Actual Narrator announcements,
keyboard focus, display scaling, Copy placement and microphone interaction remain
part of native acceptance. The new candidate has not been launched. The delivered
UX launcher and its `build-8a1f1b70683d41b6a0b4992c2125ebab` data remain unchanged;
this follow-up is not another user-test request or accepted native UX result.

## App-owned recorder session (September 20)

The first implementation step toward the corrected resident utility is integrated.
`App` now creates one `NativeAppSession` after launch validation and smoke dispatch,
before constructing MainWindow. It owns paths/store, recorder composition and
coordinator, provider cache, terminal admission and shared recorder/settings/data
gates. MainPage borrows these resources; it cannot construct a fallback session.
Session construction can create private data directories but does not open the
microphone, create a transcription provider or begin inference.

Initialization is one memoized operation, including failure. A second settings
page claim is rejected while shortcut/observer registration still lives in the
page. Repeat launch activation does not replace the session's launch/data-root
facts. A page registers its cleanup callback before timers/Loaded work starts,
allowing App to retire resources after a window-construction failure. If that
page cleanup itself fails, App still independently closes admission and attempts
recorder shutdown; it reports cleanup attention rather than claiming full retirement.

Normal shutdown ordering is preserved: terminal admission first, UI cancellation,
pending VAD save, recorder composition stop, admitted-handler/persistence/grammar
and input-adapter settlement, then provider retirement. Shared gates remain valid
while final UI reservations unwind. The composition remains the only disposer
of its coordinator.

Verification:

- 87 selected Windows tests passed, none skipped, including six new session tests
  and existing RightCtrl, grammar insertion and data-operation tests. New tests
  cover no microphone creation, stable/memoized initialization, failure memoization,
  duplicate-surface rejection, immediate terminal admission, and recorder shutdown
  completion before an outstanding handler lease allows final retirement.
- Evidence: `artifacts/resident-session/tests-3f6348a7cae24bae9017b587c73780e2/resident-session.trx`.
- Ordinary native App Release build passed with zero warnings/errors at
  `artifacts/resident-session/build-1a97d102d7db48b38780851623a29c7e/app`.
  This is a compile-only base-profile artifact, not a packaged speech runtime or
  a replacement user preview. It was not launched.
- Tests and compilation ran sequentially in owned jobs with 180-second deadlines,
  4 GiB aggregate commit caps and bounded logs. Peak reported job memory was about
  295 MiB for accepted tests and 165 MiB for the final compile. Both process trees
  were confirmed empty. Each evidence directory includes `process.json` and logs.
- Sol supplied/reviewed lifecycle tests; Astra reviewed ownership and shutdown
  ordering. The final App failure-path correction was rebuilt successfully.

This moves resource ownership, not all command orchestration. Remaining next steps:
move runtime/selected-microphone/readiness inputs and recording commands out of
XAML controls; initialize shortcuts against a resident message host; migrate
observers/timers; then add tray/menu and hide-settings behavior. The current window
still opens and closes as before until a reachable tray/Exit path exists. Palette,
compact indicator and professional theme remain implementation work. No native
UX acceptance or active microphone recording is claimed by this test run.

## Resident recording inputs (September 20)

`NativeAppSession` now owns `NativeRecordingState`, including the stable runtime
draft, microphone enumeration/selection, model activity and profile/vocabulary.
Recording captures a detached set of inputs after settings are flushed while the
recorder gate is held. Later asynchronous preparation uses that snapshot rather
than reading controls. Microphone enumeration failures preserve the display list
but prevent recording until enumeration succeeds. Missing saved microphones do
not silently fall back to another device.

Committed settings preserve draft identity and invalidate old save epochs. A
failed post-commit refresh blocks recording until reconciliation succeeds. Late
cancellation after a database commit still refreshes controls to the committed
values. Profile and vocabulary publish together as copied state.

Verification: all 377 Windows tests passed with none skipped at
`artifacts/resident-session/tests-b409624ba77d41bfae482319a1899c2b/resident-session.trx`.
The final ordinary native Release build passed with zero warnings/errors at
`artifacts/resident-session/build-d0ad819777fa487fa078896b8c209fc9/app`.
Sol's final integration review had no actionable findings; Astra reviewed the
capture ordering and post-commit reconciliation decisions. Both runs retained
180-second deadlines and 4 GiB process-tree memory caps, peaked at about 206 MiB
and 166 MiB respectively, and confirmed empty process trees. The full Windows
suite required normal directory-handle permissions and a shorter temporary path
for SQLite backup journals; failed attempts also confirmed cleanup.

This is another prerequisite for tray operation, not a completed resident UI.
Recording command orchestration and shortcut hosting still need to move out of
the settings page. No app was launched, no microphone was opened, and no native
visual acceptance is claimed. The existing user preview remains unchanged.

## Neutral native theme foundation (September 20)

Removed the forced dark theme and brown/gold palette from `App.xaml`. All ten app
brushes now have Light, Default and High Contrast definitions. Neutral surfaces,
strokes, text and accents use resources verified in the installed WinUI package.
The app no longer overrides native navigation, link, accent or selection brushes,
including in High Contrast. Native templates retain their focus/disabled states.
The HUD retains an opaque base under its card surfaces and dynamic waveform
brushes; the native title bar and Mica remain unchanged.

The ordinary App Release build passed with zero warnings/errors at
`artifacts/resident-session/build-30b05a69bd774e28a35aa3f2ee6cb930/app`.
Its bounded job peaked at about 193 MiB, exited successfully and confirmed process
tree cleanup. Static XML inspection confirmed matching app-only keys in all three
theme dictionaries. Luna inventoried resources; Astra reviewed the scope and
window/contrast constraints. These checks do not establish native visual quality.

Light/Dark overrides in Settings, overall layout polish, a compact indicator,
native menu and palette are still pending. Engineering-only Voice Edit preview
surfaces have separate pending changes and explicit colors outside this scope.
No app was launched or user preview replaced. Inspect the new surfaces together
in actual Windows light/dark/high-contrast modes before visual acceptance.

## App-owned resident input host (September 20)

`App` creates one session-owned `ResidentInputHost` after launch validation and
before MainWindow. Its invisible, zero-size top-level native window uses the
existing UI thread. It has no Settings parent or owner, no activation and no
additional message-loop thread. The shortcut service, dispatcher and hold timer
belong to this host; MainPage borrows them through the session. A single temporary
command bridge attaches during existing startup, and readiness must explicitly
enable recording admission. The constructor does not register a shortcut or open
the microphone. Duplicate owners, late attachment and replacement during shutdown
are rejected.

The window has a separate lifetime subclass before shortcut installation. It
tracks exact `WM_NCDESTROY`, clears the HWND and releases its native callback root;
it remains present after shortcut-subclass removal. Unexpected destruction makes
input unavailable and cannot cause later destruction of a recycled handle.
Failed cleanup retains ownership and reports attention rather than claiming
success. The native API ownership constraints were checked against Microsoft's
[CreateWindowEx documentation](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-createwindowexw)
and [DestroyWindow documentation](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-destroywindow).

Unexpected input loss preserves the exact hold ticket and bound recording/attempt
IDs before hotkey state is cleared. A matching pending/Starting attempt cancels;
a matching active recording stops and transcribes accepted speech. Automatic
grammar insertion for that affected capture is cancelled. Manual/toggle recordings,
other attempts and completed recordings are not stopped by the loss. The action is
selected and issued on the dispatcher before awaiting it, under an admitted
lifetime lease. The existing HotkeyService generation, hold receipt and RightCtrl
settlement rules remain in use.

Shutdown stops shortcuts at the existing early point. Recorder shutdown starts
independently of shortcut cleanup, then admitted work and input observers settle
before session retirement destroys the input HWND on its owning UI thread.

Verification:

- All 393 Windows tests passed with none skipped, including new fake-input tests,
  real invisible HWND creation/disposal/unsolicited-close tests, and a bounded
  single-thread synchronization-context test of the real session/input ownership.
  The lifecycle test confirms an outstanding lease keeps the HWND alive after
  recorder completion, and releasing it permits same-thread destruction.
- Evidence: `artifacts/resident-session/tests-245aa8ce5b7f4db3a185081c2a65eb01/resident-session.trx`.
- Final ordinary native Release compile passed with zero warnings/errors at
  `artifacts/resident-session/build-1f1e0cc852f04a689c3be9c60440379f/app`.
- These runs retained 180-second deadlines, 4 GiB aggregate process memory caps
  and bounded output. Reported peaks were about 308 MiB for final tests and 165 MiB
  for compilation; both confirmed process-tree cleanup.
- Luna supplied native-window tests; Sol supplied input/lifecycle/loss regression
  tests and routine review; Astra reviewed lifetime and exact held-recording loss.

The tests created only invisible test HWNDs, without showing or activating them,
registering real recording shortcuts, launching WhisperDesk, or opening audio.
This is not native daily-use/UX acceptance. Existing user previews are unchanged.
Recording/startup orchestration still needs to leave MainPage; tray/menu, palette,
compact indicator, single-instance behavior and hidden configured startup remain
unfinished. Closing the current main window still exits the app.

## Native tray menu and shared Exit flow (September 20)

The session now owns a tray icon and a native Windows popup menu on its existing
resident input HWND. The first functional menu contains Start/Stop recording with
the configured shortcut, Settings, a separator and Exit WhisperDesk. Unavailable
recording shows a short reason. Palette, Pause and Help are omitted until working.
Commands are dispatched after the native popup returns and recheck current
readiness and exact Start/Stop intent before entering the existing recording flow.
Tray recording does not claim an external insertion target.

The controller handles notification version 4, keyboard/left/right invocation,
re-registration after Explorer restart, nested-menu prevention and invalidation of
stale queued commands. Context-menu positioning resolves the tray icon rectangle.
Native popup ownership includes foreground preparation, dismissal cleanup and
menu destruction. The callback remains rooted while native ownership remains.
Failed icon deletion preserves HWND-destruction observation, so later cleanup
cannot use a recycled window handle. These contracts follow Microsoft's
[notification API](https://learn.microsoft.com/en-us/windows/win32/api/shellapi/nf-shellapi-shell_notifyiconw)
and [popup menu documentation](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-trackpopupmenu).

Tray Exit and window close share one observed shutdown result. Settings cleanup is
awaited, and an independent recorder-stop attempt runs even if it fails. Shortcuts
are stopped without prematurely destroying the input HWND. Full retirement still
requires successful page/recorder settlement. Incomplete cleanup leaves the window
visible with attention and does not replay failed shutdown as a successful retry.
Normal retirement removes the tray icon before destroying the resident HWND.

Verification:

- All 422 Windows tests passed, none failed or skipped, at
  `artifacts/resident-session/tests-dacfee23160e418abe57e4f417bcaadf/resident-session.trx`.
  Coverage includes fake Shell/menu callbacks, queued command admission, Explorer
  restart, failed cleanup, memoized Exit outcomes, independent recorder/shortcut
  stop despite synchronous or asynchronous faults, and real invisible HWND lifetime
  with a fake tray API attached to the real native subclass.
- The final ordinary App Release build passed with zero warnings/errors at
  `artifacts/resident-session/build-b14712b4b5444b0c9610627a3dd4c749/app`.
- Both runs used 180-second deadlines, 4 GiB aggregate process memory caps and
  bounded logs; tests peaked at about 336 MiB and compilation at 165 MiB. Both
  confirmed process-tree cleanup.
- Luna supplied the native API wrapper and session ownership coverage; Sol supplied
  controller/Exit tests and routine review; Astra reviewed native lifetime,
  notification coordinates and failure settlement.

No real Shell tray/menu, Explorer restart, visible app or microphone was exercised.
The user preview is unchanged. This source integration is not native UX acceptance.
Ordinary startup still opens the main window and closing still exits. Hidden
configured startup, hide-on-close, single-instance activation, remaining command
extraction, compact indicator, palette and settings layout are still pending.

## Settings visibility separated from Exit (September 20)

Closing the main window now cancels the native close and hides the existing window
when startup (including RightCtrl initialization) has completed, tray access is
available, and no dialog, model file picker, data transfer, diagnostic export or
history review needs a visible owner. This check does not require recording
readiness: a missing microphone does not prevent hiding Settings. It does not
cancel recording/prestart, close lifetime admission, stop shortcuts, stop the page
timer, flush/cancel settings writes, or replace the page/session. The approach uses
[AppWindow.Hide](https://learn.microsoft.com/en-us/windows/windows-app-sdk/api/winrt/microsoft.ui.windowing.appwindow.hide?view=windows-app-sdk-1.8)
and cancels the native close event; hide preserves the window object.

The window's navigation footer explains tray residence and provides explicit Exit
WhisperDesk, including when the tray is unavailable. Exit reveals the existing
owner before shutdown can await cleanup acknowledgement. Tray Settings and repeat
activation share Show/Restore/Activate, while tray failure and background errors
reveal the current surface without navigating away from pending interaction.
Requests during an active interaction reveal it in place; they do not queue a
surprise navigation after completion. Background errors reveal Settings before
publishing their announcement. Explicit dictation announcements are suppressed
while Settings is hidden. A failed hide leaves a visible explanation; a close
attempt during terminal cleanup preserves the specific cleanup message.

Verification:

- All 428 Windows tests passed with none skipped at
  `artifacts/resident-session/tests-c8b426715a6c41fb98ad98bd368a42f4/resident-session.trx`.
  Visibility tests cover admission and failed-hide recovery ordering. The real
  session/native-input lifecycle test invokes hide/reopen with fake surface actions
  and confirms the same session, input HWND and tray ownership survive, recorder
  shutdown is not started and shortcuts remain active until explicit retirement.
- The ordinary App Release build passed with zero warnings/errors at
  `artifacts/resident-session/build-c2ed188b06404d9693bea9e59b79b10e/app`.
- Both final runs used the existing 180-second deadline, 4 GiB aggregate memory cap
  and bounded logs, peaking at about 338 MiB for tests and 165 MiB for the build.
  All workers, including an initial test compile failure corrected before rerun,
  confirmed process-tree cleanup.
- Luna inventoried visibility/lifecycle dependencies; Sol added tests and reviewed
  navigation behavior; Astra reviewed owner visibility and attention ordering.

Actual WinUI hide/reopen, focus, pickers, tray loss and active recording remain
native acceptance tasks. No visible app or microphone was launched and the user
preview is unchanged. Ordinary startup still activates the window. Startup and
recording orchestration still depend on MainPage, and its 100 ms timer continues
while hidden; this is not proof of the intended idle-performance behavior. Next:
explicit memoized initialization, quiet configured startup, then the compact
indicator, clipboard palette and Settings restructuring. Active-work Exit
confirmation and native daily-use acceptance also remain part of the UX plan.

## Explicit initialization and quiet configured startup (September 20)

App now constructs the window without activating it, installs the tray, and awaits
MainPage.InitializeAsync. One memoized task owns initialization, including RightCtrl
settlement and any queued initial microphone preference save. MainPage.Loaded no
longer starts this work. Shortcut admission, tray recording and recording commands
remain blocked until the full initializer settles. The existing lifetime lease and
terminal checks remain; shutdown cannot be followed by startup reopening Settings.
The page's 100 ms timer starts after initialization rather than in its constructor.

Configured ordinary launches do not call Activate/Show when the selected effective
configuration and microphone are usable and no startup or recovery attention exists.
Setup opens Get started; recovery opens History; configuration repair opens Settings.
Catalog/bundled-runtime absence does not block a valid custom configuration. Invalid
VAD/grammar/cleanup preferences, failed enabled shortcut/RightCtrl initialization,
unsaved runtime defaults and recovery-list failures remain visible. Intentionally
unsupported engineering-only grammar/insertion is passive status in ordinary builds,
so it does not force every default launch visible. Engineering builds remain visible.

An explicit Settings request or error during initialization stays visible: successful
completion never hides an already-open window. Initial navigation respects explicit
user navigation; startup attention replaces informational messages while preserving
existing errors. The obsolete initial Dictate navigation method was removed. No
Activate-then-Hide workaround is used.

Verification:

- All 439 Windows tests passed, none skipped, at
  `artifacts/resident-session/tests-7963a12a9a084b10bcae49bbef55135b/resident-session.trx`.
  New tests cover shared in-flight/completed initialization, synchronous/asynchronous
  fault memoization, and startup visibility decisions including terminal suppression.
  These are orchestration tests, not actual WinUI startup/visibility tests.
- The ordinary native App Release build passed with zero warnings/errors at
  `artifacts/resident-session/build-42b874a9cd9149d1839c6b6409b0a697/app`.
- Final tests/build retained the 180-second deadlines, 4 GiB process-tree caps and
  bounded logs; peaks were about 295 MiB and 165 MiB. All workers confirmed cleanup.
- Luna audited pre-Loaded dependencies/status flags; Sol supplied startup tests and
  routine review; Astra reviewed lifecycle, attention, custom configuration and
  engineering capability behavior.

No visible app, real recording or new user preview was launched. Pre-Loaded native
control projection, actual quiet startup without a window flash or focus change,
early tray actions, concurrent Exit, and recovery presentation need native acceptance.
The constructed Settings page still hosts command orchestration and periodic work.
Idle-performance cleanup, single-instance activation, compact indicator, palette,
Settings layout and active-work Exit confirmation remain unfinished.

## Compact recording indicator (September 20)

Replaced the 440×390 recorder panel with a frameless 400×92 DIP indicator. It shows
preparation, listening, processing, stopping and review states, elapsed recording
time, and a small real microphone waveform. Transcript text, backend disclaimers,
status prose and nested panels were removed. Neutral native surfaces have an opaque
base; the live microphone signal uses the native critical brush with the Listening
label. No synthetic waveform or processing animation was added.

Stop/Cancel commands carry the displayed recording and attempt IDs, recovery
revision when applicable, and a separate pre-start revision for preparation. Stop
never calls the recording toggle handler. Commands are checked on dispatcher entry
and before coordinator mutation; retained/error states expose Review, not Cancel.
Pointer press captures the displayed command so Stop cannot change into Cancel
between press and click. Pre-start cancellation invalidates the matching request;
recovery retry cancellation preserves the existing recovery cancellation path.

Snapshot rendering now controls visibility, including retries while Settings is
hidden. Pre-start changes also render immediately. Successful saved completion
without retained attention hides the indicator. Error/retained/no-speech-with-audio
states remain reviewable. Review opens the existing current-capture recovery controls,
persisted History recovery or configuration as appropriate, then dismisses that
acknowledged attention identity. It does not discard audio. Current-capture recovery
still temporarily uses the existing Dictate surface; a focused replacement remains
part of the Settings/recovery redesign. Active work ignores native window-close
requests. A failed indicator is closed best-effort and Settings provides fallback.

The native window uses WS_EX_NOACTIVATE and TOOLWINDOW with Show(false), no title
bar and no switcher entry. Initial placement follows the foreground monitor; logical
dimensions are converted using the indicator window DPI and clamped to the monitor
work area, including negative screen coordinates. Placement checks are limited to
once a second while visible and move only when bounds change. API contracts were
checked against Microsoft's [extended window styles](https://learn.microsoft.com/en-us/windows/win32/winmsg/extended-window-styles),
[window DPI](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-getdpiforwindow)
and [work area](https://learn.microsoft.com/en-us/windows/windows-app-sdk/api/winrt/microsoft.ui.windowing.displayarea.workarea?view=windows-app-sdk-1.6)
documentation. Native view/HWND construction failures retain cleanup protection.

Verification:

- All 455 Windows tests passed with none skipped at
  `artifacts/resident-session/tests-ffba9749492045dfa1e5d24d8a2c06ce/resident-session.trx`.
  New tests cover stale attempt and same-attempt phase commands, preparation and
  recovery identity, retained/no-speech review, completion dismissal, and 100/150/200%
  placement with negative coordinates and small work areas.
- The final ordinary native Release build passed with zero warnings/errors at
  `artifacts/resident-session/build-5cf65a99293d4c81afbdae4ab4b58507/app`.
- Final tests/build retained 180-second deadlines, 4 GiB process-tree memory caps
  and bounded logs, peaking at about 412 MiB and 348 MiB. All process trees confirmed
  cleanup. An existing launch-failure drain was marked explicitly unawaited to
  preserve its intended independent recorder-stop behavior without compiler warnings.
- Luna implemented the compact view; Sol supplied state/identity/placement tests
  and routine review; Astra reviewed command targeting, native ownership and recovery.

No actual native indicator, mouse action, focus behavior, high contrast, text scaling,
monitor change or live microphone was exercised. These tests prove state/placement
logic and compilation, not visual polish or native interaction. The existing user
preview remains unchanged. Palette, single-instance activation, idle-performance
cleanup, Settings/recovery layout, active-work Exit confirmation and native daily-use
acceptance remain unfinished.

## On-demand clipboard palette

The conventional tray menu now has a real Clipboard… command. It opens one lazy,
App-owned tool window with neutral native light/dark surfaces, search, a selectable
list of recent transcriptions and saved snippets, full-text preview and Copy/Close.
Search accepts keyboard selection and Enter to Copy; Escape from child controls or
window deactivation dismisses it. Copy success stays visible with truthful feedback.
Opening is explicit; recording completion never opens it. This surface does not
monitor the system clipboard or attempt external insertion.

Queries debounce while typing and materialize bounded results from both sources,
with a shared 100-item display limit and a quota preventing snippet starvation.
Dismissal cancels pending work and clears search, selection and cached text. A new
open/search generation rejects stale completion. Copy rereads the exact source ID,
rejects changed/deleted text, and rechecks generation/admission immediately before
the existing nonroaming clipboard writer runs. Clipboard busy, unavailable and
persistence-unconfirmed results remain distinct from success.

Data operations, modal admission loss, Settings activation and content mutations
dismiss the palette. Snippet writes now share the data gate used for palette reads
and clipboard publication. Shutdown cancels the palette before draining its lifetime
leases; presentation failures cannot bypass the independent recorder stop. Cleanup
failures remain visible. A failed palette offers its recorded error through a later
explicit tray request. The native window activates only on request and does not
force focus back to another application when dismissed. Window API behavior follows
Microsoft's [windowing overview](https://learn.microsoft.com/en-us/windows/apps/develop/ui/windowing-overview).

Luna implemented the bounded store queries and native view. Sol added flow/store
regressions and reviewed behavior. Astra reviewed ownership, stale-copy authority,
data exclusion and exit failure paths. Automated verification is recorded below.

Native visual polish, focus/keyboard behavior, text scaling, high contrast, mixed-DPI
monitors and real clipboard use are not yet exercised. Palette shortcut and supported
external Apply remain work, along with single-instance activation, idle rendering,
Settings/recovery restructuring and active-work Exit confirmation. The frozen user
preview remains unchanged; these are source/build changes, not a replacement user
candidate.

Palette verification:

- 472 Windows tests passed, none skipped, at
  `artifacts/resident-session/tests-4783c72e45a6476382667b4bd54e44b6/resident-session.trx`.
  Coverage includes late searches after reopen, cancellation while waiting for the
  data gate or source read, lifetime drain, changed/deleted source rows, clipboard
  outcomes, bounded results, source fairness and tray admission.
- Final ordinary Release build passed with zero warnings/errors at
  `artifacts/resident-session/build-3b89897a114a4fef8b364579f0cc0dc8/app`.
- Final test/build jobs peaked at about 349/365 MiB and confirmed empty process
  trees under the existing 180-second, 4 GiB, bounded-output launcher. An intermediate
  test exposed an ordering assumption in its cancellation observer; it now observes
  the caught cancellation and still requires operation settlement and no publication.
- Source review verified that DisplayArea.WorkArea offsets are relative to display
  bounds, so native placement adds OuterBounds once. Actual mixed-monitor acceptance
  is still required.

## Single-instance startup and data ownership

A custom synchronous STA entry point preserves COM-wrapper initialization and the
generated WinUI dispatcher synchronization context, while claiming ownership before
any NativeStore, recorder or window is constructed. The app resolves an immutable
canonical data root, validates preview capability/isolation using the existing
parsers, and rejects missing/duplicate roots and directory-link aliases. The key
identifies the root, not the recording profile. A repeated valid launch requests
Settings in the existing instance; its arguments never reconfigure that session.

Windows App SDK registration redirects within the SDK's app/version scope. A
per-user root mutex and a persistent, exclusively open `.resident.lock` file cover
participating builds and smoke tests outside that scope, including physical path
aliases that have different lexical keys. A leftover empty lock file is harmless;
the live file handle owns the lock. No lock file is deleted or truncated on release.
Different data folders remain independent. Older binaries built before this lease
cannot honor it, so exclusion against those binaries is not claimed.

Redirected launches create no XAML window or store. A failed or timed-out redirect
shows a launch error rather than starting another session. The ten-second COM-aware
wait retains event ownership through late completion and observes late failures.
It follows Microsoft's [single-instance STA guidance](https://learn.microsoft.com/en-us/windows/apps/windows-app-sdk/applifecycle/applifecycle-single-instance).
Successful redirection means that the request was delivered/queued; it does not
prove that the primary finished startup or became foreground.

Activation requests coalesce until the existing Settings owner is attached. They
are dispatched onto its UI queue, preserve explicit visibility during startup and
only reveal the current cleanup/error window during shutdown. Valid smoke launches
keep their own runner/result flow and acquire the same root lease; rejected smoke
launches can write the existing bounded failure receipt but never run against an
owned store. Luna inventoried/extracted bootstrap helpers, Sol supplied regression
and native-primitive tests, and Astra reviewed identity, apartment and ownership
decisions.

Native packaged/unpackaged repeat-launch, Explorer/Start-menu foreground behavior,
launch-during-recording, startup failure and shutdown acceptance remain required.
The app and microphone were not launched for this verification, and the frozen
delivered user preview remains unchanged. Broader Settings/idle-performance work,
palette shortcut/insertion and packaging/release readiness remain open.

Single-instance verification:

- All 494 Windows tests passed with none skipped at
  `artifacts/resident-session/tests-99fa689bb2a341b1b8d07f69a40a2983/resident-session.trx`.
  New cases cover pre-attachment/coalesced activation, queue rejection and shutdown,
  canonical identity across launch profiles, malformed/smoke launches, real Windows
  mutex and physical file-lock exclusion, independent roots, release/reacquisition,
  and STA redirect completion, original errors and bounded timeout/late settlement.
- An intermediate run caught validation occurring after Windows had normalized
  trailing dots/spaces away. Raw root spelling is now checked before normalization;
  ordinary dot navigation still resolves consistently.
- Final ordinary native Release build passed with zero warnings/errors at
  `artifacts/resident-session/build-bb0deeb241f842b1a42b0b62a840e7a7/app`.
- Final test/build jobs peaked at about 320/351 MiB. Both retained 180-second
  deadlines, 4 GiB aggregate process-tree caps and bounded logs; cleanup was confirmed.
  These tests exercise Windows primitives and pure coordination, not real two-process
  AppInstance redirection or visible native UX acceptance.

## Idle presentation and held-key wakeups

The page no longer starts a permanent 100 ms status timer. Recorder structural
revisions complete an asynchronous signal under the existing coordinator lock;
continuations run asynchronously and no UI callback executes under that lock.
The revision check and wait share the publication lock, preventing lost changes
between reading a snapshot and waiting. Audio amplitude/sample updates retain their
revision and do not wake the structural observer.

A cancelable page observer coalesces UI requests. It refreshes readiness, indicator,
grammar status and first-dictation/History completion on change. Async History work
is serialized; a change while it awaits causes another drain. Every newly observed
recorder/grammar task gets one settlement refresh even when already complete, closing
the race where admission rendered before task settlement. Identity deduplication
prevents completed tasks from creating an idle loop. Settings visibility and changed
gate/modal/data/model facts also invalidate presentation, without a periodic poll.

The only page timer now runs during `Recording`, for real elapsed time and waveform.
It does not repaint hidden Settings telemetry. Preparation, transcription, retained
attention and ordinary idle use explicit state/completion updates. Privacy admission
no longer attaches an additional timer handler. Presentation watchers are canceled
before lifetime drain and retired before their cancellation source is disposed.

Right Ctrl's independent 50 ms watchdog also no longer runs while installed but
idle. It arms on a gesture receipt, keeps checking evidence through unsettled end,
and disarms after matching acknowledgement. Each arm captures the exact receipt;
retirement defers while an evidence callback can still publish. The reusable timer
keeps existing terminal drain guarantees. Distinct status changes notify the UI
through the existing dispatcher instead of depending on the page timer.

Luna inventoried poll-only responsibilities, Sol added snapshot behavior regressions
and independently reviewed held-key races, and Astra implemented/reviewed the
watchdog and lifecycle decisions.

Verification:

- All 502 Windows tests passed, none skipped, at
  `artifacts/resident-session/tests-4614cf10adf34f0f865d5f0a685bc1e4/resident-session.trx`.
  New coverage includes structural lifecycle/discard wakes, lost-notification safety,
  amplitude-only suppression, observer cancellation without recorder cancellation,
  idle/active watchdog arming, old-arm rejection, timer reuse/drain and status callbacks.
- The ordinary Release build passed with zero warnings/errors at
  `artifacts/resident-session/build-95bcc0f526c644458b827cf32fd3a4dd/app`.
- Test/build workers peaked at about 374/362 MiB, with the existing 180-second,
  4 GiB, bounded-output limits and confirmed process-tree cleanup.

These results prove the tested notification/watchdog behavior and compilation.
Actual native idle CPU/wakeup counts, recording/focus/held-key behavior, dynamic
monitor changes with a static attention indicator and full visual acceptance have
not been measured. No app, microphone or speech model was launched for this check.
Settings/recovery restructuring, palette shortcut/insertion and broader packaging
and release readiness remain work; the frozen user preview stays unchanged.

## September 20 — Audio preferences and restrained Settings structure

The main window is now titled WhisperDesk Settings. Audio is the ordinary Settings
landing page, with the microphone selector, current model/setup evidence and actual
shortcut status visible before the optional test. The old Dictate hero and decorative
local-processing badge are removed. The recorder, meter and transcript remain in one
collapsed Test dictation section, with an explicit disclosure that it saves to History.
Explicit test, snippet append, current-capture recovery and indicator-failure fallback
reveal that section. Normal startup, tray Settings and recorder completion do not
automatically show the transcript. The existing internal dictate tag/namescope preserve
command and engineering-preview ownership; microphone controls are not duplicated.

Settings navigation prioritizes Audio, Speech models and Dictation preferences, followed
by supporting configuration/data surfaces. Recording shortcuts, voice detection and
output now have distinct preference groups; search maps microphone, shortcut, VAD and
output terms to their actual controls. Advanced/reference sections start collapsed.
Headings and corner radii are reduced, retaining the Windows neutral theme resources.
Setup/readiness guidance now describes shortcut/tray use and the palette, and reflects
the actual microphone location. This is the first Settings restructure, not complete
visual acceptance or a replacement for focused recovery.

Luna handled bounded inventories and catalogue/guide copy changes. Astra reviewed the
surface split and recovery ownership; Sol reviewed the resulting navigation/controls.
A focused test caught an incorrect expected search category introduced during test
updates: history cleanup correctly belongs to Privacy; the assertion was corrected.

Verification on the final source:

- 97 focused Core tests passed (search, first-use guide and recording readiness):
  `artifacts/resident-session/coretests-a34268425f50449cb7960b44ec10683f/settings-ux.trx`.
- All 502 Windows tests passed, none skipped:
  `artifacts/resident-session/tests-1a6bfa2263e84624bcb257b0dfa32cb3/resident-session.trx`.
- Release x64 base build passed, zero warnings/errors:
  `artifacts/resident-session/build-5df99d0d32e847deb13599a8b1051025/app`.
- Final Core/Windows/build workers peaked at 545/337/365 MiB with confirmed cleanup,
  enforced 180-second deadlines, 4 GiB aggregate commit limits and bounded output.

No app, microphone or model was launched. Native appearance, high contrast, scaling,
keyboard/focus and recovery interaction still require real UI acceptance. Theme
Light/Dark overrides, further settings consolidation and focused recovery, palette
shortcut/insertion and release readiness remain open. The delivered preview is unchanged.

## September 20 — Saved appearance across native surfaces

Dictation preferences now includes Appearance with Follow Windows, Light and Dark,
plus an explicit Save action. The session owns the isolated appearance.theme setting;
loading and saving it does not alter runtime/microphone configuration or start capture.
Unknown values remain unchanged on disk and display a local warning while using the
Windows mode. Save uses the existing data gate and lifetime admission, publishes only
after persistence, and reports visual refresh failure separately from save failure.

App-owned UISettings and AccessibilitySettings events coalesce onto the UI dispatcher.
They read the current committed preference at delivery and update Settings, an existing
indicator and an existing palette without showing or activating them. New transient
windows receive the current appearance before first Show. Windows-following uses the
documented foreground-color test; forced caption themes are released in high contrast
or when accessibility state is unavailable. The closed coalescer makes late events
inert and subscriptions detach when the owning Settings window closes.

Official API contracts consulted:
- https://learn.microsoft.com/en-us/windows/apps/desktop/modernize/ui/apply-windows-themes
- https://learn.microsoft.com/en-us/windows/windows-app-sdk/api/winrt/microsoft.ui.xaml.frameworkelement.requestedtheme?view=windows-app-sdk-1.8
- https://learn.microsoft.com/en-us/windows/windows-app-sdk/api/winrt/microsoft.ui.windowing.titlebartheme?view=windows-app-sdk-1.8

Luna updated the settings catalogue/search assertions; Sol added five persistence and
admission tests and reviewed the wiring; Astra reviewed theme, accessibility and
lifecycle decisions. Tests cover restart without capture, unknown-value preservation,
key isolation, busy/closing refusal and a SQLite-triggered save failure leaving the
published and stored preference unchanged.

Validation uncovered and corrected a separate elapsed-deadline defect in the shared
build runner. See BUILD_GATE_SAFETY.md for the anomalous receipt, limits of causal
evidence, fix and 12 passing runner checks. The overlong first build is not treated
as a bounded pass. Fresh final verification used the corrected runner:

- 507 Windows tests passed, none skipped:
  `artifacts/resident-session/tests-fc50701cc5ff4c1893d249b67b8845b0/resident-session.trx`.
- 100 focused Core tests passed:
  `artifacts/resident-session/coretests-a6d3cb68ad84463dac859c3806bd7e2d/settings-ux.trx`.
- Release x64 base build passed in about 17 seconds with zero warnings/errors:
  `artifacts/resident-session/build-75232985d65642188e1abc2081759ec9/app`.
- Final Windows/Core/build workers peaked at 364/534/361 MiB, with confirmed cleanup.

Native visual/high-contrast/caption/focus acceptance is still unverified. No app,
microphone or model was launched and the delivered preview was not replaced. Further
Settings/recovery consolidation, palette shortcut and ordinary-app insertion, packaging
and release acceptance remain open.

## September 20 — Configurable clipboard palette shortcut

The palette now has a separate enabled/chord preference under Dictation preferences.
Ctrl+Alt+V is suggested, with the shortcut off until explicitly enabled. Clipboard
remains accessible from the tray. The tray displays the shortcut only when a native
registration is active. Invalid saved values are preserved until corrected; recording
preferences are never used as the palette's persisted keys.

The resident input host owns both shortcut services on its existing HWND. Recording
keeps its original registration range/subclass; Palette uses a closed distinct scope,
its own native wrapper and timer, and the tested Toggle dispatch/save transaction.
Palette rejects Hold and never advertises external hold admission. Cross-action chord
conflicts are rejected before registration or persistence in both directions, including
the shared recording save path used for import. App saves reserve the recorder gate
through registration/persistence so concurrent shortcut changes cannot race. Failure
keeps the previous binding, and shutdown invalidates queued actions and disposes both
services before the input HWND is destroyed.

Palette invocation rechecks current lifetime/admission and does not interrupt a held
recording gesture. Repeated invocation of the open palette preserves search and any
in-flight copy. Keyboard Copy rejects modified or repeated Enter, including when a
native button has focus; pointer Copy remains an explicit action. These changes add
no clipboard monitor, external paste or idle timer.

Luna implemented the typed settings/tests and inventoried constants. Sol added five
shared-HWND/conflict/rollback/shutdown tests with a shared fake native registry. Astra
reviewed ownership/admission and identified repeated-Enter hardening. Focused tests
caught three incorrect test expectations (Ctrl+V is permitted by the shared parser,
and sorted keys put chord first); those expectations were corrected without narrowing
the supported chord grammar.

Final verification:

- 512 Windows tests passed, none skipped:
  `artifacts/resident-session/tests-ff76f44edd73413c9abfe76ca5184b4f/resident-session.trx`.
- 109 focused Core tests passed, none skipped:
  `artifacts/resident-session/coretests-914f9f32fbe644c0851bcc0fa9519159/settings-ux.trx`.
- Release x64 base build passed with zero warnings/errors:
  `artifacts/resident-session/build-6ac9f1f75296494c9bf945e72c0a4d9c/app`.
- Final Windows/Core/build workers peaked at 362/525/383 MiB with confirmed cleanup
  under the corrected elapsed-deadline runner, bounded output and job memory limits.

No native app, microphone or model was launched. Real keyboard registration/conflict,
modifier release, repeated invocation, focus and accessibility behavior still need
native acceptance. The delivered preview is unchanged. Ordinary-app insertion,
focused recovery, remaining Settings consolidation and packaging/release work remain.

## September 20 — Active dictation exit choices

Explicit Exit now has a reversible decision phase before palette, page, input or
session shutdown. Recording/transcription offers Finish and exit, Discard and exit,
and Keep running (the default). Preparing offers cancellation; cancellation already
underway offers an awaited finish. Another owned dialog, picker or recovery action
is revealed for completion instead of interrupted. Closing Settings still hides it.
Keep running restores admission and hides Settings again if the exit dialog revealed it.

New recording/retry/configuration actions are blocked while deciding or finishing;
Stop/Cancel and already-owned hold releases remain available. The Core action checks
recording and attempt IDs atomically, joins existing discard work and observes actual
source teardown, artifact cleanup and saved state. A stale prompt cannot discard a
new recording or retry. Finish/Discard failure stays nonterminal and reveals recovery.
A save that wins cancellation remains truthfully marked as saved; an old test which
expected false despite its successful save was corrected. Already-saved history is
never deleted by a late Discard choice.

Finish explicitly offers/awaits the final grammar/insertion observation before
teardown. Even a nonbusy snapshot waits for recorder and result-action settlement,
because Completed can precede final source cleanup. No lifetime lease or recorder
gate crosses into shutdown drain. Concurrent Exit requests share one decision;
Keep running or a decision failure permits a later request.

Luna inventoried existing dialog/test patterns and diagnosed the test wait points.
Astra reviewed attempt ownership and the completion-to-insertion handoff. Sol added
12 tests and reviewed the final admission/lifecycle changes.

Verification:

- 524 Windows tests passed, none skipped:
  `artifacts/resident-session/tests-651a09fc7ee940e7bc2653148162f642/resident-session.trx`.
- 82 focused recorder/ownership/recovery/permission/Core session tests passed:
  `artifacts/resident-session/coretests-d5dc127e1e16460da2ad48f2105020dd/settings-ux.trx`.
- Release x64 base build passed with zero warnings/errors in about 18 seconds:
  `artifacts/resident-session/build-1e641f469a0443219de4bd52ab813f40/app`.
- Final Windows/Core/build workers peaked at 360/525/408 MiB with confirmed cleanup.

The first Core run was incorrectly launched inside the restricted sandbox. Private
directory checks failed before source/provider test signals could fire, and existing
unbounded signal waits stalled the suite. The 180-second job deadline stopped it and
confirmed cleanup (537 MiB peak); evidence is in
`artifacts/resident-session/coretests-3def93bc09eb4016bf6d46d194dff5e6/process.json`.
The same recorder suite passed with the required Windows handle access. Future
recorder/ownership/recovery tests need that access, like the Windows suite; do not
weaken the private-directory checks or bypass the bounded launcher.

The app was not launched and the frozen user preview was not replaced. Native
dialog layout, focus restoration, real held-key behavior and microphone acceptance
remain unverified. This is a source checkpoint, not release or visual acceptance.

## September 20 — Focused current recording recovery

Current retained recording recovery now lives at the top of History & recovery,
separate from Audio's optional test. It presents current snapshot text, explicit
Copy, Retry transcription or Save transcript, and confirmed Discard recording or
Finish audio cleanup. Saved history is never offered Retry. Storage copy promises
restart recovery only when the coordinator reports that capability. An ordinary
active capture does not expose retained-recording actions.

The existing Audio Cancel control now handles live work only. Manual retained retry
has Stop retry, keep audio; the indicator and Audio cancellation paths route to that
same exact retry instead of generic destructive cancellation. The persisted inbox
also has its own visible Stop retry control. Source/helper work is still awaited;
there is no forced process abandonment or inference added while idle.

New Core retained commands check recording ID, attempt ID and recovery revision
atomically, require a settled retained capture and reject live or stale targets.
Stopping a retry captures its cancellation source under the coordinator lock and
signals it outside that lock. App actions reserve the recorder gate, revalidate
after confirmation and release it before shutdown drain. Copy rechecks the displayed
target/text under the shared data gate immediately before the explicit clipboard write.

Indicator Review/failure fallback, readiness, guide and failed Exit now reveal the
focused recovery section where appropriate. Live indicator failure still exposes
Audio controls; microphone/configuration-only Review goes to Audio. Navigation is
explicit; successful background dictation does not open History. The current owned
recording is omitted from the separate inbox rows while its focused controls own it.
No transcript is taken from the optional test's editable display state for recovery.

Luna implemented the presentation projection and updated guide/inbox copy. Sol added
13 cases across retained commands and presentation, updated existing guidance tests
and reviewed the integration. Astra found the remaining destructive live Cancel paths
during manual retry; both were changed to stop-and-keep. Review also corrected Copy
admission refresh and the indicator-failure fallback.

Verification:

- 537 Windows tests passed, none skipped:
  `artifacts/resident-session/tests-731db2383a5640298ee90f339895c40d/resident-session.trx`.
- 191 focused Core settings/guide/recorder/ownership/recovery tests passed:
  `artifacts/resident-session/coretests-39b22fa7a96049e3a33b40719ff7614c/settings-ux.trx`.
- Final Release x64 base build passed with zero warnings/errors in about 17 seconds:
  `artifacts/resident-session/build-89980bed739a4ff192845039b927e483/app`.
- Windows/Core/final build workers peaked at 406/529/374 MiB with confirmed cleanup,
  under the bounded deadline/output/job-memory launcher. No stalled runs this slice.

No native app, microphone or model was launched. Actual dialog wrapping/focus,
keyboard accessibility, real retry cancellation and visual acceptance remain open.
The frozen preview is unchanged. Ordinary-app insertion, remaining preferences
consolidation, a new acceptance candidate, packaging and release-readiness remain.

## Neutral Settings information text (September 20)

Six ordinary Settings descriptions/status labels now use secondary text rather
than the accent brush: voice detection, grammar/insertion availability, custom
runtime help, license status, setup guidance and microphone guidance. Existing
status wording, live announcements and native error controls are unchanged.
The ordinary app already uses neutral WinUI surfaces and saved Windows/Light/Dark
appearance; native visual acceptance is still pending. The delivered preview and
unrelated selected-text engineering preview changes were not modified.

Validation: bounded x64 Release base build succeeded with zero warnings/errors
in 17.23 seconds, peak owned-job memory 361.9 MiB, confirmed cleanup. Output:
`native-v3/artifacts/resident-session/build-38c4fd90b6c84c66ac4a02bf9843f3e8`.
