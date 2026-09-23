# Engine protocol v1

Status: initial implementation contract, 2026-09-08. Local .NET callers use the same typed records as companion-process messages. No TCP service is needed.

## Identity and privacy

Every transcription has a UUID session ID. A provider advertises ID, display name, local/cloud destination, streaming capability, vocabulary-hint support and languages. Only English is requested initially. Local is the default policy. A cloud provider must be rejected unless that session carries explicit provider-specific consent; no exception can silently change destination.

## Requests

`TranscriptionRequest`: sessionId, audioPath (absolute local PCM16 mono 16-kHz WAV), language (`en`), optional vocabulary strings. No provider receives clipboard or screen context implicitly. Audio belongs to the session; the capture service cleans its temporary file after successful history persistence or cancellation. An error preserves it only for the current recovery session, not permanent retention.

`TranscribeAsync(request, cancellationToken)`: one terminal result or exception. Result has sessionId, text, providerId, elapsedMs. Future partial events contain the same sessionId, increasing sequence, text and isFinal; callers ignore obsolete-session events. Non-streaming providers must advertise false and never simulate streaming partials.

`ProviderSettings`: executablePath, modelPath, expectedModelSha256, threadCount. Model hash is checked before activation; local development paths are explicit. Model acquisition is separate from inference. The adapter uses process argument arrays (no shell), drains stdout/stderr, checks exit status, bounds diagnostic output without raw audio, and terminates the process tree on cancellation.

## Session lifecycle

Idle -> Recording -> Transcribing -> Completed; Recording/Transcribing -> Cancelling -> Idle; start/stop/capture/provider failures -> Error. A new session may start from Idle/Completed/Error only. Never run two microphone sessions. Cancellation invalidates the session before waiting on provider shutdown. A late completion cannot insert text or create a successful history record. UI updates dispatch onto the UI thread. All await paths release session locks; do not block a UI thread on process exit.

## Companion process transport

Task 6c implements the private local Windows host below. Capabilities/health RPCs
from the earlier design remain future work and are not advertised or accepted.
CLI child-process adapters remain final-only and use the reviewed owned lifetime.

The parent creates a random `whisperdesk-<32 hex>` pipe before launching its owned
child. Creation uses the current SID's protected ACL, first-instance and explicit
`PIPE_REJECT_REMOTE_CLIENTS`, without inherited handles. Before sending any greeting,
model or audio, the parent checks the client's PID against its exact owned process.
The child checks the server PID against its parent before reading. Failed identity
checks dispose the owned job. Connection plus greeting has a five-second deadline;
cancellation/shutdown has a two-second cooperative deadline followed by job closure
and the reviewed owned-process cleanup/drain bound.

UTF-8 JSONL frames end with LF, without BOM. Maximum frame size is 1,048,576 bytes
excluding LF, enforced before decode/parse, including unterminated frames. Maximum
depth is 16. Invalid UTF-8/Unicode, duplicate decoded keys (including escaped aliases),
missing/unknown fields, floats where integers are required, overflow, wrong versions
and invalid states fail closed. Both parsers consume `tests/fixtures/speech-wire.json`.

Every envelope has exactly `version`, `requestId`, `sessionId`, `type`, `payload`.
`version` is integer 1. Request IDs are positive signed-64-bit integers starting at
1 and increasing by exactly one per connection. Replies echo the ID; events from
one request share it. Session IDs are null for host messages and otherwise nonzero
UUIDs encoded as 32 lowercase hex characters. Replies echo them exactly. The host
retains at most 1,024 used session IDs and rejects reuse/exhaustion; a fresh host is
required after exhaustion. No request is automatically resent.

| Request | Exact payload fields | Replies |
| --- | --- | --- |
| `hello` | `{}` | `helloAck {runtimeArchive, actualBackend:null}` |
| `load` | `{modelPath, sha256, bytes, device}` | `loaded {reused, device, actualBackend:null}` |
| `start` | `{}` | `started {}` |
| `audio` | `{sequence, sampleOffset, pcm}` | zero or more `partial {text}`, then `ack {sequence, sampleOffset}` |
| `end` | `{totalSamples}` | zero or more `partial {text}`, one `final {text}`, then `finished {totalSamples}` |
| `cancel` | `{}` | `cancelled {}` |
| `shutdown` | `{}` | `bye {}` and process exit |

`modelPath` is an explicit absolute path, at most 32,767 UTF-8 bytes. `sha256` is
64 lowercase hex characters; `bytes` is 1..Int64.MaxValue; `device` is -1 (CPU
request) or 0..32 (GPU index request). Archive identity is a nonempty selected
runtime label of at most 128 UTF-8 bytes. Neither label nor device request proves
actual selection; the ABI has no actual-backend identity, so it remains null.
The unchanged engine independently verifies the digest and size on its locked
model handle before load. Identical idle configuration reuses the recognizer;
changed configuration recreates it on the sole SDK owner thread. Runtime changes
require a new provider/host. Overlapping sessions or load while active are rejected.

PCM is canonical base64 for 1..1,280 signed little-endian PCM16 mono 16-kHz samples
(2..2,560 bytes). Sequence and offset start at zero and must be contiguous. Ack
offset is the total accepted samples after that frame. The cap is 28,800,000 samples
(30 minutes); `end` must match the exact nonzero accepted total. An input producer
failure never sends `end`. The sender permits one unacknowledged frame; the native
loop has no application request queue. Pipe buffers are 8 KiB per direction and
the reader buffers at most one bounded frame plus 4 KiB. The managed revision
channel has capacity one, propagating consumer pressure to frame production.

Each text is a complete replacement hypothesis, at most 131,072 UTF-8 bytes, and
may repeat or revise the preceding text. Final acceptance waits for a correlated
`finished` confirming the total and rejects duplicate finals/intervening partials.
Cancellation guards every accepted revision; stale correlations fail closed.
All SDK calls/destruction run on one native thread. Cooperative cancel can wait
behind an SDK call; owned process termination supplies its hard deadline.

Errors contain exactly `{code}`: `model_missing`, `model_hash_mismatch`,
`runtime_missing`, `provider_failed` or `protocol_error`. Parser/SDK output, paths
and arguments are never forwarded. Bad framing without a trustworthy envelope
closes the connection. Protocol/SDK failure retires the host. Cancellation also
retires it after cooperative shutdown or the deadline. Only the next explicit
session starts a fresh host, without resending old audio or falling back to cloud.

## Error contract

Distinguish model_missing, model_hash_mismatch, runtime_missing, audio_invalid, microphone_unavailable, provider_failed, cancelled and privacy_denied. User messages suggest explicit local retry or settings; no hidden cloud upload. Diagnostic export excludes audio/transcript/clipboard/credentials by default. Log identifiers and error category, not full process arguments or transcript output.

## Acceptance

Verify wrong hashes reject before recognizer creation; cancellation stops owned
work and suppresses stale success; nonzero exit is failure; overlapping sessions
are rejected; final session IDs match requests. The bridge has synthetic CPU
acceptance only. Capture/GUI integration, benchmark replacement and Store/release
gates remain separate work.
