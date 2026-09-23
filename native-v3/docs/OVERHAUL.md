# WhisperDesk 3 Product Requirements and Native Overhaul Plan

Status: implementation authorized and in progress; release gates not yet met  
Updated: 2026-09-22; original plan: 2026-09-08

Working name: WhisperDesk 3  

This is the product requirements document (PRD) for the native app. The September 21 requirements below incorporate the user's corrections and the [UX audit](UX_AUDIT_2026_09_21.md). They replace the former Copy-first, dark/amber-first and recorder-dashboard direction. [UX implementation guidance](UX_IMPROVEMENT_PLAN.md) and [the buildout sequence](BUILDOUT_PLAN.md) implement this PRD; historical checkpoints in those documents are not current product requirements. Requirements describe the intended product, not proof that a feature has passed acceptance.

## Current implementation and acceptance status

As of September 22, the latest assembled candidate is `build-f4b8e64ee72d4eb1ab2a937e6ec8b557`; its bounded build and closure passed at `artifacts/utility-verification/aed634ffcf264095b30ce27ded40bfc9`. It includes clearer Audio, Shortcuts, Output, History and model-selection guidance. It has not replaced the running test app. The interactive run remains `build-4a8eae4c9c1348eeab131081098e1262` in brass session 1, PID 44368, using preserved F9 and model data from `build-799044ec78494532b75e167d45da6cf9`. The shared copy at `C:\Users\Public\Documents\WhisperDesk-Test-4a8eae4c` exists, but it is not established that the user launched that copy. The user confirmed F9 starts recording and saves the resulting transcript. Insertion into the Codex chat composer was refused with “couldn’t insert here — text saved.”

Both recent candidates include sound cues, native JSON restore support, and the enum-only insertion safe diagnostic `e57e2f8`. Confirmation of the audible cues, a Notepad insertion control, and live restore behavior through the UI are still pending. Reliable external-field insertion and the remaining PRD acceptance requirements are open; the candidate and closure receipt do not establish acceptance. Earlier September 22 repairs and receipts remain documented below and in the [alignment worklist](PRD_ALIGNMENT_WORKLIST.md) as historical evidence. No Store, full parity or release-ready claim follows from these results.
The native WinUI 3/C# application and C++ helpers include resident tray lifetime, settings, a transient indicator, local speech/model management, recording shortcuts, recovery, History, snippets and an on-demand palette. Earlier milestones remain historical: shortcut press-to-assign and readiness changes (`0d8641b`); automatic delivery, editable-field negotiation and delivery-specific indicator status (`bcc57a8`); candidates `build-f1204105d3764cab80a1a719c15c06f9`, `build-a4860ad0f8d74d5ba435918902f443d3`, `build-4d44fe913e494f12a7c3fe76b0efa2d4` and `build-5281d0ca0b364519954ae60a90f1c7df`. Their implementation details and bounded receipts are preserved in [automatic delivery](AUTOMATIC_DICTATION_DELIVERY.md) and the [alignment worklist](PRD_ALIGNMENT_WORKLIST.md).
## Executive decision

Build WhisperDesk 3 as a Store-first WinUI 3 tray utility while preserving the Python/PyQt legacy application and its data until native parity is proven. The native app should normally be invisible; the main window is for occasional settings and configuration, not daily dictation.

Continue the native implementation against versioned, interchangeable local engines rather than translating the legacy app line for line. Preserve the benchmark and release gates while prioritizing a complete, usable dictation journey. Engine, UI and packaging work must support that journey rather than expose their internal boundaries to the user.

Recommended target state:

- WinUI 3 and C# for the application shell, onboarding, settings, history, model management, notifications, and Store lifecycle.
- A native C++ speech runtime for production ASR, initially supporting both NeMo-Speech.cpp and whisper.cpp.
- Named pipes for private local communication between the UI and any companion process during migration.
- SQLite for durable user data, with an explicit schema migration layer.
- MSIX for Store installation, signing, differential updates, clean uninstall, and package identity.
- Reuse verified available models; when a model is missing, offer a deliberate download into a writable per-user store with progress, integrity verification and activation feedback. Ordinary setup must not require custom engine paths.
- No local web server or embedded browser in the final desktop product.
- No cloud processing unless the user deliberately enables a separately labeled cloud feature.

## Product principles

1. Normal dictation automatically inserts the recognized text into the field captured when recording begins, without recording or transcript review. The minimum accepted app is: press the recording key, speak, release, and receive text in the original field. If delivery is impossible or uncertain, preserve the text and explain the outcome briefly. Generative rewriting remains an explicit mode.
2. Microphone audio, transcripts, vocabulary, and writing context remain on the device by default.
3. The recording interaction must feel instant even when final transcription takes longer.
4. The app must remain useful without an NVIDIA GPU.
5. Models are replaceable providers, not assumptions embedded throughout the UI.
6. Store packaging must not prevent expert users from exporting their data or choosing model locations.
7. The legacy app and its data remain intact until every launch-critical native acceptance gate passes.
8. WhisperDesk 3 launches as an English-only product; multilingual ASR is not a launch requirement.
9. Everyday use happens in the user's other application. Settings, History and the palette never become mandatory stops after a successful dictation.
10. Failure must leave the user able to repair setup without silently discarding the failed attempt. Technical diagnostics belong behind Details or Advanced.

## Required user experience and acceptance

The reference interaction is focus a field → hold the configured key → speak → release → text appears once → indicator disappears. Toggle recording remains supported. Wispr Flow's [documented first-dictation flow](https://docs.wisprflow.ai/articles/6409258247-starting-your-first-dictation) is a workflow benchmark, not a requirement to adopt its cloud processing or proof of compatibility. The audit compares official documentation, not an installed competitor.

