# Native history retention Core contract

WhisperDesk Core exposes an explicit two-step preview/apply boundary for native
transcript retention. The default policy is `HistoryRetentionPolicy.PreserveForever`.
This Core slice does not persist or activate a policy, prune on startup/import,
schedule work, or add App/UI consent.

## Public API

Callers create a `HistoryRetentionRequest` with one evaluation instant, normally
from an injected `TimeProvider.GetUtcNow()`. `HistoryRetentionPolicy.KeepDays`
accepts 1 through 36,500 days. The request normalizes the evaluation instant to
UTC and freezes the cutoff as that instant minus exactly `days * 24 hours`.
Underflow is rejected.

`NativeStore.PreviewHistoryRetentionAsync` returns an opaque
`HistoryRetentionPreview`. A future App must show its fixed cutoff, complete
candidate count, and preserved unusable-metadata count before confirmation.
Only a `Ready` preview can be applied. `PreserveForever` is a complete zero-count
preview that does not open the database. `LimitExceeded` is incomplete and is
not deletion authority.

`NativeStore.ApplyHistoryRetentionAsync` accepts only the exact `Ready` preview
issued by that same `NativeStore` instance. The preview is consumed once,
including when cancellation, refusal, rollback, or uncertain settlement follows.
Another attempt requires a fresh preview and fresh caller confirmation.

Committed results report actual deleted, missing, and changed counts. Refused
and outcome-unknown results never report misleading zero counts.

## Eligibility and frozen candidates

Eligibility is strict: the parsed UTC instant must be earlier than the frozen
cutoff. An instant equal to the cutoff remains. Accepted timestamps use invariant
ISO fields with an uppercase `Z` or explicit numeric offset and zero through
seven fractional digits. Missing zones, whitespace, locale formats, invalid
dates, leap seconds, suffixes, oversized fields, non-TEXT values, empty IDs, and
malformed UTF-8 are preserved as unusable metadata.

Preview reads only bounded ID/timestamp bytes, never transcript text or provider
content. It strictly decodes the bounded bytes before retaining private candidate
strings, so malformed SQLite TEXT cannot alias a valid replacement-character ID.
Embedded NULs remain part of an ID. Apply uses `COLLATE BINARY` for candidate ID
lookup and for both ID and original-timestamp delete predicates.

The preview freezes each eligible `(ID, raw timestamp, parsed UTC ticks)` from
one short read snapshot. Apply never rescans by age or adds rows written later.
An absent ID is `Missing`; an ID whose raw timestamp differs is `Changed`; only
an exact ID/raw-timestamp match is deleted.

## Production bounds

- Complete previews scan at most 100,000 rows; row 100,001 makes the preview
  `LimitExceeded`.
- At most 10,000 candidates are retained.
- Candidate IDs are at most 512 UTF-16 code units and timestamps at most 40.
- SQLite projection gates candidates before decoding at 2,048 ID UTF-8 bytes and
  80 timestamp bytes.
- Aggregate retained candidate string payload is at most 4 MiB, counted exactly
  as `2 * (id.Length + rawTimestamp.Length)` with checked arithmetic.
- SQLite busy and command waits are bounded to five seconds. This is not a hard
  wall-clock bound for synchronous disk I/O.

Any scan, candidate, or payload overflow discards the candidate array and returns
an incomplete, non-actionable preview. Core does not automatically batch or retry
large stores.

## File, schema, and transaction admission

Preview and apply open the existing database only; they do not initialize,
migrate, create, or repair it. Each operation holds an existing-file guard without
delete sharing and captures identity directly from that held handle. The physical
volume/file index, one-link count, non-aliased canonical path, schema version 2,
UTF-8 database encoding, and compatible transcript table are required. Apply must
match the identity from preview and rechecks it after opening SQLite and immediately
before commit. UTF-16LE, UTF-16BE, and unknown encodings fail closed without
rewriting or transcoding; normal `NativeStore` databases use UTF-8.

Admission accepts only an ordinary `transcripts` table with the native schema.
It rejects transcript-owned triggers and every inbound foreign key to transcripts,
including self references and NO ACTION relationships. Schema-table, column, and
foreign-key inspection is bounded and uses fixed SQL with table names bound as
values. The native import-map foreign key targets `data_import_sources`, so it is
accepted and its source/map tombstones remain untouched.

Apply obtains an immediate write transaction, repeats schema admission before
candidate reads, and uses parameterized exact-match deletes. Cancellation before
the commit decision rolls back and settles using an uncancelled cleanup path.
After the final cancellation check, commit settlement uses no cancellation token.
If settlement cannot be known, Core returns `OutcomeUnknown` with no counts and
does not retry.

## Limitations and consumer responsibilities

Deletion followed by reinsertion of the same ID and identical raw timestamp is
an ABA case this schema cannot distinguish from the preview row; that replacement
will be deleted. Normal writers must not reuse that identity pair between preview
and apply. A stronger guarantee needs an approved schema/writer generation change.
The boundary also does not protect against malicious coordinated database/WAL
replacement or external in-place rewrites.

A future App must provide explicit policy choice, preview disclosure, confirmation,
terminal/storage-operation coordination, and honest outcome messaging. Imported
or exported `history_retention_days` values do not invoke this API.

SQLite deletion is not forensic secure erasure. Bytes may remain in free pages,
journals, WAL files, backups, or recovery artifacts. Vocabulary, snippets,
settings, metadata, import sources/maps, licenses, legacy databases, audio/recovery
artifacts, and backups are outside this deletion operation.

The Core verification suite uses only disposable synthetic databases, including
real SQLite transactions, Windows hard-link/replacement fixtures, malformed TEXT,
schema side-effect fixtures, cancellation barriers, and a tiny real legacy import.
Passing these checks is not acceptance against user data and is not a secure-erasure
claim.
