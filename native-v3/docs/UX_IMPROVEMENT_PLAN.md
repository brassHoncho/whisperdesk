# WhisperDesk UX plan: a quiet Windows utility

## September 21 audit priority

The [current UX audit](UX_AUDIT_2026_09_21.md) is the active work order. It contains
12 baseline screen captures, a 15-step journey assessment, an official-documentation
comparison with Wispr Flow, and acceptance criteria. The running baseline was
inspected without replacing the user's session or discarding its retained recording.

Automatic delivery is implemented in `bcc57a8`; press-to-assign and readiness are
in `0d8641b`. The separate candidate has passed bounded build, contract and packaging
checks, but live microphone-to-external-field acceptance remains open. The
[existing-feature alignment pass](PRD_ALIGNMENT_WORKLIST.md) repairs retained-recording
settings lockout, empty-result/palette handling, setup guidance, effective shortcut
feedback, settings/privacy presentation and appearance behavior. Its final candidate
builds without warnings/errors; 790 existing checks pass and bounded desktop
inspection confirms the documented UI repairs. Secondary feature expansion
must wait for this ordinary dictation loop. The app is not ready for another broad
user-test pass. Keep the neutral native theme and quiet tray-utility direction.

Revised September 21, 2026 following the user's correction. This replaces the
previous plan to open Dictate as the primary screen. The main window is for
settings and configuration. Everyday use happens in the user's other application.
WhisperDesk should normally be invisible, apart from its tray icon, a brief
recording/transcription indicator, and the clipboard palette when requested.

Status: implementation underway; resident resource/state/input ownership, the neutral
theme foundation, initial native tray menu, Settings hide/reopen behavior and quiet
configured startup and the compact recording indicator are integrated in source.
The on-demand palette, direct Settings destinations, focused current recovery and
saved Windows/Light/Dark appearance choices are also integrated. Full native visual
and ordinary-dictation acceptance remain unfinished; the alignment worklist
distinguishes completed desktop checks from the remaining journeys.
Earlier work remains recorded in `UX_IMPLEMENTATION_PROGRESS_2026_09_19.md`;
its dashboard-oriented acceptance tasks are superseded. Preserve delivered previews.

## Daily experience

September 21 user-test correction: the normal workflow is hold to speak, release,
and automatic delivery into the text field the user was typing in. It must not
require opening or reviewing a transcript. The earlier Copy-first default and
classic-Edit-only implementation are incomplete delivery milestones, not the
finished product. See [automatic delivery implementation direction](AUTOMATIC_DICTATION_DELIVERY.md).

1. A configured app starts quietly in the tray: no settings window, persistent
   recorder panel, microphone capture, or startup notification.
2. The user invokes their recording shortcut while working in another app.
   A small indicator appears without taking keyboard focus.
3. They stop with their configured shortcut or the indicator's Stop control.
   The indicator distinguishes microphone capture from processing.
4. Finished text is delivered automatically to the original text field and the indicator disappears.
   Recent text remains available in the palette. Successful transcription never
   opens Settings merely to show the result.
5. When needed, the user opens the palette or chooses Settings from the tray menu.

Automatic insertion into ordinary third-party applications remains a delivery
requirement with its own capability and target checks. The controlled insertion
preview does not establish that support. Until verified, expose truthful Copy
behavior through the palette. Do not silently change clipboard/output preferences
or label a copied result as inserted.

The implementation now defaults missing output settings to automatic insertion.
Explicit manual Copy remains respected; unknown values remain Copy-only. The
verified helper negotiates classic single-line Edit or modern editable UIA field
delivery before capturing the target. Actual application compatibility remains
unverified. Settings tests and tray starts save text for Copy because they do not
capture an external field through the recording shortcut. Palette Apply has its
own per-opening target and helper lifetime; it is not proof of ordinary dictation
compatibility. See the automatic-delivery checkpoint for exact scope and evidence.

## Each surface has one job