| ID | Requirement | Acceptance evidence |
|---|---|---|
| UX-01 | A configured app starts quietly in the tray. Closing Settings hides it without stopping the resident session. Use a conventional compact menu with command rows, separators, shortcut labels and checked/disabled states. | Start, hide, reopen and exit without duplicate recorder instances; exercise mouse and keyboard menu use. Stop remains available during capture. Active/retained work is resolved explicitly on exit. |
| UX-02 | The recording indicator is transient, nonactivating and glanceable. Show capture feedback, processing, Stop/Cancel and brief delivery outcome; no transcript editor, model selector or daily dashboard. Give distinct, brief audible cues when capture actually starts and when it stops; cue failure must not interrupt dictation. | The user's field retains focus. Capture, processing and delivery are distinct; the start/stop cues sound once each for a normal recording, including shortcut and automatic stop, but not for a failed start or cancellation. Success dismisses after settlement. A failure exposes a concise repair action without forcing routine transcript review. |
| UX-03 | Automatic insertion is the normal default. Capture the intended field at recording start and deliver once without moving focus. Preserve explicitly saved manual Copy; unknown/corrupt settings must not silently authorize external mutation. | A genuine microphone recording inserts into named actual browser/editor fields, including the Codex chat composer when focused, without opening Settings or History. Test Notepad as a control, then cancellation, field/caret changes, target closure, protected/read-only fields and partial/unconfirmed delivery; never automatically reinsert uncertain output. |
| UX-04 | Setup guides one successful sentence: available verified model, microphone check, key assignment, text-field trial. Show model downloaded/selected status and one clear remaining setup action. | Fresh setup succeeds without engine/provider/path expertise; existing custom settings are preserved. Missing-model download is deliberate with progress. Configured, available and tested states are distinguished; measure the three-minute target after model availability. |
| UX-05 | Microphone input is identifiable and testable. Allow refresh/change for the next attempt after failure while preserving usable audio and its configuration. | Reproduce unavailable input and failed capture; repair input without deleting retained audio. After teardown and safe cleanup or durable background preservation, the next attempt uses the new input without requiring Review or Discard. |
| UX-06 | Assign shortcuts by pressing keys, including a bare function key such as F9 with no modifier. Show the saved effective binding and hold/toggle behavior separately from a draft; conflicts and save failures are visible inline. Right Ctrl hold is an understandable opt-in recording method. | Assign a bare function key, save, use it and restart; verify it persists and works globally, and that conflicts/failures preserve the working binding. Test modifier-only behavior and cancellation below. Do not silently enable new keyboard handling on upgrade. |
| UX-07 | Ordinary failed or silent recordings never require review. Safely remove verified empty artifacts; durably preserve recoverable audio in the background and return to ready. Optional recovery remains available on demand. | Failure shows a brief plain-language outcome. The next recording works without visiting History or pressing Discard. New capture cannot race old teardown. Unverified ownership, failed storage or incomplete teardown must report a genuine system problem without masquerading as transcript approval. |
| UX-08 | Empty or whitespace-only recognition is not a successful transcript. Explain no recognized speech; do not add blank success entries. Copy/Apply require usable resolved text. | Empty provider finals, silence and whitespace produce no blank successful History entry or insertion. Valid punctuation/text remains intact. Existing blank/unreadable entries cannot overwrite the clipboard or trigger Apply; diagnose without deleting user data. |
| UX-09 | The on-demand palette is core: recent transcripts and snippets, readable text-first rows, search, preview, keyboard selection, Copy and eligible-target Apply. Do not open it after successful dictation or enable general clipboard monitoring. | Retrieve a known saved sentence and snippet; search, keyboard navigation, Escape/click-away and focus return work. Empty/no-match states explain the next action. Copy and Apply report their actual result. |
| UX-10 | Settings is concise, searchable and grouped by user tasks. Show everyday Dictation, Shortcuts and Appearance; group text tools and support/data; keep engine paths and technical proof detail in Advanced/Details. | Users find their model, input and effective key without Advanced. Repair links reach the exact setting. Saved/draft state is unambiguous; simple appearance changes provide immediate feedback. |
| UX-11 | Use polished native neutral surfaces, Windows/light/dark choices, clear typography, restrained accents and meaningful status colors. Do not force brown/gold, dark-first or amber-only branding. | Inspect actual menu, indicator, palette and Settings in Windows/light/dark/high-contrast modes and 100/125/150/200% scaling; verify keyboard focus, accessible labels and Narrator. Screenshot review alone is not accessibility acceptance. |
| UX-12 | Privacy first answers where processing occurs, what audio/text remains, retention duration and how to delete/export it. Keep technical evidence accessible without overstating microphone/runtime certainty. | Check successful, failed and interrupted sessions against actual retention and network behavior. Settings describe observed versus untested state honestly. Diagnostics exclude content/secrets by default. |
| UX-13 | Data export must not be called backup until native restore works. Provide explicit, nondestructive restore with conflict handling before claiming backup/recovery parity. Snippets and empty states explain how to begin and where saved content is used. | Export/restore representative settings, History, vocabulary and snippets; preserve timestamps/content and unrelated data. A new user can create a snippet and retrieve it in the palette without a manual. |

### Priority and acceptance order

1. Complete actual microphone-to-external-field acceptance of automatic delivery and saved shortcut behavior; preserve the user's current test session/data and use disposable profiles for engineering tests.
2. Verify the implemented configuration-lockout, recovery-label, blank-result and palette-action repairs in the ordinary live journey before another broad user-test pass.
3. Complete live first-sentence acceptance of the revised setup/readiness, effective shortcut feedback and simplified settings/privacy guidance; preserve the reviewed implementation.
4. Verify quiet startup, conventional tray menu, transient indicator, palette retrieval, restart, accessibility and display modes on the same candidate.
5. Continue remaining parity, benchmark, packaging and Store gates. Optional features must not displace ordinary dictation usability.

Automated checks, live desktop acceptance and user acceptance are separate evidence. The next user test should be short: launch quietly, assign/use a key, dictate into two named supported apps, repair an unavailable input, and retrieve the sentence from the palette. Do not ask the user to discover basic controls through a long diagnostic checklist.

## Operating modes

WhisperDesk 3 should support two intentionally separate operating modes. Choosing a model does not determine privacy by itself: Nemotron weights can run entirely on the device through NeMo-Speech.cpp, while NVIDIA and other providers can also expose speech models through hosted APIs.

### Local mode — default

