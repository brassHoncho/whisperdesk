# WhisperDesk 3 Preview app usage

WhisperDesk 3 Preview is an unpackaged WinUI desktop recorder. One selected AudioGraph microphone supplies the bounded local PCM16 mono 16 kHz WAV spool. Native streaming (Nemotron preview) displays replacement partial hypotheses; Nemo CLI and whisper.cpp transcribe the completed WAV. Only accepted final text enters the editor and native SQLite history.

## Configure and use

First use opens **Setup help**. Configure the model under **Speech models** and
the microphone under **Audio**. A configured, ready app normally starts in the
tray with Settings hidden. Use the recording shortcut or tray Start/Stop for daily
dictation; **Audio > Test dictation** is an optional configuration check.
On a fresh setup, a matching system-default
microphone is preselected and saved; when there is exactly one available device,
that sole device is used instead. A previously saved microphone is preserved
when it is still available. A missing saved device is reported and is never
silently replaced by another device.

The record action remains disabled until the local model/runtime configuration,
microphone selection, and readiness checks pass. **Finish setup** is offered when a
verified local model is present; choosing it activates the supported local setup for dictation. Normal startup
reads the native settings store; it does not auto-discover runtime defaults. The
checkout-parent discovery described in the smoke example below is limited to
that developer harness.

## Get started

The **Setup help** entry can be opened from navigation for guidance; it only
navigates to **Speech models**, the microphone on **Audio**, advanced
**Advanced**, and **History & recovery**. It does not start a
download, activate a runtime, record audio, change permissions, or copy text
automatically.

For a fresh CPU preview, open **Audio** and explicitly choose **Download and
set up** when the model is missing. The app first asks for download consent, then
downloads/verifies the pinned model and activates the local setup. If the managed
model is already downloaded and checked, choose **Finish setup** instead. This
flow is for fresh setup; existing custom or partial settings are preserved.
When a supported model is found in a known location, Audio offers **Use existing
model** instead of downloading it. **Choose an existing model file** opens a file
picker for another location, including a connected archive drive. Only the pinned
Nemotron English file's exact size and SHA-256 are accepted for this setup flow;
other custom models still use advanced configuration.

For fresh setup with no managed model, discovery checks explicit files in the
default `%LOCALAPPDATA%\WhisperDesk\Models` folder and the app's sibling
`preview-data\Models` folder, deduplicating the active managed destination. It
does not scan the PC, archive, or arbitrary preview folders. A candidate is checked
again when used. Import makes a checked copy in this app's model library (about
700 MB), preserves the original and resumable download files, and uses no network.
It then finishes fresh setup when supported speech components are available.
Importing from **Models** into an already configured app keeps current settings;
the existing **Use this model** action remains an explicit separate choice.

When setup is complete, confirm the inline model status and microphone,
then make an explicit recording attempt. The preview is not the selected
default or benchmark winner, and the packaged runtime is still required.

Configuration checked means the required settings and paths passed the existing check; it does not prove model bytes, runtime startup, or microphone permission. Selecting a microphone does not test access. The guide completes only after a non-empty final from the actual local recorder is saved to History during this app session. Imported history and edits to the transcript box cannot complete it. Completion is remembered only for this app session; changing settings does not mean the new setup was tested. A current recording, error, retry, or retained audio takes priority and directs you to Dictate. An earlier success never means retained audio was cleaned up.

If Windows denies microphone access during input creation, Dictate says
**Microphone access was denied** and offers **Open microphone settings** plus
**Try recording again**. Review access in Windows Settings and return to make an
explicit attempt. Opening Settings does not change permission, clear the observed
failure, or start recording. If the settings page cannot open, the app displays
the manual Windows Settings path.

A confirmed access denial before any samples are accepted permits cleanup of the
app-owned empty recording, but only after teardown and verified deletion succeed.
If cleanup fails or samples exist, the recording remains available for the
existing review/discard flow; a new recording cannot bypass it. Permission help
remains available after a successful explicit discard. The next recording attempt
resets the previous denial observation. A disconnected microphone or unsupported
audio format is not reported as permission denial.

Native streaming has its own **host executable** and **runtime directory** fields,
separate from the CLI executable. Supply a positive expected model byte count from
a trusted descriptor; selecting the pinned model supplies its expected bytes.
Requested processing is CPU (`-1`) or GPU device index `0` through `32`. A GPU
index is only a request: actual backend information is unavailable. Custom
runtime provenance is labeled user-configured. Validation never starts a host,
loads a model, downloads files, or infers trusted size from an arbitrary file.

