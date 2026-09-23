# WhisperDesk 3 buildout critical path

## Current priority: September 21 UX audit

Follow [the evidence-backed UX audit](UX_AUDIT_2026_09_21.md) before expanding
features. Its immediate sequence is:

1. Automatic delivery and press-to-assign are implemented (`bcc57a8`, `0d8641b`),
   with a separate built candidate; real microphone/browser/editor acceptance is open.
2. Retained-recording configuration admission and recovery labels are repaired in source.
3. Blank successful finals are rejected; palette/History/snippet actions require usable text.
4. First-use setup, effective shortcut state, privacy/settings presentation and appearance
   are aligned with the PRD. See the [repair inventory and evidence](PRD_ALIGNMENT_WORKLIST.md)
   for 790 passing existing checks, the final candidate and desktop verification limits.
5. Verify the quiet startup, tray, indicator, palette and actual destination journey
   before another general user-test pass. Preserve the user's existing session/data.

Use Luna for bounded implementation/search work, Sol for routine review, and Astra
for recovery/delivery decisions. Keep resource-bounded test launchers and confirmed
process cleanup. The audit's source findings and acceptance criteria supersede the
historical sequencing below; no release or full UX acceptance is claimed.

## Historical September 20–21 checkpoints

September 21 user-test correction takes priority over the historical sequence below:
normal dictation must automatically enter the current text field without transcript
review. The existing Copy-first/default and classic single-line Edit profile do not
meet that requirement. Implement the [modern automatic-delivery path](AUTOMATIC_DICTATION_DELIVERY.md)
alongside the concrete shortcut assignment and setup-clarity fixes. Preserve the
running user candidate and its data; do not ask the user to accept Copy as the final
dictation workflow. Failure recovery remains separate from routine delivery.

The user's attempted tests exposed unclear recording controls and model status.
The active sequence is now [the UX improvement plan](UX_IMPROVEMENT_PLAN.md),
with implemented slices and exact evidence in
[the UX progress record](UX_IMPLEMENTATION_PROGRESS_2026_09_19.md).
The focused user check is pending; do not resume additional Voice Edit features
ahead of ordinary recording usability. Preserve its delivered candidate while
awaiting feedback. Independent release-readiness work can continue, including
[the pinned speech-model notice bundle](MODEL_NOTICE_EVIDENCE.md).

The older implementation counts and next-step statements below are historical
checkpoints. The full overhaul and final release requirements remain in scope.

The September 20 [target-addressed insertion checkpoint](INSERTION.md) implements
the negotiated native single-line Edit path and managed observation semantics.
The compiler's owned auxiliary lifecycle now passes the strict native build gate.
The September 21 integration adds explicit saved output selection, lazy helper
ownership, shortcut-only insertion admission and hash-verified helper staging.
Next: assemble a coherent speech-enabled acceptance candidate, verify real
application behavior, and implement the broader destination adapters.
The historical restriction against changing the default alone is superseded by
`bcc57a8`, which updates the default, admission policy and negotiated helper together.

## September 19 implementation update

The recovery/toolchain and isolated recorder preview slices are implemented. The speech bridge and actual App smoke mode pass with synthetic audio; the current unsigned MSIX was built and audited. Per-app cleanup editing and compatible legacy cleanup migration are implemented and tested. The original checkpoints below are retained as planning history.

A separate controlled insertion engineering preview now binds the helper to one explicitly launched, authenticated classic Edit target. It requires explicit saved grammar Off and a recording shortcut; production insertion and third-party profiles remain disabled. Release builds pass with and without the engineering capability. The full Windows suite passes 346 tests, the new binding/artifact/grammar-bypass checks pass 26 tests, and native binding checks pass 89 assertions. Package audit tests pass 19 cases with two host symlink skips; MSIX rejects the engineering build. Managed, native and packaging changes received routine review.

The next evidence needed is the [controlled desktop acceptance checklist](CONTROLLED_INSERTION_PREVIEW.md), including genuine microphone-to-History/Copy and controlled insertion/focus/exit behavior. No real desktop insertion was executed in these automated results. Then choose and validate actual destination applications before broadening the profile. The full overhaul and release gates below remain open.

