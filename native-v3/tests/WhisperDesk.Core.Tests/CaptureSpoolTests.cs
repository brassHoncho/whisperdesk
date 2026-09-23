using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class CaptureSpoolTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "WhisperDeskCaptureTests", Guid.NewGuid().ToString("N"));

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task FinalizedWavAndLiveReaderContainEveryAcceptedSampleInOrder()
    {
        var session = Guid.NewGuid();
        await using var spool = await CaptureSpool.CreateAsync(session, _root);
        await using var reader = spool.ReadFramesAsync().GetAsyncEnumerator();
        var firstMove = reader.MoveNextAsync().AsTask();
        Assert.False(firstMove.IsCompleted);

        byte[] first = [1, 0, 2, 0];
        byte[] second = Enumerable.Range(0, CapturePcm16.MaxFrameBytes).Select(value => (byte)value).ToArray();
        byte[] tail = [3, 0, 4, 0, 5, 0];
        spool.Append(session, first);
        Assert.True(await firstMove);
        var streamed = new List<byte>(reader.Current.ToArray());
        spool.Append(session, second);
        spool.Append(session, tail);
        var stopping = spool.StopAsync();
        while (await reader.MoveNextAsync()) streamed.AddRange(reader.Current.ToArray());
        var result = await stopping;

        var expected = first.Concat(second).Concat(tail).ToArray();
        Assert.Equal(expected, streamed);
        Assert.Equal(CaptureOutcome.Complete, result.Outcome);
        Assert.Equal(expected.Length / 2, result.AcceptedSamples);
        Assert.Equal(result.AcceptedSamples, result.CommittedSamples);
        Assert.True(result.IsReadableWav);
        Assert.All(ChunkSizes(expected.Length), size => Assert.InRange(size, 1, CapturePcm16.MaxFrameBytes));

        await reader.DisposeAsync();
        await spool.DisposeAsync();
        await using var retry = CanonicalWav.Open(result.Artifact.Path);
        Assert.Equal(result.CommittedSamples, retry.TotalSamples);
        Assert.Equal(expected, await ReadAllAsync(retry.Frames()));
    }

    [Fact]
    public async Task AppendCopiesBorrowedFloatAndPcmInputBeforeReturning()
    {
        var session = Guid.NewGuid();
        var gate = new AsyncGate();
        var hooks = new CaptureSpoolTestHooks(BeforeDataWriteAsync: gate.WaitAsync);
        await using var spool = await CaptureSpool.CreateForTestingAsync(session, _root, hooks: hooks);
        float[] borrowed = [0.25f, -0.25f];
        byte[] borrowedPcm = [0x34, 0x12];

        spool.Append(session, borrowed);
        await gate.Entered.Task;
        spool.Append(session, borrowedPcm);
        borrowed.AsSpan().Clear();
        borrowedPcm.AsSpan().Clear();
        gate.Release.TrySetResult();
        var result = await spool.StopAsync();

        await spool.DisposeAsync();
        await using var wav = CanonicalWav.Open(result.Artifact.Path);
        Assert.Equal(new byte[] { 0x00, 0x20, 0x00, 0xe0, 0x34, 0x12 }, await ReadAllAsync(wav.Frames()));
    }

    [Fact]
    public async Task SlowConsumerTrailsDiskWithoutChangingBytesOrFrameBound()
    {
        var session = Guid.NewGuid();
        await using var spool = await CaptureSpool.CreateAsync(session, _root);
        var expected = new List<byte>();
        for (var frame = 0; frame < 24; frame++)
        {
            byte[] bytes = Enumerable.Range(0, frame % 13 + 1).Select(value => (byte)(frame + value)).SelectMany(value => new[] { value, (byte)0 }).ToArray();
            expected.AddRange(bytes);
            spool.Append(session, bytes);
        }
        var result = await spool.StopAsync();

        var actual = new List<byte>();
        await foreach (var frame in spool.ReadFramesAsync())
        {
            Assert.InRange(frame.Length, 1, CapturePcm16.MaxFrameBytes);
            actual.AddRange(frame.ToArray());
        }

        Assert.Equal(CaptureOutcome.Complete, result.Outcome);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task BoundedAdmissionOverflowFailsSessionInsteadOfYieldingCleanPrefixEof()
    {
        var session = Guid.NewGuid();
        var gate = new AsyncGate();
        var hooks = new CaptureSpoolTestHooks(BeforeDataWriteAsync: gate.WaitAsync);
        await using var spool = await CaptureSpool.CreateForTestingAsync(session, _root, new(1), hooks);
        spool.Append(session, new byte[] { 1, 0 });
        await gate.Entered.Task;
        spool.Append(session, new byte[] { 2, 0 });

        var overflow = Assert.Throws<CaptureException>(() => spool.Append(session, new byte[] { 3, 0 }));
        Assert.Equal(CaptureErrorCode.QueueOverflow, overflow.Code);
        gate.Release.TrySetResult();
        var result = await spool.Completion;

        Assert.Equal(CaptureOutcome.FailedIncomplete, result.Outcome);
        Assert.Equal(2, result.AcceptedSamples);
        Assert.Equal(2, result.CommittedSamples);
        var readerError = await ReadFailureAsync(spool);
        Assert.Equal(CaptureErrorCode.QueueOverflow, readerError.Code);
    }

    [Fact]
    public async Task RejectsInvalidFramesSessionsCapAndAppendAfterSealWithoutCountCorruption()
    {
        var session = Guid.NewGuid();
        var hooks = new CaptureSpoolTestHooks(SampleLimit: 3);
        await using var spool = await CaptureSpool.CreateForTestingAsync(session, _root, hooks: hooks);

        Assert.Equal(CaptureErrorCode.InvalidSession, Assert.Throws<CaptureException>(() => spool.Append(Guid.NewGuid(), new byte[] { 1, 0 })).Code);
        Assert.Equal(CaptureErrorCode.InvalidFrame, Assert.Throws<CaptureException>(() => spool.Append(session, Array.Empty<byte>())).Code);
        Assert.Equal(CaptureErrorCode.InvalidFrame, Assert.Throws<CaptureException>(() => spool.Append(session, new byte[] { 1 })).Code);
        Assert.Equal(CaptureErrorCode.InvalidFrame, Assert.Throws<CaptureException>(() => spool.Append(session, new byte[CapturePcm16.MaxFrameBytes + 2])).Code);
        spool.Append(session, new byte[] { 1, 0, 2, 0 });
        var cap = Assert.Throws<CaptureException>(() => spool.Append(session, new byte[] { 3, 0, 4, 0 }));
        Assert.Equal(CaptureErrorCode.DurationExceeded, cap.Code);
        var result = await spool.Completion;
        Assert.Equal(CaptureOutcome.FailedIncomplete, result.Outcome);
        Assert.Equal(2, result.AcceptedSamples);
        Assert.Equal(CaptureErrorCode.Sealed, Assert.Throws<CaptureException>(() => spool.Append(session, new byte[] { 5, 0 })).Code);
    }

    [Fact]
    public async Task EmptyStopAndSecondReaderAreTypedNonSuccesses()
    {
        var session = Guid.NewGuid();
        await using var spool = await CaptureSpool.CreateAsync(session, _root);
        await using var first = spool.ReadFramesAsync().GetAsyncEnumerator();
        var firstMove = first.MoveNextAsync().AsTask();
        await using var second = spool.ReadFramesAsync().GetAsyncEnumerator();

        var secondError = await Assert.ThrowsAsync<CaptureException>(() => second.MoveNextAsync().AsTask());
        Assert.Equal(CaptureErrorCode.SecondReader, secondError.Code);
        var result = await spool.StopAsync();
        var firstError = await Assert.ThrowsAsync<CaptureException>(() => firstMove);

        Assert.Equal(CaptureOutcome.FailedIncomplete, result.Outcome);
        Assert.Equal(CaptureErrorCode.EmptyCapture, result.ErrorCode);
        Assert.False(result.IsReadableWav);
        Assert.Equal(CaptureErrorCode.EmptyCapture, firstError.Code);
    }

    [Fact]
    public async Task ReaderCancellationWhileWaitingCancelsTheCaptureWithTypedFailure()
    {
        var session = Guid.NewGuid();
        await using var spool = await CaptureSpool.CreateAsync(session, _root);
        using var cancellation = new CancellationTokenSource();
        await using var reader = spool.ReadFramesAsync(cancellation.Token).GetAsyncEnumerator();
        var pending = reader.MoveNextAsync().AsTask();
        Assert.False(pending.IsCompleted);

        cancellation.Cancel();
        var error = await Assert.ThrowsAsync<CaptureException>(() => pending);
        var result = await spool.Completion;

        Assert.Equal(CaptureErrorCode.Cancelled, error.Code);
        Assert.Equal(CaptureOutcome.Cancelled, result.Outcome);
        Assert.False(result.IsReadableWav);
    }

    [Fact]
    public async Task CancellationInterruptsControlledWriteAndStopDrain()
    {
        var session = Guid.NewGuid();
        var gate = new AsyncGate();
        var hooks = new CaptureSpoolTestHooks(BeforeDataWriteAsync: gate.WaitAsync);
        await using var spool = await CaptureSpool.CreateForTestingAsync(session, _root, hooks: hooks);
        spool.Append(session, new byte[] { 1, 0 });
        await gate.Entered.Task;
        using var stopCancellation = new CancellationTokenSource();
        var stopping = spool.StopAsync(stopCancellation.Token);

        stopCancellation.Cancel();
        var result = await stopping;

        Assert.Equal(CaptureOutcome.Cancelled, result.Outcome);
        Assert.Equal(1, result.AcceptedSamples);
        Assert.Equal(0, result.CommittedSamples);
        Assert.Equal(CaptureErrorCode.Cancelled, (await ReadFailureAsync(spool)).Code);
    }

    [Fact]
    public async Task ReaderCancellationInterruptsControlledDiskRead()
    {
        var session = Guid.NewGuid();
        var readGate = new AsyncGate();
        var hooks = new CaptureSpoolTestHooks(BeforeReadAsync: readGate.WaitReadAsync);
        await using var spool = await CaptureSpool.CreateForTestingAsync(session, _root, hooks: hooks);
        spool.Append(session, new byte[] { 1, 0 });
        using var cancellation = new CancellationTokenSource();
        await using var reader = spool.ReadFramesAsync(cancellation.Token).GetAsyncEnumerator();
        var pending = reader.MoveNextAsync().AsTask();
        await readGate.Entered.Task;

        cancellation.Cancel();
        var error = await Assert.ThrowsAsync<CaptureException>(() => pending);
        var result = await spool.Completion;

        Assert.Equal(CaptureErrorCode.Cancelled, error.Code);
        Assert.Equal(CaptureOutcome.Cancelled, result.Outcome);
    }

    [Fact]
    public async Task StopCancelAndDisposeShareOneTerminalCompletion()
    {
        var session = Guid.NewGuid();
        var gate = new AsyncGate();
        var hooks = new CaptureSpoolTestHooks(BeforeDataWriteAsync: gate.WaitAsync);
        var spool = await CaptureSpool.CreateForTestingAsync(session, _root, hooks: hooks);
        try
        {
            spool.Append(session, new byte[] { 1, 0 });
            await gate.Entered.Task;

            var stop = Task.Run(() => spool.StopAsync());
            var cancel = Task.Run(() => spool.CancelAsync());
            var dispose = Task.Run(async () => await spool.DisposeAsync());
            var results = await Task.WhenAll(stop, cancel);
            await dispose;

            Assert.All(results, result => Assert.Equal(CaptureOutcome.Cancelled, result.Outcome));
            Assert.Same(results[0], results[1]);
            Assert.Equal(CaptureErrorCode.Sealed, Assert.Throws<CaptureException>(() => spool.Append(session, new byte[] { 2, 0 })).Code);
        }
        finally
        {
            gate.Release.TrySetResult();
            await spool.DisposeAsync();
        }
    }

    [Fact]
    public async Task SuccessfulReaderEofUnregistersCancellationAndCannotFlipCompletion()
    {
        var session = Guid.NewGuid();
        await using var spool = await CaptureSpool.CreateAsync(session, _root);
        spool.Append(session, new byte[] { 1, 0 });
        var stopped = await spool.StopAsync();
        using var providerLifetime = new CancellationTokenSource();

        Assert.Equal(new byte[] { 1, 0 }, await ReadAllAsync(spool.ReadFramesAsync(providerLifetime.Token)));
        providerLifetime.Cancel();
        var afterProviderFinally = await spool.Completion;

        Assert.Same(stopped, afterProviderFinally);
        Assert.Equal(CaptureOutcome.Complete, afterProviderFinally.Outcome);
    }

    [Fact]
    public async Task DisposalConvergesWithoutAReaderAndWithAReaderAbandonedAtYield()
    {
        var noReaderSession = Guid.NewGuid();
        var noReader = await CaptureSpool.CreateAsync(noReaderSession, _root);
        try
        {
            noReader.Append(noReaderSession, new byte[] { 1, 0 });
            Assert.Equal(CaptureOutcome.Complete, (await noReader.StopAsync()).Outcome);
        }
        finally { await noReader.DisposeAsync(); }

        var abandonedSession = Guid.NewGuid();
        var abandoned = await CaptureSpool.CreateAsync(abandonedSession, _root);
        IAsyncEnumerator<ReadOnlyMemory<byte>>? reader = null;
        try
        {
            byte[] fullFrame = new byte[CapturePcm16.MaxFrameBytes];
            abandoned.Append(abandonedSession, fullFrame);
            abandoned.Append(abandonedSession, new byte[] { 2, 0 });
            var completed = await abandoned.StopAsync();
            reader = abandoned.ReadFramesAsync().GetAsyncEnumerator();
            Assert.True(await reader.MoveNextAsync());
            Assert.Equal(CapturePcm16.MaxFrameBytes, reader.Current.Length);

            await abandoned.DisposeAsync();
            var error = await Assert.ThrowsAsync<CaptureException>(() => reader.MoveNextAsync().AsTask());

            Assert.Equal(CaptureErrorCode.Sealed, error.Code);
            Assert.Equal(CaptureOutcome.Complete, completed.Outcome);
        }
        finally
        {
            try
            {
                if (reader is not null) await reader.DisposeAsync();
            }
            finally { await abandoned.DisposeAsync(); }
        }
    }

    [Fact]
    public async Task DisposalCancelsAnInFlightReaderWithoutFlippingCompletedCapture()
    {
        var session = Guid.NewGuid();
        var readGate = new AsyncGate();
        var hooks = new CaptureSpoolTestHooks(BeforeReadAsync: readGate.WaitReadAsync);
        var spool = await CaptureSpool.CreateForTestingAsync(session, _root, hooks: hooks);
        IAsyncEnumerator<ReadOnlyMemory<byte>>? reader = null;
        Task<bool>? pendingRead = null;
        try
        {
            spool.Append(session, new byte[] { 1, 0 });
            var completed = await spool.StopAsync();
            reader = spool.ReadFramesAsync().GetAsyncEnumerator();
            pendingRead = reader.MoveNextAsync().AsTask();
            await readGate.Entered.Task;

            await spool.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            var readError = await Assert.ThrowsAsync<CaptureException>(() => pendingRead);

            Assert.Equal(CaptureErrorCode.Cancelled, readError.Code);
            Assert.Same(completed, await spool.Completion);
            Assert.Equal(CaptureOutcome.Complete, completed.Outcome);
        }
        finally
        {
            readGate.Release.TrySetResult();
            try
            {
                if (pendingRead is not null)
                {
                    try { await pendingRead; }
                    catch (CaptureException) { }
                }
                if (reader is not null) await reader.DisposeAsync();
            }
            finally { await spool.DisposeAsync(); }
        }
    }

    [Fact]
    public async Task CancellationDuringFinalizationCannotPublishStaleComplete()
    {
        var session = Guid.NewGuid();
        var finalization = new AsyncFinalizeGate();
        var hooks = new CaptureSpoolTestHooks(BeforeFinalizeAsync: finalization.WaitAsync);
        await using var spool = await CaptureSpool.CreateForTestingAsync(session, _root, hooks: hooks);
        try
        {
            spool.Append(session, new byte[] { 1, 0 });
            var stopping = spool.StopAsync();
            await finalization.Entered.Task;

            var cancelling = spool.CancelAsync();
            finalization.Release.TrySetResult();
            var results = await Task.WhenAll(stopping, cancelling);

            Assert.All(results, result => Assert.Equal(CaptureOutcome.Cancelled, result.Outcome));
            Assert.All(results, result => Assert.Equal(CaptureErrorCode.Cancelled, result.ErrorCode));
        }
        finally { finalization.Release.TrySetResult(); }
    }

    [Fact]
    public async Task ReaderFailureDuringFinalizationCannotPublishStaleComplete()
    {
        var session = Guid.NewGuid();
        var finalization = new AsyncFinalizeGate();
        var hooks = new CaptureSpoolTestHooks(
            BeforeFinalizeAsync: finalization.WaitAsync,
            BeforeReadAsync: (_, _) => ValueTask.FromException(new IOException("private read failure")));
        await using var spool = await CaptureSpool.CreateForTestingAsync(session, _root, hooks: hooks);
        try
        {
            spool.Append(session, new byte[] { 1, 0 });
            var stopping = spool.StopAsync();
            await finalization.Entered.Task;

            var readerError = await ReadFailureAsync(spool);
            finalization.Release.TrySetResult();
            var result = await stopping;

            Assert.Equal(CaptureErrorCode.WriteFailed, readerError.Code);
            Assert.Equal(CaptureOutcome.FailedIncomplete, result.Outcome);
            Assert.Equal(CaptureErrorCode.WriteFailed, result.ErrorCode);
        }
        finally { finalization.Release.TrySetResult(); }
    }

    [Fact]
    public async Task DisposeWaitsForPendingCancellationInvocationBeforeDisposingSources()
    {
        var session = Guid.NewGuid();
        using var cancellationGate = new BlockingCancellationGate();
        using var disposalBoundary = new BlockingDisposalBoundary();
        var hooks = new CaptureSpoolTestHooks(
            BeforeCancelSources: cancellationGate.BlockFirst,
            BeforeAwaitingCancellationInvocations: disposalBoundary.Block);
        var spool = await CaptureSpool.CreateForTestingAsync(session, _root, hooks: hooks);
        Task? disposing = null;
        try
        {
            var cancelling = Task.Run(() => spool.CancelAsync());
            await cancellationGate.Entered.Task;
            Assert.Equal(CaptureOutcome.Cancelled, (await spool.Completion).Outcome);

            disposing = Task.Run(async () => await spool.DisposeAsync());
            await disposalBoundary.Entered.Task;
            disposalBoundary.Release.Set();
            var premature = await Task.WhenAny(disposing, Task.Delay(TimeSpan.FromSeconds(1)));
            Assert.NotSame(disposing, premature);
            cancellationGate.Release.Set();

            Assert.Equal(CaptureOutcome.Cancelled, (await cancelling).Outcome);
            await disposing.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            disposalBoundary.Release.Set();
            cancellationGate.Release.Set();
            try
            {
                if (disposing is not null) await disposing;
            }
            finally { await spool.DisposeAsync(); }
        }
    }

    [Fact]
    public async Task DirectoryLeaseBlocksSubstitutionAfterValidation()
    {
        var sessionDirectory = Path.Combine(_root, "session-owned");
        var movedDirectory = Path.Combine(_root, "session-moved");
        var redirectTarget = Path.Combine(_root, "redirect-target");
        Directory.CreateDirectory(sessionDirectory);
        Directory.CreateDirectory(redirectTarget);
        Exception? substitutionFailure = null;
        var hooks = new CaptureSpoolTestHooks(AfterDirectoryValidated: () =>
        {
            try
            {
                Directory.Move(sessionDirectory, movedDirectory);
                Directory.CreateSymbolicLink(sessionDirectory, redirectTarget);
            }
            catch (Exception error) { substitutionFailure = error; }
        });

        await using var spool = await CaptureSpool.CreateForTestingAsync(Guid.NewGuid(), sessionDirectory, hooks: hooks);
        spool.Append(spool.SessionId, new byte[] { 1, 0 });
        await spool.StopAsync();

        Assert.NotNull(substitutionFailure);
        Assert.Equal(Path.GetFullPath(sessionDirectory), Path.GetDirectoryName(spool.Artifact.Path));
        Assert.Empty(Directory.GetFiles(redirectTarget));
    }

    [Fact]
    public async Task PostCreateHeaderFailureReturnsVerifiedRetainedArtifactState()
    {
        var hooks = new CaptureSpoolTestHooks(
            BeforeInitialHeaderAsync: _ => ValueTask.FromException(new IOException("private header failure")));

        var error = await Assert.ThrowsAsync<CaptureException>(() =>
            CaptureSpool.CreateForTestingAsync(Guid.NewGuid(), _root, hooks: hooks));

        Assert.Equal(CaptureErrorCode.WriteFailed, error.Code);
        var result = Assert.IsType<CaptureResult>(error.FailureResult);
        Assert.Equal(CaptureOutcome.FailedIncomplete, result.Outcome);
        Assert.Equal(0, result.AcceptedSamples);
        Assert.Equal(0, result.CommittedSamples);
        Assert.False(result.IsReadableWav);
        Assert.True(File.Exists(result.Artifact.Path));
        var identity = PhysicalFileIdentity.ResolveExistingFile(result.Artifact.Path);
        Assert.Equal(result.Artifact.VolumeSerialNumber, identity.VolumeSerialNumber);
        Assert.Equal(result.Artifact.FileIndex, identity.FileIndex);
        Assert.DoesNotContain(result.Artifact.Path, error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DestinationRejectionAfterHandleIdentityReturnsVerifiedUnreadableArtifact()
    {
        var hooks = new CaptureSpoolTestHooks(BeforeDestinationValidation: () =>
            throw new CaptureException(CaptureErrorCode.UnsafePath, "Controlled destination rejection."));

        var error = await Assert.ThrowsAsync<CaptureException>(() =>
            CaptureSpool.CreateForTestingAsync(Guid.NewGuid(), _root, hooks: hooks));

        Assert.Equal(CaptureErrorCode.UnsafePath, error.Code);
        Assert.Null(error.UnverifiedArtifact);
        var result = Assert.IsType<CaptureResult>(error.FailureResult);
        Assert.Equal(CaptureOutcome.FailedIncomplete, result.Outcome);
        Assert.Equal(CaptureErrorCode.UnsafePath, result.ErrorCode);
        Assert.Equal(0, result.AcceptedSamples);
        Assert.Equal(0, result.CommittedSamples);
        Assert.False(result.IsReadableWav);
        Assert.True(File.Exists(result.Artifact.Path));
        Assert.DoesNotContain(result.Artifact.Path, error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task InjectedDataWriteFailurePreservesCountsAndNeverReportsPrefixSuccess()
    {
        var session = Guid.NewGuid();
        var hooks = new CaptureSpoolTestHooks(BeforeDataWriteAsync: (_, _) => ValueTask.FromException(new IOException("secret path and pcm")));
        await using var spool = await CaptureSpool.CreateForTestingAsync(session, _root, hooks: hooks);
        spool.Append(session, new byte[] { 1, 0, 2, 0 });
        var result = await spool.StopAsync();

        Assert.Equal(CaptureOutcome.FailedIncomplete, result.Outcome);
        Assert.Equal(2, result.AcceptedSamples);
        Assert.Equal(0, result.CommittedSamples);
        Assert.Equal(CaptureErrorCode.WriteFailed, result.ErrorCode);
        var readerError = await ReadFailureAsync(spool);
        Assert.Equal(CaptureErrorCode.WriteFailed, readerError.Code);
        Assert.DoesNotContain("secret", readerError.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task InjectedDiskReadFailureIsSanitizedAndSealsALiveCapture()
    {
        var session = Guid.NewGuid();
        var hooks = new CaptureSpoolTestHooks(BeforeReadAsync: (_, _) => ValueTask.FromException(new IOException("secret read path")));
        await using var spool = await CaptureSpool.CreateForTestingAsync(session, _root, hooks: hooks);
        spool.Append(session, new byte[] { 1, 0 });

        var readerError = await ReadFailureAsync(spool);
        var result = await spool.Completion;

        Assert.Equal(CaptureErrorCode.WriteFailed, readerError.Code);
        Assert.DoesNotContain("secret", readerError.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(CaptureOutcome.FailedIncomplete, result.Outcome);
        Assert.Equal(CaptureErrorCode.WriteFailed, result.ErrorCode);
        Assert.Equal(CaptureErrorCode.Sealed, Assert.Throws<CaptureException>(() => spool.Append(session, new byte[] { 2, 0 })).Code);
    }

    [Fact]
    public async Task InjectedFinalHeaderFailureMakesCommittedPrefixUnreadableAndIncomplete()
    {
        var session = Guid.NewGuid();
        var hooks = new CaptureSpoolTestHooks(BeforeFinalizeAsync: _ => ValueTask.FromException(new IOException("secret final path")));
        await using var spool = await CaptureSpool.CreateForTestingAsync(session, _root, hooks: hooks);
        spool.Append(session, new byte[] { 1, 0, 2, 0 });
        var result = await spool.StopAsync();

        Assert.Equal(CaptureOutcome.FailedIncomplete, result.Outcome);
        Assert.Equal(2, result.AcceptedSamples);
        Assert.Equal(2, result.CommittedSamples);
        Assert.False(result.IsReadableWav);
        Assert.Equal(CaptureErrorCode.FinalizationFailed, result.ErrorCode);
        Assert.Equal(CaptureErrorCode.FinalizationFailed, (await ReadFailureAsync(spool)).Code);
        await spool.DisposeAsync();
        Assert.Throws<TranscriptionException>(() => CanonicalWav.Open(result.Artifact.Path));
    }

    [Fact]
    public async Task CreatesExclusiveRandomOwnedFileAndGuardsStableIdentityWhileLive()
    {
        var existing = Path.Combine(_root, "existing.wav");
        await File.WriteAllTextAsync(existing, "do not overwrite");
        var session = Guid.NewGuid();
        CaptureArtifact artifact;
        await using (var spool = await CaptureSpool.CreateAsync(session, _root))
        {
            artifact = spool.Artifact;
            Assert.Equal(Path.GetFullPath(_root), Path.GetDirectoryName(artifact.Path));
            Assert.NotEqual(existing, artifact.Path);
            Assert.Throws<IOException>(() => File.Open(artifact.Path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite).Dispose());
            Assert.Throws<IOException>(() => File.Delete(artifact.Path));
            var physical = PhysicalFileIdentity.ResolveExistingFile(artifact.Path);
            Assert.Equal(physical.VolumeSerialNumber, artifact.VolumeSerialNumber);
            Assert.Equal(physical.FileIndex, artifact.FileIndex);
            spool.Append(session, new byte[] { 1, 0 });
            await spool.StopAsync();
            Assert.Throws<IOException>(() => File.Delete(artifact.Path));
        }

        Assert.Equal("do not overwrite", await File.ReadAllTextAsync(existing));
        File.Delete(artifact.Path);
        Assert.False(File.Exists(artifact.Path));
    }

    [Fact]
    public async Task RejectsEmptyRelativeUncAndReparseSessionDirectories()
    {
        await AssertUnsafeAsync(Guid.Empty, _root);
        await AssertUnsafeAsync(Guid.NewGuid(), "relative-session-directory");
        await AssertUnsafeAsync(Guid.NewGuid(), @"\\server\share\session");

        var outside = Path.Combine(_root, "outside");
        var link = Path.Combine(_root, "linked-session");
        Directory.CreateDirectory(outside);
        try { Directory.CreateSymbolicLink(link, outside); }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or PlatformNotSupportedException) { return; }
        await AssertUnsafeAsync(Guid.NewGuid(), link);
        Assert.Empty(Directory.GetFiles(outside));
    }

    private static async Task AssertUnsafeAsync(Guid session, string directory)
    {
        var error = await Assert.ThrowsAsync<CaptureException>(() => CaptureSpool.CreateAsync(session, directory));
        Assert.Contains(error.Code, new[] { CaptureErrorCode.InvalidSession, CaptureErrorCode.UnsafePath });
    }

    private static async Task<CaptureException> ReadFailureAsync(CaptureSpool spool)
    {
        return await Assert.ThrowsAsync<CaptureException>(async () =>
        {
            await foreach (var _ in spool.ReadFramesAsync()) { }
        });
    }

    private static async Task<byte[]> ReadAllAsync(IAsyncEnumerable<ReadOnlyMemory<byte>> frames)
    {
        using var output = new MemoryStream();
        await foreach (var frame in frames) output.Write(frame.Span);
        return output.ToArray();
    }

    private static IEnumerable<int> ChunkSizes(int byteCount)
    {
        while (byteCount > 0)
        {
            var size = Math.Min(byteCount, CapturePcm16.MaxFrameBytes);
            yield return size;
            byteCount -= size;
        }
    }

    private sealed class AsyncGate
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask WaitAsync(ReadOnlyMemory<byte> _, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
        }

        public async ValueTask WaitReadAsync(Memory<byte> _, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
        }
    }

    private sealed class AsyncFinalizeGate
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask WaitAsync(CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
        }
    }

    private sealed class BlockingCancellationGate : IDisposable
    {
        private int _calls;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new(initialState: false);

        public void BlockFirst()
        {
            if (Interlocked.Increment(ref _calls) != 1) return;
            Entered.TrySetResult();
            Release.Wait();
        }

        public void Dispose() => Release.Dispose();
    }

    private sealed class BlockingDisposalBoundary : IDisposable
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new(initialState: false);

        public void Block()
        {
            Entered.TrySetResult();
            Release.Wait();
        }

        public void Dispose() => Release.Dispose();
    }
}
