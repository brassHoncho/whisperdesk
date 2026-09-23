using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using WhisperDesk.Core;
using Xunit.Abstractions;

namespace WhisperDesk.VadHost.Tests;

public sealed class HostInitializationDiagnosticTests(ITestOutputHelper output)
{
    private const string Repo = "C:/tools/whisper_dictation/text_to_voice_v4/.claude/worktrees/native-overhaul";
    private const string Scratch = Repo + "/.tools/e3p2-ilof-diagnostic/native-v3";
    private const string LoaderScratch = Repo + "/.tools/e3p2-load-diagnostic/native-v3";
    private const string Historical = Repo + "/.tools/task-16c-stage-final/accepted";
    private const string Approval = Repo + "/native-v3/tests/WhisperDesk.VadHost.Tests/fixtures/vad-historical-8580c72d.approval.json";
    private const string HelperPublish = Scratch + "/helper-publish";
    private const string GeometryComponent = "historical-vad-initialization-diagnostic-000000000000000000000000000000000000000000";
    private const string StageRoot = Scratch + "/stage/" + GeometryComponent;
    private const string VadRoot = StageRoot + "/Runtime/Vad";
    private const string HostDirectory = VadRoot + "/host";
    private const string ManifestHash = "6656067BA392E8804B2C544D6884D665170F6571F915B90B9D47A6E39AB4A8ED";
    private const string ApprovalHash = "8580C72DFDEFB98B8E1E25CA2BA9DA5521B3982DFC406E0EF9421D2DF0D56F46";
    private const int MaximumFrameBytes = 4096;
    private static readonly string[] HelperNames =
    [
        "WhisperDesk.VadHost.TestHelper.exe",
        "WhisperDesk.VadHost.TestHelper.dll",
        "WhisperDesk.VadHost.TestHelper.deps.json",
        "WhisperDesk.VadHost.TestHelper.runtimeconfig.json"
    ];
    private static readonly string[] NativeNames =
    [
        "vcruntime140.dll",
        "vcruntime140_1.dll",
        "msvcp140.dll",
        "msvcp140_1.dll",
        "onnxruntime_providers_shared.dll",
        "onnxruntime.dll"
    ];

    [Fact]
    public void HistoricalApprovalRemainsPinnedWithoutHostLaunch()
    {
        AssertHistoricalApproval();
    }

    [Fact]
    public async Task HistoricalHostOpenSessionReportsBoundedInitializationResultAndRetires()
    {
        var manifest = PreflightAndStage();
        output.WriteLine($"FIXTURE manifest={ManifestHash} approval={ApprovalHash} entries={manifest.Files.Length} payloadBytes={manifest.Files.Sum(file => file.Bytes)} mixedDiagnosticFixture=true approvedPublicRuntime=false");
        output.WriteLine($"GEOMETRY stageRoot={Path.GetFullPath(StageRoot).Length} helperExecutable={Path.GetFullPath(HostDirectory + "/" + HelperNames[0]).Length} helperRuntimeconfig={Path.GetFullPath(HostDirectory + "/" + HelperNames[3]).Length} helperDeps={Path.GetFullPath(HostDirectory + "/" + HelperNames[2]).Length}");
        output.WriteLine($"GEOMETRY hostExecutable={Path.GetFullPath(HostDirectory + "/WhisperDesk.VadHost.exe").Length} workingDirectory={Path.GetFullPath(HostDirectory).Length} nativeProvider={Path.GetFullPath(VadRoot + "/native/onnxruntime_providers_shared.dll").Length} model={Path.GetFullPath(VadRoot + "/model/silero-v6.2.1.onnx").Length} maximumOriginalTarget={manifest.Files.Max(file => Path.GetFullPath(StageRoot + "/" + file.Path).Length)}");

        using var pipe = OwnedChildPrivatePipe.Create("whisperdesk-vad-");
        await using var owner = WindowsOwnedProcess.Create(new ProcessRequest(
            HostDirectory + "/WhisperDesk.VadHost.TestHelper.exe",
            ["diagnose-init", "--pipe", pipe.Name, "--parent-pid", Environment.ProcessId.ToString()]),
            HostDirectory, OwnedProcessOutputMode.DiscardBytes);
        OwnedProcessStartResult? started = null;
        DiagnosticResult? result = null;
        try
        {
            started = await StartAndAuthenticateAsync(pipe, owner);

            result = await ReadAndValidateResult(pipe.Stream);
            output.WriteLine("DIAGNOSTIC " + result.Serialized);
            var exit = await owner.ParentExit.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(result.Status == "ready" ? 0 : 2, exit.ExitCode);
            output.WriteLine($"CHILD pid={started.ProcessId} status={result.Status} exit={exit.ExitCode}");
        }
        finally
        {
            await ConfirmRetirementAsync(owner, null);
        }

        Assert.NotNull(started);
        Assert.NotNull(result);
    }

