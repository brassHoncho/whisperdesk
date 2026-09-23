using System.Globalization;

namespace WhisperDesk.Core;

public static class RecorderVadSettings
{
    public const string EnabledKey = "vad_enabled";
    public const string AutoStopKey = "vad_auto_stop";
    public const string TrailingSilenceMsKey = "vad_trailing_silence_ms";

    public static readonly IReadOnlyCollection<string> Keys = Array.AsReadOnly(
        [EnabledKey, AutoStopKey, TrailingSilenceMsKey]);

    private const string InvalidError = "Saved voice detection settings are invalid. Voice detection and automatic stop are off. Review settings and save again.";

    public static RecorderVadSettingsLoad FromSettings(IReadOnlyDictionary<string, string?> values)
    {
        ArgumentNullException.ThrowIfNull(values);

        var enabledText = values.TryGetValue(EnabledKey, out var savedEnabled) ? savedEnabled : null;
        var autoStopText = values.TryGetValue(AutoStopKey, out var savedAutoStop) ? savedAutoStop : null;
        var silenceText = values.TryGetValue(TrailingSilenceMsKey, out var savedSilence) ? savedSilence : null;

        var enabledValid = TryParseBoolean(enabledText, out var enabled);
        var autoStopValid = TryParseBoolean(autoStopText, out var autoStop);

        var silenceMs = 2200;
        var silenceValid = silenceText is null ||
            IsDecimalDigits(silenceText) && int.TryParse(silenceText, NumberStyles.None, CultureInfo.InvariantCulture, out silenceMs);

        if (!enabledValid || !autoStopValid || !silenceValid)
        {
            return new(RecorderVadOptions.Disabled, false, InvalidError);
        }

        try
        {
            return new(new RecorderVadOptions(enabled, autoStop, silenceMs), true, null);
        }
        catch (ArgumentOutOfRangeException)
        {
            return new(RecorderVadOptions.Disabled, false, InvalidError);
        }
    }

    public static IReadOnlyDictionary<string, string> ToSettings(RecorderVadOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [EnabledKey] = options.Enabled ? "true" : "false",
            [AutoStopKey] = options.AutoStop ? "true" : "false",
            [TrailingSilenceMsKey] = options.TrailingSilenceMs.ToString(CultureInfo.InvariantCulture)
        };
    }

    private static bool IsDecimalDigits(string text)
    {
        return text.Length > 0 && text.All(static character => character is >= '0' and <= '9');
    }

    private static bool TryParseBoolean(string? text, out bool value)
    {
        value = text == "true";
        return text is null or "true" or "false";
    }
}

public sealed record RecorderVadSettingsLoad(RecorderVadOptions Options, bool IsValid, string? Error);
