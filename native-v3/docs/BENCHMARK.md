# WhisperDesk ASR benchmark harness

This standard-library-only offline harness validates consented corpus metadata, preserves the original single-run scorer, and compares two supplied versioned runs without executing a model or changing a default. Audio and transcript material remain local.

## Commands

From the repository root:

```text
C:\Python314\python.exe native-v3/tools/benchmark.py validate path/to/corpus.jsonl
C:\Python314\python.exe native-v3/tools/benchmark.py score path/to/corpus.jsonl path/to/legacy-predictions.jsonl --output legacy-report.json
C:\Python314\python.exe native-v3/tools/benchmark.py compare path/to/corpus.jsonl path/to/baseline.json path/to/candidate.json --output comparison-report.json
```

`compare` rejects an output path that resolves to any input and refuses to overwrite an existing output. It does not run a provider, model, native runtime, or audio capture. It does not select a model or update an application default.

## Corpus

The corpus directory is the directory containing the JSONL file. Each nonblank record has exactly `id`, `audio_path`, `reference`, `category`, `consent`, and `sha256`. IDs are unique nonempty strings. Audio paths are relative, remain inside the corpus directory, and identify readable 16-kHz mono PCM16 WAVs whose actual SHA-256 digests match. References are strings, consent is exactly `true`, and category is one of `short`, `punctuation`, `vocabulary`, `technical`, `command`, `noisy`, `long`, or `silence`.

Comparison diagnostics report the actual record and category counts against these frozen minimums: 150 short, 75 punctuation, 75 vocabulary, 50 technical, 50 command, 50 noisy, 25 long, and 25 silence, for 500 total. They also report duplicate audio-digest group/record counts and WAV-duration violations. Short clips must be 0.5 through 10 seconds; long clips must be 30 through 300 seconds, inclusive.

Passing these mechanical diagnostics does not establish consent, representativeness, held-out integrity, or independent utterances. Duplicate samples never prove independent utterances. Corpus adequacy is always `not_independently_verified`, including when all minimum counts happen to be met.

## Versioned paired-run schema (v1)

Baseline and candidate are each one JSON object, not legacy prediction JSONL:

```json
{
  "schema_version": 1,
  "metadata": {
    "corpus_version": "nonempty-version",
    "corpus_sha256": "64-hex digest of the actual corpus JSONL bytes",
    "evaluation_split": "nonempty-split",
    "postprocessing_sha256": "64-hex digest",
    "machine_id": "nonempty opaque identifier",
    "hardware_tier": "nonempty tier",
    "pacing": "nonempty pacing definition",
    "model_sha256": "64-hex digest",
    "runtime_sha256": "64-hex digest",
    "quantization": "nonempty quantization",
    "requested_backend": "nonempty requested backend",
    "actual_backend": "observed backend or null",
    "timing": {
      "definition": "annotated-speech-end-to-final-v1",
      "clock": "nonempty clock description",
      "resolution_ms": 0.001
    }
  },
  "predictions": [
    {"id": "corpus-id", "status": "success", "text": "transcript", "speech_end_to_final_ms": 123.4},
    {"id": "another-id", "status": "failure", "text": null, "speech_end_to_final_ms": null}
  ]
}
```

`timing` may be null. `actual_backend` may be null. Prediction timing is optional or null; when present it is a finite nonnegative JSON number. A success requires string `text`; a failure requires absent or null `text`. Each run has at most one row per corpus ID. Missing rows are allowed as unavailable evidence rather than converted into empty successes. Unknown fields, duplicate JSON keys, unknown or duplicate IDs, malformed row types, booleans in numeric fields, excessive JSON nesting, and NaN/Infinity are rejected with bounded reason codes.

