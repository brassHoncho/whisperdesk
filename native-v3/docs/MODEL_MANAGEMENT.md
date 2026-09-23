# Local model management

WhisperDesk stores optional speech models under the per-user `Models` directory exposed by `AppPaths`. Models are not part of the installed application, are never written into the package directory, and are not mixed with migrated legacy data.

## Preview trust root

`ModelCatalog` is the compiled trust root for the current preview. It contains one pinned candidate:

- `nemotron-en-0.6b-q8` — Nemotron English 0.6B Q8 (preview)
- 699,872,960-byte GGUF file from an immutable Hugging Face revision
- SHA-256 `d9a01898d2a611c8764e23a1c2f45e70bbd5a425dc4de93692ac951dd603812d`
- NVIDIA model-card and Open Model License links

The compiled pin is provisional release metadata, not a claim that the model has passed WhisperDesk's replacement benchmark. A signed, downgrade-resistant remote production manifest and its key lifecycle remain release work. The downloader does not fetch or trust a remote manifest.

## Caller contract

The model-manager UI is responsible for obtaining an explicit user opt-in before calling `DownloadAsync`. It must disclose that the pinned preview download contacts Hugging Face and its CDN for model bytes. Requests contain no microphone audio, transcripts, vocabulary, credentials, or other user content. The downloader independently enforces that disclosed recipient boundary before every request.

`ModelDownloadService` does not select or activate a model, change settings, start an engine, access audio, migrate legacy data, or enable cloud ASR. After it returns a path, the caller may offer activation as a separate user action.

Use `GetLocalStatusAsync` to inspect a compiled descriptor without making a network request. It reports:

- `Missing` when no final artifact exists.
- `Ready` only when the existing final file has the exact pinned length and SHA-256.
- `Conflict` when something already occupies the final path but is not the pinned artifact.

A conflict requires an explicit user resolution flow. The service never overwrites or deletes an existing final artifact.

## Acquisition and recovery

`DownloadAsync` validates the complete descriptor before filesystem or network access. URLs must use HTTPS without embedded credentials. File names must be safe single Windows path components, expected sizes are positive and bounded, and hashes are 64 hexadecimal characters.

Each artifact uses:

- A partial file whose name includes the pinned SHA-256 and size.
- A small versioned sidecar containing the exact artifact identity and ownership metadata.
- An exclusively opened lock file shared by service instances and processes.

An existing partial is resumed only when both the partial and its matching valid sidecar exist. An orphaned, malformed, differently owned, oversized, or reparse-point partial is refused. This prevents a catalog revision from silently inheriting unrelated bytes. Cancellation and transport interruption retain valid owned partial state for a later resume.

Resumes use an HTTP `Range` request and require a matching `206 Content-Range`. If a host ignores the range and returns `200`, the service restarts only the already validated owned partial. Redirects are followed manually and have a fixed bound. Every request must use HTTPS on port 443 with no URL credentials or IP-literal redirect recipient. General descriptors remain bound to their original normalized DNS host. A descriptor whose original host is the exact `huggingface.co` or `hf.co` domain, or a dot-delimited subdomain of either, may redirect only among those same two documented domain families. Suffix lookalikes and unrelated HTTPS hosts are rejected before contact, and the original policy remains immutable across all redirect hops. Future provider families require an explicit reviewed policy extension.

Responses are streamed with bounded buffers. The final hash covers the complete artifact, including bytes from earlier attempts. A size mismatch is never published. A checksum mismatch removes the service-owned partial and sidecar so the next explicit attempt starts cleanly. Cancellation is checked during transfer, hashing, and immediately before publication.

Publication is an exclusive, non-overwriting rename in the same directory. The ready filename appears only after exact size and checksum verification. If another file appears at the destination, publication fails and preserves that file for user resolution.

## Integration notes

Display `ModelDownloadProgress` stages as downloading, verifying, and ready. Byte counts are always relative to the pinned total and include resumed bytes. Treat `ModelDownloadException.Code` as the stable branch for user-facing recovery; do not display provider response bodies, redirect URLs, or inner exception details.

The production constructor owns its `HttpClient` and disables automatic redirects in the underlying handler. The injectable message-handler overload is internal and exists only for deterministic tests. Tests use tiny streamed synthetic artifacts in temporary `AppPaths`; they never access the network, the real model, or user data.
