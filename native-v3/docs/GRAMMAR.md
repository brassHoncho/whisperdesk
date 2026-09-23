# Native local grammar

WhisperDesk's native grammar pipeline is a bounded, local, non-generative correction stage. It is designed to run after the insertion helper has returned a validated finite policy selection and before finite smart spacing. The original vocabulary-interpreted final remains the history, Copy, recovery, duplicate-admission and result text; only the one derived insertion batch may contain grammar corrections.

## Settings and policy

The owned settings keys are `grammar.enabled`, `grammar.level` and `grammar.custom_words`. Missing values mean enabled, medium and an empty custom-word list. Medium applies all valid Harper rule codes except exact `SpellCheck`; high also admits spelling replacement. Invalid saved booleans or custom-word JSON disable grammar without rewriting the saved value. Unknown levels visibly fall back to medium.

Grammar is eligible only for validated Generic, Email, Chat and Document selections with no exact-text reason and an English language (`en` prefix, with a missing language defaulting to `en`). Terminal, IDE, AI-assistant, disabled cleanup, explicit automatic/empty/non-English language and Python-whitespace-only text bypass locally. Free-form per-app instructions are inert and never enter the grammar process.

Custom words are followed by corrected vocabulary forms from the copied all-profile projection. Tokenization and ordering preserve the legacy ASCII `[A-Za-z][A-Za-z'\-]*` behavior, case-insensitive first-spelling deduplication, UTF-8 without BOM, LF separators and one final LF for nonempty output. Dictionary and configuration revisions are immutable private metadata, distinct from the fresh operation snapshot identity.

## Runtime boundary

`HarperRuntimeOwner` accepts an explicit verified absolute executable descriptor, creates revision-private dictionary/configuration paths, and starts it ahead of insertion. `PolishAsync` never starts a process. One process has one immutable configuration and at most one active document/request; at most two revision slots may exist.

The LSP transport uses strict UTF-8 `Content-Length` framing and bounded JSON, frames, bytes, diagnostics, actions and edits. It advertises UTF-16 positions, uses an in-memory synthetic document URI, applies only self-contained owned-document text edits and never executes commands or applies filesystem edits. The pinned v2.6.0 configuration response contains owner-private `userDictPath`, `workspaceDictPath`, `fileDictPath` and `ignoredLintsPath`. It omits `statsPath` and never sends `shutdown`; retirement cancels and joins startup, terminates only the retained owned process tree, and uses one monotonic one-second allowance to settle exit and both redirected readers. Only after settlement does it delete the validated direct `epoch-<GUID>` child, rejecting reparse points throughout that tree; an unsettled exit or handle retains ownership and private files for an observed-exit retry.

Shutdown is admitted once and concurrent or repeated disposal callers join that same bounded work. `GetCleanupReport` returns a fresh immutable, privacy-safe snapshot from the owner's locked epoch state: `NotRequested`, `InProgress`, `Complete`, or `Incomplete`, plus only the bounded retained-epoch count. An owner with no epochs is not complete before shutdown admission. `Complete` means terminal admission and zero owned epochs after process, redirected-I/O, client and owned-directory settlement; a bounded incomplete result retains ownership for the existing later retry. A prior report does not mutate when a fresh report later observes complete cleanup.

The App awaits runtime disposal, consumes that public report, and keeps an incomplete result visible through one terminal acknowledgement before its window can close. When local audio preservation also needs acknowledgement, the existing preservation message is retained and the grammar warning is appended to the same dialog. Complete gate-off or zero-epoch shutdown stays quiet. The acknowledgement is terminal and cannot restart recording, provider, grammar or insertion work.

The coordinator keeps the existing total three-second preflight. Grammar receives `min(now + 750 ms, preflight deadline - 1100 ms)`, and completion at the deadline is late. A finite busy, unavailable or grammar-only timeout result falls back to the original while insertion authority remains valid. Cancellation, close, ticket expiry, stale identities and total-preflight expiry cannot reach Prepare or Dispatch.

## Activation status

Initial real-artifact native compatibility is now verified, including correction,
spelling levels, supplementary Unicode, custom words, exclusions and cleanup.
See [Harper runtime acceptance](HARPER_RUNTIME_ACCEPTANCE.md) for the reproduced
protocol failures, fixes, exact evidence and remaining gates. The production
activation switch remains disabled.

A separately compiled, unpackaged [grammar-capable controlled insertion candidate](GRAMMAR_INSERTION_PREVIEW.md)
now composes that runtime through the App factory. It requires explicit saved On
and current verified readiness for new capture; it retains original-text fallback
for an already admitted recording. This does not enable production destinations.

The managed policy, transport, synthetic owned-process runtime and coordinator connection have deterministic tests. This is not production activation. Broader real-artifact evaluation must still establish rule quality/parity, filesystem isolation, timing under load and cancellation behavior beyond the initial fixed cases. Packaging still requires notice/transitive-license closure and immutable installed-artifact verification; real Windows desktop acceptance, signing and release review also remain gates. Application settings/lifetime composition is implemented in the App, but it does not make the Harper artifact or target insertion available. Missing or unverified runtime status is an explicit unavailable result, never permission to find or launch an ambient executable.
