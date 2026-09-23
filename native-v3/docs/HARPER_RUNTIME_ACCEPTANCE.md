# Harper v2.6.0 native runtime acceptance

September 19, 2026: the actual production `HarperRuntimeOwner`, `HarperLspClient`
and `LocalGrammarPolisher` passed seven fixed synthetic cases against the exact
recovered Windows executable. This establishes initial native compatibility;
production grammar activation and destination insertion remain disabled.

## Artifact and reproduction

The recovered executable matches `HarperArtifactManifest`: version 2.6.0,
58,918,400 bytes, SHA-256
`2757AFD872A1572962659AAB2762CC55FB075DDE97D5FC59960111D01F1D2038`.
The official release is [Harper v2.6.0](https://github.com/Automattic/harper/releases/tag/v2.6.0).
The recovered Apache-2.0 text is 11,343 bytes, SHA-256
`516659B5EBCA507444FA0FC6ED97A01863CE081C2A04771C6F0CD7BEFCEF1008`.
Transitive notice closure is still pending.

`tools/stage_grammar_runtime.py` requires explicit absolute executable, license,
and fresh output paths. It checks the immutable executable pins, rejects link
chains, verifies copied bytes, and produces an artifact receipt. A failed stage
retains any partial output for inspection and cannot overwrite an existing stage.
The staging command does not download or execute anything:

```powershell
python native-v3/tools/stage_grammar_runtime.py --executable C:\absolute\harper-ls.exe --license C:\absolute\LICENSE.txt --output C:\absolute\fresh-stage --source-artifact-archive "Recovered PC archive"
dotnet build native-v3/tests/WhisperDesk.GrammarSmoke/WhisperDesk.GrammarSmoke.csproj -c Release
dotnet native-v3/tests/WhisperDesk.GrammarSmoke/bin/Release/net10.0/WhisperDesk.GrammarSmoke.dll --executable C:\absolute\fresh-stage\harper-ls.exe --private-root C:\absolute\fresh-smoke
```

Use ordinary Windows user access. The restricted agent token prevented Harper's
Windows known-folder lookup; its default configuration panicked before LSP
initialization. Running the identical harness with ordinary access initialized
successfully. This is distinct from the protocol failures below.

## Actual failures corrected

- Every pinned Harper correction contains a `HarperRecordLint` command alongside
  its self-contained edit. Previously the client skipped all those edits. It now
  recognizes only the exact inert statistics metadata shape and applies the edit
  without executing, interpreting or retaining the command arguments. Other
  commands remain ineligible.
- Harper sends an empty diagnostic publication after `didClose`. Previously it
  arrived as an unexpected duplicate, retiring the runtime before the next
  document. The client now explicitly awaits one empty close confirmation before
  releasing active URI ownership. An additional late publication still retires
  the client and prevents subsequent documents.
- Initial diagnostics accept absent, null, or integer-1 versions; each request
  retains a unique, never-reused URI. Close confirmations require absent/null
  version and an empty diagnostics array. Wrong versions, duplicate initial
  diagnostics and nonempty close confirmations remain rejected.

These behaviors were checked against the pinned `harper-ls/src/backend.rs`,
`diagnostics.rs`, `config.rs` and `pos_conv.rs` sources and the actual process.

## Evidence and limits

The real harness verifies repeated-word correction, clean text, Medium excluding
the `SpellCheck` rule, High applying it, an emoji before the corrected span,
custom dictionary protection, and terminal exclusion. All seven passed within
the 750 ms request budget. One observed run took about 322 ms for the first
document and 4-16 ms for subsequent corrected/unchanged documents; these are
single-machine observations, not latency acceptance statistics. Disposal reported
Complete with zero retained processes/epochs and no remaining epoch directories.

The initial proposed spelling input `beautifull` is actually classified by this
Harper artifact as `SplitWords`, suggesting `beautiful l`. That undesirable
correction is an upstream quality concern, not a `SpellCheck` policy violation.
The level-comparison test therefore uses the confirmed spelling input `yesteday`.
Quality evaluation must retain this observation; seven passing compatibility
examples do not establish correction quality or authorize general activation.

Validation: 106 affected Core tests pass, including nullable/absent versions,
inert command metadata, hostile actions, cancellation, missing/duplicate close
messages, and runtime retirement. App Release builds with zero warnings/errors.
The staging suite has seven passes and one Windows symlink-capability skip.

Remaining gates include broader correction/rule evaluation, repeated timing and
cancellation under real load, observation of filesystem/network isolation,
transitive notices and package integration, explicit app activation composition,
real destination acceptance, signing and Store certification. The delivered
`ecfa5ed` user test builds are unchanged.

## September 21: official artifact identity and license integrity

The official GitHub release API and the downloaded Windows archive were compared
against the recovered runtime. The archive is 13,288,768 bytes with SHA-256
`96AF238C3DE2A53A2BCE08DDB56EEEF8E56FA39AD510C728DB791904C672A3D2`, matching
GitHub's asset digest. Its sole entry is `harper-ls.exe`; streaming that entry
through SHA-256 produced the existing executable pin above. The downloaded
executable was not executed. The release tag resolves to commit
`8d78fe55ba2bdc0349b75418d307cb3a35e474ed`; its root LICENSE matches the recovered
11,343-byte license pin. Exact source URLs, sizes, hashes and the release asset ID
are recorded in `packaging/harper-provenance.json`. Local acquisition evidence is
under `.tools/harper-v2.6.0/distribution-evidence`.

This establishes that the recovered executable matches the official published
artifact. It does not establish a reproducible source-to-binary build or complete
redistribution notices. The release workflow builds with `--locked --release`;
the acquired Cargo.lock describes the entire workspace, not a target-specific
license closure. The `harper-dictionary-wordlist` crate is a serializer/loader;
the curated dictionary instead lives in `harper-core/dictionary.dict` with
`annotations.json`. The source also includes compressed thesaurus data and trained
tagger/chunker models, whose provenance must be included in the remaining review.
Do not infer complete data licensing from the top-level Apache license.

The staging tool now requires the exact pinned license size and SHA-256. It rejects
wrong sizes before hashing and no longer reads an arbitrary file as text merely
to recognize its first two lines. App build validation checks the license hash
both in the input stage and after output copying. Stage receipt fields cannot
authorize different license bytes. `notice_closure` remains `pending`; ordinary
production grammar remains disabled and is not packaged by this change.

Review also found that a direct App build previously checked only receipt presence.
It could therefore ship malformed or misleading metadata alongside the correct
binary. Staging now copies the committed canonical
`packaging/harper/runtime-receipt.json` byte-for-byte; its fixed SHA-256 is
`AE42385E1AA597DB975FBE5473B3A77FE813C4417110558BF52AF188F69CF385`.
The App checks this hash before and after copying. The receipt records the official
archive identity, pending notices, and `distribution_ready: false`; it is neither
a signature nor proof of complete license closure. Recovery labels supplied by
callers are returned only as `recovery_label` in the staging report. They cannot
change shipped metadata. Receipt reads have an 8 KiB ceiling and pinned size/hash.

Historical stages and frozen previews retain their original receipts. Direct new
builds reject historical receipts with a restaging instruction. Run the current
stager against their pinned executable and license into a fresh directory; the
controlled-insertion build wrapper already performs that restaging. Do not edit
an old stage in place or relax the receipt pin to accept arbitrary labels.

Validation:

- All 16 canonical Grammar build gates pass in
  `artifacts/build-gates/2874bc66a8c141f59c0bc20c82418de0`, including truncated and
  same-length altered input licenses, malformed and false-closure input receipts,
  valid output, altered output license and altered output receipt.
  All workers confirmed cleanup; maximum peak job memory was 72.6 MiB.
- Staging tests: twelve passed and one skipped because the restricted Windows token
  cannot create symlinks, in
  `artifacts/build-gates/99693b94fec44b0ba686223f596f4bec`. The worker peaked at
  22.2 MiB and confirmed cleanup. The suite covers truncated Apache headers,
  changed bytes with the same size, size rejection before license hashing, and
  canonical receipts unaffected by caller labels. This does not newly verify
  Windows link handling.
- The actual pinned executable/license were restaged into the fresh directory
  `artifacts/grammar/runtime-e8b9279674354a13a4e2343bdab2102d`, now referenced by
  `.tools/latest-grammar-stage.txt`. Restaging verified all three copied files;
  its report is in `artifacts/build-gates/a5b3594053a94637bd69facf3afc94cf`, peak
  14.2 MiB with confirmed cleanup. The historical stage remains unchanged.

The next distribution step is the complete target dependency and embedded-data
notice bundle, followed by exact production package closure. Keep the separate
quality, isolation, activation and native destination gates open.
Sol's final targeted review found no remaining issues in the canonical receipt,
bounded staging reads, pre/post-copy hash checks or negative gate coverage.