**Models** offers one pinned English Nemotron Q8 preview artifact. Its card shows
the exact disk size and links to the provider model card and NVIDIA Open Model
License. The app checks local status without using the network and never starts a
download automatically. **Download or resume** first discloses that Hugging Face
and its CDN receive the model request while no recordings or transcripts are
sent. On Models, this action downloads and verifies the file; **Set up dictation**
remains a separate first-time activation action. The inline **Download and set up**
action on Dictate combines those steps for a fresh setup. Progress, verification,
and cancellation remain visible. Already configured users can choose **Use this model**
to switch to
a verified model for a compatible configured provider, including a valid built-in
selection, while preserving provider, runtime, and microphone choices. An unset
provider is refused. Record stays disabled until the
complete local configuration and its readiness checks validate. The preview is
not presented as a benchmark-selected default.

On **Dictate**, choose **Start recording**. Optional provider and vocabulary
profile changes are in **Settings > Advanced dictation options**; they are not
required for the guided first recording. Starting means the microphone is still
being initialized; Recording appears after graph start succeeds. A compact separate recorder window is
shown without requesting activation. It and the main page display elapsed time,
accepted-sample amplitude and replacement partial text at 10 updates per second.
Cold model loading can trail the already-listening microphone on disk. Capture is
limited to 30 minutes; overflow is an explicit incomplete recording, never dropped
audio or silently fabricated silence.

The recorder window uses the app's theme-aware native surfaces and a 28-sample
amplitude history that clears between recording or transcription attempts. The
Dictate page scrolls vertically and stacks recorder actions when the window is
narrow so transcript and action controls remain reachable. Build and unit-test
coverage do not establish visual, high-DPI, High Contrast, keyboard, focus, or
screen-reader acceptance; those remain controlled Windows desktop checks.

**Stop recording** stops the microphone, seals and drains the spool, waits for
the provider's final completion and then saves final text. **Cancel** explicitly
discards this recording. A readable prefix from a failure is labeled INCOMPLETE
and requires **Retry retained audio** to transcribe it deliberately. Retry never
opens the microphone. One retained recording blocks a new recording until retry
succeeds or you discard it. A database failure keeps final text and audio; Retry
attempts the same stable history record without rerunning speech recognition.
History-list refresh failure never resaves a committed recording. **Copy
transcript** is manual. The App/adapter flow for automatic insertion exists, but
target-application insertion is unavailable in this preview while its reviewed
runtime, activation, distribution and desktop-acceptance gates remain open.
Explicit Copy replaces the current clipboard with text-only content and disables
Windows clipboard history and roaming for that new text. These Windows controls
do not govern third-party clipboard monitors or the destination application, and
manually pasting into an online application can send the text online. Ordinary
WhisperDesk processing remains local.

History recovery also offers **Retry on CPU** for a registered pending
native-streaming recording whose saved request was for a GPU. The action appears
only for that case. It requires the same configured, verified local model and
runtime, requests CPU processing without changing the saved device setting, and
may be slower; the result reports CPU requested while the actual backend remains
unknown. Cancellation or failure keeps the retained audio for another retry.
Ordinary **Retry retained audio** in Dictate is unchanged. CPU retry applies when
reopening a registered item from History with no active recording or retained
retry owning the recorder; a failed recording still active in Dictate can be
reopened from History after closing and relaunching the app.

Microphone, profile and provider/runtime/model controls are frozen from Starting
through recording, transcription and retained recovery. Visible settings govern
Record even before their debounce save finishes. The chosen profile's copied
vocabulary entries remain attached to retained audio, so later edits cannot
reinterpret its retry. Native streaming provides no acoustic vocabulary boosting.

The optional **Audio > Test dictation** transcript is read-only. Use **Copy
transcript** for an explicit clipboard copy or **View history** to open saved
results. For everyday use, invoke the recording shortcut or tray menu and retrieve
saved text from the clipboard palette. **History & recovery** searches,
copies, and deletes real native-database transcripts. **Vocabulary** manages
literal, culture-invariant whole-token replacements in the selected dictation
profile; imported profiles and `general` are selectable from **Advanced >
Advanced dictation options**. Settings provides explicit enable, chord,
toggle-or-hold controls for the global
recording shortcut. The saved default is Ctrl+Alt+Space in toggle mode; for
example, Ctrl+Right selects the Right arrow. A shortcut may be a bare function
key (F1–F11 or F13–F24), or contain Ctrl or Alt and optionally Shift, followed
by a supported key: A–Z, 0–9, Space, arrow, Home, End, PageUp, PageDown,
Insert, Delete, or F1–F11/F13–F24. Win, F12,
side-specific modifiers, aliases, punctuation, sequences, duplicate modifiers,
Shift-only chords, and Ctrl+Alt+Delete are rejected. Saving is explicit and a
registration conflict leaves the previous shortcut active. Repeat messages are
suppressed. Conservative message-time filtering can discard a press created on
the same clock tick as Save or a recorder-availability boundary; make one fresh
press just afterward. **Privacy** describes local processing and the pending,
inactive wake-word status.

