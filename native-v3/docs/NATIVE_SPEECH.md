# Native speech foundation (Task 6a)

This is the development-only C++/NeMo 0.1.0 streaming foundation. Task 6c adds the
private local pipe bridge described below. It has no microphone, GUI, network
server, download, or release packaging integration.
The legacy Python application and existing .NET APIs are unchanged.

## Reusing the engine

The public interface is `native-v3/src/WhisperDesk.Speech/speech.hpp`. Compile
`speech.cpp` and `runtime.cpp` with the installed NeMo `include` directory,
C++20, Windows SDK and `bcrypt.lib`. No framework dependency is required.

The dedicated speech process must embed `speech.manifest` (UTF-8 active codepage)
and establish stdout/stderr containment **before loading the SDK**. At process
startup, call `Api::load(absolute_staged_runtime_directory)` once. This establishes
the process DLL policy: selected runtime and Windows system directories, excluding
the current directory and PATH. It rejects an already loaded NeMo/ggml runtime.
Do not add unrelated DLL search directories or preload another backend.

Construct `Engine(api, ModelSpec{absolute_model_path, trusted_expected_sha256,
trusted_expected_bytes, requested_device})`. SHA256 is checked over the complete
file through Windows CNG before recognizer creation. A read handle with only
`FILE_SHARE_READ` remains open until after recognizer destruction, denying model
write/delete access. The expected digest must come from independently trusted
metadata; computing it from an arbitrary selected file establishes no trust.

The engine is owned by one worker thread, including destruction:

1. `start(session)` starts an independent English stream. Only one is active.
   The owner should generate unique IDs so delayed transport messages cannot
   accidentally match a later session. IDs are nonempty, at most 128 bytes, and
   cannot contain NUL. Options and referenced strings outlive the SDK stream.
2. `push(Frame{session, sequence, sample_offset, pcm16le, format})` copies and
   normalizes PCM16 little-endian signed samples into float32. Format must be
   mono 16 kHz / 16 bits. Sequence and sample offset begin at zero and must be
   contiguous. Frames contain 1–1280 complete samples (at most 80 ms). An odd
   number of complete samples is valid; an odd byte count is invalid. Invalid
   frames do not advance state.
3. `pull(session)` drives the decoder and returns copied results through the
   SDK's next OK/null boundary. No callback or background SDK thread is owned
   by the wrapper. A result with `final=false` is the actual SDK partial and may
   revise or repeat the preceding partial. Empty/OK-null results are normal.
4. `finish(session)` marks end of audio, drains the final tail, requires exactly
   one terminal result, closes the stream and returns copied results. Further
   writes or a second finish are invalid. Endpointing is disabled; premature,
   duplicate or missing terminal results fail the session.
5. `cancel(session)` synchronously closes the stream at a safe boundary without
   producing a final. It preserves the warm recognizer. It cannot interrupt a
   load/decode call. A future host must queue cancellation to the owner and use
   owned process termination for a hard deadline.

SDK errors close the active stream and return fixed, sanitized wrapper errors.
Result handles are released before their stream, streams before recognizers,
and the model lock after the recognizer. The recognizer can start another
session after cancellation or a failed stream. Audio is capped at 30 minutes
per session as a provisional safety limit; transport/capture queue bounds are
the next layer's responsibility.

## Runtime lifetime and device identity

`device=-1` requests CPU; nonnegative values request a GPU index. The request is
immutable for the engine's lifetime. CUDA versus Vulkan is selected by the
binary runtime directory, not by the index. The wrapper never retries with a
different device. This ABI does not expose the actual backend, so the smoke
report records `requested_device` and `actual_backend:null`; loaded CUDA DLLs
do not by themselves establish which device performed every operation.

NeMo 0.1.0 reproduced an access violation when `FreeLibrary` unloaded its runtime
after successful stream and recognizer destruction. Consequently the loader
pins the SDK module/dependencies until **process exit**. Releasing `Api` does
not unload the binary runtime. Changing runtime builds requires a new process.
This is intentional for the dedicated companion process; it is not a library
that supports hot backend replacement. Real CPU and CUDA runs exit cleanly
with this policy and explicitly release the recognizer before completion.

## Building and synthetic acceptance

Run from the native-overhaul checkout with PowerShell 7:

```powershell
./native-v3/scripts/build-speech.ps1 -RuntimeDirectory .tools/nemo-cpu
./native-v3/scripts/test-speech.ps1 -BuildDirectory <printed-build-directory>
./native-v3/scripts/test-speech.ps1 -BuildDirectory <printed-build-directory> -UnicodeModelPath
./native-v3/scripts/build-speech.ps1 -RuntimeDirectory .tools/nemo-cuda
./native-v3/scripts/test-speech.ps1 -BuildDirectory <cuda-build-directory> -Device 0
```

The build discovers installed VS18 without modifying it, restores process
environment variables in `finally`, and writes a unique ignored
`native-v3/artifacts/speech/build-*` directory. The selected archive supplies
all staged DLLs. `runtime-manifest.json` records their source paths and SHA256;
upstream share/licenses and notices are retained. Every build starts a new
runtime directory. No installer, global PATH changes, or downloads are used.

