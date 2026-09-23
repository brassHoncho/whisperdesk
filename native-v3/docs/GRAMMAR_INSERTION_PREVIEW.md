# Local grammar with the controlled insertion target

This separate engineering build adds the verified Harper v2.6.0 runtime to the
controlled insertion preview. It can insert only into its own authenticated test
editor. It does not enable typing into other applications or production delivery.
The existing recording/manual test pack remains unchanged.

## Run the candidate

1. Close any other WhisperDesk preview to avoid shortcut conflicts. Open the
   accompanying `Launch controlled insertion preview.cmd` launcher. It supplies
   an isolated `preview-data` directory and the explicit engineering launch flag.
2. Configure the local model and microphone as in the recording preview. No
   recording or model download begins automatically.
3. In Settings, save grammar **On**, choose **Medium**, and wait for preparation.
   Fresh default settings do not count as an explicit preview selection. If
   preparation is unavailable, save **Off** to test original-text insertion.
4. Select **Start controlled insertion target**, then focus its empty text field.
   Use the recording shortcut to dictate a short sentence with a repeated word,
   such as “The the cat is sleeping.”
5. Compare the final transcript in History with the test editor. Grammar affects
   only the derived insertion text. History, the displayed original and manual
   Copy retain the transcription result. ASR may already remove a repeated word;
   an unchanged result in that case does not prove a grammar failure.

Repeat with grammar Off, then On/High, and with a custom dictionary word. Check
that saving settings keeps the app usable and the target can still receive the
next explicitly started recording. The prepared dictionary must match the saved
settings before a new grammar-On recording can be admitted for insertion.

If the target closes, focus moves, or recording is cancelled, insertion must
stop. If grammar fails after capture, the existing bounded pipeline can fall back
to the original transcript while valid target authority remains. It must never
type twice or replace the original History text.

## Scope and build evidence

The build requires `WhisperDeskInsertionEngineeringPreview=true`,
`WhisperDeskGrammarEngineeringPreview=true`, `WindowsPackageType=None`, and an
absolute verified `WhisperDeskGrammarRuntimeStage`. Both source and copied Harper
bytes are checked against the native manifest pin. The normal production factory
still has grammar activation disabled. These engineering flags cannot be used
for MSIX packaging.

`scripts/build-controlled-insertion-preview.ps1` accepts the optional
`-GrammarRuntimeStage` parameter and creates a fresh build, verified runtime copy,
source inventory and report. Without that parameter it builds the existing
grammar-Off controlled preview. Do not overwrite an earlier user test build.

Real Harper compatibility evidence is recorded in `HARPER_RUNTIME_ACCEPTANCE.md`.
Initial synthetic cases passed; live target acceptance, broader quality/timing,
filesystem/network observation and transitive notice closure remain separate
gates. Harper's `SplitWords` rule has a known undesirable `beautifull` →
`beautiful l` suggestion. This candidate is for evaluation, not a release claim.

## Verification on September 19, 2026

- All 366 Windows tests passed, including the new activation and captured-operation
  tests. Ordinary, grammar-Off controlled, and grammar-capable Release builds
  passed with zero warnings/errors.
- Actual MSBuild checks rejected missing stages, missing insertion capability,
  MSIX packaging, stages without activation, direct unvalidated compiler symbols,
  corrupted executable bytes, and stale grammar files in ordinary output.
  The builder also rejected a supplied receipt with a mismatched license hash.
- `WhisperDesk.GrammarAppSmoke` uses the real App factory and the candidate's
  pinned app-relative executable. Fresh defaults and explicit Off create no
  grammar epoch; explicit On prepares the runtime before any target adapter is
  available. Missing and corrupt artifact cases never become ready. All cases
  report complete cleanup and zero remaining epochs.
- This factory harness intentionally returns no insertion settings. It therefore
  cannot launch a desktop helper, record audio, test settings persistence or prove
  live insertion. Those limits appear in its JSON receipts.

Sol reviewed the final admission/fallback flow. Build provenance preserves and
hashes the supplied stage receipt alongside the re-staged runtime receipt. Runtime
notices remain explicitly pending closure. Existing delivered user test artifacts
at `ecfa5ed` were not changed.
