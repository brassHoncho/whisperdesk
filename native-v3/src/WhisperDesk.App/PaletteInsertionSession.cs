using WhisperDesk.Core;

namespace WhisperDesk_App;

internal sealed record PaletteInsertionResources(IInsertionAdapter Adapter, IAsyncDisposable Lifetime);
internal sealed class PaletteInsertionStartupException(PaletteInsertionResources resources, Exception inner)
    : Exception("Palette insertion startup cleanup could not be confirmed.", inner)
{
    internal PaletteInsertionResources Resources { get; } = resources;
}

// One UI-dispatcher-owned opening, one target, one attempt. Never shared with recording.
internal sealed class PaletteInsertionSession(
    Func<ExpectedInsertionTarget, IReadOnlyList<ushort>, CancellationToken, Task<PaletteInsertionResources>> start,
    TimeProvider time) : IAsyncDisposable
{
    private readonly CancellationTokenSource _cancel = new();
    private readonly Guid _source = Guid.NewGuid();
    private PaletteInsertionResources? _resources;
    private InsertionCoordinator? _coordinator;
    private InsertionTicket? _ticket;
    private Task<bool>? _capture;
    private Task<InsertionOfferResult>? _offer;
    private Task? _retirement;
    private bool _consumed;
    internal CancellationToken Token => _cancel.Token;
    internal bool Ready => _capture?.IsCompletedSuccessfully == true && _capture.Result && !_consumed && !_cancel.IsCancellationRequested;

    internal Task<bool> CaptureAsync(ExpectedInsertionTarget expected, IReadOnlyList<ushort> keys)
        => _capture ??= CaptureCoreAsync(expected, keys);

    private async Task<bool> CaptureCoreAsync(ExpectedInsertionTarget expected, IReadOnlyList<ushort> keys)
    {
        try { _resources = await start(expected, keys, Token); }
        catch (PaletteInsertionStartupException error) { _resources = error.Resources; throw; }
        Token.ThrowIfCancellationRequested();
        _coordinator = new(_resources.Adapter, time);
        _ticket = _coordinator.BeginCapture(new InsertionPolicySnapshot(Guid.NewGuid(),
            InsertionPolicySnapshot.CurrentRulesRevision, false, [], smartSpacingEnabled: false));
        return await _coordinator.CaptureCompletion(_ticket) is TargetCaptured && !Token.IsCancellationRequested;
    }

    internal Task<InsertionOfferResult> ApplyOnceAsync(string original)
    {
        if (!Ready || _coordinator is null || _ticket is null) throw new InvalidOperationException("The palette target is no longer available.");
        _consumed = true;
        _coordinator.BindSource(_ticket, _source);
        return _offer = _coordinator.OfferSourceTextAsync(_ticket, _source, original, Token);
    }

    internal void Cancel()
    {
        _cancel.Cancel();
        _coordinator?.Close();
    }

    public ValueTask DisposeAsync() => new(_retirement ??= RetireAsync());
    private async Task RetireAsync()
    {
        Cancel();
        try { if (_capture is not null) await _capture; } catch { /* Startup retains failed cleanup ownership. */ }
        try { if (_offer is not null) await _offer; } catch { /* Retirement must still settle the helper. */ }
        _coordinator?.Close();
        if (_resources is not null) await _resources.Lifetime.DisposeAsync();
        // Keep the token readable for late UI continuations and do not release a
        // failed resource epoch. A faulted retirement blocks replacement.
    }

    internal static PaletteInsertionSession CreateProduction() => new(async (expected, keys, token) =>
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Runtime", "insertion", "insertion-host.exe");
        var artifact = await InsertionRuntimeArtifact.OpenAsync(path, token);
        try
        {
            var adapter = await WindowsInsertionAdapter.StartAsync(new(path, keys,
                dispatchMode: InsertionDispatchMode.TargetAddressedEdit, expectedTarget: expected), token);
            return new(adapter, new OwnedRuntime(adapter, artifact));
        }
        catch (InsertionCleanupException error)
        {
            throw new PaletteInsertionStartupException(new(error.Adapter, new OwnedRuntime(error.Adapter, artifact)), error);
        }
        catch { artifact.Dispose(); throw; }
    }, TimeProvider.System);

    private sealed class OwnedRuntime(WindowsInsertionAdapter adapter, IDisposable artifact) : IAsyncDisposable
    {
        private Task? _retirement;
        public ValueTask DisposeAsync() => new(_retirement ??= RetireAsync());
        private async Task RetireAsync() { await adapter.DisposeAsync(); artifact.Dispose(); }
    }

    internal static string Describe(InsertionOfferResult result) => result is InsertionOfferAdmitted { Result: var receipt }
        ? receipt.Outcome switch
        {
            InsertionOutcome.ConfirmedByAdapterObservation => "Applied to your original field.",
            InsertionOutcome.SubmittedUnconfirmed => "Could not confirm insertion. Check your app before trying again.",
            _ => "Text was not inserted. The original field is unavailable or changed. Copy remains available."
        }
        : "This Apply attempt is no longer available. Copy remains available.";
}
