using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class DictationReadinessTests
{
    [Fact]
    public void Every_blocked_cross_product_has_a_visible_explanation()
    {
        var states = new[] { SessionState.Idle, SessionState.Starting, SessionState.Transcribing,
            SessionState.Cancelling, SessionState.Completed, SessionState.Error };
        foreach (var state in states)
        for (var mask = 0; mask < 1 << 12; mask++)
        {
            var input = Ready() with
            {
                State = state,
                Loading = Bit(mask, 0),
                StartupSucceeded = !Bit(mask, 1),
                Busy = Bit(mask, 2),
                HasRetainedAudio = Bit(mask, 3),
                RecorderAvailable = !Bit(mask, 4),
                ModelBusy = Bit(mask, 5),
                DataBusy = Bit(mask, 6),
                FreshSetup = Bit(mask, 7),
                CatalogModelReady = Bit(mask, 8),
                BuiltinRuntimeAvailable = Bit(mask, 9),
                MicrophoneSelected = !Bit(mask, 10),
                HasMicrophones = !Bit(mask, 11),
            };

            var result = DictationReadiness.Build(input);
            if (!result.CanRecord)
            {
                Assert.False(string.IsNullOrWhiteSpace(result.Heading));
                Assert.False(string.IsNullOrWhiteSpace(result.Detail));
                Assert.False(string.IsNullOrWhiteSpace(result.RecordLabel));
            }
        }
    }

    [Fact]
    public void Recording_can_always_be_stopped_after_configuration_or_microphone_changes()
    {
        var result = DictationReadiness.Build(Ready() with
        {
            State = SessionState.Recording,
            ConfigurationError = "The selected model moved.",
            MicrophoneSelected = false,
            HasMicrophones = false,
            SavedMicrophoneMissing = true,
            UsesBuiltinRuntime = true,
            BuiltinRuntimeAvailable = false,
        });

        Assert.True(result.CanRecord);
        Assert.Equal("Stop recording", result.RecordLabel);
        Assert.Equal("Recording", result.Heading);
        Assert.Equal(DictationSetupAction.None, result.Action);
    }

    [Theory]
    [MemberData(nameof(GlobalBlockers))]
    public void Global_operations_block_new_recording(DictationReadinessInput input, string heading)
    {
        var result = DictationReadiness.Build(input);

        Assert.False(result.CanRecord);
        Assert.StartsWith(heading, result.Heading, StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(result.Detail));
    }

    [Fact]
    public void Fresh_verified_model_routes_to_components_or_finish_setup()
    {
        var missingComponents = DictationReadiness.Build(Ready() with
        {
            FreshSetup = true,
            CatalogModelReady = true,
            BuiltinRuntimeAvailable = false,
        });
        var completeInputs = DictationReadiness.Build(Ready() with
        {
            FreshSetup = true,
            CatalogModelReady = true,
            BuiltinRuntimeAvailable = true,
        });

        Assert.Equal(DictationSetupAction.CheckComponents, missingComponents.Action);
        Assert.Contains("model selection is kept", missingComponents.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(DictationSetupAction.FinishSetup, completeInputs.Action);
        Assert.Contains("already downloaded", completeInputs.Heading, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("download speech model", completeInputs.ActionLabel, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Fresh_missing_or_conflicting_model_has_an_exact_recovery_action()
    {
        var missing = DictationReadiness.Build(Ready() with
        { FreshSetup = true, CatalogModelReady = false });
        var conflict = DictationReadiness.Build(Ready() with
        { FreshSetup = true, CatalogModelReady = false, CatalogModelConflict = true });

        Assert.Equal(DictationSetupAction.DownloadModel, missing.Action);
        Assert.Equal(DictationSetupAction.ReviewSettings, conflict.Action);
        Assert.Contains("did not pass verification", conflict.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Valid_preserved_custom_configuration_does_not_depend_on_preview_catalog()
    {
        var result = DictationReadiness.Build(Ready() with
        {
            FreshSetup = false,
            CatalogModelReady = false,
            CatalogModelConflict = true,
            BuiltinRuntimeAvailable = false,
            UsesBuiltinRuntime = false,
        });

        Assert.True(result.CanRecord);
        Assert.Equal("Ready to record", result.Heading);
        Assert.Equal(DictationSetupAction.None, result.Action);
    }

    [Fact]
    public void Existing_verified_candidate_offers_local_reuse_instead_of_download()
    {
        var result = DictationReadiness.Build(Ready() with
        { FreshSetup = true, CatalogModelReady = false, ExistingModelFound = true });

        Assert.False(result.CanRecord);
        Assert.Equal(DictationSetupAction.ReuseModel, result.Action);
        Assert.Contains("already on this PC", result.Heading);
        Assert.Contains("no download", result.Detail);
    }

    [Fact]
    public void Existing_candidate_cannot_override_a_managed_conflict_or_custom_configuration()
    {
        var conflict = DictationReadiness.Build(Ready() with
        { FreshSetup = true, CatalogModelReady = false, CatalogModelConflict = true, ExistingModelFound = true });
        var custom = DictationReadiness.Build(Ready() with
        { FreshSetup = false, CatalogModelReady = false, ExistingModelFound = true });

        Assert.Equal(DictationSetupAction.ReviewSettings, conflict.Action);
        Assert.True(custom.CanRecord);
        Assert.Equal(DictationSetupAction.None, custom.Action);
    }

    [Theory]
    [InlineData(false, false, false, false, "No microphone found", DictationSetupAction.RefreshMicrophones)]
    [InlineData(false, true, false, false, "Choose your microphone", DictationSetupAction.ChooseMicrophone)]
    [InlineData(false, true, true, false, "Your saved microphone is unavailable", DictationSetupAction.ChooseMicrophone)]
    [InlineData(false, false, false, true, "Microphones could not be checked", DictationSetupAction.RefreshMicrophones)]
    [InlineData(true, true, false, true, "Microphones could not be checked", DictationSetupAction.RefreshMicrophones)]
    public void Missing_microphone_never_reports_ready_and_distinguishes_the_recovery(
        bool selected, bool devices, bool savedMissing, bool checkFailed,
        string heading, DictationSetupAction action)
    {
        var result = DictationReadiness.Build(Ready() with
        {
            MicrophoneSelected = selected,
            HasMicrophones = devices,
            SavedMicrophoneMissing = savedMissing,
            MicrophoneCheckFailed = checkFailed,
        });

        Assert.False(result.CanRecord);
        Assert.Equal(heading, result.Heading);
        Assert.Equal(action, result.Action);
        Assert.NotEqual("Ready to record", result.Heading);
    }

    [Theory]
    [InlineData(true, true, "Your transcript is ready", "Saved locally")]
    [InlineData(true, false, "Your transcript is ready", "Could not confirm saving")]
    [InlineData(false, false, "No speech was transcribed", "Try another recording")]
    public void Completed_recording_distinguishes_text_and_history_persistence(
        bool hasText, bool historySaved, string heading, string detailFragment)
    {
        var result = DictationReadiness.Build(Ready() with
        {
            State = SessionState.Completed,
            HasFinalText = hasText,
            HistorySaved = historySaved,
        });

        Assert.True(result.CanRecord);
        Assert.Equal(heading, result.Heading);
        Assert.Contains(detailFragment, result.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Error_is_retryable_and_uses_plain_repair_copy()
    {
        var result = DictationReadiness.Build(Ready() with
        { State = SessionState.Error, SessionMessage = "Microphone access was denied." });

        Assert.True(result.CanRecord);
        Assert.Equal("Try recording again", result.RecordLabel);
        Assert.Equal("The recording could not be completed. Try again; any saved transcript remains available.", result.Detail);
    }

    [Fact]
    public void Selected_microphone_with_untested_permission_can_start_without_a_dead_end()
    {
        var result = DictationReadiness.Build(Ready());

        Assert.True(result.CanRecord);
        Assert.Equal("Start recording", result.RecordLabel);
        Assert.Contains("Windows may request access", result.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(DictationSetupAction.None, result.Action);
    }

    [Fact]
    public void Denied_microphone_offers_settings_and_an_explicit_retry_without_claiming_permission_changed()
    {
        var input = Ready() with { State = SessionState.Error, MicrophoneAccessDenied = true };
        var result = DictationReadiness.Build(input);
        Assert.Equal("Microphone access was denied", result.Heading);
        Assert.Equal(DictationSetupAction.OpenMicrophoneSettings, result.Action);
        Assert.True(result.CanRecord);
        Assert.Equal("Try recording again", result.RecordLabel);
        Assert.Equal(result, DictationReadiness.Build(input));
        Assert.DoesNotContain("Ready to record", result.Heading);
    }

    [Fact]
    public void Permission_recovery_does_not_bypass_retained_audio_or_device_availability()
    {
        var input = Ready() with { State = SessionState.Error, MicrophoneAccessDenied = true };
        var retained = DictationReadiness.Build(input with { HasRetainedAudio = true });
        var unplugged = DictationReadiness.Build(input with { MicrophoneSelected = false, HasMicrophones = false });
        Assert.False(retained.CanRecord);
        Assert.Equal(DictationSetupAction.ReviewSettings, retained.Action);
        Assert.Equal("Open settings", retained.ActionLabel);
        Assert.False(unplugged.CanRecord);
        Assert.Equal(DictationSetupAction.RefreshMicrophones, unplugged.Action);
        var afterDiscard = DictationReadiness.Build(input with { State = SessionState.Idle });
        Assert.True(afterDiscard.CanRecord);
        Assert.Equal(DictationSetupAction.OpenMicrophoneSettings, afterDiscard.Action);
    }

    [Fact]
    public void Generic_microphone_failure_is_not_presented_as_permission_denial()
    {
        var result = DictationReadiness.Build(Ready() with { State = SessionState.Error,
            SessionMessage = "Device disconnected.", MicrophoneAccessDenied = false });
        Assert.NotEqual(DictationSetupAction.OpenMicrophoneSettings, result.Action);
        Assert.Equal("The recording could not be completed. Try again; any saved transcript remains available.", result.Detail);
    }

    [Theory]
    [InlineData("other")]
    [InlineData("model")]
    [InlineData("retained")]
    public void Blank_optional_status_text_never_becomes_the_only_blocked_explanation(string source)
    {
        var input = source switch
        {
            "other" => Ready() with { OtherOperation = "   " },
            "model" => Ready() with { ModelBusy = true, ModelActivity = "" },
            _ => Ready() with { HasRetainedAudio = true, SessionMessage = "\t" },
        };

        var result = DictationReadiness.Build(input);
        if (source == "other")
        {
            Assert.True(result.CanRecord);
            Assert.Equal("Ready to record", result.Heading);
            return;
        }
        Assert.False(result.CanRecord);
        Assert.False(string.IsNullOrWhiteSpace(result.Detail));
    }

    public static TheoryData<DictationReadinessInput, string> GlobalBlockers => new()
    {
        { Ready() with { Terminal = true }, "Closing WhisperDesk" },
        { Ready() with { Loading = true }, "Checking your setup" },
        { Ready() with { StartupSucceeded = false }, "Startup needs attention" },
        { Ready() with { OtherOperation = "A settings dialog is open." }, "Please wait" },
        { Ready() with { DataBusy = true }, "Your data is being updated" },
        { Ready() with { ModelBusy = true, ModelActivity = "Verifying model bytes." }, "Preparing local speech" },
        { Ready() with { RecorderAvailable = false }, "Recording is temporarily unavailable" },
    };

    private static DictationReadinessInput Ready() => new()
    {
        StartupSucceeded = true,
        State = SessionState.Idle,
        RecorderAvailable = true,
        FreshSetup = false,
        CatalogModelReady = true,
        BuiltinRuntimeAvailable = true,
        MicrophoneSelected = true,
        HasMicrophones = true,
    };

    private static bool Bit(int value, int bit) => (value & (1 << bit)) != 0;
}