Every v1 timing number, including `resolution_ms`, is limited to at most 128 digits in its stored decimal coefficient and a stored base-10 exponent from -1000 through 1000 inclusive. Resolution must additionally be strictly positive; prediction timing remains nonnegative. Inputs outside this domain are rejected without rounding using `timing_numeric_domain_invalid`. These bounds apply before decimal expansion or rational conversion and retain far more precision/range than useful millisecond measurements.

Corpus version/hash, evaluation split, postprocessing digest, machine ID, hardware tier, and pacing must match between runs, and both claimed corpus digests must match the actual JSONL byte digest. A mismatch makes paired numerical criteria unavailable. Model digest, runtime digest, quantization, and requested/actual backend are comparison variables rather than required-equal fields. The report discloses backend difference as a Boolean and never substitutes the requested backend for missing observed-backend evidence.

These fields are supplied claims, not artifact, backend, machine, or hardware attestation. Aggregate output does not echo metadata values, opaque IDs, paths, transcripts, backend names, or exception text. It emits fixed field names, counts, Booleans, and finite reason codes. Timing resolution is emitted as a canonical decimal string; clock presence and timing compatibility are disclosed without reproducing the arbitrary clock label.

## Comparison metrics and criteria

Word normalization case-folds Unicode-aware words, preserves internal ASCII/curly apostrophes as the same contraction marker, drops punctuation outside words, and joins tokens with one ASCII space. Edit counts use integers. Admitted timing decimals are converted exactly to rational values for interpolation, canonical serialization, and the 30-percent gate, so results do not depend on the process Decimal context.

- `ordinary_short_nonregression` uses every `short` row. With common reference words it passes exactly when `100 * candidate_errors <= 103 * baseline_errors`. A zero-error baseline passes only a zero-error candidate. An empty reference-word population is unavailable.
- `domain_improvement` pools `vocabulary` plus `technical` by reference-word/error counts, while reporting both categories separately. It requires positive baseline errors and passes exactly when `100 * candidate_errors <= 90 * baseline_errors`. It is not a mean of category WERs.
- `latency_improvement` uses every speech row (every nonempty normalized reference), never silence or a clipped subset. Both runs need complete successful rows, non-null per-row `speech_end_to_final_ms`, known actual backends, and identical non-null timing metadata. A positive baseline median is required; it passes exactly when `10 * candidate_median <= 7 * baseline_median`.
- `improvement_or` passes if either the domain or latency branch passes, fails only when both available branches fail, and is otherwise unavailable with branch reasons retained.
- `no_speech_nonregression` uses every `silence` row, requires every normalized reference to be empty, complete successful predictions, and positive actual WAV exposure. Identical exposure follows from the identical validated corpus. It passes when candidate hallucination count is no greater than baseline count.

Failed or missing rows make the affected criterion unavailable; no criterion is computed on a favorable common subset. Each criterion includes availability/denominator counts and finite reasons. Timing median and p95 use exact linear interpolation at `(n - 1) * q` and are serialized as canonical decimal strings or null, avoiding binary-float or ambient-context artifacts at exact thresholds. If any required speech timing is missing, both run summaries are null rather than percentiles from a clipped subset.

Each run also contains descriptive reference-word-weighted WER, normalized CER, per-category WER/CER (including separate vocabulary and technical results), and legacy-compatible empty-reference hallucination counts with successful/failure/missing counts. Normalized CER is Unicode-code-point Levenshtein distance over the normalized word sequence. Empty denominators are null, never zero. Partial descriptive populations expose their availability and are not gate-eligible.

## Evidence boundary

Every comparison report remains `release_gate_status: not_evaluated` with `measurement_provenance: supplied_not_independently_verified`. Proper-noun/custom-term and punctuation/capitalization measures remain unavailable pending frozen annotations and alignment rules. Stable-partial latency, resource and battery observations, model/runtime rights, two-tier real-hardware testing, final-MSIX installation, corpus adequacy, and the 1000-session lifecycle remain unmeasured external gates.

