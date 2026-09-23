using System.Security.Cryptography;
using System.Text.Json;

namespace WhisperDesk.Core.Tests;

public sealed class VoiceEditTargetFactAttribute : FactAttribute
{
    public VoiceEditTargetFactAttribute()
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WD_VOICE_EDIT_TARGET_DIRECTORY")))
            Skip = "Requires an explicitly staged Windows Voice Edit target; never launches a desktop window.";
    }
}

public sealed class VoiceEditTargetModelFactAttribute : FactAttribute
{
    public VoiceEditTargetModelFactAttribute()
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WD_VOICE_EDIT_TARGET_DIRECTORY")) ||
            Environment.GetEnvironmentVariable("WD_VOICE_EDIT_TARGET_REAL_MODEL") != "1")
            Skip = "Requires explicit target and pinned local-model integration inputs.";
    }
}

public sealed class VoiceEditTargetIntegrationTests
{
    [VoiceEditTargetFact]
    public async Task Actual_owned_channel_applies_selection_and_undoes_once_without_touching_edges()
    {
        using var artifacts = await Artifacts();
        await using var target = await VoiceEditTargetClient.StartContractAsync(artifacts);
        const string source = "The meeting are at noon.";
        const string original = "Before. " + source + " After.";
        Assert.Equal(VoiceEditTargetOutcome.Revoked, await target.SetContractDocumentAsync(original));
        Assert.Equal(VoiceEditTargetOutcome.Revoked, await target.SetContractSelectionAsync(8, (uint)(8 + source.Length)));
        var capture = await target.CaptureAsync();
        Assert.Equal(source, capture.Selection?.Text);
        var applied = await target.ApplyAsync(capture.Selection!, "The meeting is at noon.");
        Assert.Equal(VoiceEditTargetOutcome.Applied, applied.Outcome);
        Assert.Equal(VoiceEditTargetOutcome.Stale, (await target.ApplyAsync(capture.Selection!, "duplicate")).Outcome);
        Assert.Equal(VoiceEditTargetOutcome.Undone, await target.UndoAsync(applied.Undo!));
        Assert.Equal(VoiceEditTargetOutcome.Stale, await target.UndoAsync(applied.Undo!));
        Assert.Equal(VoiceEditTargetOutcome.Revoked, await target.SetContractSelectionAsync(0, (uint)original.Length));
        Assert.Equal(original, (await target.CaptureAsync()).Selection?.Text);
        Assert.Equal(VoiceEditTargetOutcome.Closed, await target.CloseAsync());
        await target.Exited.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(target.IsAvailable);
    }

    [VoiceEditTargetFact]
    public async Task Actual_text_and_selection_ABA_revoke_authority_and_new_capture_revokes_undo()
    {
        using var artifacts = await Artifacts();
        await using var target = await VoiceEditTargetClient.StartContractAsync(artifacts);
        var first = (await target.CaptureAsync()).Selection!;
        await target.SetContractDocumentAsync("Changed");await target.SetContractDocumentAsync(first.Text);
        Assert.Equal(VoiceEditTargetOutcome.Stale, (await target.ApplyAsync(first, "Must not apply")).Outcome);
        var second = (await target.CaptureAsync()).Selection!;
        await target.SetContractSelectionAsync(0, 1);await target.SetContractSelectionAsync(0, (uint)second.Text.Length);
        Assert.Equal(VoiceEditTargetOutcome.Stale, (await target.ApplyAsync(second, "Must not apply")).Outcome);
        var third = (await target.CaptureAsync()).Selection!;
        var applied = await target.ApplyAsync(third, "Candidate");
        Assert.Equal(VoiceEditTargetOutcome.Applied, applied.Outcome);
        Assert.Equal("Candidate", (await target.CaptureAsync()).Selection?.Text);
        Assert.Equal(VoiceEditTargetOutcome.Stale, await target.UndoAsync(applied.Undo!));
        var fourth = (await target.CaptureAsync()).Selection!;
        Assert.Equal(VoiceEditTargetOutcome.Revoked, await target.RevokeAsync());
        Assert.Equal(VoiceEditTargetOutcome.Stale, (await target.ApplyAsync(fourth, "Must not apply")).Outcome);
    }