| Surface | Purpose and behavior |
|---|---|
| Tray icon and menu | Resident entry point. Conventional command rows, separators, shortcut labels and checkmarks. Opens palette/Settings and provides explicit Exit. |
| Recording indicator | Small transient capture/processing feedback with a real microphone meter while capturing, optional timer, Stop/Cancel. No activation, navigation, model selector, backend badges, or transcript editor. |
| Clipboard palette | On-demand compact recent-text list, search, keyboard selection, preview as needed, explicit Copy and eligible-target Apply. Escape/click-away dismisses without losing data. |
| Settings | Occasional configuration: Audio, Speech models, Shortcuts, Output, Vocabulary/snippets, Privacy/data, Appearance and Advanced. Aligned preference rows, short labels and brief help. |
| Focused recovery | Specific actionable failure and direct repair/retry. Retained audio and unsaved results remain recoverable; invisibility must not hide a failure or lose work. |

The palette initially uses WhisperDesk's transcripts and supported snippets.
A clipboard palette does not implicitly authorize collecting the system clipboard.
Do not add general clipboard monitoring or automatically open the palette after
successful transcription. Full data management can remain in Settings.

## A menu that looks and behaves like a menu

Proposed compact tray menu, in order:

- Start recording / Stop recording, with the actual configured shortcut.
- Clipboard palette, with its actual shortcut.
- Separator.
- Settings…
- Pause keyboard shortcuts, checked when paused.
- Help.
- Separator.
- Exit WhisperDesk.

Use native menu behavior: arrow keys, Enter, Escape, visible focus, accessible names,
disabled states and outside-click dismissal. Left/right tray invocation should
expose the same discoverable command menu; keyboard invocation must work too.
No card grid, large brand header, status dashboard, sidebar, or settings form inside
this menu. A blocked Record action must have a specific reason and direct repair.
Stop remains available during capture, including when shortcuts are paused.

Exit during active dictation now offers Finish and exit, Discard and exit, or
Keep running, with Keep running as the default. Starting work offers Cancel recording
and exit; cancellation already underway offers Wait and exit. An existing dialog,
picker or recovery action is revealed for completion instead of interrupted.
Decisions bind to the shown recording attempt, await its teardown and result action,
and keep the app running if finishing or discarding cannot be confirmed.
Preserve explicit retained-audio decisions. Closing Settings instead hides it and
leaves the resident session running; reopening must not create a second recorder
or duplicate shortcut registrations.

## Settings, setup and model clarity

Settings is a preferences window, not the app's home screen. Audio now opens with
the microphone selector, model availability and shortcut guidance. The optional
Test dictation section starts collapsed and discloses that the test saves a transcript.
Explicit test actions reveal its controls; routine recording completion does not.
September 22 correction: ordinary failed or silent recordings must return to ready
after safe empty cleanup or durable background preservation. They must not require
Review or Discard before the next dictation. History & recovery remains an optional
place to retrieve preserved audio; it must not open automatically at startup merely
because an earlier recording exists. Retry cancellation keeps the audio; normal
active recording cancellation remains on the indicator and optional test controls.
Its internal `dictate` tag remains temporarily for existing command and
engineering-preview ownership. Recorder orchestration still needs further separation.

Microphone availability now follows device-change notifications owned by the resident
session. Background changes preserve the saved device and leave active capture to
the recorder; removal blocks new starts and reconnection restores availability.
See [implementation and remaining physical checks](MICROPHONE_DEVICE_CHANGES.md).

Speech models shows the selected model and distinguishes checking, downloaded,
verified, selected and missing. Keep verified reuse/import, known-location checks,
custom configuration preservation and transactional setup. Do not redownload an
existing model or scan the whole PC/archive.

Implemented September 21: the model card now shows one contextual primary action:
download, reuse a verified existing file, first-time setup, select, review engine
settings, or check the engine. A selected model has no redundant selection button.
Downloaded/selected status is separate from operation progress and engine health;
a selected model stays labelled selected if its engine needs repair. Technical
model and engine details start collapsed. Setup, selection and engine-check
cancellation settle to terminal messages, including cancellation after a save.
The focused policy suite passes (75 cases), and the native build and candidate
closure checks pass. Latest native visual inspection was blocked by desktop
activation/capture errors; see `UTILITY_ACCEPTANCE_2026_09_21.md`.

First explicit use may open short setup if needed: microphone, existing model or
download, shortcut and output behavior. Finish with an optional test and explain
tray access. Subsequent background starts do not reopen setup. A blocked shortcut
attempt offers a focused repair action without activating the whole settings window.
Start with Windows is an explicit preference. Background residence never implies
an open microphone, continuous listening or inference while idle.

## Polished, professional appearance