The original `score` contract is unchanged: legacy predictions require string `text`, finite nonnegative `elapsed_ms`, and optional finite nonnegative `first_partial_ms`. Its elapsed percentiles remain generic elapsed measurements and are never treated as speech-end-to-final or stable-partial evidence. Its existing normalization, outputs, and `release_gate_status: not_evaluated` remain intact.

## Annotated orthography metrics (offline v1)

The separate `benchmark_annotations.py` entry point reads a frozen six-field
corpus JSONL, two supplied v1 paired runs, and an explicit private annotation
sidecar. It never opens audio paths, constructs a provider, runs a model, or
activates grammar editing.

```text
C:\Python314\python.exe native-v3/tools/benchmark_annotations.py quality CORPUS BASELINE CANDIDATE --annotations ANNOTATIONS --output REPORT
C:\Python314\python.exe native-v3/tools/benchmark_annotations.py corrections CORPUS BEFORE AFTER --annotations ANNOTATIONS --edits EDIT_EVIDENCE --output REPORT
```

Annotations are bound to raw corpus/reference UTF-8 SHA-256 values and the
runtime Unicode database version. The quality measure uses all minimum-cost
alignment paths: annotated proper-noun/custom-vocabulary occurrences use full
atoms, while punctuation boundaries and capitalization use lexical alignment.
Unresolved all-optimal mappings produce conservative bounds rather than a
selected traceback score. Excluded, missing, failed, unreviewed, and resource-
limited evidence is reported explicitly.

`corrections` additionally requires replayable raw-scalar edit evidence bound
to the before/after runs, annotation, corpus, editor policy, and grammar-edit
stage. It reports fixed, remaining, introduced, and preserved punctuation/case
sites only when that linkage is valid. These reports always retain
`release_gate_status: not_evaluated`, supplied provenance, and
`audio_verification: not_performed`; they do not select a model or establish
release readiness.

The annotation root has exactly `schema_version: 1`,
`algorithm: "annotated-orthography-v1"`, `unicode_version` (the Python Unicode
database version), `corpus_sha256`, `annotation_version`, `evaluation_split`,
and `items`. Each item has exactly `id`, `reference_sha256`, `terms_reviewed`,
`terms`, `punctuation_scope`, `punctuation_reviewed`, `case_scope`, and
`case_reviewed`. Review values are strict Booleans; scopes are `all` or
`excluded`. A term has exactly `occurrence_id`, `term_id`, `classes`,
`start_atom`, and `end_atom`; classes are a nonempty unique subset of
`proper_noun` and `custom_vocabulary`. Spans are nonoverlapping half-open atom
indices and contain a lexical atom. Reused term IDs bind the same normalized
atom sequence. An occurrence in both classes counts once in the pooled view.

Atoms use NFC followed by maximal Unicode letter/mark/number/underscore runs,
with ASCII or curly apostrophes allowed internally. Other non-whitespace
scalars are individual atoms. Lexical equality uses per-scalar casefolding and
maps internal curly apostrophes to ASCII. Case signatures preserve each folded
scalar's originating title/upper/lower/uncased class. Punctuation counts every
reference lexical boundary, including the two ends and expected-empty gaps,
using only Unicode punctuation characters. Symbols still matter for terms.
Whitespace uses Python `str.isspace()`; compatibility normalization is absent.

Quality exposes baseline/candidate populations and deltas globally and for
every allowed corpus category. `expected` is the complete selected site
denominator, or null if annotation gaps prevent knowing it. `declared_sites`
retains the supplied partial denominator; `expected_items`, missing/failed,
missing-annotation, unreviewed, excluded, and limit item counts make coverage
explicit. Ambiguous mappings are counted separately from unresolved scores:
multiple mappings can agree on one score. Missing rows, failures, and an empty
successful transcript retain distinct meanings. Exclusions never establish
full-corpus coverage. A Unicode-version mismatch still validates document
structure and original reference hashes, but leaves numerical metrics unavailable.