Choose **Pause keyboard shortcuts** in the tray menu to pause new keyboard starts
for this session. A checkmark shows the paused state; choose the same row to resume.
Recording, Right Ctrl and palette shortcuts cannot start new work while paused.
An active recording keeps running and can still finish through its matching hold
release, toggle Stop, indicator or tray control. Tray Start/Stop and Clipboard
remain available. Resume requires a fresh key press after release; Right Ctrl
requires its normal release-to-arm step. Pausing keeps the registered key
combinations reserved and does not change saved preferences. Restart restores the
saved enabled/disabled choices. Settings shows the session pause beside shortcuts.

Compatible legacy preference migration is available from **Your data**. Select
the separate compatible-preferences and/or saved-license checkboxes, choose a
legacy database, review the private immutable snapshot, and explicitly select
each item. Multiple shortcuts require one supported candidate; replacement,
shortcut enable/hold mode, and history-saving acknowledgement remain explicit.
The one-shot transaction uses the existing native backup/license preparation
and reloads affected local consumers before writes or recording resume. An
uncertain outcome or failed reload keeps local writes and recording blocked until
**Reload affected imported state** completes; it never replays the transaction.
Cleanup enablement, smart spacing, app exclusions and inactive stored instructions
are separately selectable. Missing settings remain absent; invalid collections
are excluded in full. Legacy privacy mode prevents importing true cleanup/spacing
flags. Any unsaved cleanup draft blocks cleanup import until saved or discarded.
The transaction preserves unselected native fields and validates the complete
bundle before committing; cleanup is reloaded before recording resumes.
Unsupported legacy privacy/archiving, provider/model, microphone,
paths, integrations, cloud consent, and recording controls remain excluded. The
existing content-only history, vocabulary, and snippet transfer remains
available.

For an advanced alternative, open **Shortcuts > Right Ctrl hold
(advanced)**. This option is off by default and is independent of the standard
chord setting. Check **Enable Right Ctrl hold**, then choose **Save preference**.
After enabling or resuming it, release Right Ctrl once to arm the gesture. Hold
physical Right Ctrl alone to dictate; release it to finish. Pressing another key
cancels this gesture, while ordinary Ctrl combinations pass through. A hold is
cancelled after 30 minutes. **Disable now** revokes this session immediately,
including during preparation or recording. If saving the preference fails, the
displayed status says the option is disabled for this session only. This
default-off feature still requires real desktop keyboard, UI, device, and
accessibility acceptance. Full selected-text Voice Edit with Apply/Undo is not
implemented. The separately enabled local-edit dialog below is a development
preview of manual source editing.

Windows controls microphone permission. The app reports permission or device errors and does not alter system privacy settings.

### Grammar for automatic insertion

Open **Output** and find **Grammar for automatic insertion**.
The loaded defaults are **Enable grammar for automatic insertion** on and
**Grammar level: Medium**, with no custom words. Choose **High — may replace
spelling** only when spelling replacements are wanted; Medium does not admit
the exact `SpellCheck` rule. Under **Ordered custom words**, each row is one
literal word or phrase (including its entered line breaks); use **Add custom
word** and **Remove** to edit the ordered list. The saved setting is a JSON
array of strings under `grammar.custom_words`, and each row is preserved
exactly. Replacement values from every vocabulary profile also contribute to
the dictionary.

Changes are drafts until **Save grammar settings** is selected. A successful
save persists the enabled state, level and custom-word list together and
refreshes the local dictionary. If saved settings are invalid, grammar is
unavailable and the controls show the disabled/Medium fallback. The custom-word
list is empty only when no non-null raw `grammar.custom_words` value was stored;
otherwise any stored raw value is shown as one visible custom-word row,
regardless of which saved field made the overall load invalid. Invalid
enabled/level text itself is not rendered. An unknown saved level is separately
shown as Medium until you
explicitly save to replace it. When
grammar is disabled, the operation status is **Off**; an ineligible transcript
is **Excluded**; an unavailable or not-yet-activated runtime is **Unavailable**
and automatic insertion preserves the original. A time-budget skip is shown
as **Skipped (time limit)**. **Applied**, **Unchanged**, and **Ready** are
status labels for the corresponding local attempt or readiness state, not a
claim that a production Harper runtime or target application is available.

