# Microphone device changes

September 21, 2026. The resident session now owns microphone inventory notifications.
Connecting, removing, enabling or renaming a capture device requests a fresh list
without opening Settings, polling while idle or creating an audio capture source.
The settings microphone selector and recorder readiness consume that same state.

`MicrophoneInventoryObserver` keeps one enumeration in flight. Device events coalesce
into a revision; superseded results are discarded before dispatcher publication.
Published device collections are detached, read-only snapshots. Enumeration failure
retains the previous list for display but disables new recording admission until a
successful check. A stopped/aborted watcher reports failure; explicit Refresh retries
notification registration without an automatic restart loop.

The saved microphone ID is never changed by a background notification. Removing the
selected device makes it unavailable; reconnecting that same device restores its
selection. An unrelated/default device does not replace it. The existing first-time
default recommendation still runs only during startup or explicit Refresh through
the normal settings save path. Already captured recording inputs stay unchanged.
`AudioGraphRecorderSource` continues to handle an active device failure itself.

Shutdown closes publication admission, detaches notifications, cancels enumeration
and drains its worker before retiring resources. Queued callbacks cannot repopulate
closed state. Notification-stop failures are returned asynchronously so they cannot
prevent recorder shutdown or independent provider/tray/input cleanup from starting.
Windows watcher Stop is asynchronous; the adapter detaches handlers as described in
the [DeviceWatcher documentation](https://learn.microsoft.com/en-us/uwp/api/windows.devices.enumeration.devicewatcher).

## Verification

Run `native-v3/scripts/test-ux-preview.ps1 -Mode MicrophoneTests` for the bounded
observer, resident-session and recording-state checks. It uses the shared runner
lock, 180-second deadline, 1-GiB job ceiling and cleanup receipt.

The focused suite passed 24 tests, none skipped, in
`artifacts/utility-verification/78db6fb0eded468482e0b6709d2dbe54`, peak 382.1 MiB,
confirmed cleanup. Tests cover event bursts, stale completion, dispatcher-only
publication, failure/recovery, watcher restart, shutdown during enumeration, late
callbacks, cleanup failure and saved/captured selection stability across reconnect.
The session integration creates no recorder source.

The native App build and candidate closure passed in
`artifacts/utility-verification/849d45e0f9d341f4afa4265ae64820a0`, with zero build
warnings/errors and confirmed cleanup. Build peak was 414.5 MiB; closure verification
peaked at 13.7 MiB. The separate, unlaunched candidate is
`artifacts/ux-readiness/build-b9b60b41befb4e7ba699edab69fb4d82`.
Sol reviewed the event/lifetime implementation; identified cleanup and failure-message
issues were fixed, and the follow-up review had no actionable findings.

Physical device acceptance remains open: unplug/reconnect the saved microphone while
idle, attach an unrelated microphone, repeat while recording and confirm the existing
failure/recovery behavior, then exit during device changes. Check hidden Settings,
tray start admission and microphone selection without manually refreshing. Synthetic
notification tests and compilation do not prove actual hardware behavior.

The user's existing candidate `build-25476cf8ee10468da762e10700251d91` remains unchanged
and does not include this feature.
