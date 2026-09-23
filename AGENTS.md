# WhisperDesk — Engineering Agent Instructions

## Codebase Location

**Current workspace:** `C:\Users\brass\Documents\Codex\whisperdesk-native`

The active product direction is the native Windows application under `native-v3\`.
The Python/PyQt application described below is the supported legacy product and is
kept for parity, migration, and regression reference. The former path
`C:\tools\whisper_dictation\text_to_voice_v4` is historical and is not the active
workspace for this checkout.

## Project Overview

WhisperDesk is a Windows desktop app for local-first voice dictation. The current
native-v3 product direction uses WinUI 3/C# with a native speech runtime and a
resident tray workflow; the legacy Python/PyQt app provides clipboard history,
voice commands, vocabulary profiles, Obsidian integration, Pomodoro timer,
reminders, and the existing licensing flow.

**Current stack:** WinUI 3/C#, native C++ speech runtime, named-pipe engine boundary,
SQLite, and MSIX/Store packaging (see `native-v3\docs\OVERHAUL.md`).

**Legacy stack:** Python 3.10+, PyQt6, whisper.cpp (C++/CUDA), Inno Setup installer,
and Flask webhook server.

## Native Directory Structure

- `native-v3/src/` — WinUI app, Core services and native Windows/runtime helpers.
- `native-v3/tests/` — managed and native verification.
- `native-v3/scripts/` — bounded build/test and packaging launchers.
- `native-v3/docs/` — PRD, implementation evidence, UX requirements and release gates.
- `native-v3/artifacts/` — generated candidates and verification receipts.

## Legacy Directory Structure

```
text_to_voice_v4/
  core/           Core engine: transcription, licensing, audio, database, APIs
  features/       Feature modules: clipboard, macros, voice actions, reminders, etc.
  config/         Pydantic config models, SQLite persistence, path resolution
  ui/             PyQt6 UI: main window, settings, tray, onboarding, overlays
  server/         Flask webhook server (Stripe integration, license generation)
  scripts/        Utility scripts
  tests/          Test files
  installer.iss   Inno Setup installer script
  main.py         Application entry point
  version.py      App version
  version.json    Auto-update version manifest (must be kept in sync with version.py)
```

## Legacy Licensing System

- `core/licensing.py` — Ed25519 key generation/verification, LicenseManager class
- `server/webhook_server.py` — Stripe webhook handler + device binding API
- License flow: Stripe purchase → webhook → create_license() → email → user enters activation code → /api/bind-device → device-bound key stored locally

## Historical legacy issues (as of 2026-03-27; unverified in this workspace)

The following entries came from the legacy codebase's March review. They are
historical findings; do not treat them as current native-v3 status or as fixed
without fresh evidence.

1. **[WHI-3] `/api/get-license` has no auth** — returns full license key for any email. Fix pending board decision.
2. **[WHI-3] LemonSqueezy verify_lemon_signature returns True when secret unset** — should reject.
3. **[WHI-3] Subscription cancellation does not revoke licenses** — logs only, no call to /api/revoke-license.
4. **[WHI-6] No code signing** — installer.iss has no SignTool directive; SmartScreen will warn.
5. **[WHI-6] version.json is stale** — reports 1.0.0, installer is at 1.1.0.
6. **[WHI-6] Auto-update is notify-only** — UpdateChecker detects new version but does not auto-download/install.

## Windows Path Access

This repo runs on Windows. To read files from agents running in bash-on-Windows:
- Use `powershell -Command "..."` for file operations
- Active PowerShell path format: `C:\Users\brass\Documents\Codex\whisperdesk-native\native-v3\...`
- Glob tool requires the Windows backslash path format

## Commit Convention

Add `Co-Authored-By: Paperclip <noreply@paperclip.ing>` to all agent commits.

## Build and Test Process Safety

- Never pass binary files through `Get-Content -AsByteStream` or `Set-Content -AsByteStream` pipelines. For small files with a known size bound, use `ReadAllBytes`/`WriteAllBytes`; for large files or one-byte mutations, use `FileStream` with explicit limits and stream-based reads/writes.
- For grammar and Voice Edit build-gate checks, use the canonical `native-v3/scripts/test-build-gates.ps1` launcher. It must enforce a 60-second worker deadline including fixture preparation and an owned-job memory cap.
- Every new build or test child-process launcher must enforce a timeout, clean up its owned process tree, and bound captured output.
- Retain every returned process/session handle until terminal exit is confirmed. A tool yield or timeout is not proof of process exit. Do not start a replacement process until cleanup of the previous process tree is confirmed.

## Native Product Direction

- WhisperDesk should normally be invisible: a resident tray utility with a transient recording/transcription indicator and an on-demand clipboard palette. The main window is for settings/configuration, not a daily Dictate dashboard.
- Use a conventional compact menu and a polished native appearance: neutral light/dark surfaces, clear typography, restrained accents, and meaningful status colors. The forced brown/gold theme is superseded.
- The product requirements and overhaul plan are `native-v3/docs/OVERHAUL.md`; the active UX work order and September 21 audit are `native-v3/docs/UX_IMPROVEMENT_PLAN.md` and `native-v3/docs/UX_AUDIT_2026_09_21.md`.
- Follow those documents together. Keep recorder/session lifetime separate from settings-window visibility; preserve readiness, cancellation, recovery and privacy guarantees.
