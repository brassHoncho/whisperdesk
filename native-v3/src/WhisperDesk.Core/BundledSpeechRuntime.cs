using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WhisperDesk.Core;

public enum BundledSpeechRuntimeStatus { Available, Missing, Invalid }

public sealed record BundledSpeechRuntimeInspection(
    BundledSpeechRuntimeStatus Status,
    BundledSpeechRuntime? Runtime,
    string? Error);

public sealed class BundledSpeechRuntime : IEquatable<BundledSpeechRuntime>
{
    private const int MaximumManifestBytes = 131_072;
    private const long MaximumPayloadBytes = 67_108_864;
    private const long MaximumAggregatePayloadBytes = 268_435_456;
    private const string ProfileName = "speech-cpu-v1";
    private const string ArchitectureName = "x64";
    private const string InvalidDiagnostic = "The bundled speech runtime package is invalid.";
    private static readonly Regex LowerHex64 = new("\\A[0-9a-f]{64}\\z", RegexOptions.CultureInvariant);
    private static readonly Regex LowerHex40 = new("\\A[0-9a-f]{40}\\z", RegexOptions.CultureInvariant);
    private static readonly string[] Destinations =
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
    private static readonly string[] BuildFlags = ["/nologo", "/std:c++20", "/EHsc", "/utf-8", "/W4", "/WX", "/O2", "/MT"];

    private BundledSpeechRuntime(string profile, string manifestSha256, string hostPath, string runtimeDirectory)
    {
        Profile = profile;
        ManifestSha256 = manifestSha256;
        HostPath = hostPath;
        RuntimeDirectory = runtimeDirectory;
    }

    public string Profile { get; }
    public string ManifestSha256 { get; }
    public string HostPath { get; }
    public string RuntimeDirectory { get; }

    public static Task<BundledSpeechRuntimeInspection> InspectAsync(
        string baseDirectory, CancellationToken cancellationToken = default) =>
        Task.Run(() => Inspect(baseDirectory, cancellationToken), cancellationToken);

    private static BundledSpeechRuntimeInspection Inspect(string baseDirectory, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(baseDirectory) || !Path.IsPathFullyQualified(baseDirectory)) return Invalid();
            var basePath = Path.GetFullPath(baseDirectory);
            if (!IsSafeAbsoluteBaseDirectory(basePath)) return Invalid();
            var runtimeRoot = Path.Combine(basePath, "Runtime");
            if (!TryGetAttributes(runtimeRoot, out var runtimeAttributes)) return Missing();
            if (!IsUnlinkedDirectory(runtimeAttributes)) return Invalid();
            var speechRoot = Path.Combine(runtimeRoot, "speech-cpu");
            if (!TryGetAttributes(speechRoot, out var speechAttributes)) return Missing();
            if (!IsUnlinkedDirectory(speechAttributes)) return Invalid();
            var manifestPath = Path.Combine(speechRoot, "runtime-package.json");
            if (!IsSafeRegularFile(basePath, manifestPath)) return Invalid();

            var manifestBytes = ReadBounded(manifestPath, MaximumManifestBytes, cancellationToken);
            var records = ValidateManifestAdmission(manifestBytes);
            ValidateRuntimeTree(speechRoot);