    [VoiceEditTargetFact]
    public async Task Invalid_candidate_does_not_consume_capture_and_unicode_offsets_remain_exact()
    {
        using var artifacts = await Artifacts();
        await using var target = await VoiceEditTargetClient.StartContractAsync(artifacts);
        Assert.Equal(VoiceEditTargetOutcome.Revoked, await target.SetContractDocumentAsync("A😀B"));
        Assert.Equal(VoiceEditTargetOutcome.Invalid, await target.SetContractSelectionAsync(1, 2));
        Assert.Equal(VoiceEditTargetOutcome.Revoked, await target.SetContractSelectionAsync(1, 3));
        var capture = (await target.CaptureAsync()).Selection!;
        Assert.Equal("😀", capture.Text);
        Assert.Equal(VoiceEditTargetOutcome.Invalid, (await target.ApplyAsync(capture, "")).Outcome);
        Assert.Equal(VoiceEditTargetOutcome.Invalid, (await target.ApplyAsync(capture, "\ud800")).Outcome);
        Assert.Equal(VoiceEditTargetOutcome.Limit, (await target.ApplyAsync(capture, new string('x', 16385))).Outcome);
        var applied = await target.ApplyAsync(capture, "🌟");
        Assert.Equal(VoiceEditTargetOutcome.Applied, applied.Outcome);
        Assert.Equal(VoiceEditTargetOutcome.Undone, await target.UndoAsync(applied.Undo!));
        Assert.Equal("😀", (await target.CaptureAsync()).Selection?.Text);
        await target.SetContractDocumentAsync("");
        Assert.Equal(VoiceEditTargetOutcome.NoSelection, (await target.CaptureAsync()).Outcome);
    }

    [VoiceEditTargetFact]
    public async Task Capture_cannot_cross_owned_target_lifetimes()
    {
        using var artifacts = await Artifacts();
        await using var first = await VoiceEditTargetClient.StartContractAsync(artifacts);
        await using var second = await VoiceEditTargetClient.StartContractAsync(artifacts);
        var capture = (await first.CaptureAsync()).Selection!;
        Assert.Equal(VoiceEditTargetOutcome.Stale, (await second.ApplyAsync(capture, "Wrong target")).Outcome);
        Assert.Equal(VoiceEditTargetOutcome.Applied, (await first.ApplyAsync(capture, "Right target")).Outcome);
    }

