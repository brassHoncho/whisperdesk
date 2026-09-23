# Harper dependency and embedded-data notice inventory

September 21, 2026. This advances the distribution work recorded in
`HARPER_RUNTIME_ACCEPTANCE.md`. It does not enable production grammar or establish
release readiness. All inventory outputs retain `notice_closure: pending` and
`distribution_ready: false`.

## Source and dependency resolution

The exact v2.6.0 source archive at commit
`8d78fe55ba2bdc0349b75418d307cb3a35e474ed` was downloaded from GitHub. All 1,658
files (46,097,494 bytes) were checked against their Git blob hashes in the commit's
complete tree. Its root license and Cargo.lock retain the previously recorded pins.
Acquisition evidence and the complete source are under
`.tools/harper-v2.6.0/distribution-evidence`.

Upstream's `rust-toolchain.toml` specifies `stable`; its release workflow uses
`--locked --release --bin harper-ls` for Windows MSVC. Rust 1.96.0 was the stable
release available on June 24, according to the
[official release history](https://blog.rust-lang.org/releases/).
Official Cargo/rustc 1.96.0 archives were checked against their component hashes,
then extracted into a private directory. No installer, compiler build or package
build script was run. This reconstructs a plausible source resolution toolchain;
it does not prove the toolchain used to build the published binary.

The rooted command was:

```text
cargo tree -p harper-ls --locked --target x86_64-pc-windows-msvc --edges normal,build --prefix none --format {p}
```

It selected **346 unique package identities**, including normal and build/procedural
macro dependencies. Machine-readable metadata was obtained with:

```text
cargo metadata --manifest-path harper-ls/Cargo.toml --locked --format-version 1 --filter-platform x86_64-pc-windows-msvc
```

Traversing metadata alone yielded 577 identities because of workspace feature
unification. Every rooted-tree identity appears uniquely in metadata; the 231
additional metadata identities are excluded from this inventory. This is a
conservative normal/build source inventory, not a measured list of code linked
into the recovered executable. See `packaging/harper/resolution-provenance.json`.

The tree process completed in 34 seconds with 367 MiB peak job memory; metadata
peaked at 183.2 MiB. Both had 180-second/1-GiB limits and confirmed cleanup.
Their receipts are respectively `resolve-0c836731fc874e12aa764a07a29f7fbc` and
`resolve-556eece7d7464670ab6dea84fef93ced` under the local evidence directory.

## Offline notice collection

`tools/collect_harper_notices.py` verifies the fixed lockfile and each selected
registry archive checksum before reading archive contents. It extracts notice
material only, rejects unsafe paths/links and ambiguous notice destination names,
and bounds inputs, expansion, entries and output sizes. Case-distinct unextracted
README files are allowed; case-colliding license files are refused. Local Harper
code packages reference the pinned root Apache license; embedded data stays a
separate review item.

Run the bounded controller with absolute paths:

```powershell
native-v3/scripts/collect-harper-notices.ps1 -Mode Collect -PythonExecutable C:\absolute\python.exe -Source C:\absolute\harper-source -Metadata C:\absolute\metadata.json -Tree C:\absolute\tree.txt -CargoHome C:\absolute\private-cargo-home
native-v3/scripts/collect-harper-notices.ps1 -Mode Tests -PythonExecutable C:\absolute\python.exe
```

The controller uses the shared build-gate lock, a 180-second deadline, a 512-MiB
job limit, bounded captured output and cleanup receipts. It does not download,
compile, modify the cache or overwrite an existing bundle. A failed collection
retains its partial output for inspection and never emits a successful inventory.

The completed collection in
`artifacts/grammar-notices/run-6fcbd342decd48e4ae02bcd684b0f06f/bundle` contains
600 notice files totaling 3,077,827 bytes, from 346 package records. It verified
38,894,962 compressed registry bytes and peaked at 67.4 MiB with confirmed cleanup.
`packaging/harper/dependency-inventory.json` records every collected notice hash;
its file paths are relative to that generated bundle. Notice files are not yet
copied into the application or treated as a reviewed distribution bundle.

Twenty-six package archives lack notice material. The collector now supplements
23 of them with 24 exact upstream license/NOTICE texts, committed under
`packaging/harper/supplemental`. Shared upstream texts are copied into each relevant
package's bundle directory, adding 32 notice files. The fixed `sources.json` hash is
`91b87252947ce92f7ee4d536bf36c09836e4804b8db294daf228448bcc652891`.
Every text is checked against its recorded length/hash. Its package mapping must
match the checksum-verified crate's repository, license declaration and complete
`.cargo_vcs_info.json`; the URL's repository and immutable commit must match as well.
Pinned bytes are protected from Git line-ending conversion. No new CLI override
can substitute a supplemental manifest or source directory.

Each supplemental output records its immutable URL, revision and source-directory
path, with `applicability_review: pending`. `archive_notice_missing` retains the
original archive gap even when supplemental material is available. These files
establish acquisition provenance; they do not prove that each upstream root notice
fully covers the crate or its bundled third-party material. An explicit crate
`license-file` requirement remains missing unless present at its archive path.

The initial 22 texts were acquired in
`upstream-notices-ad82b57ddbc74de59f36c65b9bedf7a2`. Further exact-revision inspection
found Lua's `LICENSE.md` and Git commit's `LICENCE`, collected in
`notice-trees-15744cd3d7174173858e8712341e20cb` and
`notice-trees-82be5fa18b09455d83fcfa316aeb70cc`. Both additional acquisition jobs
used a 60-second deadline and 256-MiB memory ceiling, peaked below 42 MiB and
confirmed cleanup. These directories are under the local evidence folder.

Three packages still lack collected notice text: `harper-tree-sitter-dart 0.0.5`,
`mac 0.1.1`, and `tree-sitter-groovy 0.1.2`. Complete recursive Git trees at the
recorded Dart and Groovy crate revisions have no license/notice-named paths.
This does not exclude license statements inside other files. Exact tree URLs,
response hashes and scope are in `packaging/harper/remaining-notice-evidence.json`.
The `mac` archive declares MIT/Apache-2.0 but contains neither license text nor VCS
revision evidence; a mutable repository README is not an immutable replacement.

Eighteen focused collector tests pass, none skipped, in
`artifacts/grammar-notices/run-3a0cc1f11a234237b3bb3de624a1abb7`, peak 52.8 MiB with
confirmed cleanup. They cover byte tampering, wrong crate identity, traversal,
symlinks, notice-size limits, malformed tree data and Windows path/case behavior,
plus supplemental manifest/text tampering, wrong crate/repository/VCS bindings,
duplicate supplemental destinations and extraction of verified crate VCS evidence.
Sol reviewed the supplemental integration and conservative status wording without findings.

## Embedded content and remaining work

`packaging/harper/embedded-data-inventory.json` records eight exact source files,
hashes, byte sizes and compile-time embedding references: curated dictionary and
annotations, thesaurus and word frequencies, Brill tagger/chunker JSON, and Burn
vocabulary/model weights. The source confirms their use in the default language
server path. Package manifests declare Apache-2.0, but the checked source does
not separately establish original corpus/model provenance. That distinction
remains explicit; no Moby, WordNet, SCOWL or training-corpus origin is assumed.

Remaining work is to review supplemental notice applicability, resolve the three
missing source notices and embedded-data provenance, review third-party notice
conditions, and assemble a pinned complete distribution bundle. Production package
closure, runtime isolation/quality, activation and native destination acceptance
remain separate gates. The user's short UX/dictation check can proceed with the
existing isolated utility candidate while this distribution work continues.