Replace the forced brown/gold dark theme with restrained native Windows styling.
Default to following Windows, with Light and Dark overrides. All four surfaces
share the same visual rules:

- Neutral white/light-gray surfaces in light mode; charcoal/neutral gray in dark.
  Remove brown surface tints, tan borders, gold selection and decorative amber.
- Native text, surface, border, selection, focus and disabled-state resources where
  possible. One accent for selected items and primary actions, used sparingly.
- Strong status color only for actual recording, warning or failure, always paired
  with a label/icon. Keep the capture signal visible without a large animated panel.
- Native Segoe typography, modest headings, aligned labels and consistent spacing.
  Use concise rows and subtle separators instead of nested cards and dense prose.
- Consistent monochrome icons, modest corner radii and native hover/focus treatment.
  No gradients, glow, oversized logos, promotional badges or oversized headings.
- Palette content takes priority over chrome. The indicator stays compact and
  respects scaling, monitor work areas and the user's current typing location.
- Preserve high contrast, keyboard focus, legibility and reduced motion in both
  themes. A token replacement alone is not visual acceptance.

This direction follows the user's request. Exact dimensions, spacing and accent
must be inspected on actual native surfaces before visual acceptance. This plan
is grounded in source and reported user experience, not a screenshot audit.

Use this appearance contract when reviewing each surface:

| Surface | Professional appearance criteria |
|---|---|
| Tray menu | Standard Windows command rows, OS typography, checkmark for pause, separators between command groups; no custom brand-colored background. |
| Settings | Neutral background, readable primary text, secondary help, one consistent page-title and section-title hierarchy; controls align and ordinary preferences are directly reachable. |
| Recording indicator | Compact neutral surface; an explicit recording label and restrained live signal; processing is visibly distinct. No permanent idle widget. |
| Clipboard palette | Search and saved text dominate; restrained selection highlight, quiet metadata, compact explicit actions; no promotional header or dashboard cards. |

Use the Windows accent rather than inventing another fixed brand palette. Normal
help and downloaded-model information stay neutral; amber indicates an actual
warning. A recording signal always has a text label, so it cannot be confused
with an error by color alone. Follow system high-contrast colors instead of
preserving decorative styling in that mode.

Visual sign-off requires the latest candidate's actual Settings, tray menu,
indicator and palette: Light, Dark, High Contrast, keyboard focus and 100/150/200%
scaling. Check clipping, alignment, selection, disabled states and readable help.
Source inspection or a successful build does not satisfy that sign-off.

The latest source check confirms that Settings, the palette and indicator use
native theme resources rather than fixed brown/gold colors. Ordinary help text
uses neutral secondary text; recording and errors retain labelled status colors.
The delivered frozen preview predates these changes. A new candidate must be
checked on all three visible surfaces in Light, Dark and High Contrast before
calling the professional appearance accepted; another palette-token change alone
does not resolve that remaining review.

September 21 native inspection now confirms the neutral Light/Dark Settings
appearance. It exposed and led to fixes for physical-pixel startup sizing,
content-width changes when expanding preferences, inconsistent section headings,
and stale model-checking text. The corrected Settings window opens with readable
navigation on the inspected display, keeps its content width, and completes
first-time local setup. See `UTILITY_ACCEPTANCE_2026_09_21.md` for candidate and
process evidence. The model/setup page still needs shorter prose and clearer
primary actions; tray, indicator, palette and high-contrast visual acceptance
are not covered by this Settings inspection.

## Current implementation and useful precedent

- `App.xaml.cs` constructs MainWindow without activation, installs the tray and
  explicitly awaits one memoized initialization task. Configured ordinary launches
  remain hidden when usable and free of startup/recovery attention; setup, failures
  and engineering previews show Settings. `MainWindow.xaml.cs` uses 1080×760 when
  shown. Close hides the existing window when startup is complete, tray access
  is available and no interaction requires its owner to remain visible. Explicit
  Exit in the tray or window footer uses the shared App exit flow. Tray loss and
  background errors reveal the same window. Native zero-flash/focus acceptance is
  still required for the new startup path.
- App now owns recorder composition, persisted runtime state, shared recording
  inputs and the shortcut service/dispatcher/timer against a hidden native input
  window. Settings no longer supplies the shortcut HWND. MainPage still orchestrates
  recording commands and explicitly invoked microphone, model and shortcut
  initialization through a single temporary command bridge. Initialization no
  longer depends on MainPage.Loaded, but it still projects into the constructed
  page controls. Hiding it does not finish that separation.
