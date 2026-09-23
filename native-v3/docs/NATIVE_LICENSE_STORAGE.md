# Native protected license storage

`NativeLicenseStore` is an uncomposed Core service for storing one already-bound
offline license code in the existing native SQLite settings table. It does not
activate, bind, refresh, revoke, migrate, or choose a production public key. The
application must initialize the supplied `NativeStore` itself and must later
share one service and one `LegacyFingerprintAcquisition` instance per process.

On Windows, construct the inert service with
`NativeLicenseStore.CreateWindows(store, verifier, acquisition)`. Construction
does not initialize the database, acquire identity, call DPAPI, or read a
license. The caller supplies the approved `OfflineLicenseVerifier`, the current
local calendar date on each operation, and the approved acquisition object.

## Result and entitlement semantics

The finite statuses are `Missing`, `Verified`, `Stored`, `Removed`, `Rejected`,
`AcquisitionUnavailable`, `AcquisitionUnsupported`, `CorruptStorage`,
`ProtectionUnavailable`, `StorageUnavailable`, and `WriteUncertain`; zero is
`Invalid` and is never success. Verification details are present only for
`Verified`, `Stored`, and `Rejected`. Only a `Verified` result whose verification
is `ValidBound` is entitled. `Stored` means the protected value was persisted;
the caller must perform a later read to obtain a current entitlement decision.

Every read reloads, unprotects, reacquires the current fingerprint through
`GetSnapshot`, and verifies with that call's date. There is no code, date, or
entitlement cache. A rejected or corrupt read never writes, refreshes, deletes,
or repairs storage. Acquisition failures do not manufacture a fingerprint.

## Storage format and limits

The only key is `native_license_dpapi_v1`. Its value is
`wd-license:1:` followed by canonical padded standard Base64 of nonempty DPAPI
ciphertext. Ciphertext is limited to 65,536 bytes and the complete setting to
87,397 UTF-16 characters. Unknown versions, empty or noncanonical payloads,
whitespace, and oversized values are rejected before unprotection.

Recovered plaintext is strict UTF-8 without a BOM, NUL, or normalization. It is
limited to 24,576 bytes and 8,192 UTF-16 code units. Store preserves the exact
accepted input, including permitted verifier formatting. Protection completes
before a single parameterized setting replacement. Plaintext, fingerprints,
entitlement booleans, trial dates, and metadata are never persisted. Removal is
an explicit single-key delete; a missing row is still `Removed`.

The existing `NativeStore.GetSettingAsync` materializes a setting string before
this service can check its post-allocation bound. SQLite single-statement writes
avoid a separate plaintext or temporary-file path, but do not provide a backup
or general crash-recovery system. The existing settings export is allowlisted
and excludes the protected-license key.

## Cancellation and uncertainty

One instance-local semaphore serializes reads, stores, and removals. Cancellation
while waiting or before a mutation propagates as `OperationCanceledException`
and does not hand off a mutation. Store checks cancellation after synchronous
protection and immediately before the write; remove checks immediately before
delete. After write or delete is handed off, it is awaited with
`CancellationToken.None`. A late cancellation therefore does not discard a
successful result. Any routine exception after mutation handoff is
`WriteUncertain`; reconcile it with a later read. No hard OS or SQLite timeout,
cross-process lock, retry, background loop, or rollback claim is made. Separate
processes rely on atomic SQLite statements, and the last successful writer wins.

Recoverable read failures are `StorageUnavailable`; recoverable protection or
native-library failures are `ProtectionUnavailable`. Cancellation is not
converted into routine read/protection failure, and catastrophic runtime
failures are not converted into a success or finite availability status.

## Trust, privacy, and acceptance boundary

Windows protection uses Microsoft's `System.Security.Cryptography.ProtectedData`
10.0.12, `DataProtectionScope.CurrentUser`, empty optional entropy, and fixed
managed destination buffers. There is no `LocalMachine` mode, custom encryption,
environment-derived secret, unsafe code, or application P/Invoke. Owned
temporary managed plaintext byte arrays are zeroed in `finally`; immutable
strings, GC copies, package/OS allocations, DPAPI internals, and every crash path
cannot be claimed erased.

DPAPI protects data at rest for the Windows account. It does not defend against
hostile code already running as that account, administrators, backups or replay,
or a patched verifier. Signature, schema, device, and date verification remain
mandatory. This slice has only synthetic/injected contract coverage. It does not
prove live DPAPI or MSIX behavior, customer binding, production public-key
composition, activation, migration, trial/clock-rollback/revocation policy,
packaging, telemetry, or application startup behavior.