Integers and rational bound endpoints are authoritative. Rates and exact
candidate-minus-baseline deltas use integer half-even rounding to 12 decimal
places; lower/upper bounds round outward, including fully resolved rates.
Unknown denominators have null bounds; known empty populations have null rates.
Descriptive run quality can remain available when supplied ASR provenance
prevents a paired delta. No annotation or prediction strings enter the report.

Edit evidence has exactly `schema_version: 1`, `algorithm: "edit-evidence-v1"`,
`stage: "grammar_edit"`, `before_run_sha256`, `after_run_sha256`,
`corpus_sha256`, `annotations_sha256`, `editor_id`, `editor_policy_sha256`, and
`items`. Each item has exactly `id`, `status`, `before_text_sha256`,
`after_text_sha256`, and `edits`. Status is `applied`, `unchanged`, `declined`,
or `failure`. Nonfailure hashes bind exact original UTF-8 text. Failure has
nullable before hash and null after hash/edits. An edit has exactly `start`,
`end`, and `replacement`; offsets address Unicode scalars in the original
unnormalized before text. Simultaneous right-to-left replay must equal the
after text exactly. Edits are ordered and nonoverlapping, including insertion
boundary checks. Applied evidence requires an actual change; unchanged and
declined evidence require identical strings and no edits.

Corrections preserve the original model, runtime, quantization, requested and
actual backend, corpus, split, machine, hardware tier, and pacing claims. The
after postprocessing hash must equal the editor policy hash and differ from
the before hash. Timing can differ or be null. Missing/failed run or edit rows
leave their transitions unresolved while independently valid after-quality
remains descriptive. Correction rates use fixed/(fixed+remaining), new-error
rates use introduced/(introduced+preserved), and net errors removed is
fixed-introduced. A missing denominator or unresolved transition prevents a
full correction rate; missing observed evidence never earns correction credit.

Every selected file is read once under a 128 MiB bound. Admission also limits
nesting to 16, corpus/run/sidecar items to 10,000, text to 32,768 scalars, labels
to 256 scalars, terms to 4,096/item and 40,000/document, edits to 64/item, and
replacement text to 32,768 scalars/item. Timing keeps the accepted v1 decimal
limits. Duplicate/unknown fields, invalid scalars and nonfinite numbers fail
with fixed diagnostic codes. UTF-8 BOMs are accepted and raw file hashes
include them. Audio paths receive lexical containment validation only; their
targets are never opened or stated by this entry point.

Each alignment is limited to 4,096 atoms/side and 4,000,000 cells, stored in
flat integer arrays. One item budget covers every term/punctuation/case query
across both runs: 50,000,000 site/DAG transitions, plus a separate bounded
100,000,000-operation counter for forward/backward construction. Construction
charges six predecessor comparisons per interior cell across both tables and
two boundary initializations per row/column. Site accounting conservatively
bounds traversed transitions before each query. Exceeding a limit discards all
prior scores for that item across both runs; category views reuse these same
scores and cannot obtain a fresh budget. Such reports state `alignment_limit`
instead of retaining a favorable prefix. These are offline resource bounds,
not performance or model-selection thresholds.

Tests create only public synthetic strings and temporary WAVs. Synthetic arithmetic passing a threshold is not evidence that either model passes on a real held-out corpus.

## Opt-in local measurement runner

`WhisperDesk.AsrMeasure` is a separate Windows console acquisition tool. It is not part of the App, installer, solution, model selection, or release path. Its only commands are:

```text
WhisperDesk.AsrMeasure help
WhisperDesk.AsrMeasure validate-plan --plan ABSOLUTE_FILE
WhisperDesk.AsrMeasure run --plan ABSOLUTE_FILE --execute-local
WhisperDesk.AsrMeasure finalize --run-directory ABSOLUTE_EXISTING_PRIVATE_DIR
```

