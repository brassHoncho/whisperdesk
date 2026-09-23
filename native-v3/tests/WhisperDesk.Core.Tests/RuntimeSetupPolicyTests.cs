using System.Collections.ObjectModel;
using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class RuntimeSetupPolicyTests
{
    private static readonly string[] RecorderKeys =
    [
        "provider", "runtime", "model", "hash", "native_host", "native_runtime", "model_bytes", "requested_device",
    ];

    [Fact]
    public void UnconfiguredRequiresAllRecorderFieldsAndSelectionMarkerToBeAbsentOrNull()
    {
        Assert.True(RuntimeSetupPolicy.IsUnconfigured(new Dictionary<string, string?> { ["microphone"] = "mic" }));
        Assert.True(RuntimeSetupPolicy.IsUnconfigured(RecorderKeys.Append(RuntimeSetupPolicy.SelectionKey)
            .ToDictionary(static key => key, static _ => (string?)null)));

        foreach (var value in new[] { "", " ", "invalid" })
        foreach (var key in RecorderKeys.Append(RuntimeSetupPolicy.SelectionKey))
            Assert.False(RuntimeSetupPolicy.IsUnconfigured(new Dictionary<string, string?> { [key] = value }));
    }

    [Fact]
    public void EditPatchPreservesRawValuesAndClearsOriginOnlyForRuntimeIdentityEdits()
    {
        var edits = new Dictionary<string, string>
        {
            ["runtime"] = "  raw runtime  ",
            ["microphone"] = "",
        };

        var patch = RuntimeSetupPolicy.BuildEditPatch(edits);

        Assert.Equal("  raw runtime  ", patch["runtime"]);
        Assert.Equal("", patch["microphone"]);
        Assert.Equal("", patch[RuntimeSetupPolicy.SelectionKey]);
        edits["runtime"] = "changed later";
        Assert.Equal("  raw runtime  ", patch["runtime"]);
        Assert.Throws<NotSupportedException>(() => ((IDictionary<string, string>)patch).Add("model", "x"));
    }

    [Theory]
    [InlineData("provider")]
    [InlineData("runtime")]
    [InlineData("native_host")]
    [InlineData("native_runtime")]
    [InlineData("requested_device")]
    public void RuntimeIdentityEditsClearSelection(string key)
    {
        var patch = RuntimeSetupPolicy.BuildEditPatch(new Dictionary<string, string> { [key] = "raw" });
        Assert.Equal("", patch[RuntimeSetupPolicy.SelectionKey]);
    }

    [Theory]
    [InlineData("model")]
    [InlineData("hash")]
    [InlineData("model_bytes")]
    [InlineData("microphone")]
    public void NonRuntimeEditsLeaveSelectionUntouched(string key)
    {
        var patch = RuntimeSetupPolicy.BuildEditPatch(new Dictionary<string, string> { [key] = "raw" });
        Assert.DoesNotContain(RuntimeSetupPolicy.SelectionKey, patch);
    }

    [Fact]
    public void EditPatchRejectsUnknownMarkerAndNullValues()
    {
        Assert.Throws<ArgumentException>(() => RuntimeSetupPolicy.BuildEditPatch(
            new Dictionary<string, string> { [RuntimeSetupPolicy.SelectionKey] = "x" }));
        Assert.Throws<ArgumentException>(() => RuntimeSetupPolicy.BuildEditPatch(
            new Dictionary<string, string> { ["unknown"] = "x" }));
        Assert.Throws<ArgumentException>(() => RuntimeSetupPolicy.BuildEditPatch(
            new Dictionary<string, string> { ["model"] = null! }));
        Assert.Empty(RuntimeSetupPolicy.BuildEditPatch(new Dictionary<string, string>()));
    }

    [Fact]
    public void DraftPreservesRawUnknownValuesAndAccumulatesEdits()
    {
        var committed = new Dictionary<string, string?>
        {
            ["provider"] = "bad provider",
            ["model"] = null,
            ["unknown"] = "discarded",
            [RuntimeSetupPolicy.SelectionKey] = RuntimeSetupPolicy.BuiltinSelection,
        };
        var draft = new RuntimeSettingsDraft(committed);

        draft.Edit(new Dictionary<string, string> { ["runtime"] = "custom", ["microphone"] = "mic-2" });

        Assert.Equal("bad provider", draft.Raw["provider"]);
        Assert.True(draft.Raw.ContainsKey("model"));
        Assert.Null(draft.Raw["model"]);
        Assert.DoesNotContain("unknown", draft.Raw);
        Assert.Equal("custom", draft.Raw["runtime"]);
        Assert.Equal("mic-2", draft.Raw["microphone"]);
        Assert.Equal("", draft.Raw[RuntimeSetupPolicy.SelectionKey]);
        Assert.True(draft.HasPendingChanges);
    }

    [Fact]
    public void DraftAcknowledgementClearsOnlyMatchingGenerations()
    {
        var draft = new RuntimeSettingsDraft(new Dictionary<string, string?> { ["model"] = "old" });
        draft.Edit(new Dictionary<string, string> { ["model"] = "first", ["microphone"] = "mic" });
        var first = draft.CapturePending();
        draft.Edit(new Dictionary<string, string> { ["model"] = "newer" });

        draft.Acknowledge(first);

        Assert.True(draft.HasPendingChanges);
        var remaining = draft.CapturePending();
        Assert.Equal(new[] { "model" }, remaining.Settings.Keys);
        Assert.Equal("newer", remaining.Settings["model"]);
        draft.Acknowledge(remaining);
        Assert.False(draft.HasPendingChanges);
        Assert.Equal("newer", draft.Raw["model"]);
        draft.Acknowledge(remaining);
    }

    [Fact]
    public void DraftFailedSaveWithoutAcknowledgeRemainsPendingAndOutOfOrderDoesNotRegress()
    {
        var draft = new RuntimeSettingsDraft(new Dictionary<string, string?>());
        draft.Edit(new Dictionary<string, string> { ["model"] = "one" });
        var one = draft.CapturePending();
        Assert.Equal("one", draft.CapturePending().Settings["model"]);
        draft.Edit(new Dictionary<string, string> { ["model"] = "two" });
        var two = draft.CapturePending();

        draft.Acknowledge(two);
        draft.Acknowledge(one);

        Assert.False(draft.HasPendingChanges);
        Assert.Equal("two", draft.Raw["model"]);
    }

    [Fact]
    public void DraftRejectsForeignAndResetEpochSnapshots()
    {
        var first = new RuntimeSettingsDraft(new Dictionary<string, string?>());
        var second = new RuntimeSettingsDraft(new Dictionary<string, string?>());
        first.Edit(new Dictionary<string, string> { ["model"] = "one" });
        var pending = first.CapturePending();
        Assert.Throws<ArgumentException>(() => second.Acknowledge(pending));
        Assert.Throws<InvalidOperationException>(() => first.ResetCommitted(new Dictionary<string, string?>()));
        first.Acknowledge(pending);
        first.ResetCommitted(new Dictionary<string, string?> { ["model"] = null, ["microphone"] = "new" });
        Assert.Throws<ArgumentException>(() => first.Acknowledge(pending));
        Assert.True(first.Raw.ContainsKey("model"));
        Assert.Null(first.Raw["model"]);
        Assert.Equal("new", first.Raw["microphone"]);
    }
}
