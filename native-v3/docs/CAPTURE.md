# Canonical capture spool

`WhisperDesk.Core.CaptureSpool` is the shared capture boundary used by the native
App's AudioGraph adapter. It owns one session-specific WAV and converts/copies each
borrowed callback buffer synchronously; the callback never waits for the disk
writer, transcription consumer, or UI.

## Adapter API and lifetime

1. Create one spool with
   `CaptureSpool.CreateAsync(sessionId, validatedLocalSessionDirectory)`. The
   session GUID must be nonempty and the directory must already exist on a local
   drive. UNC/network paths and any reparse point in the directory chain are
   rejected from handle metadata. Creation holds pinned directory-chain handles,
   then exclusively creates a random
   `capture-{session}-{random}.wav`; no existing path is overwritten.
2. In the AudioGraph callback, call
   `Append(sessionId, ReadOnlySpan<float>)`. The call rejects non-finite samples,
   converts finite samples to canonical PCM16 little-endian, and owns its copy
   before returning. `Append(sessionId, ReadOnlySpan<byte>)` is available when an
   upstream component already owns canonical PCM16 bytes. Every frame must have
   1 through 1,280 whole samples.
3. Pass the sole `ReadFramesAsync(providerToken)` enumerable directly to
   `IStreamingTranscriptionProvider.StreamAsync`. It reads committed bytes from
   the stable owned file identity and never buffers behind the consumer. It does
   not emit clean EOF while capture is live.
4. On normal recording stop, await `StopAsync(token)`. Stop rejects further
   appends, drains every admitted frame once, finalizes the WAV, and publishes
   clean reader EOF only for a nonempty `Complete` result. The token covers the
   drain wait: cancellation makes the whole capture `Cancelled` and interrupts
   cancellable pending work.
5. On AudioGraph, provider, or app failure, call `CancelAsync()` and await the
   shared `Completion` before reporting the session finished. Reader-token
   cancellation also cancels the whole capture. A cancelled, overflowed, or
   failed reader may first deliver bytes that were already committed, but it
   always ends with a sanitized `CaptureException`, never clean prefix EOF.
6. Dispose the spool after the provider and capture tasks have converged.
   Disposal shares terminal completion, waits for an actual in-flight disk read,
   and releases handles; it does not delete the artifact. A consumer abandoned
   while suspended at a yielded frame cannot hold disposal open, and a later
   `MoveNextAsync` receives a typed sealed error without touching the closed
   handle. A provider's linked token cancelled in `finally` after natural EOF
   cannot change an already-published `Complete` result.

`Artifact` and `CaptureResult.Artifact` contain the full physical path plus
volume serial and file index. `CaptureResult` separately reports `Outcome`,
accepted and committed sample counts, `IsReadableWav`, and an optional typed
error. Failed/incomplete artifacts are retained for explicit caller policy; the
spool never deletes an arbitrary path. Open `CanonicalWav` for an explicit retry
only after disposing the spool, when its stable ownership/share guard has been
released.

If exclusive creation succeeds but setup then fails, `CreateAsync` throws a
sanitized `CaptureException`. `FailureResult` contains a handle-verified retained
artifact with zero accepted/committed samples and `IsReadableWav == false`. It is
diagnostic state, not retry eligibility. If Windows cannot provide identity for
the newly created handle, `UnverifiedArtifact` exposes only the attempted retained
path; callers must not use that unverified record to authorize automatic cleanup
or retry. Neither path is placed in the exception message.

The directory lease's missing delete sharing blocks ordinary rename/delete while
creation is in progress, but it is not treated as proof against every possible
reparse mutation. Before any header/audio write, the spool derives identity from
the created writer handle, verifies its local parent and volume against the pinned
directory, and verifies the once-opened reader handle names that same file.

## Canonical and bounded behavior

- Format: signed PCM16 little-endian, mono, 16,000 Hz, standard 44-byte WAV
  header.
- Float conversion: reject NaN/infinity; clamp finite values to `[-1,+1]`;
  multiply by 32,768; round midpoint away from zero; clamp the integer to
  `[-32768,32767]`.
- Maximum frame: 1,280 samples / 2,560 PCM bytes.
- Maximum capture: 28,800,000 samples / 57,600,000 PCM bytes (30 minutes), plus
  the 44-byte WAV header.
- Admission: one bounded channel, default capacity 32, and one ordered writer.
  Full admission is `QueueOverflow`; it seals the incomplete session rather than
  dropping audio.
