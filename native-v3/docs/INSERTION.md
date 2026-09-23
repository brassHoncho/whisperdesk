# Automatic insertion: protocol v2 and editable-field delivery

## Current checkpoint: automatic dictation, September 21

Ordinary recording shortcuts now use the explicitly negotiated `0x7F` profile.
It adds UIA editable fields (`0x40`) to the existing classic, Unicode, observation,
context, targeted and expected-target capabilities. Classic single-line Edit
controls use one addressed edit; modern UIA fields use one Unicode batch. Selection
happens before capture; no refusal or attempted delivery falls through to a second
method. This profile accepts an optional expected-window capture constraint. Older
profiles retain their original negotiation and capture-body contracts.

Missing output settings now mean **Insert automatically**. An explicit saved Copy
choice is preserved; unknown values remain Copy-only. Settings/tray test starts
still save for Copy because they do not establish the user's external field.
See [automatic delivery](AUTOMATIC_DICTATION_DELIVERY.md) for the implementation,
exact current helper pins, tests, candidate, and remaining real-app acceptance.

The material below records the preceding classic-only checkpoints. Its old
Copy-first defaults, helper identity and empty ordinary Unicode-profile statements
are historical, superseded by the explicit automatic-field profile above.

WhisperDesk contains a Windows insertion candidate, a managed adapter, and an App-owned Core coordinator for one bounded automatic insertion attempt per recording. The App wiring pins hotkey-time capture, recorder identity, settings, cancellation, status and helper lifetime. Ordinary App output now defaults to **Save for Copy**. Explicitly saving **Insert into a supported field** starts a hash-verified helper in negotiated target-addressed mode for eligible single-line classic Edit controls. Missing or unrecognized output values never start the helper. Native acceptance remains required: this source integration does not prove real external application behavior. A separate September 19 controlled engineering build can target only its own authenticated classic Edit window; see [CONTROLLED_INSERTION_PREVIEW.md](CONTROLLED_INSERTION_PREVIEW.md).

## Saved output and runtime staging

Settings → Output contains the saved output choice.
Changes apply after Save; unknown stored values are preserved until that explicit
action. Saving for Copy leaves text in History and the palette and does not write
the clipboard. Recording insertion is admitted only for recording shortcuts; Settings test
recordings and tray-started recordings save text for Copy. Unsupported destinations
also retain the original text. Controlled engineering previews keep their separate
explicit admission and hide this ordinary output selector.

The output save reserves recorder admission through persistence and runtime
publication. Switching to Copy immediately revokes pending insertion admission,
settles owned work and retires the helper. A failed activation does not undo the
saved choice or authorize an unverified helper. Failed cleanup blocks replacement
and must remain visible as unconfirmed cleanup at shutdown.

The current reviewed host is 293,376 bytes with SHA-256
`D23DDEDAE2DF41EB3BEF2CE83CEC73813E775D6F533EBD03351147054C80E81A`.
Its clean build is `artifacts/insertion/build-5ad4e5cc6bfe464b80a471a05a7e1fac`.
It supersedes the 289,792-byte host from `build-fd8cbd6caff143b3b23281f75b951394`
(SHA-256 `294E14C496BB0628D244025F1E10B17BB9E4E5A490808D0D9304872944B08083`).
`InsertionRuntimeArtifact` holds the executable and parent directories against
replacement, rejects aliases and hardlinks, checks length and streaming hash, and
keeps the lease for the adapter lifetime. `build/InsertionRuntime.targets` verifies
the source and copied output hashes and rejects stale output, mixed engineering
previews and MSIX staging. These checks establish artifact identity, not signing
or real-destination acceptance.

Build an unpackaged acceptance candidate through the bounded launcher:

```powershell
./native-v3/scripts/test-insertion.ps1 -Mode AppBuild -NativeOutput '<absolute reviewed native build directory>'
```

This mode builds the base App plus the pinned insertion helper in a fresh output;
it does not launch the App, include speech-model weights, or modify a delivered
preview. Speech configuration and native acceptance still need a coherent user
candidate. Runtime build gate checks use `test-build-gates.ps1 -Suite Insertion
-InsertionStage '<absolute reviewed native build directory>'`.