- `RecorderHud.cs` now presents a frameless 400×92 DIP recording indicator outside
  switchers, with explicit no-activation styling, state, elapsed time, real microphone
  waveform and commands bound to the displayed attempt. It has no transcript/backend
  detail. Native focus, pointer, scaling and visual acceptance remain unverified.
- `MainPage.xaml` now leads with Audio and Speech models, with direct Shortcuts,
  Output, Appearance and Advanced destinations replacing Dictation preferences;
  supporting vocabulary/snippets, history/recovery, privacy, transfer and setup help
  remain available. Recording shortcuts, voice detection and output have separate
  preference groups and search destinations. The window is titled WhisperDesk Settings,
  uses modest headings and borders, and omits the old recorder hero/local-processing
  badge. This navigation belongs only to Settings; the tray uses its native command
  menu. `App.xaml` now
  follows Windows, maps app surfaces to neutral WinUI resources and preserves native
  control colors in Light, Default and High Contrast. Appearance preferences now
  persist Follow Windows, Light or Dark to a separate local setting. Windows theme
  and high-contrast events update existing roots without polling or activation;
  newly created palette/indicator windows receive the current choice before showing.
  Unknown saved values are preserved until explicitly replaced. Native visual
  acceptance remains work; the frozen delivered preview is unchanged.
- The session now owns a native tray icon and conventional Start/Stop recording,
  Settings and Exit menu. It uses the configured shortcut, readiness admission,
  deferred command dispatch, and Explorer-restart registration. Unsupported future
  commands are omitted. Real Shell popup/focus acceptance remains unverified.
  A dedicated clipboard palette is now available from Clipboard… in that menu,
  with bounded recent transcriptions/snippets, search, full-text preview, keyboard
  selection and explicit Copy. It uses neutral native theme resources and hides
  on Escape or deactivation. A configurable press-to-open palette shortcut is now
  available under Shortcuts. It suggests Ctrl+Alt+V and stays disabled
  until explicitly enabled. Only an active registration is labelled in the tray;
  saved recording/palette chord conflicts are rejected without replacing the old
  binding. Reopening the palette preserves its search, and keyboard Copy requires a fresh,
  unmodified Enter. Narrow Apply is integrated; actual native visual/focus and
  destination acceptance remain unfinished. The legacy app provides
  behavioral references in `main.py` and `ui/clipboard_palette.py`.
  September 21 correction: Escape/click-away previously cleared the search despite
  that intended behavior. Search text now survives dismissal in the same resident
  session; rows/preview still clear, and reopen refreshes the retained query.
  Apply uses the expected-control capture protocol described in `INSERTION.md`.
  It is available only when insertion is enabled and the palette shortcut captures
  an eligible original field. Tray-opened palettes retain Copy. Apply revalidates
  the selected stored text, hides the palette and makes one bounded attempt; no
  automatic focus restoration or uncertain retry is permitted. Admission loss
  immediately disables Apply. Normal Copy/search status and Apply guidance have
  separate text fields. This source integration still needs real native acceptance.
- Current recovery now appears at the top of History & recovery, separate from
  Audio's optional test. Review from the indicator, readiness, guide and failed Exit
  leads there. Actions bind recording/attempt/recovery revision; a changed target
  cannot be retried or discarded by an old control. Saved transcripts expose audio
  cleanup rather than Retry. Both manual retained retries and selected inbox retries
  have Stop retry, keep audio controls, including the live Cancel/indicator paths.
  The current owned inbox row is omitted while its focused controls own the audio.
  Focus, wrapping, accessibility and real helper cancellation remain native acceptance work.
- A custom STA entry point now claims one resident owner per validated data root
  before constructing the store or UI. SDK repeat launches request the existing
  Settings window; a root mutex and exclusive ownership file prevent simultaneous
  participating builds/tests from using that folder. Pending requests coalesce
  during startup, and closing sessions only reveal existing cleanup state. Real
  packaged/unpackaged redirection and focus acceptance remain unverified.
