# Offline license verification

WhisperDesk Core contains a pure, injected verifier for legacy-compatible v2
license codes. It does not activate licenses, persist entitlement, read device
identifiers, contact a service, or contain the production public key. A later
application integration must inject the existing production Ed25519 public key,
the local calendar date, and a separately obtained current-device fingerprint.

## Trust and result model

`OfflineLicenseVerifier` imports an injected Ed25519 public PEM with NSec's
`SignatureAlgorithm.Ed25519` and `KeyBlobFormat.PkixPublicKeyText`. It verifies
the exact signed JSON bytes before parsing any fields. Only `ValidBound` grants
entitlement. An authenticated unbound code is `NeedsActivation`; it is never an
offline activation success.

The complete status set is `Malformed`, `InvalidSignature`,
`CryptoUnavailable`, `UnsupportedVersion`, `NeedsMigration`, `Expired`,
`WrongDevice`, `NeedsActivation`, and `ValidBound`. Verified, schema-valid v2
results may expose only license type, expiry, and seat count. Result diagnostics
never include the original code, email, signed payload, public key, device hash,
or current fingerprint.

`CryptoUnavailable` is deliberately distinct from `InvalidSignature`. It covers
public-key import and cryptographic/native-library setup failures; malformed
framing is still `Malformed` when verification was never attempted.

## Framing and schema

The original input is limited to 8,192 UTF-16 code units. ASCII space, tab, CR,
and LF are the only ignored formatting whitespace. The verifier considers at
most the raw URL-safe-base64 candidate and one exact eight-data-character grouped
candidate. Positional separators are removed without deleting meaningful `-`
data characters. Padded and correctly unpadded outer base64 are canonicalized
strictly, including padding placement and unused-bit checks.

The decoded envelope splits at its final ASCII period. The signed JSON is at
most 4,096 bytes and the inner signature is canonical standard base64 decoding
to exactly 64 bytes. JSON is strict UTF-8, an object, duplicate-free (including
escaped-equivalent names), comment-free, trailing-comma-free, and limited to a
maximum depth of eight.

Missing versions and integer versions below 2 require migration. Integer
versions above 2 are unsupported. Version 2 accepts only required `v`, `email`,
`issued`, `type`, and `max_devices`, plus optional `expires` and `device`.
Dates use exact `yyyy-MM-dd`; `type` is exactly `lifetime` or `subscription`;
`max_devices` is a positive Int32; and a present device is exactly 64 lowercase
ASCII hex characters. Subscriptions require expiry, while an explicit lifetime
expiry is honored. A code is valid throughout its local expiry date and expires
only when the injected local date is later. Expiry precedes binding status.

## Compatible fingerprint formatting

`LegacyDeviceFingerprint.Format` is also pure. Callers inject separate read
success flags and raw component strings. Successful empty values remain present;
values are not trimmed or case-normalized. Complete component strings are sorted
ordinally, joined with `|`, UTF-8 encoded, SHA-256 hashed, and returned as 64
lowercase hex characters. Only when no component contributes does the formatter
use the injected `fallback:{hostname}:{username}` string. It performs no registry,
host-name, user-name, or other machine reads.

## Dependencies and non-goals

The Core project pins `NSec.Cryptography` 26.4.0 and `libsodium` 1.0.22. NSec's
declared compatible range is `[1.0.22, 1.0.23)`. License and attribution text is
recorded in `THIRD_PARTY_NOTICES_OFFLINE_LICENSING.md`.

This slice does not prove or implement production activation, binding service
authorization, revocation, durable storage, trials, production trust-root wiring,
real-device acquisition, MSIX deployment, or live desktop behavior.
