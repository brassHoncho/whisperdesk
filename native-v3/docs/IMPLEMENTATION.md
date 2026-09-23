# Native implementation tasks

Global constraints: Preserve all legacy code and user data. Local audio remains local. Do not claim benchmark or Store gates passed without actual evidence. New code lives under native-v3. No production deployment or user data migration during implementation.

## Task 1: English ASR benchmark harness

Ownership: native-v3/tools/benchmark.py and native-v3/tests/test_benchmark.py, plus native-v3/docs/BENCHMARK.md only. Use Python standard library so this works with installed Python 3.11. Do not modify application code or install packages.

Build a CLI with subcommands `validate <corpus.jsonl>` and `score <corpus.jsonl> <predictions.jsonl> --output <report.json>`. Corpus JSONL: id (unique nonempty string), audio_path (relative to corpus directory), reference (string), category (one of short, punctuation, vocabulary, technical, command, noisy, long, silence), consent (must be true), sha256 (64 hex actual file digest). Validate all referenced files exist, are 16-kHz mono PCM16 WAV, hashes match, and no duplicate ids; absolute paths and escaping corpus directory are invalid. Validation exits nonzero on any defect and prints concise actionable errors with line/id. No audio uploads or generated corpus. At least one record required.

Predictions JSONL: id, text, elapsed_ms (finite nonnegative), optional first_partial_ms (finite nonnegative). Exactly one prediction per corpus id; reject missing/duplicate/unknown ids and wrong types. Normalize case and punctuation for WER using Unicode-aware words, retain contractions consistently. Implement edit distance using standard library; calculate aggregate word-weighted WER, per-category WER, count of empty-reference clips with nonempty prediction (hallucination), median and p95 elapsed_ms using documented percentile formula, counts and total reference words. Avoid divide-by-zero: WER null if denominator zero; hallucination separate. Include `release_gate_status: not_evaluated` and category counts; 500 sample availability flag is metadata, never certification of adequacy. Reports must not contain transcript text, audio paths, or audio bytes. Output JSON allow_nan false, deterministic field ordering, no stdout transcripts.

Tests use unittest and generated tiny temporary WAVs only. Cover valid corpus, duplicate ids, bad hash/format, path escape, false consent, missing predictions, unknown ids, NaN timing, aggregate weighted WER, empty references and hallucination. Document exact CLI examples and real-corpus requirements without fabricating benchmark scores. Run `py -3.11 -m unittest discover -s native-v3/tests -p test_benchmark.py -v` from worktree. Self-review and report. No commits; controller captures review diff and commits at milestone.

## Task 2: Native core and versioned engine contract

Define v1 provider/session and migration specifications before implementing .NET core. Supply an executable test harness for lifecycle, local privacy policy, verified model loading and isolated SQLite persistence. Integrate real native CLI through adapter only after contract exists.

## Task 3: WinUI dictation vertical slice

Create buildable WinUI 3 shell with native capture, recorder state, local provider execution, transcript history, settings, and safe insertion. No embedded browser or HTTP listener. Prove launch and microphone lifecycle on available machine; do not substitute static UI for functional dictation.

## Task 4: Wake-word export

Follow shared-feature rebuild workstream in OVERHAUL.md; obtain verified source and weight terms before exports, retain existing classifier only after parity, explicitly record unavailable training/audio evidence.

## Task 5: Parity and package

Implement remaining launch features and MSIX; validate separately from externally blocked Store account submission or real-device acceptance.

## Task 6: Review and release gates

Review all implementation and record actual test results, pending corpus/hardware/Store gates, precise user input requirements, and preservation of legacy app.
