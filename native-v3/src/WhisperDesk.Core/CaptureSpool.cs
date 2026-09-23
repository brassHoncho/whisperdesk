using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;

namespace WhisperDesk.Core;

internal sealed record CaptureSpoolTestHooks(
    long? SampleLimit = null,
    Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask>? BeforeDataWriteAsync = null,
    Func<CancellationToken, ValueTask>? BeforeFinalizeAsync = null,
    Func<Memory<byte>, CancellationToken, ValueTask>? BeforeReadAsync = null,
    Action? BeforeCancelSources = null,
    Action? AfterDirectoryValidated = null,
    Func<CancellationToken, ValueTask>? BeforeInitialHeaderAsync = null,
    Action? BeforeAwaitingCancellationInvocations = null,
    Action? BeforeDestinationValidation = null);

/// <summary>
/// Owns one bounded, disk-backed canonical capture. Appends synchronously copy borrowed input;
/// one writer performs all file I/O and one reader may trail committed bytes.
/// </summary>
public sealed class CaptureSpool : IAsyncDisposable
{
    private const int WavHeaderBytes = 44;
    private const uint DuplicateSameAccess = 0x00000002;
    private readonly object _gate = new();
    private readonly Channel<byte[]> _admission;
    private readonly SafeFileHandle _writerHandle;
    private readonly SafeFileHandle _readerHandle;
    private readonly SafeFileHandle _ownershipHandle;
    private readonly CaptureSpoolTestHooks _hooks;
    private readonly long _sampleLimit;
    private readonly CancellationTokenSource _ioCancellation = new();
    private readonly CancellationTokenSource _readerLifetime = new();
    private readonly TaskCompletionSource<CaptureResult> _completion = NewCompletionSource<CaptureResult>();
    private TaskCompletionSource _dataChanged = NewCompletionSource();
    private TaskCompletionSource? _noActiveReads;
    private TaskCompletionSource? _noActiveCancellationInvocations;
    private TaskCompletionSource? _disposeCompletion;
    private long _acceptedSamples;
    private long _committedBytes;
    private bool _accepting = true;
    private bool _readerClaimed;
    private bool _readerHandleClosing;
    private bool _cancellationSourcesRequested;
    private int _activeReads;
    private int _activeCancellationInvocations;
    private CaptureOutcome? _requestedOutcome;
    private CaptureErrorCode? _requestedError;
    private CaptureResult? _terminal;