`help` reads nothing. `validate-plan` reads only the explicit plan, corpus metadata, annotation document, and runtime manifest; it does not read audio, model, executable, runtime payload files, create output, or construct a provider. A successful validation reports `payload_verification_pending`, not run readiness. `run` first creates a new private output directory and then verifies and read-locks the exact declared model, manifest, and runtime files before constructing an existing local provider. `finalize` never constructs a provider and never resumes inference; it can recover a strict incomplete journal by marking unreached IDs `failure/not_attempted`.

Every plan field is explicit. As planning placeholders, an item deadline of 120000 ms and teardown deadline of 5000 ms are recommended, but the item deadline must be increased for audio whose duration or expected decode time can exceed it. These are admission and cleanup bounds, not performance thresholds. File-mode runs use the exact pacing identity `file-batch-v1/fresh-request-v1`; streamed runs preserve 1,280-sample frames, release the first full frame at 80 ms, use absolute sample-end deadlines, and record feed lateness without correcting measured latency.

The runner writes new-only `run-header.json`, `journal.jsonl`, `paired-run.json`, `evidence.json`, and `run-final-header.json`, plus a runner-owned `scratch` directory. `run-header.json` is the immutable initial identity record: it remains `incomplete`/`pending` even after finalization. `run-final-header.json` is published last as the finalization commit record and links the exact initial-header, paired-run, and evidence SHA-256 bytes while recording finalization origin, finalized expected-ID completeness, and acquisition completeness. A recovered acquisition is always acquisition-incomplete; a live acquisition is complete only when every expected item was attempted without interruption or abort. Missing `run-final-header.json` means the artifact is incomplete, including when another final-output file exists. Existing final or pending output names are refused rather than overwritten or deleted, so a publication failure is not a successful finalization and needs a separate recovery workflow.

Output-cap accounting includes existing header/journal bytes, each bounded journal record, and temporary plus final copies of every finalization output before any final or pending file is created. Recovery reads the header under a 16 MiB absolute bound and streams journal records under the frozen output budget; it can logically ignore only a syntactically incomplete final journal line, without rewriting that original journal. Per-item streaming pacing evidence retains each frame's pull, target, release, and next-pull ticks, then contains frame count, exact integer sum/max release lateness ticks, exact integer sum/max next-pull-minus-release ticks, and clock-order validity independently derived from those raw observations (including cross-frame handoff and input exhaustion), not from a persisted validity flag. This is pacing-order evidence only; `timing_eligibility` additionally evaluates annotation, feed lateness, final, and settlement conditions. File-mode or absent observations remain unavailable rather than zero-valued measurements.

The output DACL permits only the current Windows user and SYSTEM, with protected inheritable full-control rules. This prevents ordinary cross-user disclosure but does not protect against the same user, an administrator, or other privileged malicious code. Outputs are private because prediction text and opaque IDs are retained; references, audio, and partial text are not written.

The measurement-specific runtime manifest proves only that the explicitly declared files match their stated byte lengths and SHA-256 digests. It does not prove DLL dependency-closure completeness, source or build attestation, artifact rights, or the meaning of a metadata receipt. Source commit/tree values and archive/quantization/machine labels remain declarations. The runner records its actual assembly digest and the Core assembly digest, but it never activates or selects a production package.

Private v1 records expose neither an observed backend nor a public load boundary or committed-token/stable-partial signal. Accordingly `actual_backend`, `load_request_ms`, and `stable_partial_ms` remain unavailable with explicit reason codes. Native provider setup-to-first-input, generic file call-to-settlement time, and provider-reported generic elapsed are descriptive and are not substituted for annotated speech-end latency. Real provider execution still requires separately approved corpus, reviewed annotations, selected artifacts and rights, machine tier, lifetime/primer, private retention location, and deadlines. Synthetic runner tests do not satisfy the 500-item, two-tier hardware, resource/battery, 1,000-session, final-MSIX, WACK, Store, or release gates.

### Private v2 native load observations

