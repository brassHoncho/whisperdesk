# Native data transfer

WhisperDesk's native transfer service is explicit and local. It never scans for a legacy database, never imports on startup, and never uses transfer data for diagnostics or telemetry. Callers must show the selected source and categories and obtain confirmation before invoking an import or export.

## Supported import

The Import button accepts an explicitly selected legacy SQLite database. The separate Restore button accepts a native JSON export. `ImportLegacyAsync` does not accept JSON; `PrepareNativeRestoreAsync` and `RestoreNativeAsync` provide the native path.

`NativeDataTransfer.PreviewLegacyAsync` validates and counts a user-selected legacy SQLite database without writing it or the native database. Only the documented legacy schema version 5 is accepted. Before opening SQLite, WhisperDesk resolves the selected source and prospective native destination through Windows file handles and physical parent paths. The operation rejects the same file reached through a lexical path, hardlink, file reparse point, or directory reparse point. The source is opened with SQLite read-only mode, private cache, and connection pooling disabled. Required tables and columns plus `PRAGMA integrity_check` are verified.

`NativeStore.InitializeAsync` independently fails closed at app startup when an existing native database path has multiple hardlinks, resolves through a file/directory alias, contains non-native tables without `metadata`, or has any existing user table without a native schema version. This includes a directly addressed, single-link database containing only `metadata` with unrelated keys. This check also protects the source before the transfer screen is opened; only a genuinely empty, single-link database file may initialize as new.

`ImportLegacyAsync` accepts explicit `History`, `Vocabulary`, and/or `Snippets` flags. Before changing native data it creates two SQLite API backups under `%LOCALAPPDATA%\WhisperDesk\Backups` (or the injected test root):

- `legacy-*.db` is a consistent snapshot of the selected source, including committed WAL transactions. It is copied in cancellable 32-page SQLite backup steps with native busy timeout disabled and a token-aware retry bound.
- `native-*.db` is a consistent pre-import native restore point.

These files contain private user data. Do not attach them to diagnostics or reports. The returned report exposes only their file names, counts, and issue categories; it contains no source path or user text.

All selected rows are imported in one native transaction. Cancellation, size-limit failure, destination failure, or a key conflict rolls back transcripts, vocabulary, snippets, source registration, and ID mappings together. The source database and its WAL are never modified.

Native schema 2 adds `data_import_sources` and `data_import_map`. A source ID is the SHA-256 digest of a versioned label plus the normalized absolute source path; the raw path is not stored. Mappings use source ID + legacy table + legacy row ID. Re-importing the same source therefore leaves previously imported native rows unchanged and adds only newly observed legacy IDs. Rows are not merged by transcript text, vocabulary text, or snippet name. A native primary-key collision aborts the import instead of overwriting an unrelated row. Moving or copying a legacy database to a different path deliberately creates a distinct source identity.

Legacy timestamps with `Z` or an explicit offset are converted to UTC. Naive legacy timestamps are interpreted in the local time zone explicitly supplied by the caller (`TimeZoneInfo.Local` by default), then converted to UTC. Invalid and nonexistent local times are skipped and counted.

File-backed transcript rows are skipped even if they contain preview text. The importer never opens `file_path`, never traverses a path from database content, and never substitutes `content_preview` for full content. Null/empty content, malformed timestamps/rows, and unknown record types are skipped and counted. After the immutable backup is complete, a separate length-only query pass uses direct SQLite `octet_length(column)` projections for every selected field. Only after that complete pass succeeds can raw-value queries run. This reserves an all-field budget for IDs, types, text, timestamps, vocabulary profiles, snippet fields, and path/preview metadata on skipped rows without casting/projecting the full value first. Defaults are 100,000 rows per selected category, 8 MiB per field, 256 MiB across selected/inspected row fields, and 1 GiB for the complete source database plus WAL/SHM and resulting backup page count. Callers may choose lower positive limits.

Compatible legacy preference migration is available only through the explicit
App review flow. It captures an immutable private snapshot, starts every item
unchecked, keeps saved license selection separate, and requires explicit
shortcut/conflict/history acknowledgements. The prepared transaction uses the
existing native backup and license preparation, then reloads affected local
consumers before writes or recording are restored. An uncertain commit or failed
reload remains blocked until an explicit read-only reload succeeds; no import
transaction is replayed. Legacy privacy/archiving, cleanup, provider/model/
language, microphone, paths, startup/integrations, wake/insertion, cloud
consent, credentials, and activation booleans remain outside the native transfer
contract.

