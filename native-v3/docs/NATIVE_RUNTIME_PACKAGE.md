# Native runtime package contract

Task 10a defines one explicit, model-free native speech package profile:
`speech-cpu-v1`. It is an unsigned development artifact format. It does not
select the runtime at startup, download or select a model, install a package, or
establish redistribution approval.

## Reviewed input record

`native-v3/packaging/native-runtime-inputs.json` is schema version 1. The root
object permits exactly these fields:

```text
schema_version: integer 1
profile: string "speech-cpu-v1"
architecture: string "x64"
components: { speech_host, vendor_runtime }
files: ordered array of exactly 24 file records
offline_licensing: { notice_destination, dependencies }
```

`components.speech_host` contains exactly `name`, `source_commit`,
`source_tree_sha256`, `compiler`, `build_flags`, `headers`, and
`notice_destinations`. `compiler` contains `name`, `version`, and
`target_architecture`. `headers` is the ordered two-record nlohmann-json and
NeMo ASR header inventory; each record contains `name`, `version`,
`workspace_source`, `bytes`, and `sha256`.

`components.vendor_runtime` contains exactly `name`, `version`, `release_asset`,
`release_asset_bytes`, `release_asset_sha256`, `release_url`,
`upstream_revision`, `compiler`, and `notice_destinations`. The reviewed release
identity is NVIDIA NeMo-Speech.cpp v0.1.0, CPU Windows x86_64 asset, 4,730,421
bytes, SHA-256
`5e4ea81046012edcd77fd8848de8eefb5a4ba38cc26f52eb544ab184695a75d6`.
The vendor repository revision and compiler remain `null`; the release receipt
does not prove them.

Each `files` record contains exactly `role`, `source`, `destination`, `bytes`,
and lowercase `sha256`. The one host has role `host`, nine fixed CPU DLLs have
role `runtime`, and 14 individually named notices have role `notice`. Source and
destination are normalized workspace-relative and package-relative POSIX paths,
respectively. The file order and membership are fixed by the staging tool.

`offline_licensing` contains `notice_destination` and an ordered two-record
`dependencies` array. Each dependency contains exactly `name`, `version`,
`package_path`, `bytes`, and `sha256`. The package paths are root-level
`NSec.Cryptography.dll` for NSec.Cryptography 26.4.0 and `libsodium.dll` for
libsodium 1.0.22. The Release package pins the ReadyToRun NSec binary at 278,528
bytes / SHA-256
`eb62dd1c769f9970654ad968fb8b373b33b3a77f883db5f8f88f508cb74a053f`
and libsodium at 462,848 bytes / SHA-256
`64a1f143868309069f0a0a3c8141c0853c4f17243ddf734e92b11c5411739771`.
The .NET App build, not the native stager, copies those two binaries.

The parser rejects unknown keys and duplicate JSON keys. The JSON limit is 128
KiB, the record cap is 32 (the profile requires exactly 24), and a relative path
is capped at 240 characters. Null, Boolean, negative, and fractional sizes are
rejected. Absolute, drive, UNC, backslash, traversal, linked/reparse, escaping,
case-fold duplicate, wrong-role, wrong-profile, and wrong-architecture inputs
fail closed. The stager requires a new output path and verifies each source
stream before copying and each destination stream after copying.

## Package layout and sanitized manifest

The 24 staged files have these exact package destinations:

```text
Runtime/speech-cpu/speech-host.exe
Runtime/speech-cpu/runtime/nemo_speech_asr_c.dll
Runtime/speech-cpu/runtime/nemo_speech_asr.dll
Runtime/speech-cpu/runtime/ggml.dll
Runtime/speech-cpu/runtime/ggml-base.dll
Runtime/speech-cpu/runtime/ggml-cpu.dll
Runtime/speech-cpu/runtime/msvcp140.dll
Runtime/speech-cpu/runtime/vcruntime140.dll
Runtime/speech-cpu/runtime/vcruntime140_1.dll
Runtime/speech-cpu/runtime/vcomp140.dll
Runtime/speech-cpu/notices/nlohmann-json-LICENSE.MIT
Runtime/speech-cpu/notices/nlohmann-json.md
Runtime/speech-cpu/notices/nemo-speech/LICENSE
Runtime/speech-cpu/notices/nemo-speech/NOTICE
Runtime/speech-cpu/notices/nemo-speech/THIRD_PARTY_NOTICES.md
Runtime/speech-cpu/notices/nemo-speech/third_party/cpp-httplib/LICENSE
Runtime/speech-cpu/notices/nemo-speech/third_party/ggml/LICENSE
Runtime/speech-cpu/notices/nemo-speech/third_party/llama.cpp/LICENSE
Runtime/speech-cpu/notices/nemo-speech/third_party/miniaudio/LICENSE
Runtime/speech-cpu/notices/nemo-speech/third_party/vcpkg/abseil/LICENSE
Runtime/speech-cpu/notices/nemo-speech/third_party/vcpkg/protobuf/LICENSE
Runtime/speech-cpu/notices/nemo-speech/third_party/vcpkg/sentencepiece/LICENSE
Runtime/speech-cpu/notices/nemo-speech/third_party/vcpkg/utf8-range/LICENSE
Notices/THIRD_PARTY_NOTICES_OFFLINE_LICENSING.md
```