- Resident presentation now waits for recorder revisions and distinct operation
  completions instead of polling hidden Settings. The 100 ms presentation timer
  runs only during recording for elapsed time/meter telemetry. Right Ctrl's 50 ms
  watchdog is armed only for unsettled gestures. Actual native idle CPU/wakeup
  measurement and end-to-end interaction acceptance remain unverified.
- The native tray menu now includes a checked **Pause keyboard shortcuts** command.
  Pause is session-only and blocks new recording, Right Ctrl and palette keyboard
  starts while retaining active recording, exact hold release and toggle Stop.
  Tray commands and Settings remain available. Pending shortcut preparation is
  cancelled before recorder ownership begins; pause never discards active audio.
  Resume requires fresh input after release. Existing hotkey registrations remain
  reserved, and saved preferences are unchanged. Settings shows the paused status.
  Automated lifecycle checks and routine review are recorded in the acceptance
  notes; actual Shell checkmark, physical keys and microphone acceptance remain open.

## Implementation sequence

September 21 Settings consolidation: each of Shortcuts, Output and Appearance
now opens its form directly, without a second expander to reach the primary
controls. Advanced retains provider/profile and custom runtime/license groups;
Voice detection lives under Audio. Existing control instances and unsaved drafts
survive navigation, while leaving Advanced clears the license entry. Search routes
to real pages, including Speech models, Vocabulary and Privacy, and no longer
offers unavailable Integrations. The duplicate navigation/status cards were removed;
the speech engine's technical status belongs in Advanced, including hashes, paths,
verification evidence and runtime identifiers. Speech models shows availability,
selection and useful setup actions only. Native visual,
keyboard and scaling acceptance is still required.

1. **Resident lifecycle.** One App-owned session owns recorder, shortcuts, readiness,
   persistence and recovery. Surfaces observe it and invoke shared commands.
   Preserve launch/data isolation, admission, cancellation and awaited helper cleanup.
   Separate Hide Settings from Exit before changing startup behavior.
2. **Tray/menu.** Add the resident native message/tray host and single-instance
   activation. Configured startup stays hidden; shortcuts work with Settings never
   opened. Recover the tray icon after Explorer restart; never leave an unreachable
   hidden process. Use the professional menu styling from the outset.
3. **Indicator.** Reuse recorder state/nonactivation, remove transcript/backend
   detail, provide immediate controls, dismiss success and make failure discoverable.
4. **Palette.** Dedicated recent-text/snippet surface with search, keyboard control,
   Copy feedback and predictable dismissal. Capture the external target before
   activation; supported Apply revalidates it without forced focus or bypassing gates.
5. **Settings and theme.** Consolidate configuration, relocate setup/model status,
   replace theme resources and align all four surfaces with the visual direction.
6. **Native acceptance.** Verify real daily use, focus, themes, scaling and recovery
   before another user suite. Build a separate candidate; preserve delivered previews.
   Use the new bounded build/test process safeguards.

Luna handles bounded inventories and straightforward changes; Sol reviews routine
behavior/tests; Astra owns lifecycle, focus, insertion and product-structure decisions.
This sequence takes priority over adding features to the old main screen. The broader
native buildout remains open. Existing readiness/model/recovery work stays useful.

## Acceptance: stay in the user's application

- Launch and dictate with Settings unopened. No keyboard focus is stolen; recording
  and processing are distinct; completion leaves the user in their original app.
- Recognize the tray menu's commands immediately. Repeatedly close/reopen Settings
  without stopping capture, duplicating subscriptions or changing shortcuts.
- Invoke the palette, find/copy text with the keyboard and dismiss it predictably.
  No automatic palette activation or implicit system clipboard monitoring.
- Identify model availability in Settings/setup, reuse it, and repair missing-model,
  microphone or permission problems directly while preserving existing guarantees.
- Inspect light/dark/high-contrast themes, 100/150/200% scaling, keyboard/screen-reader
  use, multiple monitors and indicator placement. Earlier Settings light/dark
  observations are recorded in the acceptance notes. The latest capture attempt
  failed; the remaining surface, scaling and accessibility checks are unverified.
- Exit releases the microphone, shortcuts and helper processes. Closing Settings
  leaves tray access intact. Idle means no recording, inference or sustained rendering.

The next short user check is: **dictate from another app; retrieve text from the
palette; find a setting through the tray menu.** This replaces the old open-Dictate,
press-Record, copy-from-the-main-window test.
