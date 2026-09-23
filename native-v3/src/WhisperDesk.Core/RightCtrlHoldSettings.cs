namespace WhisperDesk.Core;

public sealed record RightCtrlHoldSettings(bool Enabled)
{
    public const string EnabledKey = "right_ctrl_hold_enabled";
    public static readonly IReadOnlyCollection<string> Keys = Array.AsReadOnly([EnabledKey]);
    public static RightCtrlHoldSettings Default { get; } = new(false);

    public static RightCtrlHoldSettingsLoad FromSettings(IReadOnlyDictionary<string, string?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (!values.TryGetValue(EnabledKey, out var raw) || raw is null)
            return new(Default, true, null);
        if (raw == "true") return new(new(true), true, null);
        if (raw == "false") return new(Default, true, null);
        return new(Default, false,
            "The saved Right Ctrl hold preference is invalid. It remains off until you save it again.");
    }

    public IReadOnlyDictionary<string, string> ToSettings() =>
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [EnabledKey] = Enabled ? "true" : "false"
        };
}

public sealed record RightCtrlHoldSettingsLoad(RightCtrlHoldSettings Settings, bool IsValid, string? Error);