Private v2 introduced `schema_version=2` with `protocol_version=whisperdesk-asr-measure-v2` and the native load boundary below. Private v3 retains this load contract and adds owned-process resource evidence. The plan and paired scorer export remain strict v1. Recovery explicitly accepts the original private `(1, whisperdesk-asr-measure-v1)`, `(2, whisperdesk-asr-measure-v2)`, and `(3, whisperdesk-asr-measure-v3)` pairs; mixed rows and other versions reject. V1 retains its exact keys and unavailable semantics, with no `native_load` member. No timing is inferred from historical setup/ready observations.

Each v2 item has `native_load`: a nullable raw `observation` containing locally correlated `session_id`, signed `request_ticks`, nullable `validated_loaded_ticks`, `timestamp_frequency`, and nullable `reused_recognizer`; a canonical exact decimal string or null `request_to_validated_loaded_ms`; and fixed `eligibility`. The run-level `load_request_ms` stays null because there is no single run scalar; its v2 reason is `per_item_native_load_observation`. Both native streaming and native file requests traverse this boundary. CLI isolated load is `unsupported_provider_signal`; missing acquisition is `not_attempted`. File acoustic/partial timing and all pacing identities remain unchanged.

The definition is `native-load-request-to-validated-loaded-v1`, using `TimeProvider.System.GetTimestamp`. Timing begins directly before the load command after startup/hello, and ends after request identity, null wire session, loaded schema and requested-device validation. It includes managed serialization/IPC/scheduling, native file verification and recognizer creation when performed, reply transit and validation. It excludes host startup/hello, subsequent start/audio/transcription and teardown. Reused recognition measures the reuse handshake; it is not isolated library initialization, OS-cache cold/warm timing, RAM/VRAM or backend evidence. Preflight hashing can warm filesystem caches. Core and runner clocks have independent epochs: only the two endpoints of one Core observation are subtracted.

Raw invalid clocks remain diagnostic. Derivation widens endpoints before subtraction, reduces the rational interval and requires an exactly representable System.Decimal coefficient and scale, without rounding or clamping. Zero duration and negative absolute ticks are legal. Eligibility is `eligible`, `not_attempted`, `unsupported_provider_signal`, `observation_missing`, `observation_session_mismatch`, `load_not_completed`, `clock_order_invalid`, `non_decimal_clock`, or `decimal_range_invalid`. A correlated completed observation contradicting metadata reuse is discarded as `observation_reuse_mismatch`, legal only on a failed row; otherwise-successful transcription becomes `native_load_reuse_mismatch`. Existing provider failures retain their reason. Foreign-session raw evidence never attaches to a row.

Live append/finalization and recovery use the same raw derivation and validation, rejecting forged durations, eligibility, identity, null pairing and reuse contradictions. V2 bytes count toward the existing bounded journal, admission and final publication budgets. Diagnostics remain on failed transcription/cleanup rows and do not become successful measurements. Primer timing is excluded and not persisted; a warm evaluation run does not contain its primer's cold load timing. There are no load aggregates in this version. Actual backend, stable partials, hardware/resource measurements, representative corpus quality, model selection and release acceptance remain open gates; synthetic verification supplies no real model-load measurement.

### Private v3 owned-process CPU and memory

New acquisitions use private `(3, whisperdesk-asr-measure-v3)`. The benchmark factory alone enables `CollectOwnedProcessResources`; ordinary native and CLI settings default to false. The existing process owner queries its already-owned Windows handle with `GetProcessTimes` and `K32GetProcessMemoryInfo`. There is no PID reopening, process discovery, periodic sampler, descendant measurement, or machine-capacity normalization. A CLI that delegates inference to descendants can substantially underreport inference work in this direct-child measurement.

Each v3 item requires `owned_process_resources`: nullable `observation`, finite `availability`, and nullable `derived`. The raw observation has local opaque session/generation Guids, `process_kind` (`native_host` or `cli_child`), `timestamp_frequency`, and six fixed nullable slots:

