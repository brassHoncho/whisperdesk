using System.Collections.ObjectModel;
using System.Text.Json;

namespace WhisperDesk.Core;

/// <summary>A single editable per-app cleanup rule. A null instruction means no instruction key.</summary>
public sealed class CleanupRuleRow
{
    public CleanupRuleRow(string processBasename, bool disabled, string? instruction = null)
    {
        ArgumentNullException.ThrowIfNull(processBasename);
        ProcessBasename = processBasename;
        Disabled = disabled;
        Instruction = instruction;
    }

    public string ProcessBasename { get; }
    public bool Disabled { get; }
    public string? Instruction { get; }

    public override string ToString() =>
        $"CleanupRuleRow(disabled={Disabled}, has-instruction={Instruction is not null})";
}

/// <summary>Copy-on-input editor state for the bounded per-app cleanup settings.</summary>
public sealed class CleanupRulesDraft
{
    private readonly ReadOnlyCollection<CleanupRuleRow> _rows;

    private CleanupRulesDraft(IEnumerable<CleanupRuleRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var copy = rows.Select(row =>
        {
            ArgumentNullException.ThrowIfNull(row);
            return new CleanupRuleRow(row.ProcessBasename, row.Disabled, row.Instruction);
        }).ToArray();
        _rows = Array.AsReadOnly(copy);
    }

    public IReadOnlyList<CleanupRuleRow> Rows => _rows;

    public static CleanupRulesDraft FromRows(IEnumerable<CleanupRuleRow> rows) =>
        new(rows);

    public static CleanupRulesDraft FromLoaded(CleanupSettingsLoadResult loaded)
    {
        ArgumentNullException.ThrowIfNull(loaded);
        if (!loaded.IsValid)
            throw new ArgumentException("Only valid saved cleanup settings can be edited.", nameof(loaded));

        var selectors = loaded.Settings.DisabledApps
            .Concat(loaded.Settings.PerAppInstructions.Keys)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);
        var rows = selectors.Select(selector => new CleanupRuleRow(
            selector,
            loaded.Settings.DisabledApps.Contains(selector),
            loaded.Settings.PerAppInstructions.TryGetValue(selector, out var instruction) ? instruction : null));
        return new CleanupRulesDraft(rows);
    }

    public static CleanupRulesDraft Defaults() =>
        FromLoaded(CleanupSettingsCodec.Load(new Dictionary<string, string?>()));

    /// <summary>Builds a fresh, strict four-key result from the current rows.</summary>
    public CleanupSettingsLoadResult Build(bool enabled = true, bool smartSpacingEnabled = true)
    {
        var selectorValidation = CleanupSettingsCodec.Load(new Dictionary<string, string?>
        {
            [CleanupSettingsCodec.DisabledAppsKey] = JsonSerializer.Serialize(_rows.Select(row => row.ProcessBasename).ToArray()),
        });
        if (!selectorValidation.IsValid)
            return selectorValidation;

        var disabled = _rows.Where(row => row.Disabled).Select(row => row.ProcessBasename).ToArray();
        var values = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [CleanupSettingsCodec.EnabledKey] = enabled ? "true" : "false",
            [CleanupSettingsCodec.SmartSpacingKey] = smartSpacingEnabled ? "true" : "false",
            [CleanupSettingsCodec.DisabledAppsKey] = JsonSerializer.Serialize(disabled),
            [CleanupSettingsCodec.PerAppInstructionsKey] = SerializeInstructions(),
        };
        return CleanupSettingsCodec.Load(values);
    }

    public override string ToString() =>
        $"CleanupRulesDraft(row-count={_rows.Count}, disabled-count={_rows.Count(row => row.Disabled)}, instruction-count={_rows.Count(row => row.Instruction is not null)})";

    private string SerializeInstructions()
    {
        // Write properties individually so duplicate raw selectors remain visible to the codec.
        // This lets it reject duplicates after normalization instead of a Dictionary hiding them.
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var row in _rows)
            {
                if (row.Instruction is not null)
                    writer.WriteString(row.ProcessBasename, row.Instruction);
            }
            writer.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }
}
