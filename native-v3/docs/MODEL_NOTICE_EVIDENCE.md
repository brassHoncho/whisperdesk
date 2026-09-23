# Pinned speech-model notice evidence

The ordinary UX preview includes the supported Nemotron model as a verified local
copy. Its notice bundle is now kept under
`third-party/models/nemotron-en-0.6b-q8` and staged next to those model bytes by
`build-ux-preview.ps1`. This adds concrete notice artifacts to the preview build;
it does not establish full product redistribution or release acceptance.

The bundle contains:

- The required `Notice.txt` attribution.
- NVIDIA's original Open Model License PDF, version October 24, 2025.
- NVIDIA's original Trustworthy AI terms PDF referenced by that agreement.
- The model card from the same immutable revision as the supported GGUF.
- A manifest of source URLs, retrieval date, sizes and SHA-256 hashes, tied to
  the model's exact ID, byte count and SHA-256.

Sources: the [pinned model repository](https://huggingface.co/nvidia/nemotron-speech-streaming-en-0.6b/tree/ebe59e5a817142986528bbbee5dba8db7b38ed50),
[NVIDIA agreement](https://www.nvidia.com/en-us/agreements/enterprise-software/nvidia-open-model-license/),
and [referenced terms](https://www.nvidia.com/en-us/agreements/trustworthy-ai/terms/).
The model repository links to the NVIDIA agreement; the PDF and terms were
retrieved from the download links on NVIDIA's official pages on September 20,
2026. The agreement URL can change, so the manifest identifies the retrieved
version rather than claiming that a mutable URL is an immutable historical copy.

`tools/stage_model_notices.py` operates offline. It verifies the model identity,
required file set, bounded notice bytes, hashes and attribution before creating a
new output directory. It copies the bytes it verified rather than reopening the
inputs, refuses an existing output, and emits a manifest digest. The preview
builder fails if this stage fails and records the digest in its build report.
Git attributes preserve the pinned input bytes across Windows checkouts.

This does not change the fixed `speech-cpu-v1` runtime manifest, its existing
notices, or any delivered user-test pack. The already delivered UX check remains
frozen for usability feedback. Future builds include this model-specific bundle.

Remaining work includes product-wide dependency/notice review, licensing evidence
for the recovered Qwen model, the static local-edit runtime's transitive notices,
and integration of model notices into the final signed package/download flow.
The model choice and production release gates in `BUILDOUT_PLAN.md` remain open.

## Verification

Eight offline `test_stage_model_notices.py` cases passed using the bundled Python
runtime. They cover the actual pinned notice files, missing/corrupt inputs,
incorrect model identity, changed attribution, unexpected manifest file names,
and preservation of an existing output directory. Run with:

```powershell
& 'C:\Users\brass\.cache\codex-runtimes\codex-primary-runtime\dependencies\python\python.exe' -m unittest discover -s native-v3/tests -p test_stage_model_notices.py -v
```

A fresh ordinary build exercised notice staging end to end at
`native-v3/artifacts/ux-readiness/build-8ea0ab74adcc4376aceed810cc37fc2e`.
The build passed with zero warnings and errors.
Its notice manifest digest is
`e8ed87ba219cbf5ddcdb58977f3c4b00497bf1d812150f6343d90609d4203e96`.
The bundle contains four notice inputs plus their manifest. The user's focused
UX launcher remains pinned to `build-8a1f1b70683d41b6a0b4992c2125ebab`.

## Ordinary app and unsigned package integration (September 20)

`build/ModelNotices.targets` now includes five explicit, hash-pinned files in
every App build, copied to `Notices/nemotron-en-0.6b-q8` in output and publish
directories. This also supplies notices to installed-app users who download or
import a model later. Model weights remain outside the MSIX.

Both package audit profiles require the exact notice bundle. The shared read-only
verifier pins the manifest independently of its asset records. Missing, changed,
linked or extra bundle members fail the audit; a rejected linked extra cannot
produce a verified-bundle result. Existing directory/extension exclusions,
private-key checks and the 24-file speech runtime contract remain unchanged.

The staging suite now passes ten tests. The package audit suite passes 24 tests,
with three host-privilege-dependent symlink tests skipped. A deterministic linked
extra-file test passes without those privileges. These are offline fixture and
artifact checks, not Windows installation or usability acceptance.

Actual accepted unsigned `speech-cpu-v1` MSIX evidence:

- Directory: `artifacts/packages/preview-ac43f021fcd0439ba00505559a7bd0e1`.
- Build: Release, zero warnings/errors; extracted package audit passed.
- Inventory: 558 package files, five verified model-notice files, 24 verified
  speech runtime files, and two verified offline licensing dependencies.
- MSIX SHA-256:
  `e8b79a4ae2b7902599512bd783101aef86120559f25706390bf6aa1e66747739`.
- `package-audit.json`, `source-inventory.tsv`, and schema-2
  `package-build-report.json` retain the audit, source hashes, pre-build revision
  and dirty status. The source inventory is checked before and after the build.

An earlier package at `preview-51c20d2dcabd4aeb894068389d4237a6` passed its content
audit but is not accepted build-provenance evidence: Git ownership checks left
its revision fields empty. The builder now uses an exact-root, invocation-scoped
Git exception and fails if source identity or inventory cannot be obtained.
It does not change global Git configuration.

The separate unpackaged build at
`artifacts/packages/model-notice-unpackaged-20260920` also passed with zero
warnings/errors. `notice-verification.json` records verification of its exact
five notice files; the compiled XAML is present. Neither build was launched,
installed, signed, published or submitted. The base profile was covered by
fixture tests; this slice did not build a base-profile MSIX.

Luna authored the fixed build target; Sol reviewed the implementation, package
audit regressions and build receipt changes; Astra reviewed the packaging design.
Remaining release work includes signed-package and clean-machine acceptance,
product-wide notice completeness, and the unresolved Qwen/local-edit evidence
described above. The delivered UX check stays frozen.
