using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

[CollectionDefinition("RecoverySerial", DisableParallelization = true)]
public sealed class RecoverySerialCollection;

internal sealed class RecoveryTestFixture : IAsyncDisposable
{
    private RecoveryTestFixture(string root, AppPaths paths, NativeStore store)
    {
        Root = root;
        Paths = paths;
        Store = store;
        Service = new RecoveryService(store, paths);
    }

    internal string Root { get; }
    internal AppPaths Paths { get; }
    internal NativeStore Store { get; }
    internal RecoveryService Service { get; }

    internal static async Task<RecoveryTestFixture> CreateAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskRecoveryTests", Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(root);
        var store = new NativeStore(paths);
        await store.InitializeAsync();
        return new(root, paths, store);
    }

    internal async Task<(RecoverySession Session, CaptureResult Capture)> CreateRegisteredAsync(
        Guid? recordingId = null,
        DateTimeOffset? createdUtc = null)
    {
        var (session, capture) = await CreateLiveOwnerAsync(recordingId, createdUtc);
        try
        {
            var result = await session.RegisterCompleteAsync();
            Assert.Equal(RecoveryResultCode.Success, result.Code);
            return (session, capture);
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    internal async Task<(RecoverySession Session, CaptureResult Capture)> CreateLiveOwnerAsync(
        Guid? recordingId = null,
        DateTimeOffset? createdUtc = null,
        RecorderRequest? request = null)
    {
        var id = recordingId ?? Guid.NewGuid();
        var spool = await CaptureSpool.CreateAsync(id, Paths.Sessions);
        CaptureResult capture;
        try
        {
            spool.Append(id, new byte[] { 1, 0, 2, 0, 3, 0, 4, 0 });
            capture = await spool.StopAsync();
        }
        finally { await spool.DisposeAsync(); }
        request ??= new RecorderRequest(
            new RecorderConfiguration("WhisperCpp", "unused", "unused", new string('a', 64)),
            "",
            "default",
            [new VocabularyEntry(7, "default", "code x", "Codex")],
            new StubProvider());
        var session = Service.CreateLiveOwner(id, createdUtc ?? new DateTimeOffset(2025, 1, 2, 3, 4, 5, TimeSpan.Zero), request, capture);
        return (session, capture);
    }

    internal static RecorderRequest Request(
        string profile = "default",
        IReadOnlyList<VocabularyEntry>? vocabulary = null,
        RecorderConfiguration? configuration = null,
        ITranscriptionProvider? provider = null) => new(
            configuration ?? new RecorderConfiguration("WhisperCpp", "unused", "unused", new string('a', 64)),
            "",
            profile,
            vocabulary ?? [new VocabularyEntry(7, profile, "code x", "Codex")],
            provider ?? new StubProvider());

    public ValueTask DisposeAsync()
    {
        try { Directory.Delete(Root, true); } catch { }
        return ValueTask.CompletedTask;
    }

    internal sealed class StubProvider : ITranscriptionProvider
    {
        public ProviderCapabilities Capabilities { get; } = new(
            "local-provider", "Local", ProviderDestination.Local, false, true, new HashSet<string> { "en" });

        public Task<TranscriptionResult> TranscribeAsync(TranscriptionRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Recovery persistence tests must not invoke a provider.");
    }
}

internal sealed class RecoveryReadinessTimeoutException(bool ownershipSettled) : TimeoutException
{
    internal bool OwnershipSettled { get; } = ownershipSettled;
}

internal sealed class RecoverySettlementTimeoutException(bool ownershipSettled) : TimeoutException
{
    internal bool OwnershipSettled { get; } = ownershipSettled;
}

internal sealed class RecoveryBlockedOperation<T> : IAsyncDisposable
{
    private readonly CancellationTokenSource _cancellation = new();
    private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _lateAdmission = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly bool _releaseOnly;
    private readonly TimeSpan _settlementTimeout;
    private Task<T>? _operation;
    private Task? _disposal;

    internal RecoveryBlockedOperation(bool releaseOnly = false, bool delayHookAdmission = false, TimeSpan? settlementTimeout = null)
    {
        _releaseOnly = releaseOnly;
        _settlementTimeout = settlementTimeout ?? TimeSpan.FromSeconds(5);
        if (!delayHookAdmission) _lateAdmission.SetResult();
    }

    internal Func<CancellationToken, Task> CancellableHook => EnterAsync;
    internal Func<Task> ReleaseOnlyHook => () => EnterAsync(CancellationToken.None);
    internal bool IsDisposalCompleted => (_disposal ?? throw new InvalidOperationException("Disposal has not started.")).IsCompleted;

    internal void Start(Func<CancellationToken, Task<T>> operation)
    {
        if (_operation is not null) throw new InvalidOperationException("The blocked operation already started.");
        _operation = operation(_cancellation.Token);
    }

    internal async Task WaitUntilEnteredAsync(TimeSpan timeout)
    {
        try { await _entered.Task.WaitAsync(timeout); }
        catch (TimeoutException)
        {
            var settled = await SettleAsync(releaseLateAdmission: true);
            throw new RecoveryReadinessTimeoutException(settled);
        }
    }

    internal void StartDisposal(Func<Task> disposal)
    {
        if (_disposal is not null) throw new InvalidOperationException("Disposal already started.");
        _disposal = disposal();
    }

    internal async Task<T> ObserveOperationAsync()
    {
        var operation = _operation ?? throw new InvalidOperationException("The blocked operation has not started.");
        try { return await operation.WaitAsync(_settlementTimeout); }
        catch (TimeoutException) when (!operation.IsCompleted)
        {
            var settled = await SettleAsync(releaseLateAdmission: true);
            throw new RecoverySettlementTimeoutException(settled);
        }
    }

    internal async Task ObserveDisposalAsync()
    {
        var disposal = _disposal ?? throw new InvalidOperationException("Disposal has not started.");
        try { await disposal.WaitAsync(_settlementTimeout); }
        catch (TimeoutException) when (!disposal.IsCompleted)
        {
            var settled = await SettleAsync(releaseLateAdmission: true);
            throw new RecoverySettlementTimeoutException(settled);
        }
    }

    internal void CancelAndRelease()
    {
        _cancellation.Cancel();
        _release.TrySetResult();
    }

    internal void ReleaseLateAdmissionForRegression() => _lateAdmission.TrySetResult();

    public async ValueTask DisposeAsync()
    {
        _lateAdmission.TrySetResult();
        if (!await SettleAsync(releaseLateAdmission: true))
            throw new TimeoutException("The recovery test operation did not settle within its ownership deadline.");
        _cancellation.Dispose();
    }

    private async Task EnterAsync(CancellationToken cancellationToken)
    {
        await _lateAdmission.Task;
        _entered.TrySetResult();
        if (_releaseOnly) await _release.Task;
        else await _release.Task.WaitAsync(cancellationToken);
    }

    private async Task<bool> SettleAsync(bool releaseLateAdmission)
    {
        if (releaseLateAdmission) _lateAdmission.TrySetResult();
        _cancellation.Cancel();
        _release.TrySetResult();
        var settled = true;
        if (_operation is not null) settled &= await ObserveAsync(_operation);
        if (_disposal is not null) settled &= await ObserveAsync(_disposal);
        return settled;
    }

    private async Task<bool> ObserveAsync(Task task)
    {
        try { await task.WaitAsync(_settlementTimeout); return true; }
        catch (TimeoutException) when (!task.IsCompleted) { return false; }
        catch { return true; }
    }
}
