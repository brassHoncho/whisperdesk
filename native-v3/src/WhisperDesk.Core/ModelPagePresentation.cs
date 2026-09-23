namespace WhisperDesk.Core;

public enum ModelPageAction { None, Download, Reuse, Setup, Select, ReviewSettings, CheckComponents }

public sealed record ModelPagePresentation(string Availability, ModelPageAction Action, bool OfferExistingFile)
{
    private static readonly ModelDescriptor Descriptor = ModelCatalog.NemotronEnglish06BQ8Preview;

    public static ModelPagePresentation Build(ModelLocalStatus? model,
        IReadOnlyDictionary<string, string?>? raw, bool existingModelFound, bool builtinAvailable,
        bool operationActive, bool pendingSettings)
    {
        if (model is null || raw is null)
            return new("Model availability not checked", ModelPageAction.None, false);
        if (operationActive)
            return new("", ModelPageAction.None, false);
        if (pendingSettings)
            return new("Recording settings have unsaved changes", ModelPageAction.ReviewSettings, false);
        if (model.State == ModelLocalState.Conflict)
            return new("Local model file needs attention", ModelPageAction.None, false);

        var isFresh = RuntimeSetupPolicy.IsUnconfigured(raw);
        if (model.State == ModelLocalState.Missing)
            return new("Not downloaded", existingModelFound && isFresh ? ModelPageAction.Reuse : ModelPageAction.Download, true);

        if (isFresh)
            return new("Downloaded and verified", builtinAvailable ? ModelPageAction.Setup : ModelPageAction.CheckComponents, false);

        var compatible = ModelSetupPolicy.BuildModelSelectionPatch(model.Path, Descriptor, raw);
        if (compatible.Settings is null)
            return new("Downloaded; current engine settings need review", ModelPageAction.ReviewSettings, false);

        var selected = string.Equals(raw.GetValueOrDefault("model"), model.Path,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) &&
            string.Equals(raw.GetValueOrDefault("hash"), Descriptor.Sha256, StringComparison.OrdinalIgnoreCase) &&
            long.TryParse(raw.GetValueOrDefault("model_bytes"), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var bytes) && bytes == Descriptor.ExpectedSize;

        var needsBuiltinCheck = raw.GetValueOrDefault(RuntimeSetupPolicy.SelectionKey) == RuntimeSetupPolicy.BuiltinSelection && !builtinAvailable;
        return new(selected ? "Downloaded and selected" : "Downloaded and verified",
            needsBuiltinCheck ? ModelPageAction.CheckComponents : selected ? ModelPageAction.None : ModelPageAction.Select, false);
    }
}