## Coordinator ownership

`BeginCapture` pins a fresh operation-local policy snapshot identity before Capture. The first matching interpreted final and its `RecordingId` remain immutable for history, recovery, result display, and manual Copy. An identical duplicate shares the original completion; a conflicting duplicate is rejected.

After Capture, the coordinator enters `ReadingContext` and makes one Context call. A successful reply contains only finite spacing facts, a finite policy selection, and a one-use opaque evidence token. The coordinator validates the echoed snapshot, rules revision, slot, and flags against its pinned settings. User instructions remain copied in managed memory, inert, and are never serialized.

Core then calls `AppCleanupPolicy.PrepareFromFacts`, validates the complete derived text as one `UnicodeInsertionBatch`, and passes that same batch instance to Prepare and Dispatch. The original final is never replaced. Added spacing that takes the derived text past 4,096 UTF-16 units refuses without truncation, splitting, or retry.

The three-second preflight deadline begins at first final admission and includes Capture overlap, Context, local transformation, encoding, and Prepare. Context and Prepare each receive at most one second and at most the remaining preflight time. Dispatch and exact-span observation retain their existing independent bounds. Cancellation or expiry revokes authority; no stage may regain focus, retry Context, retry Prepare, or authorize a second dispatch.

## Private protocol v2

All frames require protocol version 2; there is no v1 fallback. Legacy Hello requests capability mask `0xF`, facts revision 1, rules revision 1, and up to eight invocation keys. HelloAck is exactly 24 bytes. Accepted legacy helper masks are:

- `0xB`: classic Edit candidate, one Unicode batch, and finite Context/rules-v1.
- `0xF`: the same mandatory capabilities plus exact-span observation.

Explicit `WindowsInsertionSettings.DispatchMode = TargetAddressedEdit` instead
requests and requires exactly `0x1D`: classic Edit, exact observation, finite context
and target-addressed delivery (`0x10`). It excludes the keyboard batch capability.
Neither mode silently falls back to the other. Existing controlled-preview frames
and default settings remain unchanged; a bound preview rejects targeted mode.

### Expected-control capture foundation (September 21)

An optional immutable `WindowsInsertionSettings.ExpectedTarget` now requests and
requires exactly `0x3D`, adding expected-control capture (`0x20`) to targeted
delivery. It cannot be combined with keyboard-batch or engineering-preview mode.
Old `0xF`/`0x1D` requests retain empty Capture bodies. A `0x3D` session requires
the explicit body on every Capture and rejects an empty body; legacy sessions
reject the explicit body. There is no negotiation downgrade.

The explicit Capture body is exactly 33 bytes: tag `01`, top HWND (`uint64`),
focused child HWND (`uint64`), PID (`uint32`), process creation FILETIME (`uint64`),
GUI thread ID (`uint32`), in that order, little-endian. Every identity field must
be nonzero. The shared wire fixture fixes the byte representation. Native capture
compares the expected control/process/thread before selection messages or UIA/text
reads; process creation time is checked after the minimal process-time query and
before further probing. Protection, integrity, focus relationships, caret/context
guards and final identity checks still come from independently collected native
evidence. No token is issued for a mismatch.

This binds the invocation's **control**, not its invocation-time caret/selection.
The native capture establishes caret/context when it executes. Later dispatch
still requires that captured evidence to remain unchanged. Palette Apply binds
the invocation control only; it does not promise invocation-time caret capture.

The promoted helper is
`artifacts/insertion/build-5ad4e5cc6bfe464b80a471a05a7e1fac/insertion-host.exe`,
293,376 bytes, SHA-256
`D23DDEDAE2DF41EB3BEF2CE83CEC73813E775D6F533EBD03351147054C80E81A`.
This is now the App's pinned/staged helper in source and new utility candidates.
Earlier candidates and frozen previews retain their original artifacts. The palette
requests expected-control capture only after shortcut invocation in an eligible
field with the saved Insert choice active. Real target acceptance remains open.