    [VoiceEditTargetFact]
    public async Task Lost_reply_after_committed_apply_is_unknown_and_never_retried()
    {
        using var artifacts = await Artifacts();
        await using var target = await VoiceEditTargetClient.StartContractAsync(artifacts, dropApplyResponse: true);
        var capture = (await target.CaptureAsync()).Selection!;
        var applied = await target.ApplyAsync(capture, "The meeting is at noon.");
        Assert.Equal(VoiceEditTargetOutcome.OutcomeUnknown, applied.Outcome);
        Assert.Null(applied.Undo);
        Assert.False(target.IsAvailable);
        Assert.Equal(VoiceEditTargetOutcome.Stale, (await target.ApplyAsync(capture, "Retry forbidden")).Outcome);
        Assert.Equal(VoiceEditTargetOutcome.Unavailable, (await target.CaptureAsync()).Outcome);
        await target.Exited.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [VoiceEditTargetModelFact]
    public async Task Actual_selection_real_Qwen_preview_apply_and_undo_use_one_owned_channel()
    {
        using var artifacts = await Artifacts();
        await using var target = await VoiceEditTargetClient.StartContractAsync(artifacts);
        var capture = await target.CaptureAsync();
        Assert.Equal(VoiceEditTargetOutcome.Captured, capture.Outcome);
        await using var composition = LocalEditDevelopmentPreview.Create(ModelDescriptor());
        var session = new VoiceEditPreviewSession(composition.Provider, composition.Model);
        try
        {
            Assert.Equal(VoiceEditPreviewGenerateOutcome.PreviewReady,
                await session.GenerateAsync(capture.Selection!.Text, "Correct the grammar.").WaitAsync(TimeSpan.FromSeconds(130)));
            Assert.Equal("The meeting is at noon.", session.Snapshot.Candidate);
            var applied = await target.ApplyAsync(capture.Selection, session.Snapshot.Candidate!);
            Assert.Equal(VoiceEditTargetOutcome.Applied, applied.Outcome);
            Assert.Equal(VoiceEditTargetOutcome.Undone, await target.UndoAsync(applied.Undo!));
            Assert.Equal(capture.Selection.Text, (await target.CaptureAsync()).Selection?.Text);
        }
        finally { await session.CloseAsync(); }
    }

#if DEBUG
    [VoiceEditTargetModelFact]
    public async Task Actual_App_flow_captures_generates_applies_and_undoes_with_real_owned_components()
    {
        VoiceEditTargetClient? client = null;
        var composition = LocalEditDevelopmentPreview.Create(ModelDescriptor());
        var flow = new WhisperDesk_App.VoiceEditPreviewFlow(composition.Provider, composition.Model, composition, async () =>
        {
            var artifacts = await Artifacts();
            try
            {
                client = await VoiceEditTargetClient.StartContractAsync(artifacts);
                return new WhisperDesk_App.VoiceEditPreviewTarget(artifacts, client);
            }
            catch { artifacts.Dispose(); throw; }
        });
        try
        {
            Assert.Equal(VoiceEditTargetOutcome.Revoked, await flow.StartTargetAsync());
            Assert.Equal(VoiceEditTargetOutcome.Captured, await flow.CaptureSelectionAsync());
            var original = flow.SelectedSource!;
            Assert.Equal(VoiceEditPreviewGenerateOutcome.PreviewReady,
                await flow.GenerateAsync(original, "Correct the grammar.").WaitAsync(TimeSpan.FromSeconds(130)));
            Assert.True(flow.TryGetDisplay(out var display));
            Assert.Equal("The meeting is at noon.", display.Candidate);
            Assert.True(flow.CanApply(display.Identity));
            Assert.Equal(VoiceEditTargetOutcome.Applied, await flow.ApplyAsync(display.Identity));
            Assert.False(flow.CanApply(display.Identity));
            Assert.True(flow.CanUndo);
            Assert.Equal(VoiceEditTargetOutcome.Undone, await flow.UndoAsync());
            Assert.False(flow.CanUndo);
            Assert.Equal(VoiceEditTargetOutcome.Captured, await flow.CaptureSelectionAsync());
            Assert.Equal(original, flow.SelectedSource);
        }
        finally { await flow.CloseAsync().WaitAsync(TimeSpan.FromSeconds(15)); }
        Assert.NotNull(client);
        await client.Exited.WaitAsync(TimeSpan.FromSeconds(5));
    }
#endif

    private static async Task<VoiceEditTargetArtifacts> Artifacts()
    {
        var root = Environment.GetEnvironmentVariable("WD_VOICE_EDIT_TARGET_DIRECTORY")!;
        Assert.True(Path.IsPathFullyQualified(root));
        using var record = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(root, "voice-edit-target-inputs.json")));
        Assert.Equal("cooperative-voice-edit-v1", record.RootElement.GetProperty("profile").GetString());
        var executable = record.RootElement.GetProperty("executable");
        Assert.Equal("voice-edit-target.exe", executable.GetProperty("name").GetString());
        return await VoiceEditTargetArtifacts.OpenAsync(Path.Combine(root, "voice-edit-target.exe"),
            executable.GetProperty("bytes").GetInt64(), executable.GetProperty("sha256").GetString()!);
    }
    private static LocalEditPreviewDescriptor ModelDescriptor()
    {
        var path = Environment.GetEnvironmentVariable("WD_EDIT_ACCEPTED_RECORD")!;
        var expected = Environment.GetEnvironmentVariable("WD_EDIT_ACCEPTED_RECORD_SHA256");
        var bytes = File.ReadAllBytes(path);
        Assert.Equal(expected, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
        using var record = JsonDocument.Parse(bytes);
        var runtime = record.RootElement.GetProperty("privateRuntime");
        var executable = record.RootElement.GetProperty("binaries").EnumerateArray().Single(item => item.GetProperty("name").GetString() == "WhisperDesk.Edit.exe");
        var identity = runtime.GetProperty("heldRootIdentity");
        return new(runtime.GetProperty("productionExecutable").GetString()!, runtime.GetProperty("productionDirectory").GetString()!,
            executable.GetProperty("bytes").GetInt64(), executable.GetProperty("sha256").GetString()!,
            record.RootElement.GetProperty("buildIdentitySha256").GetString()!, runtime.GetProperty("canonicalRuntimeRoot").GetString()!,
            identity.GetProperty("volumeSerialNumber").GetUInt32(), identity.GetProperty("fileIndex").GetUInt64(),
            Environment.GetEnvironmentVariable("WD_EDIT_REAL_MODEL_PATH")!);
    }
}
