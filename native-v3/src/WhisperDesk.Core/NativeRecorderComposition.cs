using System.Runtime.Versioning;

namespace WhisperDesk.Core;

[SupportedOSPlatform("windows")]
internal sealed record NativeRecorderPreparation(
    VadMaterializationState State,
    IsolatedVadClient? Client = null,
    Func<Task<VadCleanupResult>>? Cleanup = null)
{
    internal static NativeRecorderPreparation Unavailable { get; } = new(VadMaterializationState.Unavailable);

    internal static NativeRecorderPreparation FromMaterialization(
        VadMaterializationResult result,
        IVadWindowsBindings? bindings = null,
        TimeProvider? timeProvider = null)
    {
        if (result.State == VadMaterializationState.Prepared && result.Owner is not null && result.Descriptor is not null)
        {
            var client = new IsolatedVadClient(result.Descriptor, bindings, timeProvider);
            return new(result.State, client, result.Owner.CleanupAfterRetirementAsync);
        }
        return new(result.State, Cleanup: result.Owner is null ? null : result.Owner.CleanupAfterRetirementAsync);
    }
}

/// <summary>
/// Owns the native recorder, its optional isolated VAD client, and the exact materialization lifetime.
/// Construction is inert; VAD preparation is admitted only by a new recording whose VAD option is enabled.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class NativeRecorderComposition : IAsyncDisposable
{
    private static readonly TimeSpan DefaultPreparationBudget = TimeSpan.FromSeconds(30);
    private readonly object _gate = new();
    private readonly Func<CancellationToken, Task<NativeRecorderPreparation>> _prepare;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _preparationBudget;
    private readonly CancellationTokenSource _lifetimeCancellation = new();
    private readonly TaskCompletionSource<NativeRecorderShutdownResult> _shutdownCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private NativeVadAvailability _availability = new(NativeVadAvailabilityState.NotPrepared);
    private Task<IsolatedVadClient?>? _preparation;
    private IsolatedVadClient? _client;
    private Func<Task<VadCleanupResult>>? _cleanup;
    private Task<VadCleanupResult>? _clientSettlement;
    private bool _clientCreated;
    private bool _clientUsable;
    private bool _storageAttention;
    private bool _terminal;
    private Task? _shutdownWorker;

    private NativeRecorderComposition(
        string sessionDirectory,
        Func<IRecorderSource> sourceFactory,
        Func<TranscriptRecord, CancellationToken, Task> save,
        RecoveryService? recoveryService,
        Func<CancellationToken, Task<NativeRecorderPreparation>> prepare,
        TimeProvider? timeProvider,
        TimeSpan preparationBudget)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionDirectory);
        ArgumentNullException.ThrowIfNull(sourceFactory);
        ArgumentNullException.ThrowIfNull(save);
        ArgumentNullException.ThrowIfNull(prepare);
        if (preparationBudget <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(preparationBudget));

        _prepare = prepare;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _preparationBudget = preparationBudget;
        Coordinator = LiveRecorderCoordinator.CreateWithVadAcquisition(
            sessionDirectory, sourceFactory, save,
            (id, token) => CaptureSpool.CreateAsync(id, sessionDirectory, cancellationToken: token),
            AcquireClientAsync, recoveryService);
    }

    public LiveRecorderCoordinator Coordinator { get; }

    public NativeVadAvailability VadAvailability
    {
        get { lock (_gate) return _availability; }
    }

    public Task<NativeRecorderShutdownResult> ShutdownCompletion => _shutdownCompletion.Task;

    public static NativeRecorderComposition CreateCurrentApplication(
        string sessionDirectory,
        Func<IRecorderSource> sourceFactory,
        Func<TranscriptRecord, CancellationToken, Task> save,
        RecoveryService? recoveryService = null) =>
        new(sessionDirectory, sourceFactory, save, recoveryService,
            _ => Task.FromResult(NativeRecorderPreparation.Unavailable),
            null, DefaultPreparationBudget);