- Audio and transcripts never leave the computer.
- ASR runs through locally downloaded English Nemotron or another verified English provider.
- Local model downloads and update checks are network activity, but they never contain microphone audio or transcript content.
- All ordinary onboarding, marketing, and privacy language describes this default mode.
- If the local engine fails, WhisperDesk offers another local engine or explains the failure. It never sends the audio to a cloud service automatically.

### Cloud mode — explicit opt-in

Future capability requirements, not a claim that cloud mode is implemented or required for the current local-dictation acceptance milestone:

- Intended for users who prioritize broad hardware compatibility, convenience, or a particular hosted model over local processing.
- Requires a first-use consent screen that names the selected provider, the data sent, and links to the provider's current retention and training policies.
- Displays an unmistakable text label for `Cloud` throughout recording and processing; color alone must not communicate data destination.
- Can be enabled globally or for one transcription session through an explicit settings/menu choice before capture. Keep `Local only` readily available there; the transient indicator is not a provider-configuration panel.
- Provider credentials are stored in Windows Credential Manager or mediated by a WhisperDesk account service; never in SQLite or plain-text settings.
- Every cloud request records provider, time, duration, and result status locally, but not raw audio by default.
- Cloud mode is a separate provider choice, not a hidden failover. Network failure returns the captured audio to the user or offers an explicit local retry.

### Provider architecture

Both modes implement the same transcription contract:

```text
Recorder session
      |
      v
Transcription provider interface
      +--> Local: NeMo-Speech.cpp / whisper.cpp / Moonshine
      |
      +--> Cloud: provider adapter selected by the user
```

The contract exposes capabilities such as streaming partials, timestamps, vocabulary hints, supported languages, estimated cost, cancellation, and data destination. The UI derives its labels and controls from these capabilities rather than assuming every provider behaves like Whisper.

Cloud providers should not be selected in this planning phase. They require a separate benchmark covering transcription quality, streaming latency, price, geographic availability, retention controls, contractual privacy terms, outage behavior, and Store disclosure requirements.

## Legacy baseline — historical, not native implementation status

The inventory below records the Python/PyQt baseline used for the original September 8 plan. Package sizes, versions, model assessments and distribution behavior describe that baseline, not the current native build; they have not been remeasured in the September 21 UX update. See the current status section above for native progress.

### Legacy runtime and application

- Python/PyQt6 desktop shell with an embedded React/Mantine settings surface through QtWebEngine.
- `main.py` is a large application coordinator with UI, lifecycle, transcription, tray, and feature responsibilities.
- whisper.cpp is the preferred packaged ASR runtime, with faster-whisper and OpenAI Whisper fallbacks.
- Audio capture uses `sounddevice`; VAD uses Silero through OpenWakeWord with an energy fallback.
- Global hotkeys, clipboard insertion, Windows UI Automation, tray behavior, wake word, reminders, OCR, local LLM actions, and TTS are integrated into the Python process.
- SQLite-backed configuration and repositories already exist.
- Current user-writable data largely lives under `%APPDATA%\WhisperDesk` and Documents.

### Legacy model inventory

| Capability | Current implementation | Current assessment |
|---|---|---|
| ASR default/fallback | Whisper small English Q8, medium, large-v3-turbo | Proven and retain as benchmark/fallback |
| ASR high accuracy | Whisper large-v3 | Too large to bundle by default |
| Voice activity | Silero VAD via OpenWakeWord, energy fallback | Keep architecture; update and decouple |
| Wake word | Custom `hey_gliph` through OpenWakeWord | Retain trained classifier; rebuild shared feature exports with documented commercial rights and compatibility checks |
| Local intent/rewrite | Qwen3.5-2B Q4 through llama.cpp Python binding | Current and commercially suitable; retain initially |
| Local TTS | Kokoro 82M ONNX | Lightweight, fast, Apache 2.0; retain initially |

### Legacy packaging constraints identified at planning time

- Current distribution contains roughly 4.17 GB across 3,501 files.
- The Inno installer requests administrator privileges and is not signed.
- The current updater downloads and launches the Inno installer; the Store edition must use Store updates instead.
- Model path resolution can select `core\Release\models` under the executable directory. MSIX installation files are protected and must be treated as read-only.
- The model manifest contains empty SHA-256 values and a placeholder remote manifest URL.
- The package currently carries multiple large models and UI runtimes that should become optional downloads or disappear.

## Model research snapshot

Research date: 2026-09-07. Retained as a dated research snapshot, not refreshed vendor/version/license verification. Vendor benchmark claims are inputs to the WhisperDesk benchmark, not release decisions. Revalidate exact artifact terms, versions and measurements before shipment; the September 21 UX update does not certify them.

| Candidate | Why it matters | Strengths | Constraints | Plan |
|---|---|---|---|---|
| NVIDIA Nemotron Speech Streaming English 0.6B | New English streaming ASR released March 2026 | Cache-aware streaming, 80 ms to 1.12 s operating points, punctuation/capitalization, endpointing and word boosting through NeMo-Speech.cpp, 700 MB Q8 GGUF available | NVIDIA Open Model License; official model card still lists Linux as preferred while the newer C++ runtime supports Windows | Benchmark as likely English default |
| NVIDIA Nemotron 3.5 ASR Streaming 0.6B | New multilingual streaming ASR released June 2026 | One 600M model, native streaming, punctuation/capitalization, official GGUF path | Multilingual breadth is outside the English-only launch scope; very new Windows runtime; OpenMDW 1.1 license review required | Research reference only; do not ship in V3 launch |
| Whisper large-v3-turbo | Current production baseline | Mature whisper.cpp integration, familiar failure modes, MIT model lineage | Not truly streaming in the current design; no native word boosting; 1.62 GB full model; multilingual breadth is not valuable to the launch scope | Retain adapter and benchmark through beta; do not bundle when Nemotron passes |
| Distil-Whisper large-v3.5 | Faster English Whisper-family option | MIT, supported by whisper.cpp and faster-whisper, about 1.5x the reported speed of turbo with competitive short-form English WER | English only; still decoder-based and not the best architectural fit for live partials | Include in benchmark; ship only if it wins a hardware tier |
| NVIDIA Parakeet TDT 0.6B v3 | Strong, efficient multilingual comparison | 25 languages, punctuation, timestamps, permissive CC BY 4.0, official native runtime support | NeMo-Speech.cpp feature matrix lacks word boosting and endpointing for this model | Benchmark as a challenger, not the presumed default |
| Moonshine v2 streaming | Low-resource streaming alternative | Native streaming, Windows/ONNX support, MIT code and current model terms, models from 34M to 245M parameters | Smaller ecosystem and less evidence on WhisperDesk-style vocabulary/proper nouns | Benchmark for CPU-only and low-power tier |

