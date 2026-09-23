using System.Collections.Frozen;
using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WhisperDesk.Core;

/// <summary>Finite outcomes from loading the bounded persisted cleanup settings.</summary>
public enum CleanupSettingsLoadError
{
    None,
    InvalidBoolean,
    InvalidJson,
    InvalidSelector,
    DuplicateSelector,
    InvalidInstruction,
    TooLarge,
}

/// <summary>Immutable, persistence-safe cleanup preferences. Instruction text is inert data.</summary>
public sealed class CleanupPreferences
{
    internal CleanupPreferences(bool enabled, bool smartSpacingEnabled,
        IEnumerable<string> disabledApps, IEnumerable<KeyValuePair<string, string>> instructions)
    {
        Enabled = enabled;
        SmartSpacingEnabled = smartSpacingEnabled;
        DisabledApps = disabledApps.ToFrozenSet(StringComparer.Ordinal);
        PerAppInstructions = instructions.ToFrozenDictionary(StringComparer.Ordinal);
    }

    public bool Enabled { get; }
    public bool SmartSpacingEnabled { get; }

    [JsonIgnore]
    public IReadOnlySet<string> DisabledApps { get; }

    [JsonIgnore]
    public IReadOnlyDictionary<string, string> PerAppInstructions { get; }

    public override string ToString() =>
        $"CleanupPreferences(enabled={Enabled}, smart-spacing-enabled={SmartSpacingEnabled}, disabled-count={DisabledApps.Count}, instruction-count={PerAppInstructions.Count})";
}

/// <summary>Result of a strict load. Raw and canonical values are hidden from generic diagnostics.</summary>
public sealed class CleanupSettingsLoadResult
{
    internal CleanupSettingsLoadResult(bool isValid, CleanupPreferences settings,
        IReadOnlyDictionary<string, string?> storedValues,
        IReadOnlyDictionary<string, string> canonicalValues, CleanupSettingsLoadError error)
    {
        IsValid = isValid;
        Settings = settings;
        StoredValues = storedValues;
        CanonicalValues = canonicalValues;
        Error = error;
    }

    public bool IsValid { get; }
    public CleanupPreferences Settings { get; }

    [JsonIgnore]
    public IReadOnlyDictionary<string, string?> StoredValues { get; }

    [JsonIgnore]
    public IReadOnlyDictionary<string, string> CanonicalValues { get; }

    public CleanupSettingsLoadError Error { get; }

    public override string ToString() =>
        $"CleanupSettingsLoadResult(valid={IsValid}, error={Error}, enabled={Settings.Enabled}, smart-spacing-enabled={Settings.SmartSpacingEnabled}, disabled-count={Settings.DisabledApps.Count}, instruction-count={Settings.PerAppInstructions.Count})";
}

/// <summary>Strict codec for the four independent native cleanup settings keys.</summary>
public static class CleanupSettingsCodec
{
    public const string EnabledKey = "cleanup.enabled";
    public const string SmartSpacingKey = "cleanup.smart_spacing";
    public const string DisabledAppsKey = "cleanup.disabled_apps";
    public const string PerAppInstructionsKey = "cleanup.per_app_instructions";

    private const int MaximumBundleBytes = 262_144;
    private const int MaximumInstructionUnits = 4_096;
    private const int MaximumInstructionBytes = 16_384;
    private const int MaximumSelectors = 64;

    private static readonly string[] KeyOrder =
    [DisabledAppsKey, EnabledKey, PerAppInstructionsKey, SmartSpacingKey];
    private static readonly IReadOnlyList<string> ReadOnlyKeys =
        new ReadOnlyCollection<string>([EnabledKey, SmartSpacingKey, DisabledAppsKey, PerAppInstructionsKey]);
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
    private static readonly JsonDocumentOptions JsonOptions = new()
    {
        MaxDepth = 8,
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
    };

    public static IReadOnlyList<string> Keys => ReadOnlyKeys;

    public static CleanupSettingsLoadResult Load(IReadOnlyDictionary<string, string?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var stored = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var key in Keys)
            if (values.TryGetValue(key, out var raw)) stored[key] = raw;

        if (!WithinRawBound(stored, out var rawError))
            return Invalid(stored, rawError);