These settings and the App's lifetime/composition wiring are implemented in
the preview. Production Harper artifact verification, runtime distribution,
real Windows desktop acceptance, signing and release review remain open gates;
automatic insertion into another application remains unavailable in this
preview until its reviewed runtime, activation, distribution and desktop-
acceptance gates pass. The
transcript box, History, recovery, result text and **Copy transcript** retain
the original vocabulary-interpreted final. If shutdown cannot confirm private
grammar-runtime cleanup, WhisperDesk shows a terminal cleanup acknowledgement
and retains the private resources for the existing retry; a complete cleanup
stays quiet. Selected-text Voice Edit with Apply/Undo remains missing.

**Snippets** creates, edits, copies, and deletes reusable text in the native
database. Select a row to edit it, or choose **New snippet**. **Add to draft**
appends its text to the current editor without replacing the draft or pasting
into another application. Errors appear in a message bar visible from any page.

**Your data** is now implemented in the native preview UI. The described
history, vocabulary, and snippet path is a **content-only import**: it explicitly
selects a schema-5 legacy database and the content categories to transfer. The
confirmation shows the selected file name and categories. The importer creates
private backups of both databases, preserves the original source, and keeps each
import transactional and repeatable. Compatible preferences and saved license
use the separately selected, reviewed preview described above; the license choice
remains unchecked unless explicitly selected. File-backed or incomplete
transcripts, unsupported preference fields, cloud consent, audio, and other
unsupported legacy features remain excluded and are disclosed in the
confirmation/results. Synthetic verification and compile evidence do not imply
device, Store, or real Windows acceptance.

Export explicitly selects history, vocabulary, snippets, and/or the currently
safe settings allowlist. It creates a new private JSON file without overwriting
existing files and excludes secrets, credentials, paths, audio, diagnostics,
and arbitrary settings. The native preview has no JSON restore/import flow;
schema-5 legacy import is the only implemented import path.

## Cleanup and smart-spacing preferences

In **Output > Cleanup and smart spacing**, saved cleanup preferences
now load before insertion initialization. The two toggles are drafts until **Save
cleanup preferences** completes. Smart spacing can be disabled separately while
cleanup remains enabled; disabling cleanup also suppresses spacing. Existing
per-app exclusions and edit instructions load into editable rows. Use **Add app
rule**, enter an executable name without a path, and select exclusion and/or a
stored instruction. **Remove app rule** removes only that draft row; **Discard
unsaved cleanup changes** restores the saved state. Up to 64 distinct applications
are supported. Instructions preserve whitespace and remain inert in this preview.
Compatible legacy cleanup migration is available through the explicit **Your data**
preview described above; no legacy settings are imported automatically.

Invalid saved preferences leave cleanup and spacing off without replacing the
stored values. **Restore cleanup defaults** prepares a new draft; only the
subsequent Save replaces the saved values and clears app-specific cleanup rules.
The message remains explicit about that replacement when the toggles change.

Saving reserves the recorder until persistence and publication settle. A capture
uses its own immutable settings snapshot. These controls do not activate the
production insertion runtime, alter Transcript/History/Copy, or establish live
desktop acceptance. Automatic insertion remains subject to the existing gates.

## Local edit development preview (explicit engineering build)

On **Dictate**, **Local edit preview (development)** opens a manual-text dialog
when startup is complete and the recorder, model, and data operations are idle.
This button is absent from ordinary Debug and Release builds. The separate
unpackaged candidate uses an explicitly prepared, hash-checked descriptor and
private runtime bound to its physical directory identity. See
[Voice Edit runtime recovery](VOICE_EDIT_RUNTIME_RECOVERY.md) for the build
command and verified local Qwen results. Runtime distribution and production
model selection remain unfinished.

**Source text** and **Edit instruction** start empty. Enter both, then choose
**Generate preview**. The respective limits are 16 KiB and 4 KiB of UTF-8 text.
The dialog does not automatically read the transcript, history, clipboard,
files, or another application's selection. A candidate appears only after its
generation finishes. Repeated clicks do not queue additional generations.

