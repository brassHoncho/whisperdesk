using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class ModelPagePresentationTests
{
    private static readonly ModelDescriptor Descriptor = ModelCatalog.NemotronEnglish06BQ8Preview;
    private const string VerifiedPath = @"C:\models\nemotron.gguf";

    [Fact]
    public void Missing_model_or_raw_settings_stays_checking_without_actions()
    {
        Assert.Equal(new ModelPagePresentation("Model availability not checked", ModelPageAction.None, false),
            ModelPagePresentation.Build(null, new Dictionary<string, string?>(), false, false, false, false));
        Assert.Equal(new ModelPagePresentation("Model availability not checked", ModelPageAction.None, false),
            ModelPagePresentation.Build(new(ModelLocalState.Ready, VerifiedPath), null, false, true, false, false));
    }

    [Fact]
    public void Active_operation_hides_availability_and_actions()
    {
        var result = ModelPagePresentation.Build(new(ModelLocalState.Ready, VerifiedPath), Fresh(), true,
            true, operationActive: true, pendingSettings: true);

        Assert.Equal("", result.Availability);
        Assert.Equal(ModelPageAction.None, result.Action);
        Assert.False(result.OfferExistingFile);
    }

    [Fact]
    public void Pending_recording_settings_requires_review()
    {
        var result = ModelPagePresentation.Build(new(ModelLocalState.Missing, VerifiedPath), Fresh(),
            true, false, false, pendingSettings: true);

        Assert.Equal("Recording settings have unsaved changes", result.Availability);
        Assert.Equal(ModelPageAction.ReviewSettings, result.Action);
        Assert.False(result.OfferExistingFile);
    }

    [Fact]
    public void Conflicting_model_has_no_selection_action()
    {
        var result = ModelPagePresentation.Build(new(ModelLocalState.Conflict, VerifiedPath), Fresh(),
            false, true, false, false);

        Assert.Equal("Local model file needs attention", result.Availability);
        Assert.Equal(ModelPageAction.None, result.Action);
        Assert.False(result.OfferExistingFile);
    }

    [Theory]
    [InlineData(true, ModelPageAction.Setup)]
    [InlineData(false, ModelPageAction.CheckComponents)]
    public void Fresh_setup_with_optional_microphone_does_not_claim_selected(bool runtimeAvailable, ModelPageAction expected)
    {
        var freshWithMicrophone = Fresh();
        freshWithMicrophone["microphone"] = "device-id";
        var result = ModelPagePresentation.Build(new(ModelLocalState.Ready, VerifiedPath),
            freshWithMicrophone, false, runtimeAvailable, false, false);

        Assert.Equal("Downloaded and verified", result.Availability);
        Assert.Equal(expected, result.Action);
        Assert.False(result.OfferExistingFile);
    }

    [Fact]
    public void Missing_model_offers_reuse_only_for_fresh_configuration()
    {
        var missing = new ModelLocalStatus(ModelLocalState.Missing, VerifiedPath);
        var reuse = ModelPagePresentation.Build(missing, Fresh(), true, false, false, false);
        var download = ModelPagePresentation.Build(missing, Fresh(), false, false, false, false);
        var configured = ModelPagePresentation.Build(missing, new Dictionary<string, string?>
        {
            ["provider"] = "Nemo",
            ["runtime"] = "custom-runtime",
        }, true, false, false, false);

        Assert.Equal(ModelPageAction.Reuse, reuse.Action);
        Assert.True(reuse.OfferExistingFile);
        Assert.Equal(ModelPageAction.Download, download.Action);
        Assert.True(download.OfferExistingFile);
        Assert.Equal(ModelPageAction.Download, configured.Action);
        Assert.True(configured.OfferExistingFile);
    }

    [Fact]
    public void Exact_verified_model_identity_is_the_only_selected_state()
    {
        var raw = BuiltinSettings();
        var result = ModelPagePresentation.Build(new(ModelLocalState.Ready, VerifiedPath), raw,
            false, true, false, false);

        Assert.Equal("Downloaded and selected", result.Availability);
        Assert.Equal(ModelPageAction.None, result.Action);
    }

    [Fact]
    public void Selected_model_keeps_its_identity_but_exposes_missing_builtin_engine()
    {
        var result = ModelPagePresentation.Build(new(ModelLocalState.Ready, VerifiedPath), BuiltinSettings(),
            false, false, false, false);
        Assert.Equal("Downloaded and selected", result.Availability);
        Assert.Equal(ModelPageAction.CheckComponents, result.Action);
    }

    [Theory]
    [InlineData("hash")]
    [InlineData("model_bytes")]
    public void Wrong_hash_or_size_never_claims_selected(string changedKey)
    {
        var raw = BuiltinSettings();
        raw[changedKey] = changedKey == "hash" ? new string('0', 64) : "1";
        var result = ModelPagePresentation.Build(new(ModelLocalState.Ready, VerifiedPath), raw,
            false, true, false, false);

        Assert.Equal("Downloaded and verified", result.Availability);
        Assert.Equal(ModelPageAction.Select, result.Action);
    }

    [Fact]
    public void Explicit_blank_selection_can_be_selected_but_unknown_custom_engine_is_reviewed()
    {
        var explicitBlank = new Dictionary<string, string?>
        {
            ["provider"] = "Nemo",
            ["runtime"] = "",
            [RuntimeSetupPolicy.SelectionKey] = "",
        };
        var unknownSelection = explicitBlank.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        unknownSelection[RuntimeSetupPolicy.SelectionKey] = "custom-selection-v9";
        var refusedProvider = explicitBlank.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        refusedProvider["provider"] = "OtherEngine";

        var select = ModelPagePresentation.Build(new(ModelLocalState.Ready, VerifiedPath), explicitBlank,
            false, false, false, false);
        var unknown = ModelPagePresentation.Build(new(ModelLocalState.Ready, VerifiedPath), unknownSelection,
            false, false, false, false);
        var refused = ModelPagePresentation.Build(new(ModelLocalState.Ready, VerifiedPath), refusedProvider,
            false, false, false, false);

        Assert.Equal(ModelPageAction.Select, select.Action);
        Assert.Equal(ModelPageAction.ReviewSettings, unknown.Action);
        Assert.Equal("Downloaded; current engine settings need review", unknown.Availability);
        Assert.Equal(ModelPageAction.ReviewSettings, refused.Action);
    }

    private static Dictionary<string, string?> Fresh() => new(StringComparer.Ordinal);

    private static Dictionary<string, string?> BuiltinSettings() => new(StringComparer.Ordinal)
    {
        [RuntimeSetupPolicy.SelectionKey] = RuntimeSetupPolicy.BuiltinSelection,
        ["provider"] = "NemoNative",
        ["runtime"] = "",
        ["model"] = VerifiedPath,
        ["hash"] = Descriptor.Sha256,
        ["native_host"] = "",
        ["native_runtime"] = "",
        ["model_bytes"] = Descriptor.ExpectedSize.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["requested_device"] = "-1",
    };
}
