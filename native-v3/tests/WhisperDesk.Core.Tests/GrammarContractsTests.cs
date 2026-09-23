using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class GrammarContractsTests
{
    [Fact]
    public void SnapshotCopiesForExplicitOperationWithoutChangingRevisionsOrWords()
    {
        var words = new List<string> { "Zorptech" };
        var original = new GrammarSnapshot(Guid.NewGuid(), "settings-A", "dictionary-A", true,
            GrammarLevel.Medium, words, "en-US", settingsValid: true);
        words[0] = "changed";
        var operationId = Guid.NewGuid();

        var copy = original.CopyForOperation(operationId);

        Assert.Equal(operationId, copy.SnapshotId);
        Assert.Equal("settings-A", copy.ConfigurationRevision);
        Assert.Equal("dictionary-A", copy.DictionaryRevision);
        Assert.Equal(new[] { "Zorptech" }, copy.DictionaryWords);
        Assert.DoesNotContain("Zorptech", copy.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("dictionary-A", copy.ToString(), StringComparison.Ordinal);
        Assert.Throws<GrammarValidationException>(() => original.CopyForOperation(Guid.Empty));
    }

    [Theory]
    [InlineData(InsertionCleanupCategory.Terminal, "en", ExactTextReason.Terminal, GrammarReason.Excluded)]
    [InlineData(InsertionCleanupCategory.AiAssistant, "en", ExactTextReason.None, GrammarReason.Excluded)]
    [InlineData(InsertionCleanupCategory.Document, "es", ExactTextReason.None, GrammarReason.NonEnglish)]
    [InlineData(InsertionCleanupCategory.Document, "auto", ExactTextReason.None, GrammarReason.NonEnglish)]
    [InlineData(InsertionCleanupCategory.Document, "", ExactTextReason.None, GrammarReason.NonEnglish)]
    public void EligibilityBypassesExcludedCategoriesAndNonEnglish(
        InsertionCleanupCategory category, string language, ExactTextReason exactText, GrammarReason expected)
    {
        var snapshot = Snapshot(language);
        var selection = new InsertionPolicySelection(snapshot.SnapshotId, InsertionPolicySnapshot.CurrentRulesRevision, 0,
            category, category == InsertionCleanupCategory.AiAssistant ? CleanupMode.PromptWriting : CleanupMode.Dictation, exactText);

        Assert.Equal(expected, GrammarPolicy.GetBypassReason(snapshot, selection, "hello"));
    }

    [Fact]
    public void MissingLanguageDefaultsEnglishAndPythonWhitespaceBypasses()
    {
        var snapshot = Snapshot(null);
        var selection = Selection(snapshot);

        Assert.Null(GrammarPolicy.GetBypassReason(snapshot, selection, "hello"));
        Assert.Equal(GrammarReason.Empty, GrammarPolicy.GetBypassReason(snapshot, selection, "\u2003\u001f"));
    }

    [Fact]
    public void RuleFilteringIsExactAndNeverCoercesMissingCodes()
    {
        Assert.False(GrammarPolicy.ShouldApplyRule(GrammarLevel.Medium, "SpellCheck"));
        Assert.True(GrammarPolicy.ShouldApplyRule(GrammarLevel.Medium, "spellcheck"));
        Assert.True(GrammarPolicy.ShouldApplyRule(GrammarLevel.Medium, "RepeatedWords"));
        Assert.True(GrammarPolicy.ShouldApplyRule(GrammarLevel.High, "SpellCheck"));
        Assert.Throws<GrammarValidationException>(() => GrammarPolicy.ShouldApplyRule(GrammarLevel.High, ""));
    }

    [Fact]
    public void RequestsAndResultsRequireExactIdentityAndRedactText()
    {
        var snapshot = Snapshot("en");
        var recording = Guid.NewGuid();
        var request = new GrammarRequest(Guid.NewGuid(), 1, recording, snapshot.SnapshotId,
            "private transcript", snapshot, Selection(snapshot), 1234);
        var result = GrammarResult.Unchanged(request, 1200);

        request.ValidateResult(result);
        Assert.DoesNotContain("private transcript", request.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("private transcript", result.ToString(), StringComparison.Ordinal);
        Assert.Throws<GrammarValidationException>(() => request.ValidateResult(new GrammarResult(
            Guid.NewGuid(), 1, recording, snapshot.SnapshotId, GrammarOutcome.Unchanged,
            GrammarReason.None, "private transcript", 1200)));
    }

    private static GrammarSnapshot Snapshot(string? language) => new(Guid.NewGuid(), "c", "d", true,
        GrammarLevel.Medium, Array.Empty<string>(), language, settingsValid: true);
    private static InsertionPolicySelection Selection(GrammarSnapshot snapshot) => new(snapshot.SnapshotId,
        InsertionPolicySnapshot.CurrentRulesRevision, 0, InsertionCleanupCategory.Document,
        CleanupMode.Dictation, ExactTextReason.None);
}