    [Fact]
    public async Task PinnedNativeLoaderReportsCanonicalAndExtendedResultsAndRetiresEachChild()
    {
        var layout = new DiagnosticLayout(LoaderScratch, GeometryComponent);
        var manifest = PreflightAndStage(layout);
        output.WriteLine($"FIXTURE manifest={ManifestHash} approval={ApprovalHash} entries={manifest.Files.Length} payloadBytes={manifest.Files.Sum(file => file.Bytes)} mixedDiagnosticFixture=true approvedPublicRuntime=false");
        WriteGeometry(layout, manifest);

        var canonical = await RunLoaderChild(layout, "canonical");
        var extended = await RunLoaderChild(layout, "extended");

        Assert.Equal("canonical", canonical.Mode);
        Assert.Equal("extended", extended.Mode);
        output.WriteLine("LOADER canonical=" + canonical.Serialized);
        output.WriteLine("LOADER extended=" + extended.Serialized);
    }

    [Theory]
    [InlineData("vcruntime140.dll")]
    [InlineData("vcruntime140_1.dll")]
    [InlineData("msvcp140.dll")]
    [InlineData("msvcp140_1.dll")]
    [InlineData("onnxruntime_providers_shared.dll")]
    [InlineData("onnxruntime.dll")]
    public async Task LoaderResultParserAcceptsAnyKnownPreLoadIdentityFailure(string library)
    {
        var json = $"{{\"Schema\":1,\"Mode\":\"canonical\",\"Phase\":\"identity-failed\",\"Library\":\"{library}\",\"Win32Error\":null,\"LoadedCount\":0}}";
        using var frame = LoaderFrame(json);

        var result = await ReadAndValidateLoaderResult(frame, "canonical");

        Assert.Equal("identity-failed", result.Phase);
        Assert.Equal(json, result.Serialized);
    }

    [Theory]
    [InlineData("{\"Schema\":1,\"Mode\":\"canonical\",\"Phase\":\"identity-failed\",\"Library\":null,\"Win32Error\":null,\"LoadedCount\":0}")]
    [InlineData("{\"Schema\":1,\"Mode\":\"canonical\",\"Phase\":\"identity-failed\",\"Library\":\"unknown.dll\",\"Win32Error\":null,\"LoadedCount\":0}")]
    [InlineData("{\"Schema\":1,\"Mode\":\"canonical\",\"Phase\":\"identity-failed\",\"Library\":\"vcruntime140.dll\",\"Win32Error\":5,\"LoadedCount\":0}")]
    [InlineData("{\"Schema\":1,\"Mode\":\"canonical\",\"Phase\":\"identity-failed\",\"Library\":\"vcruntime140.dll\",\"Win32Error\":null,\"LoadedCount\":-1}")]
    [InlineData("{\"Schema\":1,\"Mode\":\"canonical\",\"Phase\":\"identity-failed\",\"Library\":\"onnxruntime.dll\",\"Win32Error\":null,\"LoadedCount\":6}")]
    [InlineData("{\"Schema\":1,\"Mode\":\"canonical\",\"Phase\":\"identity-failed\",\"Library\":\"onnxruntime.dll\",\"Win32Error\":null,\"LoadedCount\":4}")]
    public async Task LoaderResultParserRejectsMalformedIdentityFailureCorrelations(string json)
    {
        using var frame = LoaderFrame(json);
        await Assert.ThrowsAnyAsync<Exception>(() => ReadAndValidateLoaderResult(frame, "canonical"));
    }

    [Fact]
    public async Task LoaderResultParserAcceptsExactMaximalEnvelope()
    {
        const string json = "{\"Schema\":1,\"Mode\":\"canonical\",\"Phase\":\"load-failed\",\"Library\":\"onnxruntime_providers_shared.dll\",\"Win32Error\":-2147483648,\"LoadedCount\":4}";
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(json), 1, MaximumFrameBytes);
        using var frame = LoaderFrame(json);

