# Resident utility candidate acceptance notes - 2026-09-21

Current status, September 22: use the [PRD alignment record](PRD_ALIGNMENT_WORKLIST.md)
and [automatic-delivery acceptance checkpoint](AUTOMATIC_DICTATION_DELIVERY.md#current-acceptance-checkpoint-september-22)
for candidate `build-5281d0ca0b364519954ae60a90f1c7df`, its passing build/existing checks,
interrupted desktop inspection and open live gates. The synthetic-speech receipt there
belongs to the preceding a486 candidate. The sections below are historical
candidate-specific receipts; their then-current support limitations and next steps
must not override the current PRD or be attributed to the latest binary.

Candidate `artifacts/ux-readiness/build-e05025efe9854da5add3d37507dd7be6` passed the stronger dependency-closure run `artifacts/utility-verification/fa3672b368a54572bb0ebc9d8e61ba9f`. That run predates the verifier's new pristine-initial-data check, so it is not final initial-state acceptance. The earlier `build-356af109cd524f58b0d4a0952e11bf3d` was correctly rejected by successive closure checks while the NSec runtime provenance was being reconciled.

The NSec difference is now explained for the normal `dotnet build` path: `NATIVE_RUNTIME_PACKAGE.md` documents the 278,528-byte ReadyToRun runtime assembly, while the normal build resolves the `lib/net9.0` asset at 111,104 bytes. The official NuGet archive was independently stream-hashed and matches both the cached archive and offline-feed archive. A separate normal-build input manifest and provenance receipt now describe that resolved asset. This establishes the normal-build input provenance only; it is not Release publish, ReadyToRun, signing, or redistribution acceptance.

The real staged RecorderSmoke run `artifacts/utility-verification/9d3287d54fac4dc3b19fd96205f1ef79` emitted: “PASS synthetic recorder -> canonical spool -> private CPU bridge: 83840 samples, final phrase matched, one history save, audio deleted by verified handle; actual backend unavailable.” The job peaked at 3,856.9 MiB and cleanup was confirmed. This exercises the existing synthetic WAV and callback-based recording path; it does not verify SQLite persistence or microphone capture.

The latest observed desktop run is `artifacts/utility-verification/540c76578b4d4569ab8897ba1d95fac8`: it exited cleanly, cleanup was confirmed, and peak job memory was 136.7 MiB. The first window opened at a stable size of about 1,000 DIPs with navigation labels. Expanded and collapsed layouts then kept a stable width, and first-run dictation setup succeeded through the UI. No microphone capture was tested. The earlier desktop run `af8d9141774946638700fa4bc9970117` had observed a width jump and stale model checking; the later layout/setup observations supersede those UI findings.

The verifier now requires pristine `preview-data` containing only the pinned model and its complete verified notice bundle; preseeded settings or database state fail. Run `artifacts/utility-verification/b251ebdbc6af46ceaad54800250d4d28` correctly rejected e050 after its UI session had created settings. That is an expected rejection of an already-used data root, not an application failure.

Fresh candidate `artifacts/ux-readiness/build-be591e6e2fb241fbb027aa401f86ab91` passed the complete initial-assembly check in `artifacts/utility-verification/5702dae7cef941cd82c08736d3028afe`: 24 speech payloads, two offline dependencies, the pinned insertion helper, model, four notice assets plus their fixed manifest, required UI artifacts and pristine data. Build peak was 399.4 MiB; verifier peak was 13.6 MiB; both exited normally with confirmed cleanup. Build had zero warnings/errors. This fresh candidate has not been launched; native UI observations above belong to e050 and the source changes it contains. Its launcher is `Launch WhisperDesk UX preview.cmd` in the candidate directory.

The bounded utility wrapper offers `Build`, `Verify`, `CoreTests`, `RecorderSmoke`, and `Desktop`. Build, focused Core tests and smoke phases use bounded child jobs with 180-second deadlines; candidate closure verification uses 60 seconds and a 1 GiB memory limit; desktop observation has a configurable 60–1,800-second deadline. Child output is capped at 128 KiB, and each phase records logs and process receipts. These runs do not establish release, signing, package, or redistribution acceptance.

Existing user-test and frozen preview outputs remain untouched. The assembly milestone is verified; full product acceptance remains open. Next visual work is to simplify the model/setup prose and competing setup actions, then inspect the conventional tray menu, transient recording indicator and palette in light/dark/high-contrast use. Real microphone dictation, third-party insertion, and full release acceptance remain separate checks.

## Model setup simplification, later September 21

The model card now has a truthful availability label and a single contextual primary action. The first-time setup button lives beside its verified model; downloaded/selected models no longer show redundant download/select actions. Engine repair remains visible when necessary, while technical detail starts collapsed. Existing import, consent, verification, custom-setting and transactional save behavior is retained. Selection, setup and engine-check cancellation now leave a terminal result rather than stale Selecting/Checking/Cancelling text. Late cancellation after persistence reports the saved result. Sol reviewed these terminal paths with no findings.

Focused Core run `artifacts/utility-verification/8e9feb0696ce46678e20f3a81bc7a16b` passed 75 tests, including new presentation cases and existing setup/readiness/draft policies. Peak job memory was 547.9 MiB and cleanup was confirmed. This suite covers presentation/policy decisions; the App event-handler terminal messages were checked by review and compilation, not runtime cancellation injection.

Final candidate `artifacts/ux-readiness/build-ece96804dc48468baa01a06a04f16c95` passed native build and complete initial-assembly closure verification in run `artifacts/utility-verification/684512c3f68a4f90826ac7eee45d1551`. Build peak was 421.1 MiB and verifier peak 13.5 MiB; both completed with confirmed cleanup. The candidate includes the terminal-message fixes. Its launcher is `Launch WhisperDesk UX preview.cmd` in that directory.

Native observation run `artifacts/utility-verification/abfb3e95819c4a70bc075def259dab82` launched that candidate, but Computer Use activation returned `GetCursorPos failed: Access is denied. (0x80070005)`. After refreshing the returned window binding, capture returned `IGraphicsCaptureItemInterop.CreateForMonitor failed: Could not capture the given monitor. (0x80070057)`. No Settings interactions or recording were performed. The exact candidate process (PID 46092) was then stopped after rechecking its executable path. The runner recorded desktop passed=False, peak 129.1 MiB, cleanup confirmed. This is an interrupted native observation, not a visual or graceful-exit pass. The earlier successful desktop observations apply to the earlier candidates only.

This candidate has been launched and its data root may contain startup-created state; its pristine-initial-data receipt describes the state before that launch. Do not delete its data to rerun initial-state acceptance. The previously delivered fresh candidate and frozen previews are preserved. Next acceptance work remains visual inspection of the simplified model page, the actual tray menu, indicator and palette, followed by microphone/focus/theme/scaling checks.

## Palette search and expected-control capture foundation

Candidate `artifacts/ux-readiness/build-bbaf088ad085401385770c72e6d2e957` includes the palette search-preservation correction: dismissal clears results/preview but retains the query, and explicit reopen refreshes it. Build and complete initial-assembly closure passed in `artifacts/utility-verification/03c5879920064c48b1ae387e7620da57`, with peaks of 396.0 MiB and 13.5 MiB, confirmed cleanup, and zero build warnings/errors. This candidate has not been launched. Previous visual observations do not establish this new palette interaction.

That checkpoint added the negotiated native expected-control capture foundation for palette Apply; exact artifact and tests are recorded in `INSERTION.md`. The bbaf candidate stages the preceding pinned helper and exposes Copy only. The later integration below supersedes this source status while preserving that candidate. Sol reviewed search preservation and the early expected-identity fence without remaining findings.

## Palette Apply candidate

Fresh candidate `artifacts/ux-readiness/build-982328d3750c4513b627abee1ff6ca94`
includes per-opening palette Apply and the promoted 293,376-byte insertion helper
documented in `INSERTION.md`. It passed native build and complete initial-assembly
closure in `artifacts/utility-verification/26d9e4ee30824954a6ebe3c70c64eb93`.
Build peak was 399.5 MiB; verifier peak was 13.4 MiB. Both completed with confirmed
cleanup. This candidate has not been launched. Its launcher is
`Launch WhisperDesk UX preview.cmd` in the candidate directory.

The focused palette suite passed 84 tests, insertion suite 134 tests, and all eight
insertion staging gates passed; exact receipts and the resolved sandbox-only
directory-lease failure are recorded in `INSERTION.md`. Final Sol review was clean.
An earlier candidate `build-7adcb89514fd46859528786ebfd93e9b` also built and passed
closure but predates the final admission-loss render correction; use 982 above.

User acceptance should verify these visible behaviors in the latest candidate:

1. In Settings, choose Windows, Light and Dark appearance. Check readable neutral
   surfaces, clear labels and restrained accent use. Close Settings and confirm
   the app stays in the tray; its menu should use ordinary command rows.
2. Open the palette from the tray. Search for saved text, select it, Copy and paste
   manually into a disposable field. Enter should Copy; Escape/click-away should
   dismiss. Reopen and confirm the search is preserved. Apply is unavailable here.
3. With insertion explicitly enabled and the palette shortcut configured, focus
   a supported classic single-line Edit test field and invoke the shortcut. Select
   saved text and Apply. Check the destination yourself; only one attempt is allowed
   per opening, with no automatic focus restoration or retry. Browser/Electron,
   rich-text and multiline fields are outside the current support profile.
4. Reopen the palette to read the retained Apply result. If confirmation was
   unavailable, inspect the destination before another attempt. Change the output
   choice to Copy and confirm Apply becomes unavailable while Copy still works.

No new desktop observation is claimed. Native focus handoff, actual destination
mutation, microphone recording, tray/HUD/palette visuals, theme/scaling/accessibility
and release acceptance remain open. Earlier screenshot observations apply only to
their recorded candidates, not this new Apply flow.

## Session-only shortcut pause

Candidate `artifacts/ux-readiness/build-2310729bb5344639b2d86cd68bd5cf75` adds the
checked native **Pause keyboard shortcuts** menu row and paused status in Settings.
Saved preferences and hotkey registrations remain intact. New keyboard recording,
Right Ctrl and palette starts pause; active recording, matching hold release,
toggle Stop and tray controls remain available. Shortcut prestart cancellation
is limited to preparation before the recorder has claimed ownership. Pending
palette shortcut opening is invalidated; already-open palettes remain usable.

The input lifecycle suite passed **202 tests, none skipped** in
`artifacts/utility-verification/9810987b2c2f4f0c85eea985a86a22f4`, peak 363.6 MiB,
confirmed cleanup. Coverage includes recording/palette stale callbacks, held-key
resume, unadmitted hold cancellation, saved shortcut changes while paused, active
standard/external hold release, Right Ctrl pending receipt cancellation and deferred
rearming, plus existing input-host, App-flow, exit and tray regressions. The first
run `1c8d79b8281f41998381f25abf15e4a7` passed 199 and failed one new fixture case:
an unmatched Right Ctrl Up intentionally triggered evidence-loss protection. The
corrected case uses a physical Down/Up sequence and still requires a fresh release
after resume. Sol identified a separate resume publication race; intent/revision
now publish atomically. Final review found no remaining issues.

The full App built with zero warnings/errors and passed initial-assembly dependency
closure in `artifacts/utility-verification/bd023ccb8eba48c9af0c64922ca58316`.
Build peak was 412.7 MiB; verifier peak 13.6 MiB; cleanup was confirmed for both.
The candidate has not been launched. Its launcher is
`Launch WhisperDesk UX preview.cmd`. Earlier candidates remain untouched.

Native acceptance still needs the real Shell menu checkmark, physical-key release
and resume while recording, pause during keyboard preparation, continued tray
Start/Stop/Clipboard access, and restart restoring saved preferences. App prestart
and palette-opening composition were reviewed and compiled, not exercised through
the WinUI desktop in these tests. These checks do not replace microphone, actual
destination, theme/scaling/accessibility or release acceptance.

## Direct Settings destinations

Candidate `artifacts/ux-readiness/build-25476cf8ee10468da762e10700251d91` replaces
the long Dictation preferences page with direct Shortcuts, Output, Appearance and
Advanced navigation. Voice detection moves to Audio. Primary forms open directly;
provider/profile and custom runtime/license groups remain under Advanced. Existing
controls and drafts are retained. Leaving Advanced clears the license entry.

Search now navigates to actual pages. Duplicate Models, Vocabulary and Privacy
cards and the unavailable Integrations section are removed. Speech engine status
has one home on Speech models. Search returns nine available sections and retains
the old Integrations enum only for source compatibility. The model/runtime repair
links now open Advanced; shortcut setup links open Shortcuts. Data-operation
redirection remains before destination rendering and license clearing.

The focused search suite passed **39 tests, none skipped** in
`artifacts/utility-verification/c12b2770c06b46cd98cd108f8df15f1f`, peak 549.4 MiB,
confirmed cleanup. App build and full initial-assembly dependency closure passed in
`artifacts/utility-verification/4035d4f046eb45489a0560b1ed2df2cf`, with zero build
warnings/errors, build peak 413.7 MiB and verifier peak 13.6 MiB. Both phases exited
normally with confirmed cleanup. The candidate has not been launched; a subsequent
source-only change removed whitespace on one blank XAML line. Previous candidates
are preserved.

These results cover search metadata and compiled XAML/code, not actual layout or
navigation behavior. Desktop acceptance still needs switching destinations with
unsaved drafts, search jumps and keyboard focus, runtime repair links, leaving a
partially entered license, refusal to navigate during active data/modal operations,
and 100/150/200% scaling with light/dark/high-contrast themes. The source retains
the quiet tray lifecycle and does not start recording on navigation.
Sol's final source review found no actionable issues in routing, focus transfer,
data-operation gates, draft retention, license clearing or event bindings.

### Latest Settings candidate capture attempt

Candidate `build-25476cf8ee10468da762e10700251d91` was subsequently launched with
the bounded Desktop verifier in
`artifacts/utility-verification/403c616209dc4c8e963ade9aa200780e`. Windows returned
a distinct `WhisperDesk Settings` window, but screenshot capture failed with
`IGraphicsCaptureItemInterop.CreateForMonitor` error `0x80070057`. A fresh window
binding produced the same failure. No UI input or recording occurred.

The exact candidate PID 45680 and executable path were checked before terminating
that test process. The runner reached terminal exit and confirmed cleanup, with
98.8 MiB peak job memory. This interrupted observation is a failed Desktop check,
not graceful-exit or visual acceptance evidence. The previously delivered preview
was left running. Do not treat this candidate's data directory as pristine after
startup, or remove its data to make initial-assembly verification pass.

### User test launch recovery

The user subsequently requested that candidate be launched. The first shell-launched
instance (PID 50200) reported a Settings window through process metadata, but the user
could not see it and Computer Use returned no targetable WhisperDesk window. Process
metadata was insufficient evidence of a successful visible launch. Redirection to
that instance did not resolve it. No recording files or speech helper were active.

After explicit user approval to force-close and relaunch that instance, its exit was
confirmed and the same candidate/data root was launched through the interactive
execution path (PID 11012). Computer Use returned window 525582, successfully activated
it, and read its Settings accessibility tree. Speech models showed `Downloaded and
verified` and `Set up dictation`. No recording or configuration action was taken by
the agent. This proves a visible, targetable Settings surface and its reported model
status, not visual appearance, microphone transcription or complete user acceptance.

### Shortcut assignment after user testing

The user reported that pressing a shortcut did not assign/save it. Source confirmed
that the old screen offered only a plain text field. Both recording and palette
shortcuts now have **Press keys to change…** controls. A focused capture dialog
shows the selected combination and saves through the existing transactional
registration/persistence path; Escape/Cancel leaves the saved choice unchanged.
Save reports success or the existing conflict/persistence error. The Shortcuts page
also exposes recording readiness and the direct setup action, so a downloaded model
is not mistaken for configured dictation.

During assignment the recorder gate is held and keyboard starts are paused without
changing the session's pause preference. Already registered WhisperDesk combinations
are diverted to the focused editor; unrelated combinations use normal focused key
events. Closing/reopening the editor invalidates queued shortcut messages. Promotion
of a new binding checks its physical key and requires release before a fresh press,
preventing a still-held assigned chord from starting recording as Save completes.
The key parser uses virtual-key codes, not lowercase ASCII aliases that overlap
numpad and function keys. No typed text is logged.

The bounded ShortcutTests run
`artifacts/utility-verification/712df4aa795e4138a7a76431ce0e775a` passed 68 Core and
212 Windows checks, none skipped, peak 182.7/343.2 MiB with cleanup confirmed.
An earlier run caught an old polling test counting the new one-time activation
check; it now asserts that check separately and retains the hold-frequency checks.
Sol identified the new-chord held-key gap; the promotion fence and regression tests
fixed it, and final review was clean.

Build and initial candidate closure passed in
`artifacts/utility-verification/d4a9ebc1e72d4c04a6ccc7f21ee97879`, zero warnings/errors,
414.7/13.4 MiB peak with cleanup confirmed. The separate, unlaunched candidate is
`build-2d24e29d10bc4709b2137b01e63a33ad`. It includes microphone device notifications
and these shortcut/setup changes. Actual modal focus, physical key assignment,
conflict/save feedback and cancel/close behavior still require native acceptance.
The user's running `build-25476cf8ee10468da762e10700251d91` was not replaced.

These fixes do not complete automatic delivery into modern applications. That is
the next primary implementation task under the user's clarified requirement.
