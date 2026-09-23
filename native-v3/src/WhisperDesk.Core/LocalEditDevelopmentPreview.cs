namespace WhisperDesk.Core;

public sealed class LocalEditDevelopmentPreview : IAsyncDisposable
{
    private readonly object _gate = new();
    private Task? _disposeTask;

    private LocalEditDevelopmentPreview(ILocalEditProvider provider, LocalEditModelSpec model)
    {
        Provider = provider;
        Model = model;
    }

    public ILocalEditProvider Provider { get; }
    public LocalEditModelSpec Model { get; }

    public static LocalEditDevelopmentPreview Create(LocalEditPreviewDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        return Compose(descriptor, static (build, _, profile) => new LocalEditProvider(
            new WindowsLocalEditPeerFactory(build), profile, TimeProvider.System));
    }

    internal static LocalEditDevelopmentPreview CreateForTest(
        LocalEditPreviewDescriptor descriptor,
        Func<LocalEditDeveloperBuild, LocalEditModelSpec, LocalEditProfile, ILocalEditProvider> createProvider)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(createProvider);
        return Compose(descriptor, createProvider);
    }

    private static LocalEditDevelopmentPreview Compose(
        LocalEditPreviewDescriptor descriptor,
        Func<LocalEditDeveloperBuild, LocalEditModelSpec, LocalEditProfile, ILocalEditProvider> createProvider)
    {
        var provider = createProvider(descriptor.InternalBuild, descriptor.Model,
                LocalEditDeveloperRuntime.CreateQwen35Profile(descriptor.InternalBuild)) ??
            throw new InvalidOperationException("The local edit development provider is unavailable.");
        return new LocalEditDevelopmentPreview(provider, descriptor.Model);
    }

    public ValueTask DisposeAsync()
    {
        TaskCompletionSource? completion = null;
        Task result;
        lock (_gate)
        {
            if (_disposeTask is not null) return new ValueTask(_disposeTask);
            completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _disposeTask = completion.Task;
            result = _disposeTask;
        }

        _ = CompleteProviderDisposalAsync(completion);
        return new ValueTask(result);
    }

    private async Task CompleteProviderDisposalAsync(TaskCompletionSource completion)
    {
        try
        {
            await Provider.DisposeAsync().ConfigureAwait(false);
            completion.TrySetResult();
        }
        catch (OperationCanceledException exception)
        {
            completion.TrySetCanceled(exception.CancellationToken);
        }
        catch (Exception exception)
        {
            completion.TrySetException(exception);
        }
    }

    public override string ToString() => "LocalEditDevelopmentPreview([redacted])";
}
