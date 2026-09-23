using System.Globalization;
using System.Text.RegularExpressions;

namespace WhisperDesk.Core;

public sealed record RecorderConfiguration(string Kind, string Runtime, string Model, string Hash,
    string NativeHost = "", string NativeRuntime = "", long ExpectedBytes = 0, int RequestedDevice = -1,
    string RuntimeSelection = "")
{
    public BundledSpeechRuntime? ResolvedRuntime { get; internal init; }
    public bool IsNative => Kind == "NemoNative";
    public StreamingModel StreamingModel => new(Model, Hash, ExpectedBytes, RequestedDevice);
    public NativeHostSettings HostSettings => RuntimeSetupPolicy.HasResolvedBuiltinRuntime(this)
        ? new(ResolvedRuntime!.HostPath, ResolvedRuntime.RuntimeDirectory, "local package metadata matched")
        : new(NativeHost, NativeRuntime, "user-configured runtime; provenance unverified");
    public string? Validate()
    {
        if (!string.IsNullOrEmpty(RuntimeSelection) && RuntimeSelection != RuntimeSetupPolicy.BuiltinSelection)
            return "The runtime selection is unknown and cannot be used.";
        var resolutionError = RuntimeSetupPolicy.BuiltinResolutionError(this);
        if (resolutionError is not null) return resolutionError;
        if (Kind is not ("NemoNative" or "Nemo" or "WhisperCpp")) return "Choose a supported local provider.";
        if (!File.Exists(Model)) return "Choose an existing local model file.";
        if (!Regex.IsMatch(Hash, "\\A[0-9a-fA-F]{64}\\z")) return "Enter the expected model SHA-256.";
        if (IsNative)
        {
            var effectiveHost = HostSettings;
            if (!File.Exists(effectiveHost.ExecutablePath) || !Directory.Exists(effectiveHost.RuntimeDirectory))
                return "Choose the native host executable and its separate runtime directory.";
            if (ExpectedBytes <= 0) return "Enter a positive expected model byte count from a trusted descriptor.";
            if (RequestedDevice is < -1 or > 32) return "Requested processing must be CPU (-1) or device 0 through 32; actual backend is unavailable.";
        }
        else if (!File.Exists(Runtime)) return "Choose an existing CLI runtime executable.";
        return null;
    }
    public IReadOnlyDictionary<string, string> Settings(string? microphone = null)
    {
        var values = new Dictionary<string, string> { ["provider"] = Kind, ["runtime"] = Runtime, ["model"] = Model, ["hash"] = Hash,
            ["native_host"] = NativeHost, ["native_runtime"] = NativeRuntime, ["model_bytes"] = ExpectedBytes.ToString(CultureInfo.InvariantCulture),
            ["requested_device"] = RequestedDevice.ToString(CultureInfo.InvariantCulture), [RuntimeSetupPolicy.SelectionKey] = RuntimeSelection };
        if (microphone is not null) values["microphone"] = microphone;
        return values;
    }
    public static RecorderConfiguration FromSettings(IReadOnlyDictionary<string, string?> values)
    {
        string V(string name, string fallback = "") => values.GetValueOrDefault(name) ?? fallback;
        return new(V("provider", "Nemo"), V("runtime"), V("model"), V("hash"), V("native_host"), V("native_runtime"),
            long.TryParse(V("model_bytes"), out var bytes) ? bytes : 0, int.TryParse(V("requested_device", "-1"), out var device) ? device : -2,
            V(RuntimeSetupPolicy.SelectionKey));
    }
    public static readonly string[] Keys = ["provider", "runtime", "model", "hash", "native_host", "native_runtime", "model_bytes", "requested_device", RuntimeSetupPolicy.SelectionKey];
}

/// <summary>App lifetime ownership. Caller serializes acquisition with recorder/configuration operations.</summary>
public sealed class RecorderProviderCache : IAsyncDisposable
{
    private readonly Func<RecorderConfiguration, ITranscriptionProvider> _factory;
    private RecorderConfiguration? _configuration;
    private ITranscriptionProvider? _provider;
    private bool _disposed;
    public RecorderProviderCache(Func<RecorderConfiguration, ITranscriptionProvider>? factory = null) => _factory = factory ?? (c => c.IsNative
        ? new NativeStreamingProvider(c.HostSettings, c.StreamingModel)
        : new LocalCliProvider(c.Kind == "WhisperCpp" ? LocalCliKind.WhisperCpp : LocalCliKind.Nemo,
            new(c.Runtime, c.Model, c.Hash, Math.Max(1, Environment.ProcessorCount / 2))));
    public async Task<ITranscriptionProvider> GetAsync(RecorderConfiguration configuration, bool idle)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!idle) throw new InvalidOperationException("Provider configuration is frozen during a recording or retained retry.");
        var resolutionError = RuntimeSetupPolicy.BuiltinResolutionError(configuration);
        if (resolutionError is not null || (!string.IsNullOrEmpty(configuration.RuntimeSelection) &&
            configuration.RuntimeSelection != RuntimeSetupPolicy.BuiltinSelection))
        {
            if (_provider is IAsyncDisposable rejectedProvider) await rejectedProvider.DisposeAsync().ConfigureAwait(false);
            _provider = null; _configuration = null;
            throw new InvalidOperationException(resolutionError ?? "The runtime selection is unknown.");
        }
        if (_configuration == configuration && _provider is not null) return _provider;
        if (_provider is IAsyncDisposable old) await old.DisposeAsync().ConfigureAwait(false);
        _provider = null; _configuration = null;
        _provider = _factory(configuration); _configuration = configuration;
        return _provider;
    }
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return; _disposed = true;
        if (_provider is IAsyncDisposable provider) await provider.DisposeAsync().ConfigureAwait(false);
        _provider = null; _configuration = null;
    }
}