    private CaptureSpool(
        Guid sessionId,
        CaptureArtifact artifact,
        SafeFileHandle writerHandle,
        SafeFileHandle readerHandle,
        SafeFileHandle ownershipHandle,
        CaptureSpoolOptions options,
        CaptureSpoolTestHooks hooks)
    {
        SessionId = sessionId;
        Artifact = artifact;
        _writerHandle = writerHandle;
        _readerHandle = readerHandle;
        _ownershipHandle = ownershipHandle;
        _hooks = hooks;
        _sampleLimit = hooks.SampleLimit ?? CapturePcm16.MaxCaptureSamples;
        _admission = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(options.QueueCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
            AllowSynchronousContinuations = false,
        });
        _ = RunWriterAsync();
    }

    public Guid SessionId { get; }
    public CaptureArtifact Artifact { get; }
    public long AcceptedSamples { get { lock (_gate) return _acceptedSamples; } }
    public long CommittedSamples { get { lock (_gate) return _committedBytes / CapturePcm16.BytesPerSample; } }
    public Task<CaptureResult> Completion => _completion.Task;

    public static Task<CaptureSpool> CreateAsync(
        Guid sessionId,
        string validatedLocalSessionDirectory,
        CaptureSpoolOptions? options = null,
        CancellationToken cancellationToken = default) =>
        CreateCoreAsync(sessionId, validatedLocalSessionDirectory, options ?? new(), new(), cancellationToken);

    internal static Task<CaptureSpool> CreateForTestingAsync(
        Guid sessionId,
        string validatedLocalSessionDirectory,
        CaptureSpoolOptions? options = null,
        CaptureSpoolTestHooks? hooks = null,
        CancellationToken cancellationToken = default) =>
        CreateCoreAsync(sessionId, validatedLocalSessionDirectory, options ?? new(), hooks ?? new(), cancellationToken);

    public void Append(Guid sessionId, ReadOnlySpan<float> samples)
    {
        DemandSession(sessionId);
        if (samples.Length is 0 or > CapturePcm16.MaxFrameSamples)
            throw Error(CaptureErrorCode.InvalidFrame, "A capture frame must contain 1 to 1,280 whole samples.");
        AppendOwned(sessionId, CapturePcm16.Convert(samples));
    }

    public void Append(Guid sessionId, ReadOnlySpan<byte> pcm16)
    {
        DemandSession(sessionId);
        if (pcm16.Length is 0 or > CapturePcm16.MaxFrameBytes || pcm16.Length % CapturePcm16.BytesPerSample != 0)
            throw Error(CaptureErrorCode.InvalidFrame, "A capture frame must contain 1 to 1,280 whole PCM16 samples.");
        AppendOwned(sessionId, pcm16.ToArray());
    }

    public IAsyncEnumerable<ReadOnlyMemory<byte>> ReadFramesAsync(CancellationToken cancellationToken = default) =>
        ReadFramesCoreAsync(cancellationToken);

    public async Task<CaptureResult> StopAsync(CancellationToken cancellationToken = default)
    {
        using var registration = cancellationToken.UnsafeRegister(static state => ((CaptureSpool)state!).RequestCancellation(), this);
        RequestStop();
        return await _completion.Task.ConfigureAwait(false);
    }

    public async Task<CaptureResult> CancelAsync()
    {
        RequestCancellation();
        return await _completion.Task.ConfigureAwait(false);
    }

    public ValueTask DisposeAsync()
    {
        Task task;
        TaskCompletionSource? starter = null;
        lock (_gate)
        {
            if (_disposeCompletion is null)
            {
                _disposeCompletion = NewCompletionSource();
                starter = _disposeCompletion;
            }
            task = _disposeCompletion.Task;
        }
        if (starter is not null) _ = DisposeCoreAsync(starter);
        return new(task);
    }

    private static async Task<CaptureSpool> CreateCoreAsync(
        Guid sessionId,
        string directory,
        CaptureSpoolOptions options,
        CaptureSpoolTestHooks hooks,
        CancellationToken cancellationToken)
    {
        if (sessionId == Guid.Empty)
            throw Error(CaptureErrorCode.InvalidSession, "A capture requires a nonempty session identifier.");
        if (options.QueueCapacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "Capture queue capacity must be positive.");
        if (hooks.SampleLimit is <= 0 or > CapturePcm16.MaxCaptureSamples)
            throw new ArgumentOutOfRangeException(nameof(hooks), "The test sample limit is outside the production bound.");

        CaptureDirectoryLease lease;
        try { lease = CaptureDirectoryLease.Acquire(directory); }
        catch (CaptureException) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or Win32Exception)
        {
            throw Error(CaptureErrorCode.UnsafePath, "The capture session directory is not a safe local directory.");
        }
        using (lease)
        {
            hooks.AfterDirectoryValidated?.Invoke();

            SafeFileHandle? writer = null;
            SafeFileHandle? reader = null;
            SafeFileHandle? ownership = null;
            string? candidate = null;
            CaptureArtifact? artifact = null;
            var created = false;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                candidate = Path.Combine(lease.Directory.FinalPath, $"capture-{sessionId:N}-{Guid.NewGuid():N}.wav");
                writer = File.OpenHandle(candidate, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read,
                    FileOptions.Asynchronous | FileOptions.WriteThrough);
                created = true;

                var writerIdentity = CaptureHandleIdentityReader.Read(writer);
                artifact = writerIdentity.ToArtifact();
                hooks.BeforeDestinationValidation?.Invoke();
                CaptureDirectoryLease.DemandLocal(writerIdentity.FinalPath);
                if (writerIdentity.VolumeSerialNumber != lease.Directory.VolumeSerialNumber ||
                    !SamePath(lease.Directory.FinalPath, Path.GetDirectoryName(writerIdentity.FinalPath)))
                    throw Error(CaptureErrorCode.UnsafePath, "The created capture did not remain in the pinned local session directory.");

                ownership = Duplicate(writer);
                reader = File.OpenHandle(artifact.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, FileOptions.Asynchronous);
                var readerIdentity = CaptureHandleIdentityReader.Read(reader);
                if (!writerIdentity.IsSameFile(readerIdentity))
                    throw Error(CaptureErrorCode.UnsafePath, "The capture reader did not retain the created file identity.");

                if (hooks.BeforeInitialHeaderAsync is not null)
                    await hooks.BeforeInitialHeaderAsync(cancellationToken).ConfigureAwait(false);
                await RandomAccess.WriteAsync(writer, CreateWavHeader(0), 0, cancellationToken).ConfigureAwait(false);
                RandomAccess.FlushToDisk(writer);

                var spool = new CaptureSpool(sessionId, artifact, writer, reader, ownership, options, hooks);
                writer = null;
                reader = null;
                ownership = null;
                return spool;
            }
            catch (OperationCanceledException)
            {
                throw CreationError(
                    CaptureErrorCode.Cancelled,
                    "Capture creation was cancelled.",
                    sessionId,
                    artifact,
                    created ? candidate : null);
            }
            catch (CaptureException error)
            {
                if (!created) throw;
                throw CreationError(error.Code, error.Message, sessionId, artifact, candidate);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or Win32Exception)
            {
                throw CreationError(
                    CaptureErrorCode.WriteFailed,
                    "A new capture artifact could not be created.",
                    sessionId,
                    artifact,
                    created ? candidate : null);
            }
            finally
            {
                reader?.Dispose();
                ownership?.Dispose();
                writer?.Dispose();
            }
        }
    }

    private void AppendOwned(Guid sessionId, byte[] ownedFrame)
    {
        DemandSession(sessionId);
        var samples = ownedFrame.Length / CapturePcm16.BytesPerSample;
        CaptureException? rejection = null;
        var completeAdmission = false;
        lock (_gate)
        {
            if (!_accepting)
            {
                rejection = Error(CaptureErrorCode.Sealed, "The capture no longer accepts audio.");
            }
            else if (_acceptedSamples > _sampleLimit - samples)
            {
                _accepting = false;
                _requestedOutcome = CaptureOutcome.FailedIncomplete;
                _requestedError = CaptureErrorCode.DurationExceeded;
                completeAdmission = true;
                rejection = Error(CaptureErrorCode.DurationExceeded, "The capture exceeded its 30-minute sample limit.");
            }
            else if (!_admission.Writer.TryWrite(ownedFrame))
            {
                _accepting = false;
                _requestedOutcome = CaptureOutcome.FailedIncomplete;
                _requestedError = CaptureErrorCode.QueueOverflow;
                completeAdmission = true;
                rejection = Error(CaptureErrorCode.QueueOverflow, "The bounded capture queue is full; this capture is incomplete.");
            }
            else
            {
                _acceptedSamples += samples;
            }
        }
        if (completeAdmission) _admission.Writer.TryComplete();
        if (rejection is not null) throw rejection;
    }

    private void DemandSession(Guid sessionId)
    {
        if (sessionId == Guid.Empty || sessionId != SessionId)
            throw Error(CaptureErrorCode.InvalidSession, "The frame does not belong to this capture session.");
    }

    private void RequestStop()
    {
        var complete = false;
        lock (_gate)
        {
            if (_terminal is not null || !_accepting) return;
            _accepting = false;
            _requestedOutcome = CaptureOutcome.Complete;
            complete = true;
        }
        if (complete) _admission.Writer.TryComplete();
    }

    private void RequestCancellation()
    {
        var complete = false;
        var invokeCancellation = false;
        lock (_gate)
        {
            if (_terminal is not null) return;
            if (_requestedOutcome is not CaptureOutcome.FailedIncomplete)
            {
                _accepting = false;
                _requestedOutcome = CaptureOutcome.Cancelled;
                _requestedError = CaptureErrorCode.Cancelled;
            }
            complete = true;
            if (!_cancellationSourcesRequested)
            {
                _cancellationSourcesRequested = true;
                _activeCancellationInvocations++;
                invokeCancellation = true;
            }
        }
        if (complete) _admission.Writer.TryComplete();
        if (invokeCancellation)
        {
            try
            {
                _hooks.BeforeCancelSources?.Invoke();
                _ioCancellation.Cancel();
                _readerLifetime.Cancel();
            }
            finally { EndCancellationInvocation(); }
        }
    }

    private void EndCancellationInvocation()
    {
        TaskCompletionSource? idle = null;
        lock (_gate)
        {
            _activeCancellationInvocations--;
            if (_activeCancellationInvocations == 0 && _noActiveCancellationInvocations is not null)
            {
                idle = _noActiveCancellationInvocations;
                _noActiveCancellationInvocations = null;
            }
        }
        idle?.TrySetResult();
    }

    private void RequestWriteFailure()
    {
        lock (_gate)
        {
            if (_terminal is not null || _requestedOutcome is CaptureOutcome.Cancelled) return;
            _accepting = false;
            _requestedOutcome = CaptureOutcome.FailedIncomplete;
            _requestedError = CaptureErrorCode.WriteFailed;
        }
        _admission.Writer.TryComplete();
    }

    private async Task RunWriterAsync()
    {
        try
        {
            await foreach (var frame in _admission.Reader.ReadAllAsync(_ioCancellation.Token).ConfigureAwait(false))
            {
                if (_hooks.BeforeDataWriteAsync is not null)
                    await _hooks.BeforeDataWriteAsync(frame, _ioCancellation.Token).ConfigureAwait(false);
                long offset;
                lock (_gate) offset = WavHeaderBytes + _committedBytes;
                await RandomAccess.WriteAsync(_writerHandle, frame, offset, _ioCancellation.Token).ConfigureAwait(false);
                TaskCompletionSource signal;
                lock (_gate)
                {
                    _committedBytes += frame.Length;
                    signal = _dataChanged;
                    _dataChanged = NewCompletionSource();
                }
                signal.TrySetResult();
            }
        }
        catch (OperationCanceledException) when (_ioCancellation.IsCancellationRequested)
        {
            RequestCancellation();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            RequestWriteFailure();
        }

        long committedBytes;
        lock (_gate)
        {
            if (_requestedOutcome is null)
            {
                _requestedOutcome = CaptureOutcome.FailedIncomplete;
                _requestedError = CaptureErrorCode.WriteFailed;
                _accepting = false;
            }
            committedBytes = _committedBytes;
        }

        var finalized = false;
        try
        {
            if (_hooks.BeforeFinalizeAsync is not null)
                await _hooks.BeforeFinalizeAsync(CancellationToken.None).ConfigureAwait(false);
            RandomAccess.SetLength(_writerHandle, WavHeaderBytes + committedBytes);
            await RandomAccess.WriteAsync(_writerHandle, CreateWavHeader(committedBytes), 0, CancellationToken.None).ConfigureAwait(false);
            RandomAccess.FlushToDisk(_writerHandle);
            finalized = true;
        }
        catch (Exception finalError) when (finalError is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            finalized = false;
        }
        finally
        {
            _writerHandle.Dispose();
        }

        CaptureResult result;
        TaskCompletionSource signalAtTerminal;
        lock (_gate)
        {
            var outcome = _requestedOutcome!.Value;
            var errorCode = _requestedError;
            if (!finalized)
            {
                outcome = CaptureOutcome.FailedIncomplete;
                errorCode = CaptureErrorCode.FinalizationFailed;
            }
            else if (outcome == CaptureOutcome.Complete && committedBytes == 0)
            {
                outcome = CaptureOutcome.FailedIncomplete;
                errorCode = CaptureErrorCode.EmptyCapture;
            }
            result = new CaptureResult(
                SessionId,
                outcome,
                Artifact,
                _acceptedSamples,
                committedBytes / CapturePcm16.BytesPerSample,
                finalized && committedBytes > 0,
                errorCode);
            _terminal = result;
            _accepting = false;
            signalAtTerminal = _dataChanged;
            _dataChanged = NewCompletionSource();
        }
        signalAtTerminal.TrySetResult();
        _completion.TrySetResult(result);
    }

    private async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadFramesCoreAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_readerClaimed)
                throw Error(CaptureErrorCode.SecondReader, "A capture spool supports one consumer.");
            if (_readerHandleClosing)
                throw Error(CaptureErrorCode.Sealed, "The capture spool has been disposed.");
            _readerClaimed = true;
        }

        using var registration = cancellationToken.UnsafeRegister(static state => ((CaptureSpool)state!).RequestCancellation(), this);
        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _ioCancellation.Token,
            _readerLifetime.Token);
        var token = linkedCancellation.Token;
        long cursor = 0;
        while (true)
        {
            long committedBytes;
            CaptureResult? terminal;
            Task changed;
            lock (_gate)
            {
                committedBytes = _committedBytes;
                terminal = _terminal;
                changed = _dataChanged.Task;
            }

            if (cursor < committedBytes)
            {
                var length = (int)Math.Min(CapturePcm16.MaxFrameBytes, committedBytes - cursor);
                var frame = new byte[length];
                try
                {
                    BeginRead();
                    try
                    {
                        if (_hooks.BeforeReadAsync is not null)
                            await _hooks.BeforeReadAsync(frame, token).ConfigureAwait(false);
                        await ReadExactlyAsync(_readerHandle, frame, WavHeaderBytes + cursor, token).ConfigureAwait(false);
                    }
                    finally { EndRead(); }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    RequestCancellation();
                    throw Error(CaptureErrorCode.Cancelled, "Capture reading was cancelled.");
                }
                catch (Exception readError) when (readError is IOException or UnauthorizedAccessException or ObjectDisposedException)
                {
                    RequestWriteFailure();
                    throw Error(CaptureErrorCode.WriteFailed, "Capture storage could not be read; the capture is incomplete.");
                }
                cursor += length;
                yield return frame;
                continue;
            }

            if (terminal is not null)
            {
                if (terminal.Outcome == CaptureOutcome.Complete) yield break;
                throw Error(terminal.ErrorCode ?? CaptureErrorCode.WriteFailed, TerminalMessage(terminal.ErrorCode));
            }

            try { await changed.WaitAsync(token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                RequestCancellation();
                throw Error(CaptureErrorCode.Cancelled, "Capture reading was cancelled.");
            }
        }
    }

    private void BeginRead()
    {
        lock (_gate)
        {
            if (_readerHandleClosing)
                throw Error(CaptureErrorCode.Sealed, "The capture spool has been disposed.");
            _activeReads++;
        }
    }

    private void EndRead()
    {
        TaskCompletionSource? idle = null;
        lock (_gate)
        {
            _activeReads--;
            if (_activeReads == 0 && _noActiveReads is not null)
            {
                idle = _noActiveReads;
                _noActiveReads = null;
            }
        }
        idle?.TrySetResult();
    }

    private async Task DisposeCoreAsync(TaskCompletionSource completion)
    {
        try
        {
            RequestCancellation();
            await _completion.Task.ConfigureAwait(false);
            _hooks.BeforeAwaitingCancellationInvocations?.Invoke();
            Task? cancellationsFinished = null;
            lock (_gate)
            {
                if (_activeCancellationInvocations != 0)
                {
                    _noActiveCancellationInvocations ??= NewCompletionSource();
                    cancellationsFinished = _noActiveCancellationInvocations.Task;
                }
            }
            if (cancellationsFinished is not null) await cancellationsFinished.ConfigureAwait(false);
            _readerLifetime.Cancel();
            Task? readsFinished = null;
            lock (_gate)
            {
                _readerHandleClosing = true;
                if (_activeReads != 0)
                {
                    _noActiveReads ??= NewCompletionSource();
                    readsFinished = _noActiveReads.Task;
                }
            }
            if (readsFinished is not null) await readsFinished.ConfigureAwait(false);
            _readerHandle.Dispose();
            _ownershipHandle.Dispose();
            _ioCancellation.Dispose();
            _readerLifetime.Dispose();
            completion.TrySetResult();
        }
        catch (Exception error) { completion.TrySetException(error); }
    }

    private static CaptureException CreationError(
        CaptureErrorCode code,
        string message,
        Guid sessionId,
        CaptureArtifact? artifact,
        string? createdPath)
    {
        var outcome = code == CaptureErrorCode.Cancelled ? CaptureOutcome.Cancelled : CaptureOutcome.FailedIncomplete;
        var result = artifact is null
            ? null
            : new CaptureResult(sessionId, outcome, artifact, 0, 0, false, code);
        var unverified = artifact is null && createdPath is not null
            ? new UnverifiedCaptureArtifact(createdPath)
            : null;
        return new CaptureException(code, message, result, unverified);
    }

    private static SafeFileHandle Duplicate(SafeFileHandle source)
    {
        var process = GetCurrentProcess();
        if (!DuplicateHandle(process, source, process, out var duplicate, 0, false, DuplicateSameAccess))
            throw new IOException();
        return duplicate;
    }

    private static async ValueTask ReadExactlyAsync(
        SafeFileHandle handle,
        Memory<byte> destination,
        long offset,
        CancellationToken cancellationToken)
    {
        var read = 0;
        while (read < destination.Length)
        {
            var count = await RandomAccess.ReadAsync(
                handle,
                destination[read..],
                offset + read,
                cancellationToken).ConfigureAwait(false);
            if (count == 0) throw new IOException();
            read += count;
        }
    }

    private static byte[] CreateWavHeader(long pcmBytes)
    {
        var header = new byte[WavHeaderBytes];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(header, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4, 4), checked((uint)(36 + pcmBytes)));
        Encoding.ASCII.GetBytes("WAVEfmt ").CopyTo(header, 8);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(20, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(22, 2), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(24, 4), CapturePcm16.SampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(28, 4), CapturePcm16.SampleRate * CapturePcm16.BytesPerSample);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(32, 2), CapturePcm16.BytesPerSample);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(34, 2), 16);
        Encoding.ASCII.GetBytes("data").CopyTo(header, 36);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(40, 4), checked((uint)pcmBytes));
        return header;
    }

    private static bool SamePath(string left, string? right) =>
        right is not null && string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static string TerminalMessage(CaptureErrorCode? code) => code switch
    {
        CaptureErrorCode.Cancelled => "Capture was cancelled.",
        CaptureErrorCode.QueueOverflow => "The bounded capture queue overflowed; the capture is incomplete.",
        CaptureErrorCode.DurationExceeded => "The capture exceeded its sample limit and is incomplete.",
        CaptureErrorCode.EmptyCapture => "An empty capture cannot be transcribed.",
        CaptureErrorCode.FinalizationFailed => "The capture WAV header could not be finalized.",
        _ => "Capture storage failed; the capture is incomplete.",
    };

    private static CaptureException Error(CaptureErrorCode code, string message) => new(code, message);
    private static TaskCompletionSource NewCompletionSource() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static TaskCompletionSource<T> NewCompletionSource<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateHandle(
        IntPtr sourceProcess,
        SafeFileHandle sourceHandle,
        IntPtr targetProcess,
        out SafeFileHandle targetHandle,
        uint desiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandle,
        uint options);
}
