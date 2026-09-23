# WhisperDesk 3 native overhaul

Active implementation on `codex/native-overhaul`. This directory is separate from the supported Python/PyQt app. The development build is not Store-certified and does not promote a new ASR default until evaluation gates pass.

## WhisperDesk 3 Preview data UI

Your data UI is now implemented in the native preview. You can explicitly
select a schema-5 legacy database and choose history, vocabulary, and/or
snippets for import. The confirmation names the selected source and categories;
the importer makes private backups, preserves the original, and keeps selected
categories transactional. File-backed or incomplete transcripts and unsupported
legacy settings, licenses, cloud consent, audio, and other legacy features are
excluded.

Export creates a new JSON file for selected history, vocabulary, snippets, and
safe settings only. Existing files are not overwritten, and secrets,
credentials, paths, audio, diagnostics, and arbitrary settings are excluded.
The preview does not provide native JSON restore/import; schema-5 legacy import
is the implemented import path.

## WhisperDesk 3 Preview model setup

The native Models page exposes the pinned English Nemotron Q8 preview as an
explicit opt-in download. It reports local missing/verified/conflict state,
discloses the Hugging Face/CDN request before network access, shows download and
verification progress, and supports cancellation and core-managed resume.
Verification alone does not change the configured provider. **Use this model**
atomically selects the verified model/hash/Nemotron tuple while preserving the
current runtime. A compatible runtime is still required before recording is
enabled. The preview model is not the benchmark-selected default.

## Build

Windows x64 with Windows SDK 10.0.26100 and C++ build tools. A pinned local .NET SDK is downloaded and checksum-verified without changing system PATH:

```powershell
./native-v3/scripts/bootstrap.ps1
./native-v3/scripts/build.ps1 -Test
```

The mel-export suite is an optional separate dependency environment (see the
wake-word rebuild guide). `-Test` uses `.tools/wakeword-env` when present;
otherwise it checks the default Python environment and reports a clear skip
when those optional dependencies are absent. A skip is not export verification.

`bootstrap.ps1 -DownloadEnglishModel` also downloads the pinned English Nemotron Q8 model (about 700 MB) for local evaluation. Downloads contact Microsoft, GitHub and Hugging Face; inference never uploads audio. Source/license records must be completed before redistribution.

Default development builds are unpackaged/self-contained; Store packaging is a separate build and requires the actual Partner Center identity. The template development identity is not a publisher registration. Use disposable development data roots during tests; importing live legacy data is an explicit user action.

## Design and acceptance

- [Product requirements and overhaul plan](docs/OVERHAUL.md)
- [Engine protocol](docs/ENGINE_PROTOCOL.md)
- [Data migration](docs/DATA_MIGRATION.md)
- [English benchmark](docs/BENCHMARK.md)
- [Development app usage](docs/APP_USAGE.md)
- [Wake-word rebuild](docs/WAKEWORD_REBUILD.md)
- [Development packaging](docs/PACKAGING.md)
- [Observed verification and remaining gates](docs/VERIFICATION.md)

Remaining external evidence includes a consented representative dictation and wake-word corpus, multiple target hardware tiers, Store account identity/certification, and confirmed source/weight rights for shared wake-word exports. Generated test audio cannot establish real-world accuracy.
