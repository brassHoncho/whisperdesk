using System.Collections.ObjectModel;
using System.Globalization;

namespace WhisperDesk.Core;

public sealed record RuntimeConfigurationResolution(RecorderConfiguration? Configuration, string? Error);

public static class RuntimeSetupPolicy
{
    public const string SelectionKey = "runtime_selection";
    public const string BuiltinSelection = "builtin-speech-cpu-v1";

    internal static readonly string[] EditKeys =
    [
        "provider", "runtime", "model", "hash", "native_host", "native_runtime", "model_bytes", "requested_device", "microphone",
    ];

    private static readonly HashSet<string> RuntimeIdentityKeys = new(
        ["provider", "runtime", "native_host", "native_runtime", "requested_device"], StringComparer.Ordinal);
    private static readonly HashSet<string> AllowedEditKeys = new(EditKeys, StringComparer.Ordinal);

    public static bool IsUnconfigured(IReadOnlyDictionary<string, string?> raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        return RecorderConfiguration.Keys.Append(SelectionKey).All(key => !raw.TryGetValue(key, out var value) || value is null);
    }

    public static IReadOnlyDictionary<string, string> BuildEditPatch(IReadOnlyDictionary<string, string> changedRawFields)
    {
        ArgumentNullException.ThrowIfNull(changedRawFields);
        var patch = new Dictionary<string, string>(StringComparer.Ordinal);
        var clearSelection = false;
        foreach (var (key, value) in changedRawFields)
        {
            if (!AllowedEditKeys.Contains(key) || value is null)
                throw new ArgumentException("Only known runtime settings with non-null raw values may be edited.", nameof(changedRawFields));
            patch[key] = value;
            clearSelection |= RuntimeIdentityKeys.Contains(key);
        }
        if (clearSelection) patch[SelectionKey] = "";
        return new ReadOnlyDictionary<string, string>(patch);
    }

    public static IReadOnlyDictionary<string, string> BuildBuiltinActivationSettings(
        BundledSpeechRuntime runtime, string verifiedModelPath, ModelDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        if (string.IsNullOrWhiteSpace(verifiedModelPath) || !Path.IsPathFullyQualified(verifiedModelPath))
            throw new ArgumentException("An absolute verified model path is required.", nameof(verifiedModelPath));
        if (descriptor != ModelCatalog.NemotronEnglish06BQ8Preview)
            throw new ArgumentException("The model descriptor is not the pinned built-in model.", nameof(descriptor));
        return ReadOnly(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [SelectionKey] = BuiltinSelection,
            ["provider"] = "NemoNative",
            ["runtime"] = "",
            ["model"] = verifiedModelPath,
            ["hash"] = descriptor.Sha256,
            ["native_host"] = "",
            ["native_runtime"] = "",
            ["model_bytes"] = descriptor.ExpectedSize.ToString(CultureInfo.InvariantCulture),
            ["requested_device"] = "-1",
        });
    }

    public static RuntimeConfigurationResolution ResolveEffective(
        RecorderConfiguration logical, BundledSpeechRuntimeInspection? inspection)
    {
        ArgumentNullException.ThrowIfNull(logical);
        if (string.IsNullOrEmpty(logical.RuntimeSelection))
            return new(logical with { ResolvedRuntime = null }, null);
        if (!string.Equals(logical.RuntimeSelection, BuiltinSelection, StringComparison.Ordinal))
            return Refused();
        if (logical.Kind != "NemoNative" || logical.RequestedDevice != -1 ||
            logical.Runtime != "" || logical.NativeHost != "" || logical.NativeRuntime != "")
            return Refused();
        if (inspection is not { Status: BundledSpeechRuntimeStatus.Available, Runtime: not null } ||
            inspection.Runtime.Profile != "speech-cpu-v1")
            return Refused();
        return new(logical with { ResolvedRuntime = inspection.Runtime }, null);
    }

    internal static string? BuiltinResolutionError(RecorderConfiguration configuration)
    {
        if (configuration.RuntimeSelection != BuiltinSelection) return null;
        return HasResolvedBuiltinRuntime(configuration)
            ? null
            : "The built-in runtime selection is unresolved or conflicting.";
    }

    internal static bool HasResolvedBuiltinRuntime(RecorderConfiguration configuration) =>
        configuration.RuntimeSelection == BuiltinSelection && configuration.Kind == "NemoNative" && configuration.RequestedDevice == -1 &&
        configuration.Runtime == "" && configuration.NativeHost == "" && configuration.NativeRuntime == "" &&
        configuration.ResolvedRuntime is { Profile: "speech-cpu-v1" };

    private static RuntimeConfigurationResolution Refused() =>
        new(null, "The runtime selection is unavailable or conflicts with the saved configuration.");
    private static IReadOnlyDictionary<string, string> ReadOnly(Dictionary<string, string> values) =>
        new ReadOnlyDictionary<string, string>(values);
}
