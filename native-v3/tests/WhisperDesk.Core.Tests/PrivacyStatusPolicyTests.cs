using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class PrivacyStatusPolicyTests
{
    [Fact]
    public void NullSettingsAreUnavailableAndEmptySettingsDoNotManufactureDefaults()
    {
        var unavailable = PrivacyStatusPolicy.Capture(null, null, null);
        var unconfigured = PrivacyStatusPolicy.Capture(new Dictionary<string, string?>(), null, null);
        var explicitNulls = PrivacyStatusPolicy.Capture(new Dictionary<string, string?>
        {
            ["provider"] = null,
            ["requested_device"] = null,
        }, null, null);

        Assert.Equal(PrivacyConfigurationState.Unavailable, unavailable.Configuration);
        Assert.Equal(PrivacyProviderIntent.Unavailable, unavailable.ConfiguredProvider);
        Assert.Equal(PrivacyRuntimeIntent.Unavailable, unavailable.ConfiguredRuntime);
        Assert.Equal(PrivacyModelIntent.Unavailable, unavailable.ConfiguredModel);
        Assert.Equal(PrivacyRequestedDevice.Unavailable, unavailable.RequestedDevice);
        Assert.Equal(PrivacyConfigurationState.Unconfigured, unconfigured.Configuration);
        Assert.Equal(PrivacyProviderIntent.Unspecified, unconfigured.ConfiguredProvider);
        Assert.Equal(PrivacyRequestedDevice.Unspecified, unconfigured.RequestedDevice);
        Assert.Equal(unconfigured, explicitNulls);
    }

    [Theory]
    [InlineData("NemoNative", PrivacyProviderIntent.NemoNative)]
    [InlineData("Nemo", PrivacyProviderIntent.NemoCli)]
    [InlineData("WhisperCpp", PrivacyProviderIntent.WhisperCpp)]
    [InlineData("", PrivacyProviderIntent.Unsupported)]
    [InlineData(" ", PrivacyProviderIntent.Unsupported)]
    [InlineData("1", PrivacyProviderIntent.Unsupported)]
    [InlineData("nemonnative", PrivacyProviderIntent.Unsupported)]
    public void ProviderIntentUsesOnlyExactRawValues(string raw, PrivacyProviderIntent expected)
    {
        var snapshot = CaptureWith(("provider", raw));

        Assert.Equal(PrivacyConfigurationState.Existing, snapshot.Configuration);
        Assert.Equal(expected, snapshot.ConfiguredProvider);
    }

    [Theory]
    [InlineData("-1", PrivacyRequestedDevice.Cpu)]
    [InlineData("0", PrivacyRequestedDevice.AcceleratorRequested)]
    [InlineData("32", PrivacyRequestedDevice.AcceleratorRequested)]
    [InlineData("33", PrivacyRequestedDevice.Unsupported)]
    [InlineData("-2", PrivacyRequestedDevice.Unsupported)]
    [InlineData("", PrivacyRequestedDevice.Unsupported)]
    [InlineData("1.0", PrivacyRequestedDevice.Unsupported)]
    [InlineData("2147483648", PrivacyRequestedDevice.Unsupported)]
    public void RequestedDeviceUsesBoundedInvariantIntegerIntent(string raw, PrivacyRequestedDevice expected)
    {
        Assert.Equal(expected, CaptureWith(("requested_device", raw)).RequestedDevice);
    }

    [Fact]
    public void RuntimeAndModelIntentRemainConfigurationClaimsOnly()
    {
        var descriptor = ModelCatalog.NemotronEnglish06BQ8Preview;
        var builtin = CaptureWith(
            (RuntimeSetupPolicy.SelectionKey, RuntimeSetupPolicy.BuiltinSelection),
            ("model", @"C:\private\model.gguf"),
            ("hash", descriptor.Sha256.ToUpperInvariant()),
            ("model_bytes", descriptor.ExpectedSize.ToString(CultureInfo.InvariantCulture)));
        var custom = CaptureWith(("runtime", " "), ("model", @"C:\custom\model.gguf"));
        var unsupported = CaptureWith((RuntimeSetupPolicy.SelectionKey, " builtin-speech-cpu-v1 "));

        Assert.Equal(PrivacyRuntimeIntent.BuiltinCpu, builtin.ConfiguredRuntime);
        Assert.Equal(PrivacyModelIntent.PinnedNemotronIntent, builtin.ConfiguredModel);
        Assert.Equal(PrivacyRuntimeIntent.Custom, custom.ConfiguredRuntime);
        Assert.Equal(PrivacyModelIntent.CustomIntent, custom.ConfiguredModel);
        Assert.Equal(PrivacyRuntimeIntent.Unsupported, unsupported.ConfiguredRuntime);
        Assert.Equal(PrivacyRuntimeIntent.Unspecified, CaptureWith().ConfiguredRuntime);
        Assert.Equal(PrivacyModelIntent.Unspecified, CaptureWith(("model", " ")).ConfiguredModel);
    }

    [Fact]
    public void BundleObservationAcceptsOnlyKnownConsistentShapes()
    {
        var supported = Runtime("speech-cpu-v1");
        var unsupported = Runtime("future-profile");

        Assert.Equal(PrivacyBundleObservation.NotInspected, PrivacyStatusPolicy.Capture(null, null, null).LastBundleInspection);
        Assert.Equal(PrivacyBundleObservation.AvailableCpu, Bundle(new(BundledSpeechRuntimeStatus.Available, supported, null)));
        Assert.Equal(PrivacyBundleObservation.Missing, Bundle(new(BundledSpeechRuntimeStatus.Missing, null, null)));
        Assert.Equal(PrivacyBundleObservation.Invalid, Bundle(new(BundledSpeechRuntimeStatus.Invalid, null, "ignored private error")));
        Assert.Equal(PrivacyBundleObservation.Unavailable, Bundle(new(BundledSpeechRuntimeStatus.Available, supported, "conflict")));
        Assert.Equal(PrivacyBundleObservation.Unavailable, Bundle(new(BundledSpeechRuntimeStatus.Available, null, null)));
        Assert.Equal(PrivacyBundleObservation.Unavailable, Bundle(new(BundledSpeechRuntimeStatus.Available, unsupported, null)));
        Assert.Equal(PrivacyBundleObservation.Unavailable, Bundle(new(BundledSpeechRuntimeStatus.Missing, supported, null)));
        Assert.Equal(PrivacyBundleObservation.Unavailable, Bundle(new((BundledSpeechRuntimeStatus)99, null, null)));

        var configured = PrivacyStatusPolicy.Capture(
            new Dictionary<string, string?> { ["provider"] = "WhisperCpp" },
            new(BundledSpeechRuntimeStatus.Missing, null, null), null);
        Assert.Equal(PrivacyProviderIntent.WhisperCpp, configured.ConfiguredProvider);
        Assert.Equal(PrivacyBundleObservation.Missing, configured.LastBundleInspection);
    }

    [Theory]
    [InlineData(SessionState.Idle, PrivacyRecorderLifecycle.Idle, PrivacyRecorderCaptureSignal.Unavailable)]
    [InlineData(SessionState.Starting, PrivacyRecorderLifecycle.Starting, PrivacyRecorderCaptureSignal.Unavailable)]
    [InlineData(SessionState.Recording, PrivacyRecorderLifecycle.Recording, PrivacyRecorderCaptureSignal.CaptureReported)]
    [InlineData(SessionState.Transcribing, PrivacyRecorderLifecycle.Transcribing, PrivacyRecorderCaptureSignal.Unavailable)]
    [InlineData(SessionState.Cancelling, PrivacyRecorderLifecycle.Cancelling, PrivacyRecorderCaptureSignal.Unavailable)]
    [InlineData(SessionState.Completed, PrivacyRecorderLifecycle.Completed, PrivacyRecorderCaptureSignal.Unavailable)]
    [InlineData(SessionState.Error, PrivacyRecorderLifecycle.Error, PrivacyRecorderCaptureSignal.Unavailable)]
    public void RecorderLifecycleNeverManufacturesMicrophoneOff(
        SessionState state, PrivacyRecorderLifecycle lifecycle, PrivacyRecorderCaptureSignal capture)
    {
        var status = PrivacyStatusPolicy.Capture(null, null, new RecorderSnapshot(null, null, state, 1));

        Assert.Equal(lifecycle, status.RecorderLifecycle);
        Assert.Equal(capture, status.RecorderCaptureSignal);
        Assert.DoesNotContain(PrivacyStatusPolicy.Describe(status), row =>
            row.Text.Contains("microphone off", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void RecentUsageUsesLatestSnapshotPrecedenceWithoutInventoryClaims()
    {
        Assert.Equal(PrivacyRecentLocalUsage.Unavailable, Usage(null));
        Assert.Equal(PrivacyRecentLocalUsage.Unavailable, Usage(new RecorderSnapshot(Guid.NewGuid(), null, SessionState.Error, 1, HistorySaved: true, AcceptedSamples: -1)));
        Assert.Equal(PrivacyRecentLocalUsage.HistorySaved, Usage(new RecorderSnapshot(Guid.NewGuid(), null, SessionState.Completed, 1, HistorySaved: true, AcceptedSamples: 10)));
        Assert.Equal(PrivacyRecentLocalUsage.AudioReceived, Usage(new RecorderSnapshot(Guid.NewGuid(), null, SessionState.Recording, 1, AcceptedSamples: 10)));
        Assert.Equal(PrivacyRecentLocalUsage.RecordingObserved, Usage(new RecorderSnapshot(Guid.NewGuid(), null, SessionState.Starting, 1)));
        Assert.Equal(PrivacyRecentLocalUsage.NoRecordingObserved, Usage(new RecorderSnapshot(Guid.Empty, null, SessionState.Idle, 1)));
        Assert.Equal(PrivacyRecentLocalUsage.NoRecordingObserved, Usage(new RecorderSnapshot(null, null, SessionState.Idle, 1)));

        var noActivityText = PrivacyStatusPolicy.Describe(
            PrivacyStatusPolicy.Capture(null, null, new RecorderSnapshot(null, null, SessionState.Idle, 1)))
            .Single(row => row.Field == PrivacyStatusField.RecentLocalUsage).Text;
        Assert.Contains("latest recorder snapshot", noActivityText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("database", noActivityText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("empty", noActivityText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DescribeUsesFixedPlainLanguageForIntentObservationAndPolicy()
    {
        var status = PrivacyStatusPolicy.Capture(
            new Dictionary<string, string?>
            {
                ["provider"] = "NemoNative",
                [RuntimeSetupPolicy.SelectionKey] = RuntimeSetupPolicy.BuiltinSelection,
                ["requested_device"] = "-1",
            },
            new(BundledSpeechRuntimeStatus.Missing, null, null),
            new RecorderSnapshot(Guid.NewGuid(), null, SessionState.Recording, 1, HistorySaved: true));
        var rows = PrivacyStatusPolicy.Describe(status);

        Assert.Equal(Enum.GetValues<PrivacyStatusField>().Length, rows.Count);
        Assert.Equal("Requested processing: CPU. Actual backend: unavailable.", Row(rows, PrivacyStatusField.RequestedDevice));
        Assert.Equal("Recorder reports capture active. Independent microphone observation: unavailable.", Row(rows, PrivacyStatusField.MicrophoneObservation));
        Assert.Equal("Active model: unavailable. A model choice does not prove which model is running.", Row(rows, PrivacyStatusField.ActiveModel));
        Assert.Equal("Recording policy: local processing only. Explicit model downloads contact Hugging Face/CDN. Network activity is not measured.", Row(rows, PrivacyStatusField.NetworkPolicy));
        Assert.Equal("Latest recorder snapshot reports a local history save. This is not a history inventory.", Row(rows, PrivacyStatusField.RecentLocalUsage));
        Assert.Contains("intent", Row(rows, PrivacyStatusField.ConfiguredRuntime), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("last completed", Row(rows, PrivacyStatusField.LastBundleInspection), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Actual backend: unavailable.", Row(rows, PrivacyStatusField.ActualBackend));
        Assert.Throws<NotSupportedException>(() => ((IList<PrivacyStatusRow>)rows)[0] = rows[0]);
    }

    [Fact]
    public void ForbiddenInputSentinelsNeverReachDtoDisplayOrEncodedBytes()
    {
        var sentinels = Enumerable.Range(1, 20).Select(i => $"FORBIDDEN_SENTINEL_{i:00}").ToArray();
        var raw = new Dictionary<string, string?>
        {
            ["provider"] = sentinels[0], ["runtime"] = sentinels[1], ["model"] = sentinels[2],
            ["hash"] = sentinels[3], ["native_host"] = sentinels[4], ["native_runtime"] = sentinels[5],
            ["model_bytes"] = sentinels[6], ["requested_device"] = sentinels[7],
            [RuntimeSetupPolicy.SelectionKey] = sentinels[8], ["microphone"] = sentinels[9],
            [sentinels[10]] = sentinels[11],
        };
        var runtime = Runtime("speech-cpu-v1", sentinels[12], sentinels[13], sentinels[14]);
        var inspection = new BundledSpeechRuntimeInspection(BundledSpeechRuntimeStatus.Invalid, runtime, sentinels[15]);
        var recorder = new RecorderSnapshot(Guid.NewGuid(), Guid.NewGuid(), SessionState.Error, 42,
            Partial: sentinels[16], FinalText: sentinels[17], Message: sentinels[18],
            Capture: null, Amplitude: 123, Elapsed: TimeSpan.FromHours(2), ShutdownPreservation: sentinels[19]);

        var snapshot = PrivacyStatusPolicy.Capture(raw, inspection, recorder);
        var display = string.Join("\n", PrivacyStatusPolicy.Describe(snapshot).Select(row => row.Text));
        var json = Encoding.UTF8.GetString(NativeDiagnosticExport.EncodeForTesting(snapshot));

        Assert.All(sentinels, sentinel => Assert.DoesNotContain(sentinel, display, StringComparison.Ordinal));
        Assert.All(sentinels, sentinel => Assert.DoesNotContain(sentinel, json, StringComparison.Ordinal));
    }

    [Fact]
    public void DiagnosticEncodingHasExactSchemaDeterministicLabelsAndConservativeUnknowns()
    {
        var invalid = new PrivacyStatusSnapshot(
            (PrivacyConfigurationState)99, (PrivacyProviderIntent)99, (PrivacyRuntimeIntent)99,
            (PrivacyModelIntent)99, (PrivacyRequestedDevice)99, (PrivacyBundleObservation)99,
            (PrivacyRecorderLifecycle)99, (PrivacyRecorderCaptureSignal)99, (PrivacyRecentLocalUsage)99);
        const string expected = "{\"schema\":\"whisperdesk-safe-diagnostic\",\"schema_version\":2,\"configuration\":\"unavailable\",\"configured_provider\":\"unavailable\",\"configured_runtime\":\"unavailable\",\"configured_model\":\"unavailable\",\"requested_device\":\"unavailable\",\"last_bundle_inspection\":\"unavailable\",\"recorder_lifecycle\":\"unavailable\",\"recorder_capture_signal\":\"unavailable\",\"microphone_observation\":\"unavailable\",\"active_model\":\"unavailable\",\"actual_backend\":\"unavailable\",\"network_policy\":\"local_recording_explicit_model_downloads\",\"network_activity\":\"not_measured\",\"recent_local_usage_scope\":\"latest_recorder_snapshot\",\"recent_local_usage\":\"unavailable\",\"last_insertion_diagnostic\":null}";

        var first = NativeDiagnosticExport.EncodeForTesting(invalid);
        var second = NativeDiagnosticExport.EncodeForTesting(invalid);

        Assert.Equal(expected, Encoding.UTF8.GetString(first));
        Assert.Equal(first, second);
        Assert.InRange(first.Length, 1, NativeDiagnosticExport.MaximumEncodedBytes);
        Assert.False(first.AsSpan().StartsWith(Encoding.UTF8.Preamble));
        Assert.NotEqual((byte)'\n', first[^1]);
    }

    [Fact]
    public void EveryDeclaredStatusValueAndInvalidHasItsExactWireLabelAndCompleteSchema()
    {
        AssertWireCases(ConfigurationWireCases, "configuration", (snapshot, value) => snapshot with { Configuration = value });
        AssertWireCases(ProviderWireCases, "configured_provider", (snapshot, value) => snapshot with { ConfiguredProvider = value });
        AssertWireCases(RuntimeWireCases, "configured_runtime", (snapshot, value) => snapshot with { ConfiguredRuntime = value });
        AssertWireCases(ModelWireCases, "configured_model", (snapshot, value) => snapshot with { ConfiguredModel = value });
        AssertWireCases(DeviceWireCases, "requested_device", (snapshot, value) => snapshot with { RequestedDevice = value });
        AssertWireCases(BundleWireCases, "last_bundle_inspection", (snapshot, value) => snapshot with { LastBundleInspection = value });
        AssertWireCases(LifecycleWireCases, "recorder_lifecycle", (snapshot, value) => snapshot with { RecorderLifecycle = value });
        AssertWireCases(CaptureWireCases, "recorder_capture_signal", (snapshot, value) => snapshot with { RecorderCaptureSignal = value });
        AssertWireCases(UsageWireCases, "recent_local_usage", (snapshot, value) => snapshot with { RecentLocalUsage = value });
    }

    [Fact]
    public void DescribeMapsInvalidStatusValuesToExactConservativeRows()
    {
        var invalid = new PrivacyStatusSnapshot(
            (PrivacyConfigurationState)99, (PrivacyProviderIntent)99, (PrivacyRuntimeIntent)99,
            (PrivacyModelIntent)99, (PrivacyRequestedDevice)99, (PrivacyBundleObservation)99,
            (PrivacyRecorderLifecycle)99, (PrivacyRecorderCaptureSignal)99, (PrivacyRecentLocalUsage)99);
        var rows = PrivacyStatusPolicy.Describe(invalid);
        var expected = new (PrivacyStatusField Field, string Text)[]
        {
            (PrivacyStatusField.Configuration, "Configuration snapshot: unavailable."),
            (PrivacyStatusField.ConfiguredProvider, "Configured provider intent: unavailable."),
            (PrivacyStatusField.ConfiguredRuntime, "Configured runtime intent: unavailable."),
            (PrivacyStatusField.ConfiguredModel, "Configured model intent: unavailable."),
            (PrivacyStatusField.RequestedDevice, "Requested processing: unavailable. Actual backend: unavailable."),
            (PrivacyStatusField.LastBundleInspection, "Last completed bundle inspection: unavailable."),
            (PrivacyStatusField.RecorderLifecycle, "Latest recorder lifecycle: unavailable."),
            (PrivacyStatusField.RecorderCaptureSignal, "Recorder capture signal: unavailable."),
            (PrivacyStatusField.MicrophoneObservation, "Independent microphone observation: unavailable. Recorder state does not prove the microphone is off."),
            (PrivacyStatusField.ActiveModel, "Active model: unavailable. A model choice does not prove which model is running."),
            (PrivacyStatusField.ActualBackend, "Actual backend: unavailable."),
            (PrivacyStatusField.NetworkPolicy, "Recording policy: local processing only. Explicit model downloads contact Hugging Face/CDN. Network activity is not measured."),
            (PrivacyStatusField.RecentLocalUsage, "Recent local usage from the latest recorder snapshot: unavailable."),
        };

        Assert.Equal(Enum.GetValues<PrivacyStatusField>(), rows.Select(row => row.Field).ToArray());
        Assert.Equal(expected, rows.Select(row => (row.Field, row.Text)).ToArray());
    }

    private static void AssertWireCases<TEnum>(
        IReadOnlyList<WireCase<TEnum>> cases,
        string selectedProperty,
        Func<PrivacyStatusSnapshot, TEnum, PrivacyStatusSnapshot> apply)
        where TEnum : struct, Enum
    {
        var declaredFixtures = cases.Where(item => Enum.IsDefined(item.Value)).Select(item => item.Value).ToArray();
        var invalidFixtures = cases.Where(item => !Enum.IsDefined(item.Value)).ToArray();
        Assert.Equal(Enum.GetValues<TEnum>(), declaredFixtures);
        Assert.Single(invalidFixtures);
        Assert.Equal("unavailable", invalidFixtures[0].ExpectedLabel);

        foreach (var item in cases)
        {
            var bytes = NativeDiagnosticExport.EncodeForTesting(apply(UnavailableSnapshot, item.Value));
            Assert.InRange(bytes.Length, 1, NativeDiagnosticExport.MaximumEncodedBytes);
            Assert.False(bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble));
            Assert.DoesNotContain((byte)'\r', bytes);
            Assert.DoesNotContain((byte)'\n', bytes);
            Assert.DoesNotContain((byte)'\t', bytes);
            Assert.DoesNotContain((byte)' ', bytes);
            Assert.Equal((byte)'}', bytes[^1]);

            using var document = JsonDocument.Parse(bytes);
            var root = document.RootElement;
            Assert.Equal(WirePropertyOrder, root.EnumerateObject().Select(property => property.Name).ToArray());
            Assert.Equal("whisperdesk-safe-diagnostic", root.GetProperty("schema").GetString());
            Assert.Equal(2, root.GetProperty("schema_version").GetInt32());
            Assert.Equal(JsonValueKind.Null, root.GetProperty("last_insertion_diagnostic").ValueKind);
            Assert.Equal(item.ExpectedLabel, root.GetProperty(selectedProperty).GetString());
            Assert.Equal("unavailable", root.GetProperty("microphone_observation").GetString());
            Assert.Equal("unavailable", root.GetProperty("active_model").GetString());
            Assert.Equal("unavailable", root.GetProperty("actual_backend").GetString());
            Assert.Equal("local_recording_explicit_model_downloads", root.GetProperty("network_policy").GetString());
            Assert.Equal("not_measured", root.GetProperty("network_activity").GetString());
            Assert.Equal("latest_recorder_snapshot", root.GetProperty("recent_local_usage_scope").GetString());
        }
    }

    private static readonly PrivacyStatusSnapshot UnavailableSnapshot = new(
        PrivacyConfigurationState.Unavailable,
        PrivacyProviderIntent.Unavailable,
        PrivacyRuntimeIntent.Unavailable,
        PrivacyModelIntent.Unavailable,
        PrivacyRequestedDevice.Unavailable,
        PrivacyBundleObservation.Unavailable,
        PrivacyRecorderLifecycle.Unavailable,
        PrivacyRecorderCaptureSignal.Unavailable,
        PrivacyRecentLocalUsage.Unavailable);

    private static readonly string[] WirePropertyOrder =
    [
        "schema", "schema_version", "configuration", "configured_provider", "configured_runtime",
        "configured_model", "requested_device", "last_bundle_inspection", "recorder_lifecycle",
        "recorder_capture_signal", "microphone_observation", "active_model", "actual_backend",
        "network_policy", "network_activity", "recent_local_usage_scope", "recent_local_usage",
        "last_insertion_diagnostic",
    ];

    private static readonly WireCase<PrivacyConfigurationState>[] ConfigurationWireCases =
    [
        new(PrivacyConfigurationState.Unavailable, "unavailable"),
        new(PrivacyConfigurationState.Unconfigured, "unconfigured"),
        new(PrivacyConfigurationState.Existing, "existing"),
        new((PrivacyConfigurationState)99, "unavailable"),
    ];

    private static readonly WireCase<PrivacyProviderIntent>[] ProviderWireCases =
    [
        new(PrivacyProviderIntent.Unavailable, "unavailable"),
        new(PrivacyProviderIntent.Unspecified, "unspecified"),
        new(PrivacyProviderIntent.NemoNative, "nemo_native"),
        new(PrivacyProviderIntent.NemoCli, "nemo_cli"),
        new(PrivacyProviderIntent.WhisperCpp, "whisper_cpp"),
        new(PrivacyProviderIntent.Unsupported, "unsupported"),
        new((PrivacyProviderIntent)99, "unavailable"),
    ];

    private static readonly WireCase<PrivacyRuntimeIntent>[] RuntimeWireCases =
    [
        new(PrivacyRuntimeIntent.Unavailable, "unavailable"),
        new(PrivacyRuntimeIntent.Unspecified, "unspecified"),
        new(PrivacyRuntimeIntent.Custom, "custom"),
        new(PrivacyRuntimeIntent.BuiltinCpu, "builtin_cpu"),
        new(PrivacyRuntimeIntent.Unsupported, "unsupported"),
        new((PrivacyRuntimeIntent)99, "unavailable"),
    ];

    private static readonly WireCase<PrivacyModelIntent>[] ModelWireCases =
    [
        new(PrivacyModelIntent.Unavailable, "unavailable"),
        new(PrivacyModelIntent.Unspecified, "unspecified"),
        new(PrivacyModelIntent.PinnedNemotronIntent, "pinned_nemotron_intent"),
        new(PrivacyModelIntent.CustomIntent, "custom_intent"),
        new((PrivacyModelIntent)99, "unavailable"),
    ];

    private static readonly WireCase<PrivacyRequestedDevice>[] DeviceWireCases =
    [
        new(PrivacyRequestedDevice.Unavailable, "unavailable"),
        new(PrivacyRequestedDevice.Unspecified, "unspecified"),
        new(PrivacyRequestedDevice.Cpu, "cpu"),
        new(PrivacyRequestedDevice.AcceleratorRequested, "accelerator_requested"),
        new(PrivacyRequestedDevice.Unsupported, "unsupported"),
        new((PrivacyRequestedDevice)99, "unavailable"),
    ];

    private static readonly WireCase<PrivacyBundleObservation>[] BundleWireCases =
    [
        new(PrivacyBundleObservation.Unavailable, "unavailable"),
        new(PrivacyBundleObservation.NotInspected, "not_inspected"),
        new(PrivacyBundleObservation.AvailableCpu, "available_cpu"),
        new(PrivacyBundleObservation.Missing, "missing"),
        new(PrivacyBundleObservation.Invalid, "invalid"),
        new((PrivacyBundleObservation)99, "unavailable"),
    ];

    private static readonly WireCase<PrivacyRecorderLifecycle>[] LifecycleWireCases =
    [
        new(PrivacyRecorderLifecycle.Unavailable, "unavailable"),
        new(PrivacyRecorderLifecycle.Idle, "idle"),
        new(PrivacyRecorderLifecycle.Starting, "starting"),
        new(PrivacyRecorderLifecycle.Recording, "recording"),
        new(PrivacyRecorderLifecycle.Transcribing, "transcribing"),
        new(PrivacyRecorderLifecycle.Cancelling, "cancelling"),
        new(PrivacyRecorderLifecycle.Completed, "completed"),
        new(PrivacyRecorderLifecycle.Error, "error"),
        new((PrivacyRecorderLifecycle)99, "unavailable"),
    ];

    private static readonly WireCase<PrivacyRecorderCaptureSignal>[] CaptureWireCases =
    [
        new(PrivacyRecorderCaptureSignal.Unavailable, "unavailable"),
        new(PrivacyRecorderCaptureSignal.CaptureReported, "capture_reported"),
        new((PrivacyRecorderCaptureSignal)99, "unavailable"),
    ];

    private static readonly WireCase<PrivacyRecentLocalUsage>[] UsageWireCases =
    [
        new(PrivacyRecentLocalUsage.Unavailable, "unavailable"),
        new(PrivacyRecentLocalUsage.NoRecordingObserved, "no_recording_observed"),
        new(PrivacyRecentLocalUsage.RecordingObserved, "recording_observed"),
        new(PrivacyRecentLocalUsage.AudioReceived, "audio_received"),
        new(PrivacyRecentLocalUsage.HistorySaved, "history_saved"),
        new((PrivacyRecentLocalUsage)99, "unavailable"),
    ];

    private sealed record WireCase<TEnum>(TEnum Value, string ExpectedLabel) where TEnum : struct, Enum;

    private static PrivacyStatusSnapshot CaptureWith(params (string Key, string? Value)[] values) =>
        PrivacyStatusPolicy.Capture(values.ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal), null, null);

    private static PrivacyBundleObservation Bundle(BundledSpeechRuntimeInspection inspection) =>
        PrivacyStatusPolicy.Capture(null, inspection, null).LastBundleInspection;

    private static PrivacyRecentLocalUsage Usage(RecorderSnapshot? snapshot) =>
        PrivacyStatusPolicy.Capture(null, null, snapshot).RecentLocalUsage;

    private static string Row(IReadOnlyList<PrivacyStatusRow> rows, PrivacyStatusField field) =>
        rows.Single(row => row.Field == field).Text;

    private static BundledSpeechRuntime Runtime(string profile, string manifest = "manifest", string host = @"C:\host.exe", string directory = @"C:\runtime")
    {
        var constructor = typeof(BundledSpeechRuntime).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic, null,
            [typeof(string), typeof(string), typeof(string), typeof(string)], null)!;
        return (BundledSpeechRuntime)constructor.Invoke([profile, manifest, host, directory]);
    }
}