Verification: bounded native build `insertion-verification/b625c8605a4e4f1aa9fda86514e79f47`
and all three native suites in `insertion-verification/a928bf13b77f487680d3f8d4c42ba3c6`
passed. Bounded managed run `utility-verification/7ed2a583a2004677a17401eae925a429`
passed 129 tests, including strict negotiation, shared wire bytes, existing adapter
and coordinator behavior, a synthetic peer exchange and the real rebuilt helper's
negotiation/refusal of an impossible expected identity. No text was submitted to
any real destination. All process cleanup was confirmed; managed peak was 520.5 MiB.
An earlier managed attempt lacked the synthetic-peer environment (28 prerequisite
failures); the launcher now requires an explicit insertion stage and supplies both
peer paths. An initial native build caught a test-only byte-conversion warning;
the corrected warning-free build above supersedes it.

Run this focused managed check with:

```powershell
./native-v3/scripts/test-ux-preview.ps1 -Mode InsertionTests -InsertionStage '<absolute current native build directory>'
```

Next palette integration must capture identity synchronously before helper startup,
keep an independent one-use helper/session, reread the unchanged selected row, and
hide before one native preflight/dispatch attempt. Never force focus, retarget,
wait for later focus, or retry an uncertain mutation. Ordinary dismissal/shutdown
revokes the session. Refusal/uncertainty is retained for the next explicit palette
open without activating over the user's app. Tray opening remains Copy-only.

Dispatch reply tag `0` still means no mutation was invoked. Legacy tag `1` contains
the accepted keyboard-event count. Targeted tag `2` is exactly one byte, `[02]`,
and means only that the target-specific mutation call was attempted. It contains
no event count or success claim. A returned call and a native call timeout both
require exact observation; a transport timeout remains attempted/unconfirmed.
The managed adapter rejects a reply from the wrong negotiated mode. The coordinator
observes a targeted attempt once with a null event count and never redispatches it.

Targeted delivery uses bounded `EM_REPLACESEL` against the retained Edit HWND with
undo enabled. The prepared token is consumed before invocation. Existing process,
foreground, focus, collapsed caret, UI Automation identity and context guards
remain required, and observation compares against the original prepared evidence.
Direct addressing avoids redirecting global keyboard input to a newly focused app;
it cannot make selection changes in another process atomic with dispatch. Supported
target acceptance must test that remaining race and uncertain outcomes. Browser,
rich-edit and modern editor adapters remain separate required work.

