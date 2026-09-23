namespace WhisperDesk.Core;

/// <summary>
/// UI-facing draft for the two global cleanup toggles. Existing selector and
/// instruction payloads are retained from a validated load and are never
/// reconstructed from UI state.
/// </summary>
public sealed class CleanupToggleDraft
{
    private readonly IReadOnlyDictionary<string, string> _canonicalValues;

    private CleanupToggleDraft(CleanupSettingsLoadResult loaded)
    {
        if (!loaded.IsValid)
            throw new ArgumentException("Only valid saved cleanup settings can be edited.", nameof(loaded));

        _canonicalValues = new Dictionary<string, string>(loaded.CanonicalValues, StringComparer.Ordinal);
        if (CleanupSettingsCodec.Keys.Any(key => !_canonicalValues.ContainsKey(key)))
            throw new ArgumentException("Saved cleanup settings do not contain the complete canonical bundle.", nameof(loaded));
    }

    public bool Enabled => ParseCanonicalBoolean(CleanupSettingsCodec.EnabledKey);
    public bool SmartSpacingEnabled => ParseCanonicalBoolean(CleanupSettingsCodec.SmartSpacingKey);

    public static CleanupToggleDraft FromLoaded(CleanupSettingsLoadResult loaded)
    {
        ArgumentNullException.ThrowIfNull(loaded);
        return new CleanupToggleDraft(loaded);
    }

    public static CleanupToggleDraft Defaults() => FromLoaded(
        CleanupSettingsCodec.Load(new Dictionary<string, string?>()));

    /// <summary>Builds a fresh codec-validated four-key result for the proposed toggle values.</summary>
    public CleanupSettingsLoadResult Build(bool enabled, bool smartSpacingEnabled)
    {
        var values = _canonicalValues.ToDictionary(
            static pair => pair.Key,
            static pair => (string?)pair.Value,
            StringComparer.Ordinal);
        values[CleanupSettingsCodec.EnabledKey] = enabled ? "true" : "false";
        values[CleanupSettingsCodec.SmartSpacingKey] = smartSpacingEnabled ? "true" : "false";
        return CleanupSettingsCodec.Load(values);
    }

    private bool ParseCanonicalBoolean(string key) =>
        string.Equals(_canonicalValues[key], "true", StringComparison.Ordinal);
}