            foreach (var record in records)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = CombineManifestPath(basePath, record.Path);
                VerifyPayload(basePath, path, record, cancellationToken);
            }

            var digest = Convert.ToHexString(SHA256.HashData(manifestBytes)).ToLowerInvariant();
            return new(BundledSpeechRuntimeStatus.Available,
                new(ProfileName, digest, Path.Combine(speechRoot, "speech-host.exe"), Path.Combine(speechRoot, "runtime")), null);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return Invalid(); }
    }

    internal static IReadOnlyList<PayloadRecord> ValidateManifestAdmission(ReadOnlyMemory<byte> manifestBytes)
    {
        if (manifestBytes.Length > MaximumManifestBytes) throw new InvalidDataException();
        try
        {
            using var document = JsonDocument.Parse(manifestBytes, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 16,
            });
            RejectDuplicateKeys(document.RootElement);
            return ValidateManifest(document.RootElement);
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("The runtime manifest is invalid.", error);
        }
    }

    private static List<PayloadRecord> ValidateManifest(JsonElement root)
    {
        ExactKeys(root, "schema_version", "profile", "architecture", "components", "files", "offline_licensing");
        if (Integer(root, "schema_version") != 1 || Text(root, "profile") != ProfileName || Text(root, "architecture") != ArchitectureName)
            throw new InvalidDataException();
        ValidateAllMetadataStrings(root);
        ValidateComponents(root.GetProperty("components"));

        var files = root.GetProperty("files");
        if (files.ValueKind != JsonValueKind.Array || files.GetArrayLength() != Destinations.Length) throw new InvalidDataException();
        var payloads = new List<PayloadRecord>(26);
        var index = 0;
        foreach (var file in files.EnumerateArray())
        {
            ExactKeys(file, "role", "destination", "bytes", "sha256");
            var destination = Text(file, "destination");
            if (destination.Length > 240 || destination != Destinations[index]) throw new InvalidDataException();
            var expectedRole = index == 0 ? "host" : index < 10 ? "runtime" : "notice";
            if (Text(file, "role") != expectedRole) throw new InvalidDataException();
            payloads.Add(new(destination, PayloadLength(file, "bytes"), Digest(file, "sha256")));
            index++;
        }

        var offline = root.GetProperty("offline_licensing");
        ExactKeys(offline, "notice_destination", "dependencies");
        if (Text(offline, "notice_destination") != Destinations[^1]) throw new InvalidDataException();
        var dependencies = offline.GetProperty("dependencies");
        if (dependencies.ValueKind != JsonValueKind.Array || dependencies.GetArrayLength() != 2) throw new InvalidDataException();
        var expected = new[] { ("NSec.Cryptography", "26.4.0", "NSec.Cryptography.dll"), ("libsodium", "1.0.22", "libsodium.dll") };
        index = 0;
        foreach (var dependency in dependencies.EnumerateArray())
        {
            ExactKeys(dependency, "name", "version", "package_path", "bytes", "sha256");
            var identity = expected[index++];
            if (Text(dependency, "name") != identity.Item1 || Text(dependency, "version") != identity.Item2 ||
                Text(dependency, "package_path") != identity.Item3) throw new InvalidDataException();
            payloads.Add(new(identity.Item3, PayloadLength(dependency, "bytes"), Digest(dependency, "sha256")));
        }
        long aggregate = 0;
        foreach (var payload in payloads)
        {
            if (payload.Length > MaximumPayloadBytes || aggregate > MaximumAggregatePayloadBytes - payload.Length)
                throw new InvalidDataException();
            aggregate += payload.Length;
        }
        return payloads;
    }

    private static void ValidateComponents(JsonElement components)
    {
        ExactKeys(components, "speech_host", "vendor_runtime");
        var host = components.GetProperty("speech_host");
        ExactKeys(host, "name", "source_commit", "source_tree_sha256", "compiler", "build_flags", "headers", "notice_destinations");
        if (Text(host, "name") != "WhisperDesk speech-host" || !LowerHex40.IsMatch(Text(host, "source_commit")) ||
            !LowerHex64.IsMatch(Text(host, "source_tree_sha256"))) throw new InvalidDataException();
        var compiler = host.GetProperty("compiler");
        ExactKeys(compiler, "name", "version", "target_architecture");
        NonemptyText(compiler, "name"); NonemptyText(compiler, "version");
        if (Text(compiler, "target_architecture") != ArchitectureName) throw new InvalidDataException();
        ExactStringArray(host.GetProperty("build_flags"), BuildFlags);
        var headers = host.GetProperty("headers");
        if (headers.ValueKind != JsonValueKind.Array || headers.GetArrayLength() != 2) throw new InvalidDataException();
        var expectedHeaders = new[] { ("nlohmann-json", "3.12.0"), ("nemo-speech-asr", "v0.1.0") };
        var index = 0;
        foreach (var header in headers.EnumerateArray())
        {
            ExactKeys(header, "name", "version", "bytes", "sha256");
            if (Text(header, "name") != expectedHeaders[index].Item1 || Text(header, "version") != expectedHeaders[index].Item2 ||
                Integer(header, "bytes") < 0) throw new InvalidDataException();
            Digest(header, "sha256"); index++;
        }
        ExactStringArray(host.GetProperty("notice_destinations"), Destinations[10..12]);

        var vendor = components.GetProperty("vendor_runtime");
        ExactKeys(vendor, "name", "version", "release_asset", "release_asset_bytes", "release_asset_sha256", "release_url",
            "upstream_revision", "compiler", "notice_destinations");
        if (Text(vendor, "name") != "NVIDIA NeMo-Speech.cpp" || Text(vendor, "version") != "v0.1.0" ||
            Text(vendor, "release_asset") != "nemo-speech-0.1.0-windows-x86_64-cpu.zip" || Integer(vendor, "release_asset_bytes") != 4_730_421 ||
            Text(vendor, "release_asset_sha256") != "5e4ea81046012edcd77fd8848de8eefb5a4ba38cc26f52eb544ab184695a75d6" ||
            Text(vendor, "release_url") != "https://github.com/NVIDIA/NeMo-Speech.cpp/releases/download/v0.1.0/nemo-speech-0.1.0-windows-x86_64-cpu.zip" ||
            vendor.GetProperty("upstream_revision").ValueKind != JsonValueKind.Null || vendor.GetProperty("compiler").ValueKind != JsonValueKind.Null)
            throw new InvalidDataException();
        ExactStringArray(vendor.GetProperty("notice_destinations"), Destinations[12..23]);
    }

    private static void ValidateRuntimeTree(string speechRoot)
    {
        var tree = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            [""] = ["speech-host.exe", "runtime-package.json", "runtime", "notices"],
            ["runtime"] = Destinations[1..10].Select(Path.GetFileName).ToArray()!,
            ["notices"] = ["nlohmann-json-LICENSE.MIT", "nlohmann-json.md", "nemo-speech"],
            ["notices/nemo-speech"] = ["LICENSE", "NOTICE", "THIRD_PARTY_NOTICES.md", "third_party"],
            ["notices/nemo-speech/third_party"] = ["cpp-httplib", "ggml", "llama.cpp", "miniaudio", "vcpkg"],
            ["notices/nemo-speech/third_party/cpp-httplib"] = ["LICENSE"],
            ["notices/nemo-speech/third_party/ggml"] = ["LICENSE"],
            ["notices/nemo-speech/third_party/llama.cpp"] = ["LICENSE"],
            ["notices/nemo-speech/third_party/miniaudio"] = ["LICENSE"],
            ["notices/nemo-speech/third_party/vcpkg"] = ["abseil", "protobuf", "sentencepiece", "utf8-range"],
            ["notices/nemo-speech/third_party/vcpkg/abseil"] = ["LICENSE"],
            ["notices/nemo-speech/third_party/vcpkg/protobuf"] = ["LICENSE"],
            ["notices/nemo-speech/third_party/vcpkg/sentencepiece"] = ["LICENSE"],
            ["notices/nemo-speech/third_party/vcpkg/utf8-range"] = ["LICENSE"],
        };
        foreach (var (relative, expectedChildren) in tree)
        {
            var directory = relative.Length == 0 ? speechRoot : Path.Combine(speechRoot, relative.Replace('/', Path.DirectorySeparatorChar));
            if (!TryGetAttributes(directory, out var attributes) || !IsUnlinkedDirectory(attributes)) throw new InvalidDataException();
            var expected = new HashSet<string>(expectedChildren, StringComparer.Ordinal);
            var count = 0;
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                if (++count > expectedChildren.Length || !expected.Remove(Path.GetFileName(entry))) throw new InvalidDataException();
                if (IsLink(entry)) throw new InvalidDataException();
            }
            if (expected.Count != 0) throw new InvalidDataException();
        }
    }

    private static void VerifyPayload(string basePath, string path, PayloadRecord record, CancellationToken cancellationToken)
    {
        if (!IsSafeRegularFile(basePath, path)) throw new InvalidDataException();
        var full = Path.GetFullPath(path);
        var prefix = basePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65_536, FileOptions.SequentialScan);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[65_536];
        long total = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var allowed = (int)Math.Min(buffer.Length, record.Length + 1 - total);
            if (allowed <= 0) throw new InvalidDataException();
            var read = stream.Read(buffer, 0, allowed);
            if (read == 0) break;
            total += read;
            hash.AppendData(buffer, 0, read);
        }
        if (total != record.Length || Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant() != record.Sha256)
            throw new InvalidDataException();
    }

    private static byte[] ReadBounded(string path, int maximum, CancellationToken cancellationToken)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 16_384, FileOptions.SequentialScan);
        using var memory = new MemoryStream();
        var buffer = new byte[16_384];
        while (memory.Length <= maximum)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var remaining = (int)Math.Min(buffer.Length, maximum + 1L - memory.Length);
            var read = stream.Read(buffer, 0, remaining);
            if (read == 0) return memory.ToArray();
            memory.Write(buffer, 0, read);
        }
        throw new InvalidDataException();
    }

    private static void RejectDuplicateKeys(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!keys.Add(property.Name)) throw new InvalidDataException();
                RejectDuplicateKeys(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var child in element.EnumerateArray()) RejectDuplicateKeys(child);
    }

    private static void ValidateAllMetadataStrings(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.String && (element.GetString()?.Length ?? 0) > 1024) throw new InvalidDataException();
        if (element.ValueKind == JsonValueKind.Object)
            foreach (var property in element.EnumerateObject()) ValidateAllMetadataStrings(property.Value);
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var child in element.EnumerateArray()) ValidateAllMetadataStrings(child);
    }

    private static void ExactKeys(JsonElement element, params string[] keys)
    {
        if (element.ValueKind != JsonValueKind.Object) throw new InvalidDataException();
        var remaining = new HashSet<string>(keys, StringComparer.Ordinal);
        var count = 0;
        foreach (var property in element.EnumerateObject()) { count++; if (!remaining.Remove(property.Name)) throw new InvalidDataException(); }
        if (count != keys.Length || remaining.Count != 0) throw new InvalidDataException();
    }

    private static string Text(JsonElement element, string property)
    {
        var value = element.GetProperty(property);
        if (value.ValueKind != JsonValueKind.String) throw new InvalidDataException();
        return value.GetString()!;
    }
    private static string NonemptyText(JsonElement element, string property)
    {
        var value = Text(element, property);
        if (value.Length == 0) throw new InvalidDataException();
        return value;
    }
    private static long Integer(JsonElement element, string property)
    {
        var value = element.GetProperty(property);
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var result)) throw new InvalidDataException();
        return result;
    }
    private static long PayloadLength(JsonElement element, string property)
    {
        var value = Integer(element, property);
        if (value < 0) throw new InvalidDataException();
        return value;
    }
    private static string Digest(JsonElement element, string property)
    {
        var value = Text(element, property);
        if (!LowerHex64.IsMatch(value)) throw new InvalidDataException();
        return value;
    }
    private static void ExactStringArray(JsonElement array, IReadOnlyList<string> expected)
    {
        if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() != expected.Count) throw new InvalidDataException();
        var index = 0;
        foreach (var item in array.EnumerateArray())
            if (item.ValueKind != JsonValueKind.String || item.GetString() != expected[index++]) throw new InvalidDataException();
    }

    private static string CombineManifestPath(string basePath, string manifestPath) =>
        Path.Combine(basePath, manifestPath.Replace('/', Path.DirectorySeparatorChar));
    private static bool IsSafeAbsoluteBaseDirectory(string path)
    {
        var chain = new Stack<string>();
        for (var current = new DirectoryInfo(path); current is not null; current = current.Parent) chain.Push(current.FullName);
        while (chain.Count != 0)
        {
            if (!TryGetAttributes(chain.Pop(), out var attributes) || !IsUnlinkedDirectory(attributes)) return false;
        }
        return true;
    }
    private static bool IsSafeRegularFile(string safeBase, string path)
    {
        var relative = Path.GetRelativePath(safeBase, path);
        if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathFullyQualified(relative))
            return false;
        var parts = relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        var current = safeBase;
        for (var index = 0; index < parts.Length; index++)
        {
            current = Path.Combine(current, parts[index]);
            if (!TryGetAttributes(current, out var attributes) || (attributes & FileAttributes.ReparsePoint) != 0) return false;
            var final = index == parts.Length - 1;
            if (final)
                return (attributes & (FileAttributes.Directory | FileAttributes.Device)) == 0;
            if (!IsUnlinkedDirectory(attributes)) return false;
        }
        return false;
    }
    private static bool TryGetAttributes(string path, out FileAttributes attributes)
    {
        try { attributes = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { attributes = default; return false; }
        catch (DirectoryNotFoundException) { attributes = default; return false; }
    }
    private static bool IsUnlinkedDirectory(FileAttributes attributes) =>
        (attributes & FileAttributes.Directory) != 0 && (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) == 0;
    private static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
    private static BundledSpeechRuntimeInspection Missing() => new(BundledSpeechRuntimeStatus.Missing, null, null);
    private static BundledSpeechRuntimeInspection Invalid() => new(BundledSpeechRuntimeStatus.Invalid, null, InvalidDiagnostic);

    public bool Equals(BundledSpeechRuntime? other) => other is not null &&
        Profile == other.Profile && ManifestSha256 == other.ManifestSha256 && HostPath == other.HostPath && RuntimeDirectory == other.RuntimeDirectory;
    public override bool Equals(object? obj) => Equals(obj as BundledSpeechRuntime);
    public override int GetHashCode() => HashCode.Combine(Profile, ManifestSha256, HostPath, RuntimeDirectory);
    internal sealed record PayloadRecord(string Path, long Length, string Sha256);
}