The next core-loop slice is also implemented: History offers explicit **Retry on CPU** for registered pending native-streaming recordings originally requesting a GPU. The same local provider/model/runtime identity is required; only the operation's requested device changes, while saved settings and the original recovery descriptor remain intact. Original Retry remains unchanged. The full Windows suite now passes 349 tests and focused Core recovery suites pass 97 tests. A synthetic GPU-request registration was reopened and transcribed through the real native CPU runtime: one original-identity History row, verified audio cleanup, saved device unchanged and no microphone opened. This is not a physical GPU-failure test or live desktop acceptance. Sol reviewed the Core/App changes without actionable findings.

Subsequent desktop verification: Windows Computer Use is available through `node_repl` and `@oai/sky`. Launching the unpackaged app exposed missing compiled XAML: a custom output path without a trailing separator placed pages beside the app folder. The controlled build script now supplies the separator, and the App build rejects any output missing its four compiled pages. After correcting the layout, the actual WinUI History screen offered Retry on CPU for a synthetic retained GPU request; clicking it produced one correct saved transcript, removed the unfinished item, and displayed completed audio cleanup. The test app then closed successfully. Genuine microphone, physical GPU failure, insertion, and broader desktop acceptance remain open.

Decision record: 2026-09-19. Implementation sequence for the authorized native buildout; no push, publication, Store submission, or legacy removal is part of this record. This plan supplements OVERHAUL.md, not its final release requirements.

## Outcome and current position

The next milestone is an app a person can launch, configure, dictate into, recover after failure, and use daily. Prefer finishing and exercising that loop over adding another layer of synthetic policy coverage. A local recorder preview with explicit Copy is useful now; it must not be presented as automatic dictation parity or a release-ready beta.

Starting checkpoint reported by the coordinating task: branch `codex/native-overhaul`, HEAD `3855a15`; recovered .NET SDK 10.0.401 and offline packages; App builds with zero warnings/errors; supported Core 1,967 and Windows 329 tests pass. Six symlink-dependent cases and LocalEditNativeIntegrationTests remain outside that result. These are reported checkpoint observations, not tests rerun for this plan. The C++ build environment is being restored independently.

The app already contains microphone capture, retained-audio recovery, local ASR providers, history, model setup, vocabulary, snippets, hotkeys, compatible preference/license migration, and explicit Copy. Remaining gaps are narrower than a fresh rewrite:

- Native insertion has App composition but production `delivery_enabled` is false and its real classic Edit profile is empty (`WhisperDesk.Insertion/classic_edit.cpp`).
- `GrammarInsertionAppFlow.cs` independently keeps `ProductionHarperActivationEnabled` false. Grammar settings are not proof of a runnable distributed grammar dependency.
- Cleanup toggles and storage exist. Per-app editing and migration remain incomplete; stored per-app instructions are deliberately inert.
- Voice Edit has a separately enabled Release manual-text preview with Copy and
  verified local Qwen generation. Selected-text Apply/Undo remains unfinished.
  See [runtime recovery and candidate evidence](VOICE_EDIT_RUNTIME_RECOVERY.md).
- Runtime package input hashes describe exact existing artifacts. A new compiler build cannot silently inherit the old binary hashes or provenance.

`INSERTION.md` predates the App wiring described by APP_USAGE.md and the source. Reconcile these documents when implementing insertion; do not treat the dated “not wired” statement as another feature to reimplement.

## Immediate slice 1: reproducible runnable recorder preview

**Deliverable:** one current, local launchable App artifact containing the correctly staged CPU speech runtime, with an exact launch command, isolated data directory, and a short first-run/recovery script. Retain the existing explicitly selected custom-runtime path as a developer fallback while packaging is repaired.

1. Finish toolchain recovery, rebuild native speech/insertion test artifacts, and run the existing native contract/bridge checks once. Fix actual failures. If the pinned speech host cannot be reproduced with the current compiler, create a deliberate new input record and hashes with its actual source/compiler identity; do not weaken verification to accept arbitrary binaries.
2. Stage and inspect the runtime in the actual App output/package layout. Validate the existing pinned model if already available. Exercise the App's explicit setup path rather than injecting a presumed default into existing user settings. Record model absence/download access as a concrete prerequisite, not a reason to delay all offline work.
3. Launch using a disposable `--data-root`. Exercise configure microphone, start, partial/final, stop, History, Copy, cancel, retained-audio retry, and restart. Use current supported desktop tooling when available. Real microphone access requires a live device and a deliberate recording of supplied or consented speech.