## Native JSON export

`ExportAsync` creates a fresh JSON file with exclusive creation and never overwrites an existing path or the native database. It takes a consistent SQLite read transaction and exports every selected history row, without the interactive 100/1,000-row list cap. JSON is flushed with cancellation checks whenever pending output reaches the configured threshold (64 KiB maximum); a callback failure or write failure removes only the incomplete newly-created file.

The version 1 document has top-level `schema` (`"whisperdesk-native-data"`), integer `version`, UTC `exportedUtc`, and `categories` (an array containing the explicitly selected category names). It includes only the selected category properties:

- `history`: objects with string `id`, `text`, `createdUtc`, and `providerId`;
- `vocabulary`: objects with string `profile`, `spoken`, and `replacement`;
- `snippets`: objects with string `name` and `content`;
- `settings`: an object containing only valid, eligible values. The JSON property names and types are `hotkeyEnabled` (boolean), `historyRetentionDays` (integer 1–36,500), `activeVocabularyProfile` (bounded non-empty string), `microphoneId` (bounded non-empty string), and, when the complete VAD setting group is valid, `vadEnabled` and `vadAutoStop` (booleans) plus `vadTrailingSilenceMs` (integer).

Malformed or out-of-range values are omitted. Arbitrary settings, runtime/model paths, hashes, provider credentials, license state, cloud consent, audio, and diagnostics are never exported. Cancellation or write failure removes the incomplete newly-created JSON file.

## Native JSON restore

Restore copies the explicitly selected export into the app's private `Backups` directory and holds that snapshot stable through preview, confirmation, and import. The bounded JSON reader validates schema/version, declared categories, exact row fields and types, UTC timestamps, safe settings, duplicate keys, and limits before changing the native database. Limits are 1 GiB source bytes, 100,000 rows per category, 8 MiB decoded field bytes, 256 MiB total decoded payload, and a 48 MiB maximum raw JSON token. Unsupported files are rejected. The original export is not changed.

After explicit category confirmation, the service saves a SQLite backup of native data and merges selected categories in one transaction. It preserves existing rows and settings outside the selection. Identical history IDs are skipped; an ID with different text, timestamp, or provider aborts the whole restore without overwriting it. The export's SHA-256 identifies the source, and vocabulary/snippet row ordinals preserve intentional duplicate rows in that file while preventing duplicates on repeat restore of the **same file**. A later deletion of a mapped entry is recovered; an edited mapped entry is an explicit conflict. A separately generated export has a different identity and may add vocabulary or snippet copies because version 1 omits their native row IDs.

Only the exported safe settings are eligible, and they replace current values only when the separate native-preferences category is checked. The app drains pending edits before restore. After preferences are committed, recording stays paused until WhisperDesk is exited and reopened so live controls cannot use stale values. If SQLite's commit or rollback outcome cannot be confirmed, recording remains paused and no automatic retry occurs; the user must restart and inspect local data. Private source/native backup file names appear in the completion report, without transcript text or secrets.

## Core integration API

```csharp
var transfer = new NativeDataTransfer(appPaths);
var preview = await transfer.PreviewLegacyAsync(sourcePath, cancellationToken);

var import = await transfer.ImportLegacyAsync(
    sourcePath,
    new LegacyImportOptions
    {
        Categories = DataTransferCategories.History |
                     DataTransferCategories.Vocabulary |
                     DataTransferCategories.Snippets,
        LegacyLocalTimeZone = TimeZoneInfo.Local,
        ProgressCallback = OnProgressAsync
    },
    cancellationToken);

var export = await transfer.ExportAsync(
    newJsonPath,
    new NativeExportOptions
    {
        Categories = DataTransferCategories.All,
        FlushThresholdBytes = 64 * 1024
    },
    cancellationToken);

await using var plan = await transfer.PrepareNativeRestoreAsync(selectedJsonPath, cancellationToken);
// Show plan.Preview and confirm the selected categories before the following call.
var restore = await transfer.RestoreNativeAsync(plan, DataTransferCategories.All, cancellationToken);
```

The Restore screen previews counts and selected categories before confirmation, keeps backup paths private, and reports the committed counts. The legacy SQLite import remains a separate flow with its own exclusions and preference review.
