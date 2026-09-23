# Recovered recorder preview — 2026-09-19

The current local recorder preview contains the per-app cleanup editor from
`4b45b53`. It is a usable development artifact with manual Copy; automatic
insertion and live microphone/desktop acceptance remain open. No publication,
installation of an MSIX, signing or Store certification was performed.

## Rebuilt inputs

- .NET SDK 10.0.401; Microsoft Build Tools 18.10.12210.168;
  compiler file version 19.51.36257.0 (MSVC toolset folder 14.51.36231).
- The recovered CPU vendor ZIP and model match the existing catalog hashes.
- New speech build: `native-v3/artifacts/speech/build-aa008cca8ee348dda7caf1754623f558`.
- New bridge: `native-v3/artifacts/speech/bridge-898d7301fe58426890d38f59522e37ba`.
- New insertion build: `native-v3/artifacts/insertion/build-7b13bc2718d14082ac1ee824c0d62095`.
- `packaging/native-runtime-inputs-20260919.json` records the actual new host,
  compiler and source identity. The historical record is preserved.

The host is 400,896 bytes, SHA-256
`7bdbe9a551b160fd12008ce526dc50324619749efdde5ec3551732851e4c86a0`.
Its source inventory is the sorted tracked files under
`native-v3/src/WhisperDesk.Speech`, one UTF-8 line per file:
`relative-POSIX-path<TAB>bytes<TAB>lowercase-SHA256<LF>`.
The SHA-256 of those concatenated lines is the source-tree digest. The precise
inventory is retained as `source-inventory.tsv` in the bridge artifact.

## Reproduction

Use the restored `.tools/Invoke-DotNet.ps1` environment wrapper for this checkout's
offline NuGet cache. Restore the App with `-p:Platform=x64` and
`-p:PublishReadyToRun=true` before packaging. The exact Crossgen2 10.0.12 package
was additionally recovered from NuGet for Release optimization.

`scripts/package-preview.ps1` accepts `-PythonExecutable` for machines without
the `py -3.11` launcher. Pass `-RuntimeProfile speech-cpu-v1` and the dated input
record. The stager now accepts one consistent `build-<32 lowercase hex>` source
directory, preserving the fixed destinations, notices, source containment and
all input/output size/hash checks. Mixed build roots remain invalid.

The current unsigned MSIX is in
`native-v3/artifacts/packages/preview-9fe01432b1294101a960f1dd9c8d9710`.
It is 108,880,323 bytes with SHA-256
`2a989b288c851474b69a09a3c66262b1f361001bee947fe33872aa3485a2f57d`.
The complete package-build receipt records the source revision and then-uncommitted
packaging tooling changes. App source was committed at build time.

The unpackaged Release output is
`native-v3/artifacts/recorder-preview-20260919/app`, built with
`WindowsPackageType=None`, the `speech-cpu-v1` profile and the package's validated
runtime stage. Its launcher uses a separate preview data root and a local copy of
the verified archived model. Choose **Set up dictation**, then select a microphone;
setup itself does not record.

## Evidence and limits

- Debug and Release App builds: zero warnings/errors.
- Per-app editor/codec: 22 focused Core tests; settings publication: 45 Windows tests.
- Native speech unit tests: 12 pass; native speech wire/host tests pass.
- Insertion wire, default-off session and synthetic session executables exit 0.
- All 12 existing private speech bridge acceptance modes pass.
- Native CPU recorder smoke: 83,840 synthetic samples, exact expected phrase,
  exactly one save and verified audio cleanup. This requires normal Windows file
  handle access; the restricted sandbox attempt failed and the ordinary-user
  process outside that sandbox passed.
- Actual unpackaged App smoke: exit 0, SQLite History reload returned
  “This is a local dictation test. My voice stays on this computer.”
  This App smoke uses the CLI provider; the separate native recorder smoke proves
  the private native bridge. Neither result claims a live microphone/UI journey.
- Python staging tests: 10 pass, one symlink environment skip. Package-audit tests:
  18 pass, two symlink environment skips. Actual MSIX package audit passes.

Remaining work follows `BUILDOUT_PLAN.md`: real desktop/microphone acceptance,
bounded insertion activation, compatible cleanup migration, broader parity and
distribution/release gates. Original archive and legacy user data are untouched.