        var enabled = true;
            var spacing = true;
            var disabled = Array.Empty<string>();
            var instructions = Array.Empty<KeyValuePair<string, string>>();
            CleanupSettingsLoadError disabledError;
            CleanupSettingsLoadError instructionError;
        try
        {
            if (stored.TryGetValue(EnabledKey, out var enabledRaw))
                enabled = ParseBoolean(enabledRaw);
            if (stored.TryGetValue(SmartSpacingKey, out var spacingRaw))
                spacing = ParseBoolean(spacingRaw);
            if (stored.TryGetValue(DisabledAppsKey, out var disabledRaw))
                disabled = ParseSelectors(disabledRaw, new HashSet<string>(StringComparer.Ordinal), out disabledError);
            else
                disabledError = CleanupSettingsLoadError.None;
            if (disabledError != CleanupSettingsLoadError.None) return Invalid(stored, disabledError);

            var disabledSet = new HashSet<string>(disabled, StringComparer.Ordinal);
            if (stored.TryGetValue(PerAppInstructionsKey, out var instructionsRaw))
                instructions = ParseInstructions(instructionsRaw, disabledSet, out instructionError);
            else
                instructionError = CleanupSettingsLoadError.None;
            if (instructionError != CleanupSettingsLoadError.None) return Invalid(stored, instructionError);

            if (disabledSet.Count + instructions.Select(x => x.Key).Count(key => !disabledSet.Contains(key)) > MaximumSelectors)
                return Invalid(stored, CleanupSettingsLoadError.TooLarge);

            var settings = new CleanupPreferences(enabled, spacing, disabled, instructions);
            var canonical = Canonical(settings);
            if (CanonicalBytes(canonical) > MaximumBundleBytes)
                return Invalid(stored, CleanupSettingsLoadError.TooLarge);
            return new CleanupSettingsLoadResult(true, settings, FreezeRaw(stored), FreezeCanonical(canonical), CleanupSettingsLoadError.None);
        }
        catch (BooleanFormatException)
        {
            return Invalid(stored, CleanupSettingsLoadError.InvalidBoolean);
        }
        catch (JsonException)
        {
            return Invalid(stored, CleanupSettingsLoadError.InvalidJson);
        }
        catch (SelectorFormatException ex)
        {
            return Invalid(stored, ex.Error);
        }
        catch (InstructionFormatException ex)
        {
            return Invalid(stored, ex.Error);
        }
        catch (ArgumentException)
        {
            return Invalid(stored, CleanupSettingsLoadError.InvalidJson);
        }
    }

    private static bool ParseBoolean(string? value)
    {
        if (value is "true") return true;
        if (value is "false") return false;
        throw new BooleanFormatException();
    }

    private static string[] ParseSelectors(string? raw, HashSet<string> existing, out CleanupSettingsLoadError error)
    {
        error = CleanupSettingsLoadError.None;
        if (raw is null) throw new JsonException();
        using var document = JsonDocument.Parse(raw, JsonOptions);
        if (document.RootElement.ValueKind != JsonValueKind.Array) throw new JsonException();
        var result = new List<string>();
        foreach (var item in document.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } selector)
                throw new JsonException();
            var normalized = NormalizeSelector(selector);
            if (!existing.Add(normalized)) throw new SelectorFormatException(CleanupSettingsLoadError.DuplicateSelector);
            result.Add(normalized);
        }
        return result.ToArray();
    }

    private static KeyValuePair<string, string>[] ParseInstructions(string? raw, HashSet<string> disabled, out CleanupSettingsLoadError error)
    {
        error = CleanupSettingsLoadError.None;
        if (raw is null) throw new JsonException();
        using var document = JsonDocument.Parse(raw, JsonOptions);
        if (document.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<KeyValuePair<string, string>>();
        foreach (var property in document.RootElement.EnumerateObject())
        {
            var selector = NormalizeSelector(property.Name);
            if (!seen.Add(selector)) throw new SelectorFormatException(CleanupSettingsLoadError.DuplicateSelector);
            if (property.Value.ValueKind != JsonValueKind.String || property.Value.GetString() is not { } instruction)
                throw new JsonException();
            ValidateInstruction(instruction);
            result.Add(new(selector, instruction));
        }
        return result.ToArray();
    }

    private static string NormalizeSelector(string value)
    {
        var trimmed = value.Trim();
        foreach (var c in trimmed)
            if (c > '~' || c < '!' || c is '/' or '\\' || char.IsWhiteSpace(c))
                throw new SelectorFormatException(CleanupSettingsLoadError.InvalidSelector);
        var normalized = trimmed.ToLowerInvariant();
        try { InsertionPolicyEntry.ValidateProcessBasename(normalized); }
        catch (ArgumentException) { throw new SelectorFormatException(CleanupSettingsLoadError.InvalidSelector); }
        return normalized;
    }

    private static void ValidateInstruction(string value)
    {
        if (value.Length > MaximumInstructionUnits || !HasValidUnicode(value))
            throw new InstructionFormatException(CleanupSettingsLoadError.InvalidInstruction);
        try
        {
            if (StrictUtf8.GetByteCount(value) > MaximumInstructionBytes)
                throw new InstructionFormatException(CleanupSettingsLoadError.InvalidInstruction);
        }
        catch (EncoderFallbackException)
        {
            throw new InstructionFormatException(CleanupSettingsLoadError.InvalidInstruction);
        }
    }

    private static bool HasValidUnicode(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (!char.IsSurrogate(value[i])) continue;
            if (!char.IsHighSurrogate(value[i]) || i + 1 >= value.Length || !char.IsLowSurrogate(value[++i])) return false;
        }
        return true;
    }

    private static Dictionary<string, string> Canonical(CleanupPreferences settings)
    {
        var disabled = JsonSerializer.Serialize(settings.DisabledApps.Order(StringComparer.Ordinal).ToArray());
        var instructionMap = settings.PerAppInstructions.OrderBy(x => x.Key, StringComparer.Ordinal)
            .ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
        var instructions = JsonSerializer.Serialize(instructionMap);
        return new(StringComparer.Ordinal)
        {
            [DisabledAppsKey] = disabled,
            [EnabledKey] = settings.Enabled ? "true" : "false",
            [PerAppInstructionsKey] = instructions,
            [SmartSpacingKey] = settings.SmartSpacingEnabled ? "true" : "false",
        };
    }

    private static int CanonicalBytes(IReadOnlyDictionary<string, string> canonical) =>
        StrictUtf8.GetByteCount(JsonSerializer.Serialize(KeyOrder.ToDictionary(k => k, k => canonical[k], StringComparer.Ordinal)));

    private static bool WithinRawBound(Dictionary<string, string?> values, out CleanupSettingsLoadError error)
    {
        error = CleanupSettingsLoadError.TooLarge;
        try
        {
            var bytes = values.Sum(pair => StrictUtf8.GetByteCount(pair.Key) + (pair.Value is null ? 0 : StrictUtf8.GetByteCount(pair.Value)));
            return bytes <= MaximumBundleBytes;
        }
        catch (EncoderFallbackException)
        {
            error = values.ContainsKey(PerAppInstructionsKey)
                ? CleanupSettingsLoadError.InvalidInstruction
                : CleanupSettingsLoadError.InvalidJson;
            return false;
        }
    }

    private static CleanupSettingsLoadResult Invalid(Dictionary<string, string?> stored, CleanupSettingsLoadError error) =>
        new(false, new CleanupPreferences(false, false, Array.Empty<string>(), Array.Empty<KeyValuePair<string, string>>()), FreezeRaw(stored), new Dictionary<string, string>(StringComparer.Ordinal), error);

    private static IReadOnlyDictionary<string, string?> FreezeRaw(Dictionary<string, string?> values) =>
        values.ToFrozenDictionary(StringComparer.Ordinal);
    private static IReadOnlyDictionary<string, string> FreezeCanonical(Dictionary<string, string> values) =>
        values.ToFrozenDictionary(StringComparer.Ordinal);

    private sealed class BooleanFormatException : Exception;
    private sealed class SelectorFormatException(CleanupSettingsLoadError error) : Exception { public CleanupSettingsLoadError Error { get; } = error; }
    private sealed class InstructionFormatException(CleanupSettingsLoadError error) : Exception { public CleanupSettingsLoadError Error { get; } = error; }
}
