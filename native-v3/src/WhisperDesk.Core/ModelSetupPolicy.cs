namespace WhisperDesk.Core;

public sealed record ModelSelectionPatchResult(IReadOnlyDictionary<string, string>? Settings, string? Error);

public sealed record ModelSetupActivity(
    SessionState SessionState,
    bool IsDataTransferActive,
    bool HasRetainedAudio,
    bool IsRecorderGateAvailable,
    bool IsModelOperationActive);

public static class ModelSetupPolicy
{
    public static ModelSelectionPatchResult BuildModelSelectionPatch(
        string verifiedModelPath,
        ModelDescriptor descriptor,
        IReadOnlyDictionary<string, string?> currentRaw)
    {
        if (string.IsNullOrWhiteSpace(verifiedModelPath) || !Path.IsPathFullyQualified(verifiedModelPath) ||
            descriptor != ModelCatalog.NemotronEnglish06BQ8Preview)
            return RefusedModelPatch();
        ArgumentNullException.ThrowIfNull(currentRaw);
        var provider = currentRaw.GetValueOrDefault("provider");
        if (provider is not ("Nemo" or "NemoNative")) return RefusedModelPatch();
        var selection = currentRaw.GetValueOrDefault(RuntimeSetupPolicy.SelectionKey);
        if (!string.IsNullOrEmpty(selection) && selection != RuntimeSetupPolicy.BuiltinSelection) return RefusedModelPatch();
        if (selection == RuntimeSetupPolicy.BuiltinSelection &&
            (provider != "NemoNative" || currentRaw.GetValueOrDefault("requested_device") != "-1" ||
             currentRaw.GetValueOrDefault("runtime") != "" || currentRaw.GetValueOrDefault("native_host") != "" ||
             currentRaw.GetValueOrDefault("native_runtime") != ""))
            return RefusedModelPatch();
        IReadOnlyDictionary<string, string> patch = new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["model"] = verifiedModelPath,
                ["hash"] = descriptor.Sha256,
                ["model_bytes"] = descriptor.ExpectedSize.ToString(System.Globalization.CultureInfo.InvariantCulture),
            });
        return new(patch, null);
    }

    private static ModelSelectionPatchResult RefusedModelPatch() =>
        new(null, "The verified model cannot be applied to the current raw runtime selection.");

    public static bool CanChangeModel(ModelSetupActivity activity) =>
        activity.SessionState is not (SessionState.Starting or SessionState.Recording or SessionState.Transcribing or SessionState.Cancelling) &&
        !activity.IsDataTransferActive &&
        activity.IsRecorderGateAvailable &&
        !activity.IsModelOperationActive;

    public static void ReleaseRecorderGateAndRefresh(SemaphoreSlim recorderGate, Action refreshControls)
    {
        ArgumentNullException.ThrowIfNull(recorderGate);
        ArgumentNullException.ThrowIfNull(refreshControls);
        recorderGate.Release();
        refreshControls();
    }

    public static IReadOnlyDictionary<string, string> BuildActivationSettings(
        string runtime,
        string verifiedModelPath,
        ModelDescriptor descriptor,
        string? microphoneId,
        RecorderConfiguration? current = null)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        if (string.IsNullOrWhiteSpace(verifiedModelPath)) throw new ArgumentException("A verified model path is required.", nameof(verifiedModelPath));
        ArgumentNullException.ThrowIfNull(descriptor);
        var settings = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["runtime"] = runtime,
            ["model"] = verifiedModelPath,
            ["hash"] = descriptor.Sha256,
            ["provider"] = current?.IsNative == true ? "NemoNative" : "Nemo",
            ["model_bytes"] = descriptor.ExpectedSize.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        if (current is not null)
        {
            settings["native_host"] = current.NativeHost;
            settings["native_runtime"] = current.NativeRuntime;
            settings["requested_device"] = current.RequestedDevice.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        if (microphoneId is not null) settings["microphone"] = microphoneId;
        return settings;
    }
}