**Acceptance:** Release x64 build succeeds; current speech host runs through the private pipe; final text is saved once and reloads; cancel/retry do not strand the recorder; the launchable artifact locates its staged runtime without developer paths. Record one genuine microphone-to-History-and-Copy run if the desktop/device is accessible. If only synthetic audio is accessible, label that result and leave the live run open. Include first-run elapsed time after model availability; do not claim the three-minute target without measuring it.

**Stop rule:** once this passes, show the actual runnable artifact and move to slice 2. Do not add unrelated protocol fuzzing, optional providers, or a new benchmark framework. Symlink tests require the appropriate Windows environment; record that separately instead of skipping them silently or changing machine security settings merely to make a count green. Local-edit native tests become relevant to the Voice Edit slice and should not block this recorder artifact.

## Immediate slice 2: activate one bounded real insertion workflow

**Deliverable:** automatic insertion into one explicitly supported real Windows destination, behind a deliberate local preview opt-in, with original final text retained for History/Copy and visible refusal/recovery for unsupported targets. The first destination must actually meet the helper's classic Edit capability checks. Do not assume current Windows Notepad uses that control.

1. Audit the existing App capture/final/lifetime composition and enumerate the exact runtime artifacts it needs. Resolve Harper artifact acquisition, hashes, launch, notices, and activation as its own dependency. If unavailable, finish the insertion-only controlled desktop acceptance path with grammar explicitly unavailable/off; do not claim grammar parity or silently remove grammar requirements from the final release.
2. Build a harmless controlled classic Edit target for focused desktop acceptance, then enable a narrowly defined real profile only after evidence supports it. Replace the independent production gates with reviewed, explicit configuration and verified artifact readiness; merely flipping constants is not completion. Preserve bounded context, target identity, no refocus, single dispatch, no retry, and honest observation status.
3. Verify the complete App hotkey → target capture → microphone → final → dispatch flow. Test focus/caret changes during speech, target closure, cancellation, protected/unsupported controls, Unicode, busy helper, and partial/unconfirmed dispatch. Confirm original History/Copy and clipboard non-interference. Then repeat on the chosen real supported application; a scripted sink or owned test editor alone does not establish third-party application support.

**Acceptance:** at least one actual external supported application receives one intended final exactly once; supported spacing/exclusion settings take effect; refusals retain usable original text; cancellation never sends late text; no clipboard corruption or focus theft; helper shutdown settles. Document the precise supported application/control/version and limitations. Run the focused regression suite and App build after the changes. Broader browser/Electron/rich-text destinations remain an explicit subsequent compatibility slice, not implied by the first result.

**Stop rule:** prioritize demonstrable delivery and failures on real surfaces. If desktop access is blocked, finish the artifact and acceptance harness, record the exact access failure, and proceed with independent slice 3. Do not spend additional iterations expanding fake-backed cases to substitute for the missing desktop evidence.

## Immediate slice 3: finish per-app cleanup settings and compatible migration

**Deliverable:** usable native per-app cleanup exclusions, lossless preservation/editing of supported stored instruction data, and an explicit migration preview for compatible cleanup settings. A small draft/editor helper is already being implemented independently; integrate it rather than create another competing abstraction.

1. Add add/edit/remove rows to the existing Cleanup settings page using CleanupSettingsCodec's selector, count, and UTF limits. Preserve draft-versus-saved behavior, recorder reservation, immutable capture snapshots, invalid-setting recovery, and deliberate default reset. Label instructions as inactive until the separate explicit edit workflow can consume them.
2. Extend the existing immutable migration preview/one-shot transaction with a narrow cleanup mapping. Preview normalized selectors, duplicates, excluded/invalid entries, and replacement semantics. Never infer equivalent behavior for unsupported legacy rules. Back up native data, preserve the source, and reload the affected cleanup consumer before recording resumes.
3. Exercise save/reopen, cancel/no-save, disabled-only app, conflicting selectors, reset, migration success, repeat import, transaction failure, and reload failure. Reuse existing transaction and codec contracts; add tests for the new user-visible behavior rather than mirror private helper methods.

**Acceptance:** a user can persist and reopen an exclusion for a supported executable; editing one row preserves unrelated rows; invalid drafts cannot overwrite saved settings; explicit migration yields the reviewed compatible state and leaves legacy data untouched. Focused tests and App build pass. With slice 2 active, demonstrate that the excluded application's insertion omits cleanup while original History/Copy remains unchanged.

## From local preview to usable beta

