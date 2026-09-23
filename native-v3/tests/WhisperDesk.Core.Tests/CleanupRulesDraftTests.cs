using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class CleanupRulesDraftTests
{
    [Fact]
    public void FromLoadedCreatesEditableUnionAndPreservesWhitespaceAndEmptyInstruction()
    {
        var loaded = CleanupSettingsCodec.Load(new Dictionary<string, string?>
        {
            [CleanupSettingsCodec.DisabledAppsKey] = "[\"B.EXE\"]",
            [CleanupSettingsCodec.PerAppInstructionsKey] = "{\"a.exe\":\"  keep  \",\"b.exe\":\"\"}",
        });

        var draft = CleanupRulesDraft.FromLoaded(loaded);

        Assert.Equal(new[] { "a.exe", "b.exe" }, draft.Rows.Select(row => row.ProcessBasename));
        Assert.Equal("  keep  ", draft.Rows[0].Instruction);
        Assert.True(draft.Rows[1].Disabled);
        Assert.Equal(string.Empty, draft.Rows[1].Instruction);

        var result = draft.Build();
        Assert.True(result.IsValid);
        Assert.Equal("{\"a.exe\":\"  keep  \",\"b.exe\":\"\"}",
            result.CanonicalValues[CleanupSettingsCodec.PerAppInstructionsKey]);
    }

    [Fact]
    public void BuildAlwaysEmitsStrictFourKeyBundleAndCopiesRows()
    {
        var source = new List<CleanupRuleRow> { new("notes.exe", true, "  exact  ") };
        var draft = CreateDraft(source);
        source[0] = new CleanupRuleRow("changed.exe", false, "changed");

        var result = draft.Build(enabled: false, smartSpacingEnabled: false);

        Assert.True(result.IsValid);
        Assert.Equal(CleanupSettingsCodec.Keys.Order(), result.CanonicalValues.Keys.Order());
        Assert.Equal("false", result.CanonicalValues[CleanupSettingsCodec.EnabledKey]);
        Assert.Equal("false", result.CanonicalValues[CleanupSettingsCodec.SmartSpacingKey]);
        Assert.Contains("notes.exe", result.CanonicalValues[CleanupSettingsCodec.DisabledAppsKey]);
        Assert.Contains("  exact  ", result.CanonicalValues[CleanupSettingsCodec.PerAppInstructionsKey]);
    }

    [Fact]
    public void FromLoadedRefusesInvalidSavedDataAndDefaultsAreExplicit()
    {
        var invalid = CleanupSettingsCodec.Load(new Dictionary<string, string?>
        {
            [CleanupSettingsCodec.EnabledKey] = "TRUE",
        });

        Assert.False(invalid.IsValid);
        Assert.Throws<ArgumentException>(() => CleanupRulesDraft.FromLoaded(invalid));
        Assert.Empty(CleanupRulesDraft.Defaults().Rows);
    }

    [Fact]
    public void BuildRejectsDuplicateNormalizedSelectorsAndInvalidValuesThroughCodec()
    {
        var duplicate = CreateDraft(new[]
        {
            new CleanupRuleRow("Foo.EXE", true),
            new CleanupRuleRow(" foo.exe ", false, "instruction"),
        }).Build();
        Assert.Equal(CleanupSettingsLoadError.DuplicateSelector, duplicate.Error);

        var invalidSelector = CreateDraft(new[] { new CleanupRuleRow("folder/app.exe", false) }).Build();
        Assert.Equal(CleanupSettingsLoadError.InvalidSelector, invalidSelector.Error);

        var invalidInstruction = CreateDraft(new[] { new CleanupRuleRow("foo.exe", false, new string('x', 4097)) }).Build();
        Assert.Equal(CleanupSettingsLoadError.InvalidInstruction, invalidInstruction.Error);
    }

    [Fact]
    public void BuildRejectsMoreThanSixtyFourUnionSelectorsThroughCodec()
    {
        var rows = Enumerable.Range(0, 65)
            .Select(index => new CleanupRuleRow($"app{index:D2}.exe", index % 2 == 0,
                index % 2 == 0 ? null : "instruction"));

        var result = CreateDraft(rows).Build();

        Assert.Equal(CleanupSettingsLoadError.TooLarge, result.Error);
    }

    [Fact]
    public void DiagnosticTextDoesNotExposeSelectorsOrInstructions()
    {
        const string selector = "private.exe";
        const string instruction = "PRIVATE INSTRUCTION";
        var draft = CreateDraft(new[] { new CleanupRuleRow(selector, true, instruction) });

        Assert.DoesNotContain(selector, draft.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(instruction, draft.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(instruction, draft.Rows[0].ToString(), StringComparison.Ordinal);
    }

    private static CleanupRulesDraft CreateDraft(IEnumerable<CleanupRuleRow> rows)
        => CleanupRulesDraft.FromRows(rows);
}