        var result = await ReadAndValidateLoaderResult(frame, "canonical");

        Assert.Equal("load-failed", result.Phase);
        Assert.Equal(json, result.Serialized);
    }

    private static MemoryStream LoaderFrame(string json)
    {
        var body = System.Text.Encoding.UTF8.GetBytes(json);
        var frame = new byte[sizeof(int) + body.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, body.Length);
        body.CopyTo(frame.AsSpan(sizeof(int)));
        return new MemoryStream(frame, writable: false);
    }

    private async Task<LoaderResult> RunLoaderChild(DiagnosticLayout layout, string mode)
    {
        using var pipe = OwnedChildPrivatePipe.Create("whisperdesk-vad-");
        await using var owner = WindowsOwnedProcess.Create(new ProcessRequest(
            layout.HostDirectory + "/WhisperDesk.VadHost.TestHelper.exe",
            ["diagnose-loader-" + mode, "--pipe", pipe.Name, "--parent-pid", Environment.ProcessId.ToString()]),
            layout.HostDirectory, OwnedProcessOutputMode.DiscardBytes);
        OwnedProcessStartResult? started = null;
        LoaderResult? result = null;
        try
        {
            started = await StartAndAuthenticateAsync(pipe, owner);

            result = await ReadAndValidateLoaderResult(pipe.Stream, mode);
            var exit = await owner.ParentExit.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(result.Phase == "loaded" ? 0 : 2, exit.ExitCode);
            output.WriteLine($"CHILD mode={mode} pid={started.ProcessId} phase={result.Phase} exit={exit.ExitCode}");
        }
        finally
        {
            await ConfirmRetirementAsync(owner, mode);
        }

        Assert.NotNull(started);
        return Assert.IsType<LoaderResult>(result);
    }

    private static async Task<OwnedProcessStartResult> StartAndAuthenticateAsync(
        OwnedChildPrivatePipe pipe, WindowsOwnedProcess owner)
    {
        var connection = pipe.Stream.WaitForConnectionAsync();
        var started = await owner.StartAsync();
        Assert.Equal(OwnedProcessStartStatus.Started, started.Status);
        await connection.WaitAsync(TimeSpan.FromSeconds(8));
        pipe.Authenticate(started.ProcessId);
        var marker = new byte[1];
        await pipe.Stream.ReadExactlyAsync(marker).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0xd1, marker[0]);
        await pipe.Stream.WriteAsync(new byte[] { 0xa1 });
        await pipe.Stream.FlushAsync();
        return started;
    }

    private async Task ConfirmRetirementAsync(WindowsOwnedProcess owner, string? mode)
    {
        owner.RequestStop();
        var observation = await owner.ObserveRetirementAsync(TimeSpan.FromSeconds(30));
        var modeField = mode is null ? string.Empty : $" mode={mode}";
        output.WriteLine($"RETIREMENT{modeField} observation={observation.Kind} retirement={observation.Retirement?.Kind} fault={observation.Fault}");
        Assert.Equal(OwnedRetirementObservationKind.Confirmed, observation.Kind);
        Assert.Equal(OwnedRetirementKind.CreatedChildTreeExited, (await owner.RetirementConfirmed).Kind);
    }

    private Manifest PreflightAndStage(DiagnosticLayout? requestedLayout = null)
    {
        var layout = requestedLayout ?? new DiagnosticLayout(Scratch, GeometryComponent);
        Assert.False(Directory.Exists(layout.StageRoot), "The exclusively owned diagnostic fixture already exists.");
        var manifestPath = Historical + "/manifest.json";
        Assert.Equal(ManifestHash, Hash(manifestPath));
        AssertHistoricalApproval();
        var manifest = JsonSerializer.Deserialize<Manifest>(File.ReadAllBytes(manifestPath)) ?? throw new InvalidDataException();
        Assert.Equal(1, manifest.SchemaVersion);
        Assert.Equal(207, manifest.Files.Length);
        Assert.Equal(101242904L, manifest.Files.Sum(file => file.Bytes));
        Assert.Equal(207, manifest.Files.Select(file => file.Path).Distinct(StringComparer.Ordinal).Count());

        var expectedSource = manifest.Files.Select(file => file.Path).Append("manifest.json").Order().ToArray();
        var actualSource = Directory.GetFiles(Historical, "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(Historical, file).Replace('\\', '/')).Order().ToArray();
        Assert.Equal(expectedSource, actualSource);

        Assert.Equal(205, Path.GetFullPath(layout.StageRoot).Length);
        Assert.Equal(257, Path.GetFullPath(layout.HostDirectory + "/WhisperDesk.VadHost.TestHelper.exe").Length);
        Assert.Equal(272, Path.GetFullPath(layout.HostDirectory + "/WhisperDesk.VadHost.TestHelper.runtimeconfig.json").Length);
        Assert.Equal(263, Path.GetFullPath(layout.HostDirectory + "/WhisperDesk.VadHost.TestHelper.deps.json").Length);
        Assert.Equal(246, Path.GetFullPath(layout.HostDirectory + "/WhisperDesk.VadHost.exe").Length);
        Assert.Equal(222, Path.GetFullPath(layout.HostDirectory).Length);
        Assert.Equal(257, Path.GetFullPath(layout.VadRoot + "/native/onnxruntime_providers_shared.dll").Length);
        Assert.Equal(242, Path.GetFullPath(layout.VadRoot + "/model/silero-v6.2.1.onnx").Length);
        Assert.Equal(276, manifest.Files.Max(file => Path.GetFullPath(layout.StageRoot + "/" + file.Path).Length));

        foreach (var entry in manifest.Files)
        {
            Assert.StartsWith("Runtime/Vad/", entry.Path, StringComparison.Ordinal);
            Assert.DoesNotContain("..", entry.Path, StringComparison.Ordinal);
            var source = Path.GetFullPath(Historical + "/" + entry.Path);
            var target = Path.GetFullPath(layout.StageRoot + "/" + entry.Path);
            Assert.StartsWith(Path.GetFullPath(Historical) + Path.DirectorySeparatorChar, source, StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith(Path.GetFullPath(layout.StageRoot) + Path.DirectorySeparatorChar, target, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(entry.Bytes, new FileInfo(source).Length);
            Assert.Equal(entry.Sha256, Hash(source), ignoreCase: true);
        }

        Directory.CreateDirectory(layout.StageRoot);
        foreach (var entry in manifest.Files)
        {
            var source = Historical + "/" + entry.Path;
            var target = layout.StageRoot + "/" + entry.Path;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(source, target);
            Assert.Equal(entry.Bytes, new FileInfo(target).Length);
            Assert.Equal(entry.Sha256, Hash(target), ignoreCase: true);
        }

        var manifestPaths = manifest.Files.Select(file => file.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var helperName in HelperNames)
        {
            var relative = "Runtime/Vad/host/" + helperName;
            Assert.DoesNotContain(relative, manifestPaths);
            var source = layout.HelperPublish + "/" + helperName;
            var target = layout.HostDirectory + "/" + helperName;
            Assert.True(File.Exists(source), "The focused helper publish output is required.");
            var sourceHash = Hash(source);
            File.Copy(source, target);
            Assert.Equal(new FileInfo(source).Length, new FileInfo(target).Length);
            Assert.Equal(sourceHash, Hash(target));
            output.WriteLine($"HELPER name={helperName} bytes={new FileInfo(source).Length} sourceSha256={sourceHash} copiedSha256={Hash(target)}");
        }

        var expectedTarget = manifest.Files.Select(file => file.Path)
            .Concat(HelperNames.Select(name => "Runtime/Vad/host/" + name)).Order().ToArray();
        var actualTarget = Directory.GetFiles(layout.StageRoot, "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(layout.StageRoot, file).Replace('\\', '/')).Order().ToArray();
        Assert.Equal(expectedTarget, actualTarget);
        return manifest;
    }

    private static void AssertHistoricalApproval()
    {
        Assert.Equal(ApprovalHash, Hash(Approval));
        using var approval = JsonDocument.Parse(File.ReadAllBytes(Approval));
        var approvedManifest = approval.RootElement.GetProperty("manifest");
        Assert.Equal(ManifestHash, approvedManifest.GetProperty("sha256").GetString(), ignoreCase: true);
        Assert.Equal(207, approvedManifest.GetProperty("entryCount").GetInt32());
        Assert.Equal(101242904L, approvedManifest.GetProperty("payloadBytes").GetInt64());
    }

    private void WriteGeometry(DiagnosticLayout layout, Manifest manifest)
    {
        output.WriteLine($"GEOMETRY stageRoot={Path.GetFullPath(layout.StageRoot).Length} helperExecutable={Path.GetFullPath(layout.HostDirectory + "/" + HelperNames[0]).Length} helperRuntimeconfig={Path.GetFullPath(layout.HostDirectory + "/" + HelperNames[3]).Length} helperDeps={Path.GetFullPath(layout.HostDirectory + "/" + HelperNames[2]).Length}");
        output.WriteLine($"GEOMETRY hostExecutable={Path.GetFullPath(layout.HostDirectory + "/WhisperDesk.VadHost.exe").Length} workingDirectory={Path.GetFullPath(layout.HostDirectory).Length} nativeProvider={Path.GetFullPath(layout.VadRoot + "/native/onnxruntime_providers_shared.dll").Length} model={Path.GetFullPath(layout.VadRoot + "/model/silero-v6.2.1.onnx").Length} maximumOriginalTarget={manifest.Files.Max(file => Path.GetFullPath(layout.StageRoot + "/" + file.Path).Length)}");
    }

    private static async Task<LoaderResult> ReadAndValidateLoaderResult(Stream stream, string expectedMode)
    {
        var prefix = new byte[sizeof(int)];
        await stream.ReadExactlyAsync(prefix).AsTask().WaitAsync(TimeSpan.FromSeconds(20));
        var size = BinaryPrimitives.ReadInt32LittleEndian(prefix);
        Assert.InRange(size, 1, MaximumFrameBytes);
        var body = new byte[size];
        await stream.ReadExactlyAsync(body).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        Assert.Equal(new[] { "Library", "LoadedCount", "Mode", "Phase", "Schema", "Win32Error" },
            root.EnumerateObject().Select(property => property.Name).Order().ToArray());
        Assert.Equal(JsonValueKind.Number, root.GetProperty("Schema").ValueKind);
        Assert.True(root.GetProperty("Schema").TryGetInt32(out var schema));
        Assert.Equal(1, schema);
        Assert.Equal(JsonValueKind.String, root.GetProperty("Mode").ValueKind);
        var mode = root.GetProperty("Mode").GetString();
        Assert.Equal(expectedMode, mode);
        Assert.Contains(mode, new[] { "canonical", "extended" });
        Assert.Equal(JsonValueKind.String, root.GetProperty("Phase").ValueKind);
        var phase = root.GetProperty("Phase").GetString();
        Assert.Contains(phase, new[] { "loaded", "load-failed", "setup-failed", "preloaded", "identity-failed" });

        var libraryElement = root.GetProperty("Library");
        Assert.Contains(libraryElement.ValueKind, new[] { JsonValueKind.Null, JsonValueKind.String });
        var library = libraryElement.ValueKind == JsonValueKind.Null ? null : libraryElement.GetString();
        var libraryIndex = Array.FindIndex(NativeNames, name => name == library);
        if (library is not null) Assert.InRange(libraryIndex, 0, NativeNames.Length - 1);

        var errorElement = root.GetProperty("Win32Error");
        Assert.Contains(errorElement.ValueKind, new[] { JsonValueKind.Null, JsonValueKind.Number });
        int? nativeError = null;
        if (errorElement.ValueKind == JsonValueKind.Number)
        {
            Assert.True(errorElement.TryGetInt32(out var parsedError));
            nativeError = parsedError;
        }
        Assert.Equal(JsonValueKind.Number, root.GetProperty("LoadedCount").ValueKind);
        Assert.True(root.GetProperty("LoadedCount").TryGetInt32(out var loadedCount));
        Assert.InRange(loadedCount, 0, NativeNames.Length);

        // LoadedCount is the identity-confirmed loaded prefix. Before loading, any known
        // pin may fail at count zero; after loading starts, the failing library is the next pin.
        switch (phase)
        {
            case "loaded":
                Assert.Null(library); Assert.Null(nativeError); Assert.Equal(6, loadedCount);
                break;
            case "load-failed":
                Assert.Equal(loadedCount, libraryIndex); Assert.NotNull(nativeError); Assert.InRange(loadedCount, 0, 5);
                break;
            case "setup-failed":
                Assert.Null(library); Assert.Null(nativeError); Assert.Equal(0, loadedCount);
                break;
            case "preloaded":
                Assert.InRange(libraryIndex, 0, 5); Assert.Null(nativeError); Assert.Equal(0, loadedCount);
                break;
            case "identity-failed":
                Assert.InRange(libraryIndex, 0, 5); Assert.Null(nativeError); Assert.InRange(loadedCount, 0, 5);
                if (loadedCount > 0) Assert.Equal(loadedCount, libraryIndex);
                break;
            default:
                throw new InvalidDataException();
        }
        return new(mode!, phase!, JsonSerializer.Serialize(root));
    }

    private static async Task<DiagnosticResult> ReadAndValidateResult(Stream stream)
    {
        var prefix = new byte[sizeof(int)];
        await stream.ReadExactlyAsync(prefix).AsTask().WaitAsync(TimeSpan.FromSeconds(20));
        var size = BinaryPrimitives.ReadInt32LittleEndian(prefix);
        Assert.InRange(size, 1, MaximumFrameBytes);
        var body = new byte[size];
        await stream.ReadExactlyAsync(body).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        Assert.Equal(new[] { "Errors", "Schema", "Status", "Truncated" },
            root.EnumerateObject().Select(property => property.Name).Order().ToArray());
        Assert.Equal(2, root.GetProperty("Schema").GetInt32());
        var status = root.GetProperty("Status").GetString();
        Assert.Contains(status, new[] { "ready", "failed" });
        var truncated = root.GetProperty("Truncated");
        Assert.Contains(truncated.ValueKind, new[] { JsonValueKind.False, JsonValueKind.True });
        var errors = root.GetProperty("Errors");
        Assert.Equal(JsonValueKind.Array, errors.ValueKind);
        Assert.InRange(errors.GetArrayLength(), status == "ready" ? 0 : 1, status == "ready" ? 0 : 8);
        if (status == "ready") Assert.False(truncated.GetBoolean());
        foreach (var error in errors.EnumerateArray())
        {
            Assert.Equal(new[] { "DeclaringType", "Dependency", "HResult", "IlOffset", "Method", "Type" },
                error.EnumerateObject().Select(property => property.Name).Order().ToArray());
            ValidateName(error.GetProperty("Type").GetString(), 160, allowEmpty: false);
            _ = error.GetProperty("HResult").GetInt32();
            ValidateName(error.GetProperty("DeclaringType").GetString(), 160, allowEmpty: true);
            ValidateName(error.GetProperty("Method").GetString(), 128, allowEmpty: true);
            var dependency = error.GetProperty("Dependency");
            if (dependency.ValueKind != JsonValueKind.Null)
            {
                var name = dependency.GetString();
                ValidateName(name, 128, allowEmpty: false);
                Assert.Equal(name, Path.GetFileName(name));
            }
            var ilOffset = error.GetProperty("IlOffset");
            if (ilOffset.ValueKind != JsonValueKind.Null)
            {
                Assert.Equal(JsonValueKind.Number, ilOffset.ValueKind);
                Assert.True(ilOffset.TryGetInt32(out var offset));
                Assert.InRange(offset, 0, 688);
                Assert.Equal("WhisperDesk.VadHost.PrivateVadRuntime", error.GetProperty("DeclaringType").GetString());
                Assert.Equal("OpenSession", error.GetProperty("Method").GetString());
            }
        }
        return new(status!, JsonSerializer.Serialize(root));
    }

    private static void ValidateName(string? value, int maximumLength, bool allowEmpty)
    {
        Assert.NotNull(value);
        Assert.InRange(value!.Length, allowEmpty ? 0 : 1, maximumLength);
        Assert.All(value, character => Assert.True(char.IsAsciiLetterOrDigit(character) ||
            character is '.' or '+' or '_' or '`'));
    }

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private sealed record DiagnosticResult(string Status, string Serialized);
    private sealed record LoaderResult(string Mode, string Phase, string Serialized);
    private sealed record DiagnosticLayout(string Scratch, string GeometryComponent)
    {
        internal string HelperPublish => Scratch + "/helper-publish";
        internal string StageRoot => Scratch + "/stage/" + GeometryComponent;
        internal string VadRoot => StageRoot + "/Runtime/Vad";
        internal string HostDirectory => VadRoot + "/host";
    }
    private sealed class Manifest
    {
        [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; init; }
        [JsonPropertyName("files")] public ManifestFile[] Files { get; init; } = [];
    }
    private sealed class ManifestFile
    {
        [JsonPropertyName("path")] public string Path { get; init; } = string.Empty;
        [JsonPropertyName("bytes")] public long Bytes { get; init; }
        [JsonPropertyName("sha256")] public string Sha256 { get; init; } = string.Empty;
    }
}