The test runner executes its owned processes with timeouts, redirects output,
and uses a separate empty working directory with PATH restricted to System32.
It tests the approved model with wrong SHA256 and wrong size before running two
sequential genuine streaming sessions using only the existing
`native-v3/artifacts/smoke/synthetic-dictation.wav`. The expected model is
699872960 bytes with independently supplied SHA256
`d9a01898d2a611c8764e23a1c2f45e70bbd5a425dc4de93692ac951dd603812d`.
The standalone executable also requires explicit trusted digest and byte-count
arguments; the developer test script supplies the checked values.

The Unicode test creates a uniquely named hard link to this downloaded model;
it does not copy user data or alter the model. Both real load and read-sharing
checks pass through that path. The executable's UTF-8 manifest is required by
the loader because upstream consumes a narrow UTF-8 model pathname.

Each run saves unique JSONL synthetic evidence. Tests require a nonempty partial
before finish, one final per session, the expected phrase (case/punctuation
normalized), successful teardown and process exit, and no SDK stdout/stderr.
Actual final output from this SDK was:
`this is a local dictation test my voice stays on this computer`.
Loaded modules are audited against the selected runtime and Windows directory;
CPU's nine-DLL and CUDA's eleven-DLL staged closures passed isolated execution.
Vulkan and other machines/drivers have not been accepted.

## Output containment and limits

Wrapper diagnostics never include model paths, raw SDK error strings or
transcripts. The synthetic result file deliberately includes only the known
synthetic transcript. The smoke runner redirects Windows standard handles and
its CRT stdout/stderr to NUL before the SDK DLL/CRT loads, then writes explicit
events to an exclusive output handle. In tested CPU/CUDA runs the parent saw
zero stdout/stderr bytes, including the rejected-model paths and teardown.

This containment belongs to the **process host**, not `Engine`: a host that
loads the SDK before redirecting handles could leak SDK paths or text. This
check covers stdout/stderr; it does not claim to intercept debugger output,
explicitly opened SDK files or arbitrary future SDK logging channels. Do not
forward SDK logs into ordinary host diagnostics. GUI, live microphone quality, production model trust,
redistribution/license review and installer signing remain separate work.

## Private persistent bridge (Task 6c)

`host.cpp` authenticates the parent PID and contains SDK output before loading.
`host_session.hpp` serializes calls into the unchanged reviewed Engine. Managed
`NativeStreamingProvider` creates/authenticates the pipe and uses the unchanged
`WindowsOwnedProcess`. See `ENGINE_PROTOCOL.md` for exact schemas and bounds.

Explicit setup/build using an existing reviewed CPU stage:

```powershell
./native-v3/scripts/bootstrap-speech-json.ps1
./native-v3/scripts/build-speech-bridge.ps1 -SpeechBuildDirectory <existing-speech-build>
.tools/dotnet/dotnet.exe build native-v3/tests/WhisperDesk.BridgeSmoke/WhisperDesk.BridgeSmoke.csproj
./native-v3/scripts/test-speech-bridge.ps1 -BridgeDirectory <printed-bridge-build> -RuntimeDirectory <existing-speech-build>/runtime
./native-v3/scripts/test-speech-bridge.ps1 -BridgeDirectory <printed-bridge-build> -RuntimeDirectory <existing-speech-build>/runtime -RealCpu
```

Only explicit bootstrap downloads the approved JSON header/license. Builds verify
both hashes offline and carry notices/runtime provenance into unique artifact
directories. Runtime DLLs remain in the existing stage. Failure controls exist in
a separate test executable. Synthetic reports are exclusive, uniquely named files.

Capture integrations retain one `NativeStreamingProvider` across successful idle
sessions. Construct it with immutable `NativeHostSettings` (executable, runtime
directory, selected archive label) and a default `StreamingModel` (path, trusted
digest/size, device request). `StreamAsync(StreamingRequest, frames, token)` yields
`StreamingRevision` replacements. Supply immutable PCM memory until the producer's
next move and honor cancellation. Backpressure waits belong to a spool consumer,
not the real-time audio callback. Overlapping sessions are rejected. Supply a new
model only on the next idle session. Runtime replacement requires idle disposal
and reconstruction. `Metadata` reports requested device/archive, unavailable actual
backend, and native recognizer reuse.

Cancellation, abandoned enumeration and concurrent repeated `DisposeAsync` suppress
late results and converge on owned shutdown. A crashed/cancelled host is discarded;
the next explicit session starts fresh. Dispose at app shutdown or idle runtime
replacement; successful sessions preserve the warm recognizer.

`TranscribeAsync` supports explicit local WAV retry by streaming the same read-locked
handle it validates, never reopening the path. The canonical reader accepts one
16-byte PCM `fmt ` chunk followed by one nonempty even-length `data` chunk with
complete RIFF framing and bounded samples. Duplicate chunks, ambiguous extensions
and truncated input are rejected. Existing CLI providers/WAV behavior are unchanged.