Windows defines no delivery result for
[EM_REPLACESEL](https://learn.microsoft.com/en-us/windows/win32/controls/em-replacesel).
The call is bounded with
[SendMessageTimeoutW](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-sendmessagetimeoutw);
its return alone does not prove that the exact text appeared at the prepared caret.

Unknown bits, unoffered bits, a missing mandatory bit, wrong revisions or limits, and malformed/trailing bodies retire the helper epoch. A `0xB` peer cannot report exact observation success; the adapter returns an honest unconfirmed result without issuing Observe.

Context (`0x0008`) carries the captured target UUID, a fresh snapshot UUID, revision 1, enabled state, and at most 64 normalized ASCII basename selectors. Only selector slot and flags cross the wire; arbitrary per-app instruction text does not. Context success is exactly 43 bytes and returns a one-use evidence UUID, echoed snapshot/revision, finite policy, and finite boundary facts. Prepare keeps its prior text-body shape but consumes the evidence UUID rather than the captured target UUID. This semantic break is why v2 is mandatory.

The native session enforces `captured -> reading_context -> context_ready -> preparing`. Context and Prepare are one-use, non-idempotent phases. Wrong target/evidence, early or repeated requests, stale identity, cancellation, expiry, worker loss, or late completion cannot restore a phase. Dispatch remains bound to the prepared token and exact derived text.

## Real bounded Windows context collector

The production helper compiles the real collector into `insertion-host.exe`, while the executable remains unrun by synthetic verification. The worker revalidates the original retained target, active desktop, process lifetime, integrity, foreground/focus chain, protection, editability, collapsed caret, exact bounded guards, keyboard layout, composition state, and authority before optional context reads and again afterward. Prepare and Dispatch recompute the bounded facts and policy and compare them with the stored Context evidence; a changed caret, guard, process, title-derived category, slot, policy, protection, or authority refuses instead of replacing evidence.

Process classification uses only the retained process handle, one fixed 1,025-unit buffer for `QueryFullProcessImageNameW` (1,024 usable path units), and a 128-unit basename cap. It has no growth fallback or process enumeration. Revision 1 ASCII-folds a complete basename; non-ASCII, over-cap, malformed, or unavailable optional evidence yields conservative classification-unknown behavior after mandatory safety succeeds.

Title classification reads only the retained original top-level caption HWND, never the focused edit value, UIA Name, descendants, or other windows. The caption must be a real non-child `WS_CAPTION` window distinct from the focused edit and from the windowless helper/current worker. Three `SendMessageTimeoutW` calls use `SMTO_BLOCK | SMTO_ABORTIFHUNG | SMTO_ERRORONEXIT`, a fixed 513-unit buffer, and at most `min(250 ms, remaining call budget)` each. Both length results, the returned count, and the measured string must agree at no more than 512 units. API failure is failure even if the message result or last-error value is zero. No `AttachThreadInput`, broadcast, unbounded message, or buffer-growth fallback is used.

Cursor facts use the retained collapsed UIA selection. The collector compares selection endpoints with the document range without reading document text, moves each cloned endpoint by at most 32 `TextUnit_Character` units, and calls `GetText(64)` only on the bounded left/right ranges. UIA character movement counts are not treated as UTF-16 distances. It never requests `GetText(-1)`, reads Value text, expands to a paragraph, changes selection, or moves the caret. Optional linguistic uncertainty produces Unknown facts only after mandatory origin and guard safety remains established.

Automatic diagnostics exclude transcript and derived text, process paths/names, captions, cursor fragments, snapshot IDs, selector slot maps, tokens, and instruction strings.

## Delivery and remaining gates

Production `delivery_enabled` remains false for legacy keyboard mode and its real
profile set remains empty. Explicit targeted mode admits eligible classic Edit
targets and invokes the target-specific sink; it never reaches `SendInput`.
Synthetic tests inject scripted probes and counting/targeted sinks; the fake peer
is a separate test executable and never mutates another application's text.

Still required before product delivery:

- the separately specified deterministic local grammar/polish dependency, with its settings and exclusion parity;
- live acceptance of the implemented App-owned hotkey-time capture, recorder/`RecordingId`, immutable settings snapshot, final admission, status, cancellation, disposal, and helper lifetime wiring;
- explicitly authorized real-desktop/provider evidence for safety, bounded context, Unicode, cancellation, crashes, partial/late submission, observation, and clipboard non-interference;
- reviewed real profile enablement and broader destinations, followed by packaging, signing, release, and Store acceptance.

For this ordinary insertion path, browser/Electron, terminal, custom or rich inputs, multiline text, selected-text
replacement, Voice Edit, an app-level Undo action, automatic clipboard fallback,
refocus, and automatic insertion retries remain unsupported. Targeted edits request the control's
native undo support. Passing synthetic tests does not show that a real field
received input; real application acceptance must be performed separately.

## Build and synthetic verification boundary

Use `native-v3/scripts/test-insertion.ps1 -Mode Build` to run the compile-only
`build-insertion.ps1` worker inside an owned job with a 180-second deadline,
4 GiB aggregate memory cap and bounded logs. It creates a fresh
`native-v3/artifacts/insertion/build-<guid>/` and reports that absolute path.
Then run `test-insertion.ps1 -Mode NativeTests -NativeOutput <reported-path>`.
Each native test has a 60-second deadline and the same memory/output limits.
Both modes use the shared runner lock and stop on unconfirmed cleanup or leftover
children. Receipts and logs are under `artifacts/insertion-verification/<guid>/`.
The build compiles the real host plus the native wire test, legacy-default-disabled
session test, synthetic scripted-session test, and fake peer. Native wire tests
consume `tests/fixtures/insertion-wire-v2.json` using the pinned test-only nlohmann
JSON header; the build verifies header/license hashes and copies the license notice.

Only explicitly selected fresh synthetic artifacts may be executed by an authorized controller: `insertion-wire-tests.exe` with the exact fixture path, `insertion-session-tests.exe`, `insertion-session-synthetic-tests.exe`, and managed focused tests pointed only at that build's `fake-insertion-host.exe`. Never use the real `insertion-host.exe` as a fake peer.

## September 21 App integration verification

- Focused Core insertion, artifact, output and Settings-search suites: **229
  passed, none skipped**. The helper is the explicit synthetic peer from the
  reviewed native build, never the real insertion host. Receipt:
  `artifacts/resident-session/coretests-a75203319671485fad974ae4a3726fbd/insertion-targeted.trx`.
- Windows suite: **544 passed, none skipped**, including Copy/unknown admission,
  explicit Insert, source restrictions, immutable capture snapshots, cancelled
  Copy publication, retirement failure and late initialization. Receipt:
  `artifacts/resident-session/tests-3c67a48ba09d4e7e86686efb0bd93f1e/resident-session.trx`.
- Insertion staging suite: **8 cases passed**, covering ordinary and prepared
  builds, missing/relative/corrupt stages, packaged/mixed-preview rejection and
  stale output. Receipt:
  `artifacts/build-gates/11b9dfbc82a949059fe71bba0ee1e64d/results.json`.
- Staged App x64 Release build: **zero warnings/errors**, 18.9 seconds,
  approximately 375 MiB peak owned-job memory, confirmed cleanup. Output:
  `artifacts/insertion-verification/d6cdc4b2221d4b77aa348a482a345d59/app`.
  The copied helper's hash matches the pinned source.
- Ordinary base App build without an insertion stage: **zero warnings/errors**,
  13.27 seconds, confirmed cleanup; its output contains no `Runtime/insertion`.
  Output: `artifacts/resident-session/build-227ae035916e4327a15aaff4e0a60ebc/app`.

Review found and fixed swallowed adapter stop failures. Adapter startup now owns
the process before awaiting start; retirement distinguishes confirmed native
cleanup from a bounded unconfirmed observation. Unconfirmed cleanup retains the
owner, stop task and executable lease, raises a typed failure, and prevents
replacement. The engineering startup path retains the same failure authority.
The existing owned-IO settlement requirement remains in place. These checks do
not establish microphone, visual, focus or real third-party insertion acceptance.

## September 20 native checkpoint and remaining work

- Managed wire/coordinator/preparation/binding and actual owned-pipe adapter tests:
  **174 passed, none skipped**. Receipt:
  `artifacts/resident-session/coretests-29700128cf5847d78d249093e6fc6477/insertion-targeted.trx`.
  The helper is the synthetic `fake-insertion-host.exe` from
  `artifacts/insertion/build-b66962df68a048ab8db8acf1c23abb4c`.
- Native wire, default-profile session and synthetic-profile session executables
  passed; these exercise injected sinks, not real external text controls.
  Receipt: `artifacts/insertion-verification/1a314d5a7e9240fe880c2a69e6799683/results.json`.
  These executables came from the clean native build
  `artifacts/insertion/build-fd8cbd6caff143b3b23281f75b951394`.
- App x64 Release base build: zero warnings/errors, 17.54 seconds, 358.9 MiB peak
  owned-job memory, confirmed cleanup. Output:
  `artifacts/resident-session/build-2eed785573534b378feda45ceb3a0117/app`.
- Process guard: all 12 checks passed, including six deterministic accounting-drain
  scenarios, original-deadline checks and live child termination evidence.
  Receipt: `artifacts/gate-runner-tests/5a5fb2fdf0da41af9aeb32f6403b636b/results.json`.

The **native build lifecycle gate now passes**: 22.4 seconds, approximately
364 MiB peak owned-job memory, exit zero and confirmed cleanup. Receipt:
`artifacts/insertion-verification/18142a81ebe14440a59083ac1cacfcfb/build/process.json`.
The earlier failure identified an owned, unsignaled `vctip.exe` child after
compilation (PID 37560), which the job terminated with confirmed cleanup. Historical evidence:
`artifacts/insertion-verification/f2f4dbf79ddc48d6839c07640ae3841a/build/process.json`.
The shell telemetry opt-out does not suppress this compiler auxiliary. No machine
registry preferences or installed toolchain files were changed.

A separate initial failure came from delayed job accounting: the native wire test
had an empty job PID list while the accounting count was one. The runner now allows
at most 100 ms for settlement, within the original deadline, and records bounded
owned-process details before termination. Real leftover children still fail.

Compiler invocations now run in nested owned jobs. The build holds read-only file
leases over the selected installed compiler and its sibling auxiliary, checks
Microsoft signatures, and records their hashes. After the compiler exits, it
retains and verifies every live member's job membership, canonical image path and
physical file identity before retiring any recognized auxiliary. Exact process
handles confirm exit within the original deadline. Per-compiler receipts record
the retirement; unexpected children still fail and trigger owned-job cleanup.
Generic process gates retain their strict success criteria.

The dedicated toolchain ownership suite also passes:
`artifacts/gate-toolchain-tests/d311ff2b95194cd383614c58b5be2fad/results.json`.
It verifies that an identical auxiliary outside the compiler job survives,
unexpected and mixed children fail with confirmed cleanup, the original deadline
terminates the owned tree, and generic launches never adopt compiler auxiliaries.
Run `scripts/test-bounded-gate-toolchain.ps1` to build and execute its fresh
windowless fixture under bounded jobs. An initial console-subsystem fixture
correctly failed on an unexpected `conhost.exe`; only the fixture was corrected.

The saved output-mode contract is implemented and its eight tests pass:
`artifacts/resident-session/coretests-448f0c8500d84270bc6175370162fc1e/dictation-output.trx`.
Missing or unknown values resolve to Save for Copy; unknown raw values remain
available for preservation. The September 21 integration above connects this
codec to App Settings and helper admission. Next produce a coherent speech-enabled
native acceptance candidate and verify real focus, insertion, Copy and shutdown
behavior before broadening destination profiles.
Broader editor support, palette Apply native acceptance, grammar activation and release gates remain
required. The frozen delivered preview is unchanged.

## Palette Apply integration (September 21)

Each shortcut opening reads the original control identity synchronously before
startup awaits, then owns a separate helper epoch and insertion coordinator. It
never borrows a recording ticket or creates a History recording. Output/admission
changes, dismissal and shutdown revoke pending capture. Copy-mode and tray-opened
palettes do not start a palette insertion helper.

Apply re-reads the selected row under the data gate, rejects changed text, and
retains that gate until the offer settles. Recorder admission stays reserved through
helper retirement. The palette hides for one preflight/dispatch attempt against
the captured evidence, with no focus forcing, retargeting or automatic retry.
Exact stored text is offered without cleanup or smart-spacing transformation.
Unconfirmed results tell the user to check the destination before trying again;
the result remains for the next explicit opening. Failed cleanup retains the
resource owner and executable lease and blocks replacement. Copy remains available.

Focused palette/session, Copy, exit and grammar-insertion regression coverage:
84 passed, none skipped, `utility-verification/a853eb6cbbc947a386fe0d3eb4ca9672`.
Focused insertion/wire/coordinator/artifact checks: 134 passed, none skipped,
`utility-verification/b94a133f4db54dcb9b6c9c8269afacc3`, peak 196.3 MiB, cleanup
confirmed. The preceding sandboxed run `77af3badb3c145f1a335e9c4c078119a` passed
132 and failed two directory-lease checks with Access denied; the bounded rerun
with native directory access passed all 134. The promoted helper passed all eight
staging gates in `artifacts/build-gates/9a222a581c9b4165ab51fa4c1e4b0692`.
Sol's final review found no remaining issues after fixing stale Apply enablement
on admission loss and preserving uncertainty across cancellation. These are
source and automated checks, not external destination or native visual acceptance.