Changing either input invalidates the old candidate. **Cancel** clears the
dialog's text; another generation must wait for the prior work to settle.
**Copy preview** explicitly replaces the clipboard with the current candidate,
using the same clipboard privacy options and limitations described above.
Nothing is copied automatically. Copy feedback appears inside the dialog.

Closing clears the dialog and starts tracked cancellation and cleanup.
Recording and conflicting operations remain unavailable until cleanup
succeeds; a cleanup failure does not silently release that reservation.
This feature does not insert, Apply, or Undo text in another app, and has not
yet passed live WinUI or clipboard acceptance. The actual runtime and preview
session passed the fixed local-model smoke test without desktop interaction.

For a controlled desktop test, launch with an explicit disposable
`--data-root`. Without that override, the default root is
`%LOCALAPPDATA%\WhisperDesk`; the preview name alone does not isolate user data.
Use harmless synthetic input and do not import legacy data for this test.

## Build

From the repository root in PowerShell:

```powershell
$env:DOTNET_CLI_HOME=(Resolve-Path .tools/dotnet-home)
$env:DOTNET_CLI_TELEMETRY_OPTOUT='1'
.tools/dotnet/dotnet.exe build native-v3/src/WhisperDesk.App/WhisperDesk.App.csproj --nologo -p:Platform=x64
```

## Synthetic WAV smoke mode

The existing final-only CLI smoke mode remains available without microphone
access. It preserves its earlier settings/provider/coordinator/general-vocabulary
contract, persists and reloads history, writes JSON and exits 0 on success or
nonzero on failure. The separate developer `WhisperDesk.RecorderSmoke` harness
tests the new recorder coordinator/spool/native bridge seam with a synthetic WAV.

```powershell
native-v3/src/WhisperDesk.App/bin/x64/Debug/net10.0-windows10.0.26100.0/win-x64/WhisperDesk.App.exe --smoke-wav C:\absolute\synthetic.wav --smoke-result C:\absolute\result.json --data-root C:\absolute\disposable-data
```

All three paths must be absolute. The input must be a PCM16 mono 16 kHz RIFF/WAV. Successful JSON contains `success` and the transcribed `text`; failed JSON contains `success: false` and an error. The result text is emitted only for this explicit synthetic local test.

## Current limits

For custom unpackaged build destinations, include a trailing directory separator
in `--output`. WinUI's XAML copy task otherwise writes compiled pages beside the
app directory. The App build now rejects missing compiled pages. The title-bar
icon resolves from the executable directory, so launchers can use any working
directory.

A separate [controlled insertion engineering preview](CONTROLLED_INSERTION_PREVIEW.md)
now connects this flow to an explicitly launched owned test editor, with saved
grammar Off and shortcut-only admission. It requires its own compile flag,
launch flag and isolated data folder. It is unpackaged, does not establish
third-party application support, and still needs live desktop acceptance.

The App/adapter flow for automatic native insertion is implemented, but this
preview does not activate or distribute the production runtime for target
applications; reviewed runtime, activation and real desktop-acceptance gates
remain open. Cloud providers, wake-word activation, selected-text Voice Edit
with Apply/Undo, automatic runtime setup, Store certification and overall
legacy feature parity are not implemented. Nemotron remains a
preview choice. Real microphone/device-loss behavior, HUD focus, DPI and
accessibility still require controlled Windows desktop acceptance; synthetic
buffer extraction and builds do not establish that acceptance. Global shortcut
registration/conflicts, background-window operation, physical hold/release,
lock-screen or elevated-window input loss, close while held or saving, latency,
and long-cycle stability likewise remain live desktop acceptance gates; the
50-ms hold sampler is not an end-to-end latency guarantee.

Closing disables new operations, hotkeys and timers before waiting for known
recording/data/model/settings operations. App-owned confirmation dialogs are
dismissed; close any outstanding Windows picker yourself. WinRT and kernel I/O
cannot be promised a hard cancellation deadline. Failed audio is retained on
close; successful/cancelled audio cleanup uses its verified identity, preserves
replaced/aliased/sharing-conflicted files, and never sweeps the Sessions directory.
Registered retained recordings are listed in the recovery inbox after relaunch,
with explicit Retry, Discard and cleanup actions. Unregistered orphan files are
not automatically scanned or adopted. An unverified creation artifact is neither a
retryable recording nor deletion authority, and its message never claims deletion.

A healthy in-progress recording is cancelled and discarded when you close.
Closing also retries cleanup of audio you explicitly chose to discard if a
temporary sharing conflict previously prevented deletion. Real failures remain
retained recovery. If cleanup still cannot safely delete audio, a final message
explains that it was preserved before the window closes.