| Slot | Boundary |
| --- | --- |
| `created_suspended` | Verified suspended child creation, before resume; only its creating session. |
| `before_load` | Before the native load timing starts. |
| `after_load` | After the validated native load timing ends. |
| `before_start` | Immediately before native start. |
| `settled` | Native entered-finally after cleanup, immediately before freezing. |
| `exit_observed` | First existing parent-wait observation of exit, before publishing exit or closing the handle. |

Each sample contains separately bracketed CPU and memory queries. `ok` includes both signed clock ticks and UInt64 counters; `query_failed` includes ticks and null counters; `handle_unavailable` includes neither and issues no native call. A null slot means unvisited. CPU and memory are separate observations, not an atomic sample. Failed queries do not fail transcription or change process lifecycle faults.

Derived startup/load/request intervals respectively use created-to-before-load, before-to-after-load, and before-start-to-settled. CLI lifetime uses created-to-exit-observed; no CLI isolated load or recognizer reuse is inferred. Supported missing endpoints remain unavailable. CPU query failure precedes invalid clock order, which precedes per-counter rollback. Positive frequency, ordered non-overlapping brackets and strictly positive elapsed before-query ticks are required. Exact arithmetic widens before subtraction and uses reduced rational strings:

```text
cpu_100ns = delta_kernel + delta_user
wall_seconds = delta_before_query_ticks / timestamp_frequency
one_core_percent = cpu_100ns * timestamp_frequency * 100 / (10_000_000 * delta_before_query_ticks)
```

Zero CPU over positive wall time is valid. Multiple busy cores can exceed 100%; the number is never clamped or divided by processor count. The CLI wall interval includes scheduling/exit-detection delay from existing polling, whose actual interval is not guaranteed. There is no comparison with the runner or load observation clock epoch.

RAM is current working set; private commit is committed private virtual memory, not resident RAM. Boundary maxima use current values actually observed in this row; an empty set yields null. OS peak working set retains its process-lifetime label and may include primer or earlier reused sessions. Load deltas are signed current after-minus-before changes, not isolated model size. Six event observations cannot establish transient item-private peaks. Repeated lifetime peaks or generations must not be summed; v3 produces no resource aggregates.

Native success freezes while the host is live. Later shutdown/retirement, including final provider disposal, has no resource teardown row and never changes a published item. This omission is not zero teardown CPU or proof of retirement: existing cleanup fields retain their independent meaning. No primer record is added. Preflight hashing can warm file caches; neither reused nor non-reused observations establish OS-cache coldness.

Foreign resource sessions and process-generation disagreement are discarded. Native load identity/reuse mismatches, or populated post-load resource boundaries without a matching completed accepted load observation, discard resource data as `load_evidence_unavailable` while preserving the resulting transcription status/reason. Ordinary incomplete loads can retain startup evidence. Recovery rejects contradictory raw data instead of silently downgrading it, and rejects this unavailable reason beside matching completed load evidence. Entire derived objects, query pairing, nested keys/types, boundary legality and generation lifecycle are revalidated before publication.

V1/v2 projection omits the resource member completely and rejects calls carrying new resource data. V3 retains v2 native load definitions, the existing 16-level JSON limit, bounded records/populations/bytes, protected output DACL and new-only publication. Missing and failed rows remain unavailable/failed; unsettled owner work retains ownership and never supplies a completed snapshot. Resource records contain no process IDs, paths, processor counts, creation times, stderr or transcript text.

Deterministic production-boundary tests and one bounded benign Windows child establish software/API behavior only. Real ASR CPU/RAM and throughput, GPU engine/VRAM attribution, battery/power boundaries, observed backend, representative 500-item corpus, hardware tiers, 1,000-session lifecycle, final MSIX/WACK and Store acceptance remain open. No unmeasured gate is zero or accepted performance.