- Maximum queued/cursor PCM storage at default settings: 32 admitted frames + 1
  writer-current frame + 1 reader-current frame = 34 frames / 87,040 bytes. A
  callback's temporary float input and the converter's synchronous output copy
  are outside this spool-retained bound. File storage grows only to the fixed
  capture cap.

The operating system may not forcibly cancel a broken kernel I/O operation or
arbitrary consumer code. The spool passes cancellation into its explicit-offset
asynchronous reads and writes and cancels every cancellable queue, hook,
notification, and reader wait it owns; disposal does not release a handle while
one of its tracked disk reads is active.

## App integration (Task 6d2)

`LiveRecorderCoordinator` owns one source/spool operation and at most one retained
recovery. `IRecorderSource` is the test seam used by both the Windows AudioGraph
adapter and synthetic fixtures. `RecorderRequest` copies the selected profile's
entries and freezes configuration before any await. `RecordingId` remains the
artifact/history identity; every explicit provider retry gets a fresh `AttemptId`
GUID because the warm native host rejects reused protocol session IDs.

`AudioGraphRecorderSource` requests and verifies float mono 16 kHz on the graph,
input and frame-output nodes, selects the exact requested microphone and never
creates a speaker-output node. `QuantumStarted` synchronously obtains and disposes
the frame; `AudioFrameExtraction` uses C#/WinRT
`reference.As<IMemoryBufferByteAccess>()`, read locking, valid `AudioBuffer.Length`,
alignment/capacity checks and finite samples. Buffer/reference lifetimes end before
the callback returns. The coordinator splits each actual quantum into at most
1,280-sample frames and sends them only to the reviewed spool. No per-frame task,
dispatcher enqueue, disk wait or model wait occurs in this callback.

The app polls immutable revisioned snapshots at 10 Hz. The HUD retains only 28
amplitude values; amplitudes advance only from accepted samples. Starting is
busy, Listening means graph start succeeded, and partials replace hypotheses.
On normal Stop, source callback admission stops and graph resources are disposed,
then the spool seals/drains. Streaming final text is accepted only after provider
completion and successful capture. CLI/final-only work opens the WAV only after
spool disposal. Source/device/read/write/overflow/engine failures converge through
the same owned operation; no second click is needed to stop capture.

Cancellation invalidates ownership before awaited teardown. Concurrent Stop,
Cancel and close share completion; simultaneous discard calls share a cleanup
attempt. A later explicit discard can retry a sharing conflict. Shutdown waits
known operations and does not abandon source/spool tasks. A failed readable prefix
remains INCOMPLETE until explicit retry; creation failures with zero samples are
never retryable. An unverified creation record is never passed to cleanup.

`CaptureArtifactCleanup.Delete` pins the directory chain, acquires an exclusive
delete-rights handle without following a final reparse point, verifies final path,
volume/file index and one hard link, then applies `FileDispositionInfo` to that
same handle. No path-based `File.Delete`, recursive sweep, wildcard or
check-then-delete occurs. Retry holds a verified read handle plus directory lease
through the provider's WAV operation. Failed identity/sharing checks preserve the
file. Disk cleanup and retry are local to the exact retained artifact.

`RecorderProviderCache` is App-owned and used only under the recorder/configuration
gate. Identical configuration retains the native provider across recordings;
idle configuration replacement and terminal shutdown dispose the old provider.
Validation is a separate side-effect-free method. Runtime provenance is a
user-configured marker; requested CPU/GPU selection never claims an actual backend.

Synthetic tests ran the actual WinRT frame/reference extraction on Windows and
one synthetic WAV through the new coordinator/spool/private CPU bridge. They do
not prove microphone quality, device-loss handling on hardware, desktop focus,
multi-monitor DPI, accessibility, Store readiness, or hard OS teardown deadlines.

Frame admission and source-fault notification have separate lifetimes. Stop
closes frame admission; graph/device faults remain latched through source
teardown, and the coordinator reconciles that latch only after disposal. Once
teardown closes the notification lifetime, stale callbacks cannot alter results.

Shutdown records artifact disposition independently from whether history was
saved. Healthy active/Starting close cancels and discards its artifact; explicit
Discard remains deletion authorization if an earlier sharing conflict prevented
cleanup. Close retries that exact verified artifact after the conflict ends.
Real capture/engine/storage failures remain recovery unless the user explicitly
discarded them or a later retry saved them. Failed cleanup is returned in the
terminal snapshot and shown in an acknowledgement before the main window closes.
