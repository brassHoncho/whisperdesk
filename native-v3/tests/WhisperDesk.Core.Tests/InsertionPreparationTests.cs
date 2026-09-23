using System.Text.Json;
using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class InsertionPreparationTests
{
    [Fact]
    public void PrepareFromFactsFalseFlagPreservesCandidateAndOldOverloadRemainsCompatible()
    {
        var snapshot = new InsertionPolicySnapshot(Guid.NewGuid(), 1, true, []);
        var selection = new InsertionPolicySelection(snapshot.SnapshotId, 1, 0,
            InsertionCleanupCategory.Document, CleanupMode.Dictation, ExactTextReason.None);
        Assert.Equal("candidate", AppCleanupPolicy.PrepareFromFacts("candidate", selection, CompleteContinuationFacts(), false));
        Assert.Equal(" candidate ", AppCleanupPolicy.PrepareFromFacts("candidate", selection, CompleteContinuationFacts()));
    }

    private static readonly JsonDocument Fixture = JsonDocument.Parse(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "insertion-context-v1.json")));

    [Fact]
    public void SharedSpacingVectorsDriveFiniteFactsAndCompatibilityBehavior()
    {
        foreach (var item in Fixture.RootElement.GetProperty("spacing_cases").EnumerateArray())
        {
            var facts = new InsertionContextFacts(
                Enum.Parse<ContextSentenceBoundary>(item.GetProperty("sentence").GetString()!),
                Enum.Parse<ContextSeparatorBoundary>(item.GetProperty("leading").GetString()!),
                Enum.Parse<ContextSeparatorBoundary>(item.GetProperty("trailing").GetString()!));
            var input = item.GetProperty("input").GetString()!;
            var expected = item.GetProperty("expected").GetString()!;

            Assert.Equal(expected, SmartSpacing.AdjustFromFacts(input, facts));
            if (item.GetProperty("complete_context").GetBoolean())
            {
                Assert.Equal(expected, SmartSpacing.Adjust(input, new CursorContext(
                    item.GetProperty("before").GetString()!, item.GetProperty("after").GetString()!)));
            }
        }
    }

    [Fact]
    public void AnyUnknownFactSuppressesTheWholeSpacingPass()
    {
        var sentences = new[] { ContextSentenceBoundary.Unknown, ContextSentenceBoundary.Start, ContextSentenceBoundary.Continuation };
        var separators = new[] { ContextSeparatorBoundary.Unknown, ContextSeparatorBoundary.Suppress, ContextSeparatorBoundary.Permit };
        foreach (var sentence in sentences)
        foreach (var leading in separators)
        foreach (var trailing in separators)
        {
            if (sentence != ContextSentenceBoundary.Unknown && leading != ContextSeparatorBoundary.Unknown && trailing != ContextSeparatorBoundary.Unknown)
                continue;
            Assert.Equal("Hello", SmartSpacing.AdjustFromFacts("Hello", new InsertionContextFacts(sentence, leading, trailing)));
        }
    }

    [Fact]
    public void SharedCharacterTablesCoverEveryWhitespaceCloserAndAttachmentUnit()
    {
        var sets = Fixture.RootElement.GetProperty("character_sets");
        foreach (var unit in sets.GetProperty("python_whitespace_units").EnumerateArray().Select(x => (char)x.GetInt32()))
        {
            Assert.Equal("hello", SmartSpacing.AdjustFromFacts("Hello", new InsertionContextFacts(
                ContextSentenceBoundary.Continuation, ContextSeparatorBoundary.Suppress, ContextSeparatorBoundary.Suppress)));
            Assert.Equal("hello", SmartSpacing.Adjust("hello", new CursorContext($"word{unit}", $"{unit}next")));
        }
        foreach (var unit in sets.GetProperty("trailing_closer_units").EnumerateArray().Select(x => (char)x.GetInt32()))
            Assert.Equal(" Next", SmartSpacing.Adjust("Next", new CursorContext($"done.{unit}", "")));
        foreach (var unit in sets.GetProperty("attach_to_previous_units").EnumerateArray().Select(x => (char)x.GetInt32()))
            Assert.False(SmartSpacing.AdjustFromFacts($"{unit}Hello", CompleteContinuationFacts()).StartsWith(' '));
        foreach (var unit in sets.GetProperty("attach_to_following_units").EnumerateArray().Select(x => (char)x.GetInt32()))
            Assert.False(SmartSpacing.AdjustFromFacts($"Hello{unit}", CompleteContinuationFacts()).EndsWith(' '));
    }

    [Fact]
    public void SharedUtf16UnitVectorsAvoidJsonSurrogateNormalization()
    {
        foreach (var item in Fixture.RootElement.GetProperty("utf16_unit_cases").EnumerateArray())
        {
            var value = new string(item.GetProperty("units").EnumerateArray().Select(x => (char)x.GetInt32()).ToArray());
            if (item.GetProperty("valid").GetBoolean())
                Assert.Equal(value, SmartSpacing.AdjustFromFacts(value, new InsertionContextFacts(
                    ContextSentenceBoundary.Start, ContextSeparatorBoundary.Suppress, ContextSeparatorBoundary.Suppress)));
            else
                Assert.ThrowsAny<ArgumentException>(() => new InsertionPolicyEntry(1, value, InsertionPolicyEntryFlags.Disabled));
        }
    }

    [Fact]
    public void FiniteDtosRejectUndefinedValuesAndInconsistentSelections()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new InsertionContextFacts((ContextSentenceBoundary)3, ContextSeparatorBoundary.Permit, ContextSeparatorBoundary.Permit));
        Assert.Throws<ArgumentOutOfRangeException>(() => new InsertionContextFacts(ContextSentenceBoundary.Start, (ContextSeparatorBoundary)3, ContextSeparatorBoundary.Permit));
        Assert.Throws<ArgumentException>(() => new PreparationEvidenceToken(Guid.Empty, Guid.NewGuid()));
        Assert.Throws<ArgumentException>(() => new PreparationEvidenceToken(Guid.NewGuid(), Guid.Empty));
        Assert.Throws<ArgumentException>(() => new InsertionPolicySelection(Guid.NewGuid(), 1, 0,
            InsertionCleanupCategory.Terminal, CleanupMode.Dictation, ExactTextReason.None));
        Assert.Throws<ArgumentException>(() => new InsertionPolicySelection(Guid.NewGuid(), 1, 0,
            InsertionCleanupCategory.Generic, CleanupMode.PromptWriting, ExactTextReason.None));
        Assert.Throws<ArgumentException>(() => new InsertionPolicySelection(Guid.NewGuid(), 1, 0,
            InsertionCleanupCategory.Unknown, CleanupMode.Dictation, ExactTextReason.None));
        Assert.Throws<ArgumentException>(() => new InsertionPolicySelection(Guid.NewGuid(), 1, 0,
            InsertionCleanupCategory.AiAssistant, CleanupMode.PromptWriting, ExactTextReason.Terminal));
    }

    [Fact]
    public void GlobalDisabledSelectionRequiresZeroSlot()
    {
        Assert.Throws<ArgumentException>(() => new InsertionPolicySelection(Guid.NewGuid(), 1, 1,
            InsertionCleanupCategory.Unknown, CleanupMode.Dictation, ExactTextReason.GlobalDisabled));
    }

    [Fact]
    public void AppDisabledSelectionRequiresNonzeroSlot()
    {
        Assert.Throws<ArgumentException>(() => new InsertionPolicySelection(Guid.NewGuid(), 1, 0,
            InsertionCleanupCategory.Unknown, CleanupMode.Dictation, ExactTextReason.AppDisabled));
    }

    [Fact]
    public void SnapshotCopiesSettingsMergesSortedSlotsAndAllocatesFreshIdentity()
    {
        var disabled = new List<string?> { " Slack.EXE ", "notes.exe" };
        var instructions = new Dictionary<string, string> { ["SLACK.exe"] = " keep wording ", ["alpha.exe"] = " alpha " };
        var settings = new CleanupSettings(disabledApps: disabled, perAppInstructions: instructions);

        var first = InsertionPolicySnapshot.CreateForOperation(settings);
        disabled[0] = "other.exe";
        instructions["SLACK.exe"] = "changed";
        var second = InsertionPolicySnapshot.CreateForOperation(settings);

        Assert.NotEqual(first.SnapshotId, second.SnapshotId);
        Assert.Equal(new[] { "alpha.exe", "notes.exe", "slack.exe" }, first.Entries.Select(x => x.ProcessBasename));
        Assert.Equal(new ushort[] { 1, 2, 3 }, first.Entries.Select(x => x.Slot));
        Assert.Equal(InsertionPolicyEntryFlags.HasUserInstruction, first.Entries[0].Flags);
        Assert.Equal(InsertionPolicyEntryFlags.Disabled, first.Entries[1].Flags);
        Assert.Equal(InsertionPolicyEntryFlags.Disabled | InsertionPolicyEntryFlags.HasUserInstruction, first.Entries[2].Flags);
        Assert.Equal("keep wording", first.Entries[2].UserInstruction);
        Assert.DoesNotContain("alpha.exe", first.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("keep wording", first.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void SnapshotRejectsCapsDuplicatesFlagsAndUnsupportedSelectors()
    {
        var limit = Fixture.RootElement.GetProperty("limits");
        var entryCap = limit.GetProperty("snapshot_entries").GetInt32();
        var selectorCap = limit.GetProperty("selector_units").GetInt32();
        var valid = Enumerable.Range(1, entryCap).Select(i => new InsertionPolicyEntry((ushort)i, $"a{i:D3}.exe", InsertionPolicyEntryFlags.Disabled));
        _ = new InsertionPolicySnapshot(Guid.NewGuid(), 1, true, valid);

        Assert.ThrowsAny<ArgumentException>(() => new InsertionPolicySnapshot(Guid.NewGuid(), 1, true,
            Enumerable.Range(1, entryCap + 1).Select(i => new InsertionPolicyEntry((ushort)i, $"a{i:D3}.exe", InsertionPolicyEntryFlags.Disabled))));
        Assert.Throws<ArgumentException>(() => new InsertionPolicySnapshot(Guid.NewGuid(), 1, true, new[]
        {
            new InsertionPolicyEntry(1, "same.exe", InsertionPolicyEntryFlags.Disabled),
            new InsertionPolicyEntry(2, "same.exe", InsertionPolicyEntryFlags.HasUserInstruction, "x")
        }));
        Assert.Throws<ArgumentException>(() => new InsertionPolicySnapshot(Guid.NewGuid(), 1, true,
            new[] { new InsertionPolicyEntry(2, "one.exe", InsertionPolicyEntryFlags.Disabled) }));
        Assert.ThrowsAny<ArgumentException>(() => new InsertionPolicyEntry(1, "one.exe", (InsertionPolicyEntryFlags)4));
        Assert.Throws<ArgumentException>(() => new InsertionPolicyEntry(1, new string('a', selectorCap + 1), InsertionPolicyEntryFlags.Disabled));
        _ = new InsertionPolicyEntry(1, new string('a', selectorCap), InsertionPolicyEntryFlags.Disabled);
        Assert.Throws<ArgumentException>(() => InsertionPolicySnapshot.CreateForOperation(new CleanupSettings(disabledApps: new[] { "café.exe" })));
        Assert.Throws<ArgumentException>(() => InsertionPolicySnapshot.CreateForOperation(new CleanupSettings(disabledApps: new[] { "folder/app.exe" })));
    }

    [Fact]
    public void SharedPolicyVectorsValidateSelectionsAndGatePreparation()
    {
        var facts = CompleteContinuationFacts();
        foreach (var item in Fixture.RootElement.GetProperty("policy_cases").EnumerateArray())
        {
            var rawEntries = item.GetProperty("entries").EnumerateArray().ToArray();
            var entries = rawEntries.Select(entry => new InsertionPolicyEntry(
                entry.GetProperty("slot").GetUInt16(), entry.GetProperty("process").GetString()!,
                (InsertionPolicyEntryFlags)entry.GetProperty("flags").GetByte(),
                (entry.GetProperty("flags").GetByte() & 2) != 0 ? "retained instruction" : null)).ToArray();
            var enabled = item.GetProperty("enabled").GetBoolean();
            var snapshot = new InsertionPolicySnapshot(Guid.NewGuid(), 1, enabled, entries);
            var selection = new InsertionPolicySelection(snapshot.SnapshotId, 1, item.GetProperty("slot").GetUInt16(),
                Enum.Parse<InsertionCleanupCategory>(item.GetProperty("category").GetString()!),
                Enum.Parse<CleanupMode>(item.GetProperty("mode").GetString()!),
                Enum.Parse<ExactTextReason>(item.GetProperty("exact").GetString()!));

            snapshot.ValidateSelection(selection);
            AssertManagedPolicyProjection(item, rawEntries, enabled, selection);
            var effectiveFacts = selection.ExactText == ExactTextReason.None ? facts : InsertionContextFacts.Unknown;
            Assert.Equal(item.GetProperty("expected").GetString(), AppCleanupPolicy.PrepareFromFacts(
                item.GetProperty("input").GetString()!, selection, effectiveFacts));
        }
    }

    [Fact]
    public void SharedPolicySetsDriveManagedProductionClassification()
    {
        var sets = Fixture.RootElement.GetProperty("policy_sets");
        var processSets = new[]
        {
            ("terminal_processes", CleanupCategory.Terminal, CleanupMode.Dictation, false),
            ("ide_processes", CleanupCategory.Ide, CleanupMode.Dictation, false),
            ("ai_processes", CleanupCategory.AiAssistant, CleanupMode.PromptWriting, false),
            ("email_processes", CleanupCategory.Email, CleanupMode.Dictation, true),
            ("chat_processes", CleanupCategory.Chat, CleanupMode.Dictation, true),
            ("document_processes", CleanupCategory.Document, CleanupMode.Dictation, true),
        };
        foreach (var (setName, category, mode, spacing) in processSets)
        foreach (var process in sets.GetProperty(setName).EnumerateArray())
        {
            var profile = AppCleanupPolicy.ResolveProfile(process.GetString(), "ordinary");
            Assert.Equal(category, profile.Category);
            Assert.Equal(mode, profile.Mode);
            Assert.Equal(spacing, profile.SmartSpacingEnabled);
        }

        var titleSets = new[]
        {
            ("ai_title_markers", CleanupCategory.AiAssistant, CleanupMode.PromptWriting),
            ("email_title_markers", CleanupCategory.Email, CleanupMode.Dictation),
            ("chat_title_markers", CleanupCategory.Chat, CleanupMode.Dictation),
        };
        foreach (var (setName, category, mode) in titleSets)
        foreach (var marker in sets.GetProperty(setName).EnumerateArray())
        {
            var profile = AppCleanupPolicy.ResolveProfile(null, $"Window - {marker.GetString()} - app");
            Assert.Equal(category, profile.Category);
            Assert.Equal(mode, profile.Mode);
            Assert.True(profile.SmartSpacingEnabled);
        }
    }

    [Fact]
    public void SnapshotRejectsSelectionsThatLieAboutSettingsSlots()
    {
        var snapshot = new InsertionPolicySnapshot(Guid.NewGuid(), 1, true, new[]
        {
            new InsertionPolicyEntry(1, "disabled.exe", InsertionPolicyEntryFlags.Disabled),
            new InsertionPolicyEntry(2, "instruction.exe", InsertionPolicyEntryFlags.HasUserInstruction, "inert")
        });
        Assert.Throws<ArgumentException>(() => snapshot.ValidateSelection(new InsertionPolicySelection(snapshot.SnapshotId, 1, 1,
            InsertionCleanupCategory.Generic, CleanupMode.Dictation, ExactTextReason.None)));
        Assert.Throws<ArgumentException>(() => snapshot.ValidateSelection(new InsertionPolicySelection(snapshot.SnapshotId, 1, 2,
            InsertionCleanupCategory.Unknown, CleanupMode.Dictation, ExactTextReason.AppDisabled)));
        Assert.Throws<ArgumentException>(() => snapshot.ValidateSelection(new InsertionPolicySelection(Guid.NewGuid(), 1, 0,
            InsertionCleanupCategory.Generic, CleanupMode.Dictation, ExactTextReason.None)));
    }

    [Fact]
    public void ContextRepliesBindIdentityEvidenceAndExactFactsWithoutLeakingTokens()
    {
        var epoch = Guid.NewGuid();
        var identity = new InsertionReplyIdentity(InsertionCall.CurrentProtocolVersion, Guid.NewGuid(), 1, Guid.NewGuid(), epoch);
        var evidence = new PreparationEvidenceToken(epoch, Guid.NewGuid());
        var selection = new InsertionPolicySelection(Guid.NewGuid(), 1, 0, InsertionCleanupCategory.Terminal, CleanupMode.Dictation, ExactTextReason.Terminal);
        var ready = new ContextReady(identity, evidence, InsertionContextFacts.Unknown, selection);
        Assert.Same(evidence, ready.Evidence);
        Assert.DoesNotContain(evidence.Value.ToString(), ready.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Throws<ArgumentException>(() => new ContextReady(identity,
            new PreparationEvidenceToken(Guid.NewGuid(), Guid.NewGuid()), InsertionContextFacts.Unknown, selection));
        Assert.Throws<ArgumentException>(() => new ContextReady(identity, evidence, CompleteContinuationFacts(), selection));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ContextRefused(identity, (InsertionRefusalReason)999));
    }

    [Fact]
    public void AutomaticDiagnosticsExcludeTokensSnapshotIdsSlotsAndTextBearingSettings()
    {
        const string process = "private.exe";
        const string instruction = "PRIVATE INSTRUCTION";
        var snapshot = new InsertionPolicySnapshot(Guid.NewGuid(), 1, true, new[]
        {
            new InsertionPolicyEntry(1, process, InsertionPolicyEntryFlags.HasUserInstruction, instruction)
        });
        var selection = new InsertionPolicySelection(snapshot.SnapshotId, 1, 1,
            InsertionCleanupCategory.Generic, CleanupMode.Dictation, ExactTextReason.None);
        var token = new PreparationEvidenceToken(Guid.NewGuid(), Guid.NewGuid());

        var json = JsonSerializer.Serialize(new { snapshot, selection, token });

        Assert.DoesNotContain(process, json, StringComparison.Ordinal);
        Assert.DoesNotContain(instruction, json, StringComparison.Ordinal);
        Assert.DoesNotContain(snapshot.SnapshotId.ToString(), json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(token.Value.ToString(), json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("MatchedSlot", json, StringComparison.Ordinal);
    }

    private static InsertionContextFacts CompleteContinuationFacts() => new(
        ContextSentenceBoundary.Continuation, ContextSeparatorBoundary.Permit, ContextSeparatorBoundary.Permit);

    private static void AssertManagedPolicyProjection(
        JsonElement item,
        JsonElement[] rawEntries,
        bool enabled,
        InsertionPolicySelection expected)
    {
        var disabled = rawEntries.Where(entry => (entry.GetProperty("flags").GetByte() & 1) != 0)
            .Select(entry => entry.GetProperty("process").GetString());
        var instructions = rawEntries.Where(entry => (entry.GetProperty("flags").GetByte() & 2) != 0)
            .ToDictionary(entry => entry.GetProperty("process").GetString()!, _ => "retained instruction");
        var settings = new CleanupSettings(enabled, disabled, instructions);
        var process = item.GetProperty("process").GetString();
        var title = item.GetProperty("title").GetString();
        var profile = AppCleanupPolicy.ResolveProfile(process, title, settings);

        if (!enabled)
        {
            Assert.Equal(ExactTextReason.GlobalDisabled, expected.ExactText);
            Assert.Equal(InsertionCleanupCategory.Unknown, expected.Category);
            Assert.False(profile.Enabled);
            Assert.False(profile.SmartSpacingEnabled);
            return;
        }

        var normalizedProcess = AppCleanupPolicy.NormalizeProcessName(process);
        if (settings.DisabledApps.Contains(normalizedProcess))
        {
            Assert.Equal(ExactTextReason.AppDisabled, expected.ExactText);
            Assert.Equal(InsertionCleanupCategory.Unknown, expected.Category);
            Assert.False(profile.Enabled);
            Assert.False(profile.SmartSpacingEnabled);
            return;
        }

        var processComplete = item.GetProperty("process_status").GetString() == "Complete";
        var titleComplete = item.GetProperty("title_status").GetString() == "Complete";
        if (!processComplete || !titleComplete)
        {
            Assert.Equal(ExactTextReason.ClassificationUnknown, expected.ExactText);
            Assert.Equal(InsertionCleanupCategory.Unknown, expected.Category);
            return;
        }

        Assert.True(profile.Enabled);
        Assert.Equal(ToInsertionCategory(profile.Category), expected.Category);
        Assert.Equal(profile.Mode, expected.Mode);
        Assert.Equal(expected.ExactText == ExactTextReason.None, profile.SmartSpacingEnabled);
    }

    private static InsertionCleanupCategory ToInsertionCategory(CleanupCategory category) => category switch
    {
        CleanupCategory.Generic => InsertionCleanupCategory.Generic,
        CleanupCategory.Email => InsertionCleanupCategory.Email,
        CleanupCategory.Chat => InsertionCleanupCategory.Chat,
        CleanupCategory.Document => InsertionCleanupCategory.Document,
        CleanupCategory.Terminal => InsertionCleanupCategory.Terminal,
        CleanupCategory.Ide => InsertionCleanupCategory.Ide,
        CleanupCategory.AiAssistant => InsertionCleanupCategory.AiAssistant,
        _ => throw new ArgumentOutOfRangeException(nameof(category)),
    };
}
