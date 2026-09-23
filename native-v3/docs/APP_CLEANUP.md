# Application-aware cleanup policy

`WhisperDesk.Core.AppCleanupPolicy` is a pure, deterministic policy for a
future native insertion path. It does not inspect the foreground window, call
an LLM, execute an instruction, alter ordinary ASR, or perform vocabulary
substitution.

## Public API

- `CleanupSettings` is immutable. Its disabled process names and per-app
  instruction values are trimmed, process-key matching is ordinal and
  case-insensitive, blank entries are ignored, and caller collections are
  copied at construction.
- `AppCleanupPolicy.ClassifyApplication(processName, windowTitle)` returns the
  strongly typed `CleanupCategory`.
- `AppCleanupPolicy.ResolveProfile(processName, windowTitle, settings)` returns
  an immutable `CleanupProfile`. It retains normalized process name and the
  selected user/built-in instructions as data for future settings/edit use.
- `AppCleanupPolicy.PrepareForInsertion(text, profile, cursorContext)` is the
  production preparation entry point. It calls the existing
  `SmartSpacing.Adjust` only when the resolved profile permits automatic
  spacing; exact, disabled, or otherwise disallowed profiles pass the supplied
  final text through unchanged. Missing cursor context also remains unchanged
  through `SmartSpacing`.
- `CleanupProfile.ToDiagnostics()` (also exposed as `ToMetadata()` for callers
  using that name) returns the safe diagnostics DTO. It contains only category,
  mode, enabled, and smart-spacing-enabled. Serialize that DTO rather than the
  profile; arbitrary object serialization is not claimed safe.

The seven built-in instruction strings are ported as data exactly from the
legacy policy. `AllowAnswerGeneration` is always false. In particular, the
AI-assistant instruction is a prompt-writing policy and never answers a prompt.

## Classification and spacing decisions

Known terminal process identity wins before every title marker; known IDE
identity wins next. The remaining checks follow the legacy AI, email, chat,
document, generic order. Therefore `pwsh.exe` titled ChatGPT is terminal and
`Code.exe` titled Gmail is IDE. Unknown or empty process/title values are
generic.

Cursor and Windsurf remain `ai_assistant` / `prompt_writing`, but automatic
SmartSpacing is disabled for ordinary dictation because these are mixed
code/chat editors. A title alone cannot enable spacing in those applications.

## Scope boundary

The native preview now loads and saves the global cleanup and smart-spacing
preferences through `GrammarInsertionAppFlow`. The Settings editor supports
adding, editing and removing up to 64 executable rules through `CleanupRulesDraft`.
Exclusions and optional inactive instructions are saved as one validated bundle;
instruction whitespace and the distinction between absent and empty are preserved.
Duplicate normalized executable names, paths and invalid instructions cannot be saved.
Unsaved changes can be discarded. Invalid saved values require an explicit default
reset and Save before replacement. The UI reserves the recorder while publishing
saved preferences.

Compatible legacy cleanup preferences are available in the explicit **Your data**
import preview. Cleanup enabled, smart spacing, executable exclusions and stored
inactive instructions are individually selectable; missing legacy keys do not
create defaults. Collection previews show counts without instruction text.
The entire resulting bundle must validate, and changes to any of the four native
keys after preview reject the commit. Unsaved cleanup drafts block those choices.
After commit, recording stays reserved until cleanup publication succeeds; reload
retries do not import again. Legacy privacy mode suppresses importing true cleanup
and spacing flags. Choosing to enable them remains an explicit native setting.

The production insertion runtime is still inactive in the preview. These settings
do not activate it or establish target-application acceptance. Explicit vocabulary
substitution remains an earlier, separate stage; legacy Python code is unchanged.