#if WHISPERDESK_VAD_ENGINEERING_PREVIEW
    public static NativeRecorderComposition CreateEngineeringPreviewCurrentApplication(
        string sessionDirectory,
        string isolatedRuntimeParent,
        Func<IRecorderSource> sourceFactory,
        Func<TranscriptRecord, CancellationToken, Task> save,
        RecoveryService? recoveryService = null)
    {
        ValidatePreviewIsolation(sessionDirectory, isolatedRuntimeParent);
        return new(sessionDirectory, sourceFactory, save, recoveryService,
            token => PrepareCurrentApplicationAsync(isolatedRuntimeParent, token),
            null, DefaultPreparationBudget);
    }
#endif

    internal static NativeRecorderComposition CreateForTests(
        string sessionDirectory,
        Func<IRecorderSource> sourceFactory,
        Func<TranscriptRecord, CancellationToken, Task> save,
        Func<CancellationToken, Task<NativeRecorderPreparation>> prepare,
        RecoveryService? recoveryService = null,
        TimeProvider? timeProvider = null,
        TimeSpan? preparationBudget = null) =>
        new(sessionDirectory, sourceFactory, save, recoveryService, prepare, timeProvider,
            preparationBudget ?? DefaultPreparationBudget);

    private Task<IsolatedVadClient?> AcquireClientAsync(CancellationToken operationToken)
    {
        lock (_gate)
        {
            if (_terminal || _storageAttention) return Task.FromResult<IsolatedVadClient?>(null);
            if (_client is not null && _clientUsable) return Task.FromResult<IsolatedVadClient?>(_client);
            if (_clientCreated) return Task.FromResult<IsolatedVadClient?>(null);
            if (_preparation is null || _preparation.IsCompleted)
            {
                _availability = new(NativeVadAvailabilityState.Preparing);
                _preparation = PrepareAndPublishAsync(operationToken);
            }
            return _preparation;
        }
    }

    private async Task<IsolatedVadClient?> PrepareAndPublishAsync(CancellationToken operationToken)
    {
        using var timeout = new CancellationTokenSource(_preparationBudget, _timeProvider);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            operationToken, _lifetimeCancellation.Token, timeout.Token);
        NativeRecorderPreparation result;
        try
        {
            result = await Task.Run(() => _prepare(cancellation.Token), CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            result = NativeRecorderPreparation.Unavailable;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            result = NativeRecorderPreparation.Unavailable;
        }

        IsolatedVadClient? publish = null;
        IsolatedVadClient? rejectedClient = null;
        Func<Task<VadCleanupResult>>? rejectedCleanup = null;
        lock (_gate)
        {
            if (result.State == VadMaterializationState.StorageAttention)
            {
                _storageAttention = true;
                _cleanup = result.Cleanup;
                _availability = new(NativeVadAvailabilityState.StorageAttention);
            }
            else if (result.State == VadMaterializationState.Prepared && result.Client is not null &&
                     result.Cleanup is not null && !_clientCreated)
            {
                _clientCreated = true;
                _client = result.Client;
                _cleanup = result.Cleanup;
                if (_terminal || cancellation.IsCancellationRequested)
                {
                    _clientUsable = false;
                    _availability = new(NativeVadAvailabilityState.RetirementPending);
                    rejectedClient = result.Client;
                    rejectedCleanup = result.Cleanup;
                }
                else
                {
                    _clientUsable = true;
                    _availability = new(NativeVadAvailabilityState.Ready);
                    publish = result.Client;
                }
            }
            else if (!_terminal)
            {
                _availability = new(NativeVadAvailabilityState.Unavailable);
            }
        }
        if (rejectedClient is not null)
        {
            rejectedClient.RequestShutdown();
            await rejectedClient.RetirementConfirmed.ConfigureAwait(false);
            var cleanupResult = await rejectedCleanup!().ConfigureAwait(false);
            lock (_gate)
            {
                _clientSettlement = Task.FromResult(cleanupResult);
                _storageAttention |= cleanupResult.State == VadCleanupState.StorageAttention;
                if (_storageAttention) _availability = new(NativeVadAvailabilityState.StorageAttention);
                else if (!_terminal) _availability = new(NativeVadAvailabilityState.Unavailable);
            }
        }
        return publish;
    }

    public void RequestShutdown()
    {
        ValueTask coordinatorShutdown;
        IsolatedVadClient? client;
        lock (_gate)
        {
            if (_terminal) return;
            _terminal = true;
            _availability = new(NativeVadAvailabilityState.Closing);
            _lifetimeCancellation.Cancel();
            coordinatorShutdown = Coordinator.DisposeAsync();
            client = _client;
            client?.RequestShutdown();
            _shutdownWorker = SettleShutdownAsync(coordinatorShutdown.AsTask());
        }
    }

    private async Task SettleShutdownAsync(Task coordinatorShutdown)
    {
        try
        {
            Task? preparation;
            lock (_gate) preparation = _preparation;
            if (preparation is null) await coordinatorShutdown.ConfigureAwait(false);
            else await Task.WhenAll(coordinatorShutdown, preparation).ConfigureAwait(false);

            IsolatedVadClient? client;
            Func<Task<VadCleanupResult>>? cleanup;
            Task<VadCleanupResult>? clientSettlement;
            lock (_gate)
            {
                client = _client;
                cleanup = _cleanup;
                clientSettlement = _clientSettlement;
                if (client is not null) _availability = new(NativeVadAvailabilityState.RetirementPending);
            }
            VadCleanupResult? cleanupResult;
            if (client is not null)
            {
                if (clientSettlement is not null) cleanupResult = await clientSettlement.ConfigureAwait(false);
                else
                {
                    client.RequestShutdown();
                    await client.RetirementConfirmed.ConfigureAwait(false);
                    cleanupResult = cleanup is null ? null : await cleanup().ConfigureAwait(false);
                }
            }
            else cleanupResult = cleanup is null ? null : await cleanup().ConfigureAwait(false);
            NativeRecorderShutdownResult result;
            lock (_gate)
            {
                _storageAttention |= cleanupResult?.State == VadCleanupState.StorageAttention;
                result = new(_storageAttention
                    ? NativeRecorderShutdownState.StorageAttention
                    : NativeRecorderShutdownState.Closed);
                _availability = new(_storageAttention
                    ? NativeVadAvailabilityState.StorageAttention
                    : NativeVadAvailabilityState.Closed);
            }
            _shutdownCompletion.TrySetResult(result);
        }
        catch (Exception exception)
        {
            _shutdownCompletion.TrySetException(exception);
        }
        finally
        {
            _lifetimeCancellation.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        RequestShutdown();
        _ = await ShutdownCompletion.ConfigureAwait(false);
    }

#if WHISPERDESK_VAD_ENGINEERING_PREVIEW
    private static async Task<NativeRecorderPreparation> PrepareCurrentApplicationAsync(
        string isolatedRuntimeParent,
        CancellationToken token)
    {
        var result = await VadPrivateMaterializer.PrepareCurrentApplicationAsync(isolatedRuntimeParent, token)
            .ConfigureAwait(false);
        return NativeRecorderPreparation.FromMaterialization(result);
    }

    private static void ValidatePreviewIsolation(string sessionDirectory, string isolatedRuntimeParent)
    {
        if (!Path.IsPathFullyQualified(sessionDirectory))
            throw new ArgumentException("Engineering-preview session directory must be an absolute isolated path.", nameof(sessionDirectory));
        if (!Path.IsPathFullyQualified(isolatedRuntimeParent))
            throw new ArgumentException("Engineering-preview runtime parent must be an absolute isolated path.", nameof(isolatedRuntimeParent));
        var session = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sessionDirectory));
        var runtime = Path.TrimEndingDirectorySeparator(Path.GetFullPath(isolatedRuntimeParent));
        if (string.Equals(session, runtime, StringComparison.OrdinalIgnoreCase) ||
            IsBelow(session, runtime) || IsBelow(runtime, session))
            throw new ArgumentException("Engineering-preview runtime and session paths must be distinct isolated siblings.");
    }

    private static bool IsBelow(string path, string parent) =>
        path.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
#endif
}