Primary sources:

- [Nemotron Speech Streaming English model card](https://huggingface.co/nvidia/nemotron-speech-streaming-en-0.6b)
- [Nemotron 3.5 ASR Streaming model card](https://huggingface.co/nvidia/nemotron-3.5-asr-streaming-0.6b)
- [NVIDIA NeMo-Speech.cpp](https://github.com/NVIDIA/NeMo-Speech.cpp)
- [Distil-Whisper large-v3.5 model card](https://huggingface.co/distil-whisper/distil-large-v3.5)
- [Parakeet TDT 0.6B v3 model card](https://huggingface.co/nvidia/parakeet-tdt-0.6b-v3)
- [Moonshine native streaming runtime](https://github.com/moonshine-ai/moonshine)

## Model decisions by capability

These are retained provisional model choices and evaluation requirements from the original plan. They are not evidence that all listed adapters or modules are implemented, benchmarked or cleared for release. Exact artifact versions, rights and performance must be recorded in the corresponding release evidence; do not infer them from the dated research summary.

### Speech recognition

Do not select a new default from public WER tables alone. Build one provider contract and compare English candidates using identical captured audio and post-processing. Multilingual coverage and translation receive no scoring weight for the V3 launch.

Provisional release tiers:

| Tier | Provisional engine | Purpose |
|---|---|---|
| Recommended English | Nemotron Speech Streaming 0.6B | Low-latency partials, endpointing, vocabulary boosting |
| Beta rollback | Whisper large-v3-turbo Q8/full | Known-good fallback while Nemotron earns production confidence; optional download only |
| Lightweight | Moonshine v2 streaming or Whisper small Q8 | CPU-only and low-memory devices; winner chosen by benchmark |

### Voice activity detection

Refresh Silero to a pinned v6.2.x ONNX model and remove the hidden dependency on OpenWakeWord. Keep the simple energy detector as a safe fallback. For Nemotron engines, compare NeMo endpointing against the shared VAD policy, but keep endpoint policy above the model provider so recording behavior is consistent.

### Local language model

Retain Qwen3.5-2B Q4 as the planned default for explicit Voice Edit and local intent tasks, subject to pinned artifact/license evidence and task-specific evaluation. The native implementation uses a provider boundary and an isolated native host rather than the legacy direct `llama-cpp-python` coupling. Controlled Voice Edit preview work does not establish selected-text Apply/Undo or release parity. Revisit larger models only after an evaluation proves an improvement in command validity, rewrite fidelity and latency.

Do not ship the proposed Bonsai 27B backend in the first native release. It competes for GPU memory with ASR, substantially increases support complexity, and does not improve ordinary dictation.

### Text to speech

Keep Kokoro 82M for the first native release. It remains small, fast, and Apache 2.0. Benchmark NVIDIA MagpieTTS 357M only for a later multilingual voice pack; do not make a larger TTS model part of the base installation.

### Wake word

Treat wake word as an optional module, disabled by default. User decision on 2026-09-08: include a reproducible rebuild/export of the shared feature components in the overhaul, retaining the existing trained `hey_gliph.onnx` if compatibility is demonstrated.

The recorded legacy inference chain is microphone audio -> `melspectrogram.onnx` -> `embedding_model.onnx` -> `hey_gliph.onnx`. The custom classifier accepts a `[1, 16, 96]` embedding tensor and emits one confidence score; it is not a raw-audio model. The legacy build copies the entire OpenWakeWord resources directory even though detection supplies the custom classifier explicitly. This inventory does not establish native wake-word support.

#### Shared-feature rebuild workstream

1. Record the existing model hashes, input/output signatures, runtime versions, thresholds, and reference results. Preserve the legacy files and behavior as the comparison baseline.
2. Verify and archive commercial-use and redistribution terms for the original source code AND pretrained embedding weights before using them as rebuild inputs. OpenWakeWord identifies Google's original speech-embedding backbone as Apache 2.0, but the exact downloaded artifact and its terms must be verified. Conversion does not change a license or remove restrictions. If suitable source weights cannot be established, record the blocker and assess a permissively licensed replacement before proceeding with dependent work.
3. Create a pinned, isolated export environment and reproducible scripts for the spectrogram component and embedding network. Use verified original weights rather than repackaging the ambiguously labelled bundled ONNX files. Preserve OpenWakeWord-compatible preprocessing, scaling, tensor shapes, and streaming behavior.
4. Compare intermediate spectrograms and embeddings, then final `hey_gliph` confidence scores, on identical consented recordings. Define numerical tolerances and acceptable detection regressions before evaluating the replacement. Keep the existing custom classifier when it passes; matching tensor dimensions alone is not proof of compatibility.
5. Document the original `hey_gliph` training procedure and rights to positive/negative audio, background noise, and any synthetic-speech sources. If compatibility fails, regenerate features and retrain the classifier using commercially cleared materials. Preserve the existing classifier as a baseline; do not assume its training materials are still available.
6. Package an explicit allowlist: approved ONNX feature exports, the approved custom classifier, required runtime files, and license/notice records. Exclude stock Alexa/Jarvis/Mycroft/Rhasspy/timer/weather classifiers and unused TFLite files. Source Silero independently through the VAD workstream.
7. Integrate and validate local wake-word inference through the native provider boundary. Verify microphone ownership, pause/resume during dictation, sleep/device recovery, and optional-module disable behavior.

Deliverables: export scripts and dependency pins, source/license records, artifact hashes, compatibility report, wake-word evaluation corpus metadata and results, and a packaging allowlist with an automated artifact check. Private recordings remain outside Git.

Acceptance gates:

- Commercial rights and required notices are documented for every shipped component, including the custom classifier's training sources.
- Rebuilding from pinned inputs produces equivalent inference behavior within recorded tolerances; byte-identical exports are not required.
- A held-out corpus measures missed activations and false activations across speakers, microphones, rooms, and extended television/background speech. Set absolute targets and permitted baseline regression before testing, and report corpus duration and sample counts.
- Final packaged tests establish detection behavior, activation latency, CPU/RAM use, microphone recovery, and no audio upload.
- The package artifact check rejects unexpected stock wake-word models and verifies approved hashes.

Planning allowance: approximately 2–4 engineering days for source verification, exports, parity checks, and packaging, with additional time for native integration and representative audio collection. Retraining or export-tool incompatibilities may extend this; the estimate is provisional until the Phase 1 spike. If the module cannot pass its gates, omit it from the release and preserve shortcut dictation.

This rebuild is the chosen engineering route, not a specific Microsoft certification requirement. Store submission requires appropriate distribution rights; re-exporting alone does not establish them.

References:

- [OpenWakeWord architecture and license statements](https://github.com/dscripka/openWakeWord)
- [Upstream conversion notebook](https://github.com/dscripka/openWakeWord/blob/main/notebooks/converting_google_speech_embedding_model.ipynb)
- [Maintainer explanation of preprocessing differences](https://github.com/dscripka/openWakeWord/issues/175)
- [Shared-model license clarification issue](https://github.com/dscripka/openWakeWord/issues/338)
- [Microsoft Store third-party content policy](https://learn.microsoft.com/en-us/windows/apps/publish/store-policies#112-content-including-names-logos-original-and-third-party)

## Benchmark program

### Corpus

Create a versioned, consented WhisperDesk evaluation corpus with at least 500 utterances:

- 150 ordinary short dictations from 0.5 to 10 seconds.
- 75 punctuation and formatting utterances.
- 75 names, product terms, medical/legal terminology, and user vocabulary.
- 50 code and technical dictations.
- 50 commands and very short fragments.
- 50 accented/noisy/far-field samples.
- 25 long-form samples from 30 seconds to 5 minutes.
- 25 silence, music, television, and adversarial no-speech samples.

Keep raw evaluation audio private and excluded from Git. Commit only consent metadata, hashes, normalized references, and reproducible public fixtures.

### Measures

- Normalized WER and character error rate.
- Proper-noun and custom-vocabulary error rate.
- Hallucination rate on silence/noise.
- Time to first stable partial transcript.
- Time from speech end to final text.
- Real-time factor for short and long clips.
- Model load time and warm/cold memory.
- CPU, RAM, GPU utilization, and peak VRAM.
- Battery impact on a laptop-class device.
- Punctuation and capitalization correction rate.
- Stability across 1,000 start/stop sessions.
- Package/download size and model initialization failure rate.

### Hardware matrix

- CPU-only Windows 11 system with 8 GB RAM.
- Modern integrated Intel or AMD graphics using CPU and Vulkan where supported.
- NVIDIA GPU with 6 GB VRAM.
- NVIDIA GPU with 8 GB VRAM.
- NVIDIA GPU with 12 GB VRAM; the original plan named an RTX 5070 workstation. Record and verify the actual machine, driver and runtime for each new result rather than inheriting that hardware assumption after the PC reset.
- At least one Windows 10 compatibility machine if Windows 10 remains supported.

### Selection gates

A candidate can replace Whisper only if it:

- Beats the current default on median end-of-speech latency by at least 30% or on domain WER by at least 10% relative.
- Does not regress ordinary dictation WER by more than 3% relative.
- Has no higher silence hallucination rate.
- Survives the 1,000-session lifecycle test.
- Has commercially acceptable model and runtime licenses documented in third-party notices.
- Works from the final MSIX install on at least two supported hardware tiers.

## Keep, refresh, replace, and defer

| Area | Decision | Rationale |
|---|---|---|
| Local-first product promise | Keep | Core differentiation and strongest trust claim |
| Press/hold or toggle dictation semantics | Keep | Proven, learnable interaction |
| Vocabulary profiles and deterministic replacements | Keep and elevate | Valuable regardless of ASR; connect to model word boosting when supported |
| Smart spacing and app-aware cleanup | Keep logic, port tests | Differentiating behavior with existing guardrails |
| Voice Edit with preview/undo | Keep, refresh UI | Useful explicit generative mode |
| SQLite repositories and user content | Keep schema initially | Reduces migration risk; add formal migrations and export |
| whisper.cpp | Keep adapter through beta | Mature rollback path; omit its large model from the base package after Nemotron passes |
| PyQt application shell | Replace | Native UI, lifecycle, accessibility, and maintainability are the goal |
| React/Mantine settings and QtWebEngine | Replace | Removes a second UI system and large embedded runtime |
| `main.py` application coordinator | Decompose | UI, engine, and lifecycle responsibilities need explicit services |
| Model manager | Rebuild | Must support providers, writable paths, integrity, resumable downloads, and hardware recommendations |
| Audio capture/VAD coordinator | Refresh | Introduce a stable streaming session contract and device recovery |
| Global hotkeys | Replace implementation | Use Win32 `RegisterHotKey`/message loop where sufficient; keep a carefully isolated hook only when necessary |
| Clipboard access | Replace implementation | One thread-safe Win32 clipboard service for explicit Copy/Apply with format preservation; ordinary insertion must not require clipboard replacement |
| On-demand clipboard palette | Core native experience | Search and retrieve readable transcripts/snippets with guarded Copy/Apply; no implicit clipboard monitoring |
| UI Automation | Keep behavior, move boundary | Centralize COM apartment ownership and expose typed context results |
| Inno installer and self-updater | Retire for Store edition | MSIX and Store own install/update lifecycle |
| Direct-download edition | Defer decision | It reintroduces signing and updater obligations |
| Flask server inside desktop footprint | Remove from desktop | Store webhook/API services belong in deployment infrastructure, not the client package |
| Wake word | Rebuild shared exports; retain custom classifier if compatible | Optional module with documented rights, reproducible artifacts, and measured detection quality |
| OCR/screen-aware composition | Optional module | Valuable but high privacy and permission surface |
| Pomodoro, weather, general assistant actions | Defer from V3 launch | Do not dilute the dictation migration or Store acceptance |
| Reminders and Obsidian integration | Migrate after core parity | Useful existing value, not launch-critical |
| Cloud provider | Separate explicit opt-in capability | Never an automatic fallback; not part of current local-dictation acceptance |

## Target architecture

```text
Windows / Microsoft Store
        |
        v
WhisperDesk.App (WinUI 3, C#)
  - onboarding and permissions
  - transient recording/processing/delivery indicator
  - on-demand palette, history, vocabulary, snippets
  - occasional settings and focused recovery
  - model/download manager UI
  - tray, notifications, activation, diagnostics
        |
        | typed in-process interfaces or private named pipes
        v
WhisperDesk.Core (.NET)
  - session state machine
  - insertion policy and smart spacing
  - settings, repositories, migrations
  - privacy policy and capability gates
  - provider selection and recovery
        |
        +----------------------+----------------------+
        |                      |                      |
        v                      v                      v
WhisperDesk.Speech      WhisperDesk.Windows     Optional Intelligence
(native C++ host)       (C#/Win32)              (isolated local host)
  - NeMo-Speech.cpp       - audio devices         - llama.cpp
  - whisper.cpp           - hotkeys               - Qwen3.5-2B
  - VAD/endpointing       - clipboard             - Kokoro TTS
  - streaming results     - UI Automation         - wake word later
        |
        v
%LOCALAPPDATA%\WhisperDesk\Models
%LOCALAPPDATA%\WhisperDesk\Data
```

### Engine protocol requirements

- Versioned request and event schema.
- Explicit session IDs and cancellation.
- Partial, revised, and final transcript events.
- Health, device inventory, model inventory, load progress, and structured errors.
- No TCP listener by default; use named pipes with current-user access controls.
- A provider crash must not terminate the UI.
- The UI can restart the engine and recover the unfinished session state safely.

## Delivery phases

These phases organize remaining release scope, not a statement that implementation has yet to begin. Native foundation and several later slices already exist; consult the dated current-status section and BUILDOUT_PLAN.md for evidence. UX-01 through UX-13 govern every phase, and the priority order above takes precedence over secondary feature expansion.

### Phase 0 — Freeze the contract and establish baselines

Deliverables:

- Record current feature inventory and launch-critical user journeys.
- Build the 500-utterance ASR evaluation corpus and benchmark harness.
- Capture current Whisper small, large-v3-turbo, and large-v3 results.
- Pin a known-good current legacy release and preserve its installer artifacts.
- Define privacy classifications for audio, transcript, clipboard, screen context, and diagnostics.
- Decide supported OS baseline and x64/ARM64 policy.
- Capture wake-word artifact/runtime baselines and locate the custom classifier's training recipe, data provenance, and evaluation recordings.

Exit gate:

- Reproducible baseline report exists.
- Ten launch-critical journeys have deterministic acceptance scripts.
- Keep the engine protocol and data migration specification versioned and verify compatibility as the existing native implementation evolves.

### Phase 1 — Model and runtime spike

Deliverables:

- Build NeMo-Speech.cpp for Windows CPU, CUDA, and Vulkan where viable.
- Add experimental adapters for English Nemotron, Moonshine, Distil-Whisper, and current Whisper. Keep Parakeet and multilingual Nemotron as research references outside the launch benchmark.
- Run the complete accuracy, latency, resource, and lifecycle benchmark.
- Complete license matrix and third-party notice requirements.
- Execute the shared-feature wake-word export spike: verify original code/weight rights, produce pinned exports, compare existing `hey_gliph` behavior, and determine whether retraining is needed. Record findings independently of ASR provider selection.
- Choose the default English and lightweight providers and the temporary beta rollback policy.

Exit gate:

- At least one new engine meets the selection gates.
- If none does, Whisper remains the default and the native overhaul continues without a model change.
- Wake-word spike records source rights, reproducibility, compatibility results, remaining corpus gaps, and an integration or retraining path. An unresolved wake-word gate blocks that optional module only.

### Phase 2 — Native foundation and Store packaging

Deliverables:

- Maintain the WinUI 3 solution in the existing separate `native-v3` tree.
- Establish MSIX identity, capabilities, microphone permission, startup behavior, and Store-ready assets.
- Implement logging, crash capture, safe mode, settings, navigation, accessibility, theming, and localization foundations.
- Implement writable model/data paths and resumable verified downloads.
- Disable legacy self-update behavior in Store builds.
- Produce the first installable MSIX and run Windows App Certification Kit.

Exit gate:

- Clean install, update, uninstall, and reinstall pass in a clean VM.
- No runtime writes target the package installation directory.

### Phase 3 — Core native dictation vertical slice

Deliverables:

- Microphone selection and resilient capture.
- Press-to-assign global dictation shortcut with effective saved state, conflict handling, toggle/hold modes and the opt-in Right Ctrl gesture specified below.
- Transient nonactivating indicator with capture/processing/delivery state and Stop/Cancel; no routine transcript review or editor.
- Automatic single delivery to the original external field using validated target identity and supported insertion capabilities. Preserve the clipboard and never steal focus or retry an uncertain mutation.
- Guided setup using verified available components; explicit missing-model downloads and explicit recovery choices rather than hidden provider changes.
- Core on-demand palette with readable saved text, search, keyboard use and guarded Copy/Apply.
- Failed-capture repair without broad configuration lockout, and no blank successful transcript publication.
- Local-only diagnostics showing exactly which provider and device were used.

Exit gate:

- The native app completes 1,000 start/stop sessions without a crash or lost hotkey.
- Median hotkey-to-visible-recording feedback is below 100 ms.
- End-of-speech-to-final-text meets the selected model target.
- Actual browser input, multiline field and desktop editor acceptance demonstrates text delivered once, clipboard preservation and no focus stealing. Record supported destinations and versions; owned test surfaces do not establish third-party compatibility.
- UX-01 through UX-09 pass the ordinary loop and recovery checks before a broad user-test invitation.

#### Right Ctrl hold requirement — approved 2026-09-09, UX wording revised 2026-09-21

Provide an explicitly enabled hold-to-speak option: **hold the Right Ctrl key by itself to dictate; release it to finish**. This means the physical right-hand Ctrl modifier, not Ctrl + Right Arrow. Distinguish it from Left Ctrl. Present it as an understandable recording method, not an unexplained advanced feature. Preserve the existing configurable standard shortcuts and toggle/hold modes; do not silently change anyone's saved shortcut or enable broader keyboard handling on upgrade.

Use the normal Windows hotkey mechanism where sufficient, with an isolated lower-level keyboard input adapter for this gesture. Native UI does not grant extra Windows permissions. The adapter must reuse the existing recorder state owner and cancellation/recovery behavior rather than introducing a second recording controller.

Behavior and privacy requirements:

- A fresh press starts at most one recording; key repeat does not restart or toggle it. Release stops the matching recording, or cancels pending startup so recording cannot begin after release.
- UI/HUD cancellation, source failure, lost input access and shutdown must safely end or invalidate the gesture. A later release must never stop a newer, unrelated recording.
- Clearly disclose that the selected modifier is reserved for dictation while this option is enabled, including its interaction with ordinary Ctrl combinations. Do not swallow unrelated keys or leave a modifier logically pressed; keep a standard-shortcut fallback available.
- Perform only the keyboard processing needed for the configured gesture. Do not record typed text, retain general key histories or send keyboard events to cloud services. Keep low-level callbacks bounded and move recording work off the callback path.
- Report unavailable input handling and degrade visibly to the standard shortcut/manual controls. Do not request elevation or attempt to bypass protected Windows surfaces merely to make the gesture work.

Acceptance requires deterministic adapter/state tests plus real desktop checks: Right Ctrl versus Left Ctrl, press/release during startup, key repeat, ordinary Ctrl combinations, UI/indicator cancellation, background-app use, input-access loss, close while held, and no stuck modifiers. Include this mode in the 1,000-cycle stability and measured feedback-latency gates. The user has exercised Right Ctrl capture in the baseline, but that observation does not close shortcut persistence, external delivery or stress acceptance.

### Phase 4 — Core product parity

Deliverables:

- History, search, delete, copy, and data retention controls.
- Vocabulary profiles, snippets, smart spacing, and app-aware cleanup.
- Voice Edit with preview, apply, cancel, and undo.
- Concise native settings, understandable privacy/retention controls, model management and opt-in diagnostics export.
- Native data export and tested restore with explicit conflict handling; export alone is not backup parity.
- License activation and offline license verification.
- Migration of existing SQLite data, preferences, vocabulary, and license state.

Exit gate:

- All launch-critical legacy journeys pass in the native app.
- Migration is reversible and never deletes the legacy app or its data automatically.

### Phase 5 — Optional modules

Evaluate and migrate independently:

- Wake word and always-listening mode: integrate the Phase 1 feature exports, retain or conditionally retrain `hey_gliph`, and complete the wake-word acceptance gates above.
- Kokoro TTS and spoken feedback.
- Reminders and actionable notifications.
- Obsidian integration.
- Scratch pad. The on-demand transcript/snippet palette is core scope in Phase 3, not an optional module.
- Screen-aware composition and OCR.
- Local assistant actions.

Each module requires its own privacy disclosure, resource budget, failure fallback, and commercial-license record. Low-value general assistant features may remain legacy-only.

### Phase 6 — Store hardening and beta

Deliverables:

- Windows App Certification Kit clean run.
- Accessibility Insights pass and keyboard-only acceptance.
- High-DPI, multi-monitor, sleep/wake, audio-device-change, and low-disk testing.
- Store privacy policy and capability declarations aligned with actual behavior.
- Signed model manifest production endpoint with rollback and revocation.
- Beta migration for current customers without forced uninstall.
- Support bundle that excludes audio, transcript content, clipboard content, and secrets by default.
- If wake word is included, verify its final MSIX model allowlist, hashes, notices, and detection/resource results; otherwise exclude the module's assets and controls.

Exit gate:

- No P0/P1 defects.
- Crash-free session target is met during beta.
- Model download success and recovery targets are met.
- Store certification succeeds before legacy deprecation is discussed.

### Phase 7 — General availability and legacy transition

- Publish WhisperDesk 3 through the Microsoft Store.
- Keep the legacy build available for a defined support window.
- Offer an explicit import wizard and side-by-side detection.
- Do not automatically remove the Inno installation.
- Announce legacy end-of-support only after native retention, crash, and support-volume metrics are healthy.

## Native experience refresh

Apply UX-01 through UX-13 with native Windows materials and behavior:

- Follow Windows appearance by default, with saved light/dark choices, neutral surfaces, restrained accents and meaningful status colors. Forced brown/gold and dark-first styling are superseded.
- The resident tray is the daily entry point; use a conventional compact menu. Settings remains occasional configuration.
- The indicator is momentary and nonactivating, with real capture feedback and distinct processing/delivery status. A waveform is not evidence of local processing, and live transcript text is not required in the indicator.
- The palette is on-demand, text-first and keyboard usable. Successful dictation does not open it automatically.
- Privacy leads with processing location, retained data, duration and deletion/export. Put provider/device evidence and diagnostic caveats behind Details; do not overstate untested microphone state.
- Onboarding should reach first successful dictation in under three minutes after the selected model is available.
- Group searchable settings by everyday preferences, text tools and support/data. Show downloaded/selected model and effective microphone/key state without requiring Advanced. Use brief labels and inline validation instead of repeated engineering explanations.
- Snippets, History and palette empty states explain the next useful action. Invalid or empty content must not expose misleading enabled actions.

## Data and migration policy

- Never mutate the legacy database in place from the new app.
- On first import, create a backup and migrate into a versioned native database.
- Preserve transcript timestamps, vocabulary, snippets, application profiles, hotkeys, content locations, and license state where compatible.
- Do not import cached microphone audio unless the user explicitly requests it.
- Store model files separately from user data so uninstall and model cleanup are predictable.
- Provide export for transcripts, vocabulary, snippets, settings, and diagnostics.
- Provide explicit native restore with a validated round trip before describing export as backup. Preserve unrelated data and require clear conflict choices.
- Never discard usable retained recordings or delete blank-looking existing entries merely to clear the UI; diagnose presentation/content separately and preserve recovery ownership. Verified empty capture artifacts may be cleaned automatically after teardown. Durable background preservation of failed audio must release the current recording gate without requiring user review.

## Security and privacy workstream

- Resolve the unauthenticated `/api/get-license` issue before broad Store exposure.
- Reject LemonSqueezy signatures when the signing secret is unset.
- Implement subscription cancellation revocation policy.
- Remove private signing material and test keys from build inputs and release artifacts.
- Threat-model named-pipe impersonation, model-manifest tampering, update downgrade, clipboard leakage, prompt injection from screen context, and log disclosure.
- Sign the remote model manifest and verify every model checksum before activation.
- Make network activity visible and attributable by feature.
- Ensure Store builds do not launch external installers or silently enable cloud endpoints.

## Test strategy

```text
Model fixtures --> provider contract tests --> ASR benchmark
Microphone simulator --> session state machine --> HUD/insertion tests
Fake Windows surfaces --> clipboard/UIA/hotkey contract tests
Legacy database copies --> migration tests --> native repository tests
Packaged MSIX VM --> install/update/uninstall --> end-to-end journeys
Real hardware matrix --> stress/power/device-loss --> beta release gate
```

Required automated suites:

- Provider conformance for every ASR engine.
- Wake-word feature/score compatibility fixtures, streaming lifecycle tests, held-out detection evaluation, and packaged-model allowlist/hash checks when the module ships.
- Golden transcript regression corpus.
- State-machine property tests for start, stop, cancel, timeout, and crash.
- Clipboard format preservation and original-target/focus validation without focus stealing or uncertain insertion retries.
- Database migration fixtures for every released schema.
- Engine protocol compatibility and malformed-message tests.
- Model-download interruption, checksum failure, disk-full, and rollback tests.
- Packaged UI automation at 100%, 125%, 150%, and 200% scaling, with Windows/light/dark/high-contrast presentation.
- Accessibility tree, labels, focus order, and keyboard operation.
- Empty/whitespace final output, unusable palette actions, failed-recording setup repair, saved shortcut persistence/conflicts and late completion from an old attempt.

Supplement automated suites with the real UX journey acceptance above. Every new build/test launcher must bound runtime, memory and captured output, own its child process tree, and confirm cleanup before a replacement starts. Use the canonical bounded build-gate runner; binary fixtures use bounded direct file reads/writes or streams, never PowerShell byte pipelines.

## Failure modes and rescue behavior

| Failure | User-visible rescue |
|---|---|
| Preferred model cannot load | Explain why, show required memory/device, and offer the verified fallback |
| GPU disappears or driver resets | Preserve audio, restart engine on CPU if possible, and clearly report slower fallback |
| Model download is interrupted | Resume from verified partial state; never activate an incomplete file |
| Engine process crashes | Keep UI alive, restart once, retain diagnostics, and offer safe mode |
| Hotkey registration conflicts | Show the unavailable binding and direct repair; preserve the previous effective binding when reassignment fails |
| Clipboard is locked during explicit Copy | Use bounded clipboard-write retry; preserve the transcript and report Copy failure. This never retries external insertion |
| Target unavailable or delivery refused | Preserve text in History/palette and offer Copy; show a brief actionable outcome without opening a routine review screen |
| Insertion partial or unconfirmed | Explain that text may already be present; preserve it and never automatically reinsert |
| Microphone/capture fails with retained audio | Preserve recoverable audio durably in the background after teardown; show a brief retry hint and allow the next attempt without Review or Discard. Keep genuine storage/ownership failure distinct. |
| Recognition returns empty/whitespace text | Explain no speech recognized, publish no blank successful transcript, and prevent Copy/Apply of unusable text |
| History save fails after transcription | Distinguish saved state from delivery outcome; retain recoverable text and provide a specific save action without re-inserting |
| Existing database migration fails | Leave legacy data untouched, restore native backup, and provide an exportable report |
| Store update changes provider behavior | Model/runtime rollback channel can restore the last verified combination |
| Privacy-sensitive context is unavailable | Degrade to ordinary dictation without capturing additional context |

## Explicitly not in the first native release

- A full rewrite of whisper.cpp or NeMo-Speech.cpp.
- Cloud transcription as an automatic fallback.
- A 27B local assistant model.
- General-purpose web search, weather, or broad agent behavior.
- Mandatory always-listening mode.
- Automatic removal of the legacy installation.
- Direct-download MSIX distribution before signing and updater obligations are deliberately funded.
- ARM64 release unless model/runtime and Windows integration tests pass on real hardware.

## Decision checkpoints

1. After Phase 1: choose the production English ASR provider, lightweight fallback, and whether Whisper remains an optional beta rollback download.
   Record the wake-word export result separately: existing classifier compatible, retraining required, or optional module blocked pending suitable source rights.
2. After Phase 3: decide whether the Python compatibility host remains necessary for beta.
3. After Phase 4: choose which optional legacy features justify native migration.
4. After Store certification: decide legacy support duration and whether direct distribution remains a business requirement.

## Definition of overhaul complete

The overhaul is complete when:

- WhisperDesk installs and updates through the Store without purchased publisher signing for the Store MSIX.
- First successful dictation is achievable in under three minutes after model availability.
- UX-01 through UX-13 pass on the release candidate: quiet tray operation, automatic external-field delivery without review, readable palette, repairable failure, clear settings/privacy and tested native restore.
- Recording feedback appears in under 100 ms.
- The chosen model suite beats or matches the legacy product on the predefined corpus and supported hardware tiers.
- User audio and text stay local by default, with verifiable network behavior.
- Legacy data migrates safely and reversibly.
- Core dictation, history, vocabulary, snippets, smart spacing, and Voice Edit meet parity acceptance.
- Ordinary dictation requires no settings window, mandatory clipboard step, transcript approval or generative rewrite. Voice Edit review remains specific to that explicit editing mode.
- The final package contains no embedded browser, no external installer updater, no writable install-directory assumptions, and no unverified models.
- Store certification, accessibility, stress, and clean-machine tests pass.
- The legacy app remains recoverable until the support-window decision is explicitly made.
