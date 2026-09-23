using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;

namespace WhisperDesk.Core;

public enum GrammarSettingsWarning { UnknownLevel = 0 }

public sealed class GrammarSettings
{
    public GrammarSettings(bool enabled, GrammarLevel level, IEnumerable<string> customWords)
    {
        if (!Enum.IsDefined(level)) throw new GrammarValidationException("Grammar level is invalid.");
        ArgumentNullException.ThrowIfNull(customWords);
        var copy = customWords.ToArray();
        if (copy.Any(static value => value is null)) throw new GrammarValidationException("Custom words cannot contain null.");
        foreach (var value in copy) GrammarSettingsCodec.ValidateUtf16(value);
        Enabled = enabled; Level = level; CustomWords = new ReadOnlyCollection<string>(copy);
    }
    public bool Enabled { get; }
    public GrammarLevel Level { get; }
    public IReadOnlyList<string> CustomWords { get; }
    public override string ToString() => $"GrammarSettings(enabled={Enabled}, level={Level}, custom-word-count={CustomWords.Count})";
}

public sealed class GrammarSettingsLoadResult
{
    internal GrammarSettingsLoadResult(bool valid, GrammarSettings settings, GrammarSettingsWarning? warning,
        IReadOnlyDictionary<string, string?> storedValues)
    { IsValid = valid; Settings = settings; Warning = warning; StoredValues = storedValues; }
    public bool IsValid { get; }
    public GrammarSettings Settings { get; }
    public GrammarSettingsWarning? Warning { get; }
    public IReadOnlyDictionary<string, string?> StoredValues { get; }
    public override string ToString() => $"GrammarSettingsLoadResult(valid={IsValid}, warning={Warning?.ToString() ?? "none"}, stored-value-count={StoredValues.Count})";
}

public static class GrammarSettingsCodec
{
    public const string EnabledKey = "grammar.enabled";
    public const string LevelKey = "grammar.level";
    public const string CustomWordsKey = "grammar.custom_words";
    public const int MaximumSerializedCustomWordsBytes = 1024 * 1024;

    public static GrammarSettingsLoadResult Load(IReadOnlyDictionary<string, string?> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var stored = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var key in new[] { EnabledKey, LevelKey, CustomWordsKey })
            if (source.TryGetValue(key, out var value)) stored[key] = value;
        var readOnly = new ReadOnlyDictionary<string, string?>(stored);
        try
        {
            var enabled = true;
            if (source.TryGetValue(EnabledKey, out var rawEnabled))
            {
                if (rawEnabled == "true") enabled = true;
                else if (rawEnabled == "false") enabled = false;
                else return Invalid(readOnly);
            }

            var level = GrammarLevel.Medium;
            GrammarSettingsWarning? warning = null;
            if (source.TryGetValue(LevelKey, out var rawLevel) && rawLevel is not null)
            {
                ValidateUtf16(rawLevel);
                var normalized = rawLevel.Trim().ToLowerInvariant();
                if (normalized == "high") level = GrammarLevel.High;
                else if (normalized != "medium") warning = GrammarSettingsWarning.UnknownLevel;
            }

            string[] words = [];
            if (source.TryGetValue(CustomWordsKey, out var rawWords))
            {
                if (rawWords is null) return Invalid(readOnly);
                ValidateUtf16(rawWords);
                if (Encoding.UTF8.GetByteCount(rawWords) > MaximumSerializedCustomWordsBytes) return Invalid(readOnly);
                using var document = JsonDocument.Parse(rawWords, new JsonDocumentOptions { MaxDepth = 4 });
                if (document.RootElement.ValueKind != JsonValueKind.Array) return Invalid(readOnly);
                var list = new List<string>();
                foreach (var element in document.RootElement.EnumerateArray())
                {
                    if (element.ValueKind != JsonValueKind.String) return Invalid(readOnly);
                    var word = element.GetString()!;
                    ValidateUtf16(word);
                    list.Add(word);
                }
                words = list.ToArray();
            }
            return new GrammarSettingsLoadResult(true, new GrammarSettings(enabled, level, words), warning, readOnly);
        }
        catch (JsonException) { return Invalid(readOnly); }
        catch (GrammarValidationException) { return Invalid(readOnly); }
    }

    public static IReadOnlyDictionary<string, string> Serialize(GrammarSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var customWords = JsonSerializer.Serialize(settings.CustomWords);
        if (Encoding.UTF8.GetByteCount(customWords) > MaximumSerializedCustomWordsBytes)
            throw new GrammarValidationException("Serialized custom-word limit exceeded.");
        return new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [EnabledKey] = settings.Enabled ? "true" : "false",
            [LevelKey] = settings.Level == GrammarLevel.High ? "high" : "medium",
            [CustomWordsKey] = customWords,
        });
    }

    internal static void ValidateUtf16(string value)
    {
        for (var index = 0; index < value.Length; index++)
        {
            if (char.IsHighSurrogate(value[index]))
            {
                if (index + 1 >= value.Length || !char.IsLowSurrogate(value[index + 1]))
                    throw new GrammarValidationException("Malformed UTF-16 is not allowed.");
                index++;
            }
            else if (char.IsLowSurrogate(value[index]))
                throw new GrammarValidationException("Malformed UTF-16 is not allowed.");
        }
    }

    private static GrammarSettingsLoadResult Invalid(IReadOnlyDictionary<string, string?> stored) =>
        new(false, new GrammarSettings(false, GrammarLevel.Medium, Array.Empty<string>()), null, stored);
}