The stager also generates
`Runtime/speech-cpu/runtime-package.json`. It has the root fields
`schema_version`, `profile`, `architecture`, `components`, `files`, and
`offline_licensing`. It is deterministic UTF-8 JSON with sorted object keys and
a final newline. Its `files` records contain only `role`, package-relative
`destination`, `bytes`, and `sha256`; the manifest never contains workspace file
sources. Its host header records omit `workspace_source` and retain only name,
version, bytes, and digest. Other component identity is preserved.

The root-level offline notice is both a `files` record in this manifest and the
value of `offline_licensing.notice_destination`. The two root-level crypto
binaries are not staged `files`; they are referenced by the manifest's
`offline_licensing.dependencies` records and are independently verified against
the reviewed input record after the .NET build copies them. The manifest does
not hash itself. The outer package receipt records its SHA-256.

The package audit treats the reviewed input record as independent authority. It
requires the in-package manifest to equal the sanitized form of that record,
then verifies all 24 staged members, the manifest, the two crypto dependencies,
and x64 package identity. It rejects unknown files in the dedicated runtime tree,
extra speech/crypto copies, fake/test/smoke/insertion peers, model weights,
synthetic audio/results, object/PDB files, source/build payloads, and the existing
whole-package model/secret/user-data/browser/legacy patterns.

The in-package `runtime-package.json` must decode to a JSON object. JSON `null`,
arrays, strings, numbers, and Booleans are invalid manifest roots and cannot
bypass comparison with the sanitized independent input. Profile verification
may open only regular files admitted by the audit's safe package enumeration.
Before each profile file is opened, the auditor rechecks every ancestor for a
link/reparse point, resolves the path strictly, and confirms that it is still
contained at the same admitted package location. A linked runtime parent is
therefore rejected without opening its external target. These checks are a
bounded static package audit; they do not claim to defeat every concurrent,
malicious filesystem mutation during the audit.

The exact pinned ReadyToRun `NSec.Cryptography.dll` contains NSec's adjacent
static PEM formatting labels, including one `BEGIN PRIVATE KEY` marker at byte
offset 33,800. The inspected binary contains the begin/end private and
begin/end public labels once each in a 160-byte cluster, rather than a PEM
payload. The general private-key scan remains active everywhere else. The only
exception is the following four-field tuple encoded in auditor source, not read
from either editable input or the in-package manifest:

```text
profile: speech-cpu-v1
path: NSec.Cryptography.dll
bytes: 278528
sha256: eb62dd1c769f9970654ad968fb8b373b33b3a77f883db5f8f88f508cb74a053f
```

That tuple is the reviewed NSec.Cryptography 26.4.0 ReadyToRun output whose
adjacent PEM begin/end public/private formatting labels are code literals, not
private material. All four values must match before the marker is accepted.
Even a mutually consistent malicious repin in both the independent input and
package manifest cannot widen this source-coded exception. Changed, relocated,
or unapproved NSec bytes still fail the whole-package marker scan, as does an
actual key payload or marker-bearing content at any other path.

## Commands

Create a unique validated stage (the output must not exist):

```powershell
py -3.11 native-v3/tools/stage_native_runtime.py --workspace-root . --inputs native-v3/packaging/native-runtime-inputs.json --output native-v3/artifacts/runtime-stage-UNIQUE
```

Build, extract once, and audit an unsigned Release package:

```powershell
native-v3/scripts/package-preview.ps1 -Configuration Release -RuntimeProfile speech-cpu-v1 -RuntimeInputs native-v3/packaging/native-runtime-inputs.json
```

Audit an already extracted speech package:

```powershell
py -3.11 native-v3/tools/audit_package.py EXTRACTED_PATH --profile speech-cpu-v1 --inputs native-v3/packaging/native-runtime-inputs.json
```

The explicit model-free developer profile is:

```powershell
native-v3/scripts/package-preview.ps1 -Configuration Release -RuntimeProfile base
```

