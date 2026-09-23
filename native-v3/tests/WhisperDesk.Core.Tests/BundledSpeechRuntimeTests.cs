using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class BundledSpeechRuntimeTests
{
    [Fact]
    public async Task MissingBundleIsDistinctFromInvalidBase()
    {
        using var fixture = new RuntimeFixture(createPackage: false);
        var missing = await BundledSpeechRuntime.InspectAsync(fixture.BaseDirectory);
        var invalid = await BundledSpeechRuntime.InspectAsync(Path.Combine(fixture.BaseDirectory, "absent"));
        Assert.Equal(BundledSpeechRuntimeStatus.Missing, missing.Status);
        Assert.Null(missing.Runtime);
        Assert.Equal(BundledSpeechRuntimeStatus.Invalid, invalid.Status);
        Assert.Null(invalid.Runtime);
        Assert.InRange(invalid.Error!.Length, 1, 240);
        Assert.DoesNotContain(fixture.BaseDirectory, invalid.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(BundledSpeechRuntimeStatus.Invalid, (await BundledSpeechRuntime.InspectAsync(null!)).Status);
        Assert.Equal(BundledSpeechRuntimeStatus.Invalid, (await BundledSpeechRuntime.InspectAsync("relative-base")).Status);
    }

    [Fact]
    public async Task ExistingRuntimeDirectoryWithoutProfileIsMissingButConflictingEntryIsInvalid()
    {
        using var fixture = new RuntimeFixture(createPackage: false);
        Directory.CreateDirectory(Path.Combine(fixture.BaseDirectory, "Runtime"));
        Assert.Equal(BundledSpeechRuntimeStatus.Missing, (await BundledSpeechRuntime.InspectAsync(fixture.BaseDirectory)).Status);
        Directory.Delete(Path.Combine(fixture.BaseDirectory, "Runtime"));
        File.WriteAllText(Path.Combine(fixture.BaseDirectory, "Runtime"), "conflict");
        Assert.Equal(BundledSpeechRuntimeStatus.Invalid, (await BundledSpeechRuntime.InspectAsync(fixture.BaseDirectory)).Status);
    }

    [Fact]
    public async Task ValidSyntheticPackageResolvesOpaqueRuntimeAndStableIdentity()
    {
        using var fixture = new RuntimeFixture();
        var first = await BundledSpeechRuntime.InspectAsync(fixture.BaseDirectory);
        var second = await BundledSpeechRuntime.InspectAsync(fixture.BaseDirectory);
        Assert.Equal(BundledSpeechRuntimeStatus.Available, first.Status);
        Assert.NotNull(first.Runtime);
        Assert.Equal("speech-cpu-v1", first.Runtime.Profile);
        Assert.Equal(Path.Combine(fixture.BaseDirectory, "Runtime", "speech-cpu", "speech-host.exe"), first.Runtime.HostPath);
        Assert.Equal(Path.Combine(fixture.BaseDirectory, "Runtime", "speech-cpu", "runtime"), first.Runtime.RuntimeDirectory);
        Assert.Equal(first.Runtime, second.Runtime);
        Assert.Null(first.Error);
    }

    [Fact]
    public async Task DifferentRootsAndChangedManifestHaveDifferentIdentity()
    {
        using var first = new RuntimeFixture();
        using var second = new RuntimeFixture();
        var one = (await BundledSpeechRuntime.InspectAsync(first.BaseDirectory)).Runtime!;
        var two = (await BundledSpeechRuntime.InspectAsync(second.BaseDirectory)).Runtime!;
        Assert.NotEqual(one, two);
        first.RewriteManifest(root => root["components"]!["speech_host"]!["source_commit"] = new string('b', 40));
        var changed = (await BundledSpeechRuntime.InspectAsync(first.BaseDirectory)).Runtime!;
        Assert.NotEqual(one, changed);
    }

    [Fact]
    public async Task BuiltinActivationAndResolutionUseOnlyInspectedOpaqueRuntime()
    {
        using var fixture = new RuntimeFixture();
        var inspection = await BundledSpeechRuntime.InspectAsync(fixture.BaseDirectory);
        var runtime = inspection.Runtime!;
        var modelPath = Path.Combine(fixture.BaseDirectory, "Models", "verified.gguf");
        var activation = RuntimeSetupPolicy.BuildBuiltinActivationSettings(runtime, modelPath, ModelCatalog.NemotronEnglish06BQ8Preview);
        Assert.Equal(9, activation.Count);
        Assert.Equal(RuntimeSetupPolicy.BuiltinSelection, activation[RuntimeSetupPolicy.SelectionKey]);
        Assert.Equal("NemoNative", activation["provider"]);
        Assert.Equal("-1", activation["requested_device"]);
        Assert.Equal("", activation["runtime"]);
        Assert.DoesNotContain("manifest_sha256", activation);
        Assert.Throws<ArgumentException>(() => RuntimeSetupPolicy.BuildBuiltinActivationSettings(runtime, "relative.gguf", ModelCatalog.NemotronEnglish06BQ8Preview));

        var logical = RecorderConfiguration.FromSettings(activation.ToDictionary(static pair => pair.Key, static pair => (string?)pair.Value));
        var resolution = RuntimeSetupPolicy.ResolveEffective(logical, inspection);
        Assert.Null(resolution.Error);
        Assert.Equal(runtime.HostPath, resolution.Configuration!.HostSettings.ExecutablePath);
        Assert.Equal(runtime.RuntimeDirectory, resolution.Configuration.HostSettings.RuntimeDirectory);
        Assert.Equal("local package metadata matched", resolution.Configuration.HostSettings.RuntimeArchive);
        Assert.Equal("", resolution.Configuration.Settings()["native_host"]);
        Assert.Null(RuntimeSetupPolicy.ResolveEffective(logical, new(BundledSpeechRuntimeStatus.Invalid, null, "invalid")).Configuration);
        Assert.Null(RuntimeSetupPolicy.ResolveEffective(logical with { RuntimeSelection = "future" }, inspection).Configuration);
        Assert.Null(RuntimeSetupPolicy.ResolveEffective(logical with { NativeRuntime = "conflict" }, inspection).Configuration);
        Assert.Null(RuntimeSetupPolicy.ResolveEffective(logical with { Runtime = null! }, inspection).Configuration);
    }

    [Fact]
    public async Task ResolvedBuiltinValidationUsesEffectivePathsWhileLogicalPathsStayEmpty()
    {
        using var fixture = new RuntimeFixture();
        var resolved = await CreateResolvedConfigurationAsync(fixture);

        Assert.Null(resolved.Validate());
        Assert.Equal("", resolved.Runtime);
        Assert.Equal("", resolved.NativeHost);
        Assert.Equal("", resolved.NativeRuntime);
        Assert.Equal("", resolved.Settings()["runtime"]);
        Assert.Equal("", resolved.Settings()["native_host"]);
        Assert.Equal("", resolved.Settings()["native_runtime"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResolvedBuiltinValidationRejectsMissingEffectiveHostOrRuntimeDirectory(bool removeHost)
    {
        using var fixture = new RuntimeFixture();
        var resolved = await CreateResolvedConfigurationAsync(fixture);
        if (removeHost) File.Delete(resolved.HostSettings.ExecutablePath);
        else Directory.Delete(resolved.HostSettings.RuntimeDirectory, recursive: true);

        Assert.Equal("Choose the native host executable and its separate runtime directory.", resolved.Validate());
    }

    [Fact]
    public async Task ChangedInspectedRuntimeIdentityReplacesCachedProvider()
    {
        using var firstFixture = new RuntimeFixture();
        using var secondFixture = new RuntimeFixture();
        var firstRuntime = (await BundledSpeechRuntime.InspectAsync(firstFixture.BaseDirectory)).Runtime!;
        var secondRuntime = (await BundledSpeechRuntime.InspectAsync(secondFixture.BaseDirectory)).Runtime!;
        var logical = new RecorderConfiguration("NemoNative", "", "model", new string('a', 64), "", "", 1, -1,
            RuntimeSetupPolicy.BuiltinSelection);
        var first = RuntimeSetupPolicy.ResolveEffective(logical, new(BundledSpeechRuntimeStatus.Available, firstRuntime, null)).Configuration!;
        var second = RuntimeSetupPolicy.ResolveEffective(logical, new(BundledSpeechRuntimeStatus.Available, secondRuntime, null)).Configuration!;
        var providers = new List<DisposableProvider>();
        await using var cache = new RecorderProviderCache(_ => { var provider = new DisposableProvider(); providers.Add(provider); return provider; });
        await cache.GetAsync(first, true);
        await cache.GetAsync(first, true);
        Assert.Single(providers);
        await cache.GetAsync(second, true);
        Assert.Equal(2, providers.Count);
        Assert.Equal(1, providers[0].Disposals);

        await Assert.ThrowsAsync<InvalidOperationException>(() => cache.GetAsync(logical, true));
        Assert.Equal(1, providers[1].Disposals);
        await cache.GetAsync(second, true);
        Assert.Equal(3, providers.Count);

        var inconsistentCopy = second with { Kind = "Nemo", NativeHost = "custom-host", NativeRuntime = "custom-runtime" };
        Assert.Equal("custom-host", inconsistentCopy.HostSettings.ExecutablePath);
        Assert.Equal("user-configured runtime; provenance unverified", inconsistentCopy.HostSettings.RuntimeArchive);
    }

    public static TheoryData<Action<JsonObject>> InvalidManifestMutations => new()
    {
        root => root["schema_version"] = 2,
        root => root["architecture"] = "arm64",
        root => root["unknown"] = true,
        root => root["files"]!.AsArray()[0]!["role"] = "runtime",
        root => root["files"]!.AsArray()[0]!["destination"] = "Runtime/speech-cpu/Speech-Host.exe",
        root => root["files"]!.AsArray()[0]!["destination"] = "C:/outside/speech-host.exe",
        root => root["files"]!.AsArray()[0]!["destination"] = "Runtime/speech-cpu/../speech-host.exe",
        root => root["files"]!.AsArray()[0]!["bytes"] = -1,
        root => root["files"]!.AsArray()[0]!["bytes"] = 1.5,
        root => root["files"]!.AsArray()[0]!["bytes"] = true,
        root => root["files"]!.AsArray()[0]!["bytes"] = "7",
        root => root["files"]!.AsArray()[0]!["sha256"] = new string('A', 64),
        root => root["files"]!.AsArray()[0]!["source"] = "not-sanitized",
        root => root["files"]!.AsArray().RemoveAt(23),
        root => root["offline_licensing"]!["dependencies"]!.AsArray().RemoveAt(1),
        root => root["components"]!["vendor_runtime"]!["upstream_revision"] = "invented",
        root => root["components"]!["speech_host"]!["headers"]!.AsArray()[0]!["name"] = "other",
        root => root["components"]!["speech_host"]!["headers"]!.AsArray()[0]!["workspace_source"] = "producer-only",
        root => root["components"]!["speech_host"]!["compiler"]!["name"] = new string('x', 1025),
    };

    [Theory]
    [MemberData(nameof(InvalidManifestMutations))]
    public void InvalidManifestShapeOrContractIsRejectedAtAdmissionBoundary(Action<JsonObject> mutate)
    {
        using var fixture = new RuntimeFixture();
        mutate(fixture.Manifest);
        Assert.Throws<InvalidDataException>(() => BundledSpeechRuntime.ValidateManifestAdmission(fixture.ManifestBytes()));
    }

    [Fact]
    public void DuplicateKeysAtNestedDepthMalformedRootAndExcessDepthAreRejectedAtAdmissionBoundary()
    {
        using var fixture = new RuntimeFixture();
        var valid = File.ReadAllText(fixture.ManifestPath);
        foreach (var json in new[]
        {
            valid.Replace("\"name\":\"WhisperDesk speech-host\"", "\"name\":\"WhisperDesk speech-host\",\"name\":\"duplicate\""),
            "null",
            "[]",
            "true",
            "\"text\"",
            "{\"x\":" + new string('[', 17) + "0" + new string(']', 17) + "}",
            valid.Replace("\"schema_version\":1", "\"schema_version\":1e0", StringComparison.Ordinal),
        })
            Assert.Throws<InvalidDataException>(() => BundledSpeechRuntime.ValidateManifestAdmission(System.Text.Encoding.UTF8.GetBytes(json)));
    }

    [Fact]
    public void DeclaredPayloadCapsAndOutOfRangeIntegersAreRejectedAtAdmissionBoundary()
    {
        using var fixture = new RuntimeFixture();
        var original = fixture.Manifest.ToJsonString();

        var perFile = JsonNode.Parse(original)!.AsObject();
        perFile["files"]!.AsArray()[0]!["bytes"] = 67_108_865L;
        Assert.Throws<InvalidDataException>(() => BundledSpeechRuntime.ValidateManifestAdmission(fixture.ManifestBytes(perFile)));

        var aggregate = JsonNode.Parse(original)!.AsObject();
        foreach (var item in aggregate["files"]!.AsArray()) item!["bytes"] = 11_000_000L;
        foreach (var item in aggregate["offline_licensing"]!["dependencies"]!.AsArray()) item!["bytes"] = 11_000_000L;
        Assert.Throws<InvalidDataException>(() => BundledSpeechRuntime.ValidateManifestAdmission(fixture.ManifestBytes(aggregate)));

        var outOfRange = original.Replace("\"bytes\":7", "\"bytes\":9223372036854775808", StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => BundledSpeechRuntime.ValidateManifestAdmission(System.Text.Encoding.UTF8.GetBytes(outOfRange)));
    }

    [Fact]
    public void OtherwiseValidOversizeManifestIsRejectedAtAdmissionBoundary()
    {
        using var fixture = new RuntimeFixture();
        var valid = fixture.ManifestBytes();
        BundledSpeechRuntime.ValidateManifestAdmission(valid);
        var oversized = new byte[131_073];
        valid.CopyTo(oversized, 0);
        Array.Fill(oversized, (byte)' ', valid.Length, oversized.Length - valid.Length);
        Assert.Throws<InvalidDataException>(() => BundledSpeechRuntime.ValidateManifestAdmission(oversized));
    }

    [Fact]
    public async Task UnexpectedMemberAndMissingOrChangedMembersAreRejectedByInspection()
    {
        using var fixture = new RuntimeFixture();
        File.WriteAllText(Path.Combine(fixture.BaseDirectory, "Runtime", "speech-cpu", "unexpected.txt"), "no");
        Assert.Equal(BundledSpeechRuntimeStatus.Invalid, (await BundledSpeechRuntime.InspectAsync(fixture.BaseDirectory)).Status);
        File.Delete(Path.Combine(fixture.BaseDirectory, "Runtime", "speech-cpu", "unexpected.txt"));

        File.Delete(fixture.HostPath);
        Assert.Equal(BundledSpeechRuntimeStatus.Invalid, (await BundledSpeechRuntime.InspectAsync(fixture.BaseDirectory)).Status);
        File.WriteAllText(fixture.HostPath, "changed");
        Assert.Equal(BundledSpeechRuntimeStatus.Invalid, (await BundledSpeechRuntime.InspectAsync(fixture.BaseDirectory)).Status);
    }

    [Theory]
    [InlineData("Runtime/speech-cpu/runtime/ggml.dll")]
    [InlineData("Runtime/speech-cpu/notices/nemo-speech/NOTICE")]
    [InlineData("Notices/THIRD_PARTY_NOTICES_OFFLINE_LICENSING.md")]
    [InlineData("NSec.Cryptography.dll")]
    [InlineData("libsodium.dll")]
    public async Task MissingRuntimeNoticeOrCryptoPayloadIsInvalid(string destination)
    {
        using var fixture = new RuntimeFixture();
        File.Delete(Path.Combine(fixture.BaseDirectory, destination.Replace('/', Path.DirectorySeparatorChar)));
        Assert.Equal(BundledSpeechRuntimeStatus.Invalid, (await BundledSpeechRuntime.InspectAsync(fixture.BaseDirectory)).Status);
    }

    [Fact]
    public async Task UnexpectedNestedRuntimeMemberIsRejected()
    {
        using var fixture = new RuntimeFixture();
        File.WriteAllText(Path.Combine(fixture.BaseDirectory, "Runtime", "speech-cpu", "runtime", "extra.dll"), "inert");
        Assert.Equal(BundledSpeechRuntimeStatus.Invalid, (await BundledSpeechRuntime.InspectAsync(fixture.BaseDirectory)).Status);
    }

    [Fact]
    public async Task CancellationBeforeInspectionThrows()
    {
        using var fixture = new RuntimeFixture();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => BundledSpeechRuntime.InspectAsync(fixture.BaseDirectory, cts.Token));
    }

    [Fact]
    public async Task ScheduledCancellationOfOwnedLargeInspectionThrows()
    {
        using var fixture = new RuntimeFixture(hostBytes: new byte[64 * 1024 * 1024]);
        using var cts = new CancellationTokenSource();
        var inspection = BundledSpeechRuntime.InspectAsync(fixture.BaseDirectory, cts.Token);
        cts.CancelAfter(TimeSpan.FromMilliseconds(2));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => inspection);
    }

    [Fact]
    public async Task LinkedBaseOrDirectedParentIsRejectedWithoutFollowingIt()
    {
        using var fixture = new RuntimeFixture();
        var link = fixture.BaseDirectory + "-link";
        try
        {
            Directory.CreateSymbolicLink(link, fixture.BaseDirectory);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            throw Xunit.Sdk.SkipException.ForSkip($"Symbolic links unavailable: {error.GetType().Name}");
        }
        try
        {
            var result = await BundledSpeechRuntime.InspectAsync(link);
            Assert.Equal(BundledSpeechRuntimeStatus.Invalid, result.Status);
        }
        finally
        {
            if (Directory.Exists(link)) Directory.Delete(link);
        }
    }

    [Fact]
    public async Task LinkedDirectedRuntimeDirectoryIsRejectedBeforeDescent()
    {
        using var fixture = new RuntimeFixture();
        var runtime = Path.Combine(fixture.BaseDirectory, "Runtime");
        var external = Path.Combine(Path.GetTempPath(), "whisperdesk-runtime-external-" + Guid.NewGuid().ToString("N"));
        Directory.Move(runtime, external);
        try
        {
            try { Directory.CreateSymbolicLink(runtime, external); }
            catch (Exception error) when (error is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
            {
                Directory.Move(external, runtime);
                throw Xunit.Sdk.SkipException.ForSkip($"Symbolic links unavailable: {error.GetType().Name}");
            }
            Assert.Equal(BundledSpeechRuntimeStatus.Invalid, (await BundledSpeechRuntime.InspectAsync(fixture.BaseDirectory)).Status);
        }
        finally
        {
            if (Directory.Exists(runtime) && (File.GetAttributes(runtime) & FileAttributes.ReparsePoint) != 0) Directory.Delete(runtime);
            if (Directory.Exists(external)) Directory.Delete(external, true);
        }
    }

    private sealed class RuntimeFixture : IDisposable
    {
        internal static readonly string[] Destinations =
        [
            "Runtime/speech-cpu/speech-host.exe",
            "Runtime/speech-cpu/runtime/nemo_speech_asr_c.dll", "Runtime/speech-cpu/runtime/nemo_speech_asr.dll",
            "Runtime/speech-cpu/runtime/ggml.dll", "Runtime/speech-cpu/runtime/ggml-base.dll",
            "Runtime/speech-cpu/runtime/ggml-cpu.dll", "Runtime/speech-cpu/runtime/msvcp140.dll",
            "Runtime/speech-cpu/runtime/vcruntime140.dll", "Runtime/speech-cpu/runtime/vcruntime140_1.dll",
            "Runtime/speech-cpu/runtime/vcomp140.dll",
            "Runtime/speech-cpu/notices/nlohmann-json-LICENSE.MIT", "Runtime/speech-cpu/notices/nlohmann-json.md",
            "Runtime/speech-cpu/notices/nemo-speech/LICENSE", "Runtime/speech-cpu/notices/nemo-speech/NOTICE",
            "Runtime/speech-cpu/notices/nemo-speech/THIRD_PARTY_NOTICES.md",
            "Runtime/speech-cpu/notices/nemo-speech/third_party/cpp-httplib/LICENSE",
            "Runtime/speech-cpu/notices/nemo-speech/third_party/ggml/LICENSE",
            "Runtime/speech-cpu/notices/nemo-speech/third_party/llama.cpp/LICENSE",
            "Runtime/speech-cpu/notices/nemo-speech/third_party/miniaudio/LICENSE",
            "Runtime/speech-cpu/notices/nemo-speech/third_party/vcpkg/abseil/LICENSE",
            "Runtime/speech-cpu/notices/nemo-speech/third_party/vcpkg/protobuf/LICENSE",
            "Runtime/speech-cpu/notices/nemo-speech/third_party/vcpkg/sentencepiece/LICENSE",
            "Runtime/speech-cpu/notices/nemo-speech/third_party/vcpkg/utf8-range/LICENSE",
            "Notices/THIRD_PARTY_NOTICES_OFFLINE_LICENSING.md",
        ];
        private static readonly string[] NoticeDestinations = Destinations[10..];
        internal string BaseDirectory { get; } = Path.Combine(Path.GetTempPath(), "whisperdesk-runtime-" + Guid.NewGuid().ToString("N"));
        internal string ManifestPath => Path.Combine(BaseDirectory, "Runtime", "speech-cpu", "runtime-package.json");
        internal string HostPath => Path.Combine(BaseDirectory, "Runtime", "speech-cpu", "speech-host.exe");
        internal JsonObject Manifest { get; }

        internal RuntimeFixture(bool createPackage = true, byte[]? hostBytes = null)
        {
            Directory.CreateDirectory(BaseDirectory);
            if (createPackage)
            {
                Manifest = BuildManifest(hostBytes);
                WriteManifest();
            }
            else Manifest = new JsonObject();
        }

        private JsonObject BuildManifest(byte[]? hostBytes)
        {
            var files = new JsonArray();
            for (var index = 0; index < Destinations.Length; index++)
            {
                var bytes = index == 0 && hostBytes is not null ? hostBytes : System.Text.Encoding.UTF8.GetBytes($"inert-{index}");
                var path = Path.Combine(BaseDirectory, Destinations[index].Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path, bytes);
                files.Add(new JsonObject
                {
                    ["role"] = index == 0 ? "host" : index < 10 ? "runtime" : "notice",
                    ["destination"] = Destinations[index], ["bytes"] = bytes.LongLength, ["sha256"] = Sha(bytes),
                });
            }
            var dependencies = new JsonArray();
            foreach (var item in new[] { ("NSec.Cryptography", "26.4.0", "NSec.Cryptography.dll"), ("libsodium", "1.0.22", "libsodium.dll") })
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes("inert-" + item.Item1);
                File.WriteAllBytes(Path.Combine(BaseDirectory, item.Item3), bytes);
                dependencies.Add(new JsonObject { ["name"] = item.Item1, ["version"] = item.Item2, ["package_path"] = item.Item3,
                    ["bytes"] = bytes.LongLength, ["sha256"] = Sha(bytes) });
            }
            return new JsonObject
            {
                ["schema_version"] = 1, ["profile"] = "speech-cpu-v1", ["architecture"] = "x64",
                ["components"] = new JsonObject
                {
                    ["speech_host"] = new JsonObject
                    {
                        ["name"] = "WhisperDesk speech-host", ["source_commit"] = new string('a', 40), ["source_tree_sha256"] = new string('b', 64),
                        ["compiler"] = new JsonObject { ["name"] = "Synthetic compiler", ["version"] = "1", ["target_architecture"] = "x64" },
                        ["build_flags"] = new JsonArray("/nologo", "/std:c++20", "/EHsc", "/utf-8", "/W4", "/WX", "/O2", "/MT"),
                        ["headers"] = new JsonArray(
                            new JsonObject { ["name"] = "nlohmann-json", ["version"] = "3.12.0", ["bytes"] = 1, ["sha256"] = new string('c', 64) },
                            new JsonObject { ["name"] = "nemo-speech-asr", ["version"] = "v0.1.0", ["bytes"] = 2, ["sha256"] = new string('d', 64) }),
                        ["notice_destinations"] = new JsonArray(NoticeDestinations[0], NoticeDestinations[1]),
                    },
                    ["vendor_runtime"] = new JsonObject
                    {
                        ["name"] = "NVIDIA NeMo-Speech.cpp", ["version"] = "v0.1.0",
                        ["release_asset"] = "nemo-speech-0.1.0-windows-x86_64-cpu.zip", ["release_asset_bytes"] = 4730421,
                        ["release_asset_sha256"] = "5e4ea81046012edcd77fd8848de8eefb5a4ba38cc26f52eb544ab184695a75d6",
                        ["release_url"] = "https://github.com/NVIDIA/NeMo-Speech.cpp/releases/download/v0.1.0/nemo-speech-0.1.0-windows-x86_64-cpu.zip",
                        ["upstream_revision"] = null, ["compiler"] = null,
                        ["notice_destinations"] = new JsonArray(NoticeDestinations.Skip(2).Take(11).Select(static x => (JsonNode?)x).ToArray()),
                    },
                },
                ["files"] = files,
                ["offline_licensing"] = new JsonObject { ["notice_destination"] = NoticeDestinations[^1], ["dependencies"] = dependencies },
            };
        }

        internal void RewriteManifest(Action<JsonObject> mutate) { mutate(Manifest); WriteManifest(); }
        internal byte[] ManifestBytes(JsonObject? manifest = null) =>
            System.Text.Encoding.UTF8.GetBytes((manifest ?? Manifest).ToJsonString(new JsonSerializerOptions { WriteIndented = false }));
        internal void WriteManifest()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ManifestPath)!);
            File.WriteAllText(ManifestPath, Manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = false }));
        }
        private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        public void Dispose() { if (Directory.Exists(BaseDirectory)) Directory.Delete(BaseDirectory, true); }
    }

    private static async Task<RecorderConfiguration> CreateResolvedConfigurationAsync(RuntimeFixture fixture)
    {
        var inspection = await BundledSpeechRuntime.InspectAsync(fixture.BaseDirectory);
        var modelPath = Path.Combine(fixture.BaseDirectory, "Models", "verified.gguf");
        Directory.CreateDirectory(Path.GetDirectoryName(modelPath)!);
        await File.WriteAllBytesAsync(modelPath, "inert model"u8.ToArray());
        var activation = RuntimeSetupPolicy.BuildBuiltinActivationSettings(
            inspection.Runtime!, modelPath, ModelCatalog.NemotronEnglish06BQ8Preview);
        var logical = RecorderConfiguration.FromSettings(
            activation.ToDictionary(static pair => pair.Key, static pair => (string?)pair.Value));
        return RuntimeSetupPolicy.ResolveEffective(logical, inspection).Configuration!;
    }

    private sealed class DisposableProvider : ITranscriptionProvider, IAsyncDisposable
    {
        internal int Disposals { get; private set; }
        public ProviderCapabilities Capabilities => new("synthetic", "synthetic", ProviderDestination.Local, true, false, new HashSet<string> { "en" });
        public Task<TranscriptionResult> TranscribeAsync(TranscriptionRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask DisposeAsync() { Disposals++; return ValueTask.CompletedTask; }
    }
}