After these slices, package a candidate and run the ten launch-critical journeys as integrated acceptance scripts. First resolve the actual compatibility destinations users need, selected-text Voice Edit Apply/Undo, remaining required data/retention parity, and fresh installation/update/recovery. Voice Edit belongs after working ordinary dictation: promote the existing local-edit runtime and dialog into an explicit selection → preview → Apply/Undo flow with separate target authority. Do not blend generative edits into normal dictation. The current DEBUG preview is reusable groundwork, not completed parity.

Use milestone labels precisely:

| Milestone | Required evidence |
|---|---|
| Local recorder preview | Slice 1 artifact, usable History/Copy and recovery, explicit known limitations |
| Local dictation beta candidate | Real supported insertion destinations, working core settings/migration, measured live first-run path, repeatable current package, no known data-loss or unintended-input defect |
| Distributable beta | Redistribution/notice review, signed/appropriately trusted installation path, clean-machine install/update/uninstall, privacy and accessibility baseline, required parity explicitly verified or visibly excluded from a limited beta |
| General availability / overhaul complete | All OVERHAUL.md launch-critical parity and final gates, successful Store certification, supported hardware/corpus evidence, approved publication and legacy support decision |

A narrow preview or limited beta can arrive before every final gate. It does not waive those gates or permit declaring the full overhaul complete.

## Remaining release gates and ownership

| Work | Agent can complete now | Genuine outside dependency, if unavailable |
|---|---|---|
| Build, stage, verify, document artifacts | Restore tools, compile, reconcile pins, run supported checks, produce package and launch instructions | Network access for missing SDK/runtime/model artifacts; report exact missing artifact |
| Desktop/core-loop acceptance | Launch and drive available approved tooling; prepare deterministic acceptance script and harmless targets | Interactive desktop access, actual microphone/keyboard actions, consented speech; unavailable API access is a test-environment blocker |
| Model choice | Reuse benchmark harness, validate corpus metadata, run available inputs and report measurements | Consented 500-utterance corpus and unavailable hardware tiers; synthetic speech cannot supply real WER evidence |
| Hardware stability | Automate 1,000 cycles, measure feedback and final latency, test accessible devices | CPU-only 8 GB, integrated graphics, 6/8/12 GB NVIDIA tiers and Windows 10 only if supported; physical hotplug/sleep/battery coverage |
| Runtime/model rights | Inventory precise sources, artifacts, notices, and documented terms; exclude optional uncleared assets | Missing original licenses/provenance, legal/business judgment where required; do not invent redistribution clearance |
| Packaging/accessibility | Produce MSIX, test on available VM, run WACK/accessibility tooling, fix defects | Partner Center publisher identity, available clean VM/device, Store review outcome; credentials cannot be fabricated |
| Licensing/security | Complete offline client tests; fix/test source for server exposures within authorized repo scope | Live service credentials and publication authorization; customer entitlement or cancellation policy decisions |
| Wake word | Finish reproducible exports and tests with cleared inputs | Missing source-weight/training rights and held-out recordings block the optional module only |
| Publication/legacy retirement | Prepare exact release artifact, checklist, and support plan | User approval for push/publication and business support-window decision; do not remove the legacy app automatically |

Preserve the existing model-selection thresholds: at least 30% lower median final latency or 10% relative domain-WER improvement; at most 3% relative ordinary-WER regression; no higher silence hallucination rate; 1,000-session stability; documented acceptable licenses; final MSIX operation on two supported hardware tiers. If a new model cannot meet the comparison gate, keep the known Whisper baseline as default while the native UI continues. Nemotron may remain an explicitly selected preview candidate.

Final release also requires sub-100 ms recording feedback, first dictation under three minutes after model availability, crash/download recovery targets fixed before measuring beta, no P0/P1 issues, local-only network verification, migration reversibility, accessibility/scaling, clean lifecycle tests, and the package exclusions described in OVERHAUL.md. These are release evidence tasks, not grounds to defer implementation indefinitely.

## Execution discipline

Maintain one short receipt per deliverable: source revision, artifact path/hash, exact checks, observed live result, and remaining gate. Report checks on the same revision and distinguish synthetic from live results. After a relevant check passes, rerun only for changed code, a failure, or an unresolved risk. Do not reopen completed design choices merely to add abstractions or accumulate test counts.

Each next work item must end in a user-visible feature, a runnable artifact, or a specific release gate closed by new evidence. If it does none of those, defer it. An external gate blocks its dependent feature or distribution milestone; it does not stop unrelated authorized implementation. Historical review language does not create a new permission requirement for the already authorized buildout.