## App setup and recording behavior

The App treats `speech-cpu-v1` as an explicit first-time local preview choice,
not a startup default. Normal startup reads the recorder settings exactly as
stored. Missing values stay absent, malformed values stay visible as entered,
and unknown providers remain unselected. The development-root discovery used by
the smoke tool is scoped to that explicit tool path and refuses to write when
any recorder selection already exists. A saved but currently unavailable
microphone remains stored intent; refreshing devices does not delete it.

`Use built-in CPU preview` is enabled only for fresh recorder settings after a
cached package-status check and a cached-ready pinned model status. The click is
still only a request: immediately before its single settings commit the App
flushes deliberate edits, inspects the package again from its exact application
base directory, locally reverifies the pinned model's size and SHA-256, rereads
the raw settings, and rechecks freshness. Existing, partial, empty-string,
malformed, native-only, or unknown selections are preserved instead of being
replaced. Model download remains a separate consented Hugging Face/CDN operation
for model bytes, and neither downloading nor `Use this model` implicitly selects
a provider or runtime. Ordinary model selection changes only model path, digest,
and expected byte count when the existing raw provider/runtime selection admits
that patch.

Built-in settings keep logical runtime and native-host fields empty. After a
successful package inspection, runtime resolution supplies effective host and
runtime-directory paths in memory for validation and provider creation. The App
shows those effective paths as read-only status; it never copies them, the
package manifest identity, or file hashes into editable logical fields or saved
settings. Custom runtime paths remain user-configured and unverified. Package
metadata matching is not represented as signing, platform trust, benchmark
selection, or commercial clearance, and a CPU request is not a claim about the
backend actually used.

Every new built-in recording start performs a fresh package inspection before
effective resolution, validation, and provider-cache access. Custom starts skip
that inspection. A previously cached provider cannot bypass a failed current
inspection; an equal provider may be reused only after the fresh check succeeds.
Retained-audio retry continues with its retained configuration and provider and
does not rebind to current settings. Stop handles an active recording before any
new-start setup work.

Pending new-start work is cancellable while settings are flushing, package bytes
are checked, or an old provider is being settled. The visible Cancel action,
shutdown, and only the matching hold-shortcut release cancel that owned work.
The App waits for owned work and provider disposal rather than abandoning them.
A successful settings commit is not rolled back merely because cancellation or
close arrives afterward. The App settings gate coordinates its own writers; it
is not a database compare-and-swap guarantee against another process.

These behaviors are source-reviewed and WinUI-compiled integration of the Core
contracts. Core policy tests exercise the policy and runtime primitives, not the
private `MainPage` scheduling, UI event gates, Windows audio/device behavior,
installed package layout, native host execution, or real user cancellation.
Those require separate authorized App/device/runtime acceptance.

The packaging script uses the repository's portable SDK with `--no-restore`, a
task-local ignored CLI home, and process-scoped telemetry, workload-notification,
and ASP.NET certificate suppression. It restores prior environment values. It
does not bootstrap, register, install, sign, certify, submit, or launch the App.

## Provenance and acceptance boundary

The host pin is a fresh x64 compile of the unchanged eight-file
`native-v3/src/WhisperDesk.Speech` tree at Git commit
`1470c9ba37d6d62ed5b594974b6f8e26f26e18c0`, using Visual Studio 18.1.1,
MSVC compiler 19.50.35721, and the actual script flags `/nologo`,
`/std:c++20`, `/EHsc`, `/utf-8`, `/W4`, `/WX`, `/O2`, and `/MT`. The host links
`bcrypt.lib` and `crypt32.lib` and embeds `speech.manifest`. The reviewed input
also pins the nlohmann-json 3.12.0 and NeMo v0.1.0 ASR headers. Exact per-file
source/blob/header/compiler evidence is retained in the Task 10a report.

The nine vendor DLLs and 11 vendor notices byte-match entry streams from the
pinned official release ZIP. This is release-asset lineage, not a recovered
vendor repository revision or compiler identity. The mechanical notices do not
establish every redistribution obligation. Microsoft runtime redistribution
terms and complete upstream rights review remain external release prerequisites.

Passing this audit proves package-byte consistency for this unsigned inspection
artifact only. It does not prove signing/trust, Store/WACK acceptance,
redistribution clearance, installed or clean-machine behavior, private-pipe
loading, startup/runtime selection, model consent/download/use, AppData/upgrade
behavior, performance, microphone/device coverage, or user acceptance. Runtime
resolution and deliberate fresh setup belong to Task 10b and must consume this
contract without inferring a model or changing existing selections.
