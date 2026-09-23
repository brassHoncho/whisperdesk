namespace WhisperDesk.Core;

public enum DictationOutputMode
{
    SaveForCopy,
    InsertIntoSupportedField
}

public sealed record DictationOutputSettings(DictationOutputMode Mode)
{
    public const string Key = "dictation_output_mode";
    public static DictationOutputSettings Default { get; } = new(DictationOutputMode.InsertIntoSupportedField);

    public static DictationOutputSettingsLoad FromSettings(IReadOnlyDictionary<string, string?> values)
    {
        ArgumentNullException.ThrowIfNull(values);

        var storedValue = values.TryGetValue(Key, out var value) ? value : null;
        if (storedValue is null)
            return new(Default, Recognized: true, StoredValue: null);

        return storedValue switch
        {
            "manual-copy" => new(new(DictationOutputMode.SaveForCopy), Recognized: true, StoredValue: storedValue),
            "insert-supported" => new(new(DictationOutputMode.InsertIntoSupportedField), Recognized: true, StoredValue: storedValue),
            _ => new(new(DictationOutputMode.SaveForCopy), Recognized: false, StoredValue: storedValue)
        };
    }

    public IReadOnlyDictionary<string, string> ToSettings() => Mode switch
    {
        DictationOutputMode.SaveForCopy => new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [Key] = "manual-copy"
        },
        DictationOutputMode.InsertIntoSupportedField => new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [Key] = "insert-supported"
        },
        _ => throw new ArgumentOutOfRangeException(nameof(Mode), "The dictation output mode is not supported.")
    };
}

public sealed record DictationOutputSettingsLoad(
    DictationOutputSettings Settings,
    bool Recognized,
    string? StoredValue);
