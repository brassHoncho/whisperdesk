# Manual transcript history cleanup

WhisperDesk's Privacy page offers one-time deletion of transcript history older
than an explicitly selected number of elapsed 24-hour days. **Keep all history**
is the default. The age choice is reset after every settled attempt and is not
saved as a preference. Future transcript history continues to be kept.

## Implemented boundary

- A raw whole-day value from 1 through 36,500 is required before Preview is
  enabled. Only one through five ASCII digits are accepted; empty, whitespace,
  signs, decimals, exponents, separators, letters, non-ASCII digits, longer
  input and out-of-range values are rejected without trimming or coercion.
- The existing terminal-operation lease, data-operation admission, vocabulary
  freeze, pending settings/snippet/vocabulary drain, UI data gate, cancellation
  source, and End path are used for the entire preview/dialog/apply lifetime.
- Core preview and apply each run in one awaited off-UI worker. That worker uses
  the existing UI data gate, rechecks terminal/cancellation admission after the
  gate, and releases it before returning to the UI.
- The confirmation uses the exact immutable Core preview object. It displays the
  fixed UTC cutoff, complete candidate count, unusable-metadata count, preserved
  data categories, irreversible-action warning, and secure-erasure limitation.
- Only a complete `Ready` preview with a positive candidate count can be applied.
  Zero candidates and incomplete/limit-exceeded previews never open destructive
  confirmation.
- Apply receives the same opaque preview once. A returned committed or unknown
  Core result wins over a late cancellation request. Committed results display
  actual deleted, missing, and changed counts before History refresh is attempted.
- An unknown outcome is never retried automatically. After the cleanup operation
  fully ends, Privacy exposes an explicit read-only **Refresh and view History**
  action. The unknown status and null counts remain; the current, searched,
  limited History list cannot prove the prior outcome.

## UI and cancellation

Privacy uses a scrollable content area and a persistent status/Cancel footer.
During cleanup, Privacy and its Cancel remain available while age/preview/review
controls, transfers, ordinary navigation, footer items, framework Settings and
other mutating surfaces are frozen. The
owned confirmation defaults to its Close/Cancel action. Cancel requests the
existing shared token and hides only the cleanup-owned dialog; the operation is
still awaited to settlement, and a completed deletion is not described as rolled
back.

## Evidence boundary

`RetentionCleanupFlow.cs` is linked directly into the Core test assembly, so its
production ordering and decisions are tested rather than copied into a test-only
handler. Deterministic tests cover strict input, fixed time/cutoff, actionable and
non-actionable previews, drain/dialog/shutdown cancellation, exact-preview use,
commit-decision cancellation on both sides with disposable real SQLite stores,
committed/refused/unknown reporting, refresh failure, and unknown-outcome review.
The WinUI App is separately compiled for x64 Debug.

These tests and compilation do not prove visual layout, supported text scaling,
hit testing, keyboard/Escape behavior, accessibility announcements, or a real
shutdown interaction. No App launch or real-user database cleanup is part of this
evidence. Windows acceptance with synthetic data remains required.

## Deliberate limits

This is manual cleanup only. It does not persist a retention policy, read or write
`history_retention_days`, create consent/version markers, prune on startup,
upgrade, import, recording completion, or a timer, schedule future deletion,
create a backup, securely erase SQLite pages/journals/backups, alter the legacy
database, or delete recordings/recovery audio, vocabulary, snippets, settings,
or license data. Ongoing opt-in retention policy and activation remain separately
scoped product work.
