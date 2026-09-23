namespace WhisperDesk_App;

internal sealed record NativeStartupResult(bool Succeeded, bool NeedsSetup, string? Attention = null,
    string Destination = "dictate")
{
    internal bool ShouldShowSettings(bool closing, bool trayAvailable, bool engineeringPreview) =>
        !closing && (engineeringPreview || !trayAvailable || !Succeeded || NeedsSetup || Attention is not null);
}

/// <summary>One startup task, independent of a XAML Loaded event or surface visibility.</summary>
internal sealed class NativeStartupFlow(Func<Task<NativeStartupResult>> initialize)
{
    // The async wrapper caches synchronous faults as well as asynchronous results.
    private readonly Lazy<Task<NativeStartupResult>> _completion = new(async () => await initialize());
    internal Task<NativeStartupResult> RunAsync() => _completion.Value;
}
