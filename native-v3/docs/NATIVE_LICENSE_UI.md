# Native offline-license Settings controls

## Scope

The native Settings page exposes three deliberate local actions: check the saved native copy, save an already device-bound code, and remove only the native saved copy after confirmation. It does not activate a code, look up an email address, import a legacy license, manage a server seat, revoke or reset a license, or enforce licensing against preview dictation.

The code field is concealed, limited to 8,192 UTF-16 code units, never filled from storage, passed to the store exactly as entered, and cleared after a save attempt, explicit cancellation, navigation away from Settings, and shutdown. These controls make no claim that managed memory has been erased.

## Trust root and local workflow

Production composition uses this Ed25519 SPKI public key only:

```text
-----BEGIN PUBLIC KEY-----
MCowBQYDK2VwAyEAMUgNp15OVwOZySe4UEAzYQPryPQiyBBFxrLA9ApZBdM=
-----END PUBLIC KEY-----
```

Its 44-byte SPKI SHA-256 is `7cc613af7b7ddbc1025d3b56e74a05fddfa8445f87db92512ef1ebf5d9b9580d`. The adopted implementation brief records that this value was compared with `core/licensing.py` lines 43–52 and `landing-page/src/lib/license.ts` lines 174–177. Actual issued-key compatibility and rotation remain unaccepted live gates. No private key is read or wired into production.

The controller delegates verification, acquisition, protection, persistence, and their mutation boundary to `NativeLicenseStore`. Construction is inert: it does not acquire device identity, invoke Windows data protection, initialize storage, or read a license. There is no startup, navigation, timer, or refresh-triggered check and no automatic retry of fingerprint acquisition.

## Coordination and cancellation

`NativeLicenseOperations` is confined to the caller/UI synchronization context. Its getters, admission predicate, confirmation callback, and completion cleanup must be called on that context. Only the real store call runs on a background worker. The controller shares the existing UI data gate and terminal lifetime; it owns neither and never disposes them.

An admitted operation retains its lifetime lease and, after acquisition, its data gate until the actual store worker completes. Cancel requests only the active operation token. It does not detach a worker, release shared ownership early, promise rollback, or impose a hard deadline. A save or delete already handed to storage may complete after cancellation. Shutdown first closes terminal admission, requests cancellation, suppresses late UI results, and drains the real worker before teardown completes.

The visible result is a point-in-time local status, not a cached entitlement grant and not authority for recording or app access. A storage result marked uncertain directs the user to run an explicit check and does not claim rollback.

## Live acceptance still required

- Windows DPAPI behavior with an actual native profile and packaged identity.
- Real issued and rotated license compatibility, including customer activation performed outside this preview.
- Keyboard, focus, text-scaling, screen-reader, and removal-dialog behavior in the packaged native UI.
- Cancellation races during the confirmation dialog and each shutdown phase.
- Coexistence with active recording, model, diagnostic, retention, import, and export workflows.
- MSIX packaging, signing, Microsoft Store policy, installation, update, and removal behavior.

Core tests use only synthetic keys and in-memory acquisition, protector, and persistence seams. An App compile proves type and XAML integration only; it does not satisfy any live acceptance item above.
