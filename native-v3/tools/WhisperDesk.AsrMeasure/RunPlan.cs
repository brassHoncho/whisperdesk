using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WhisperDesk.AsrMeasure;

internal sealed class PlanValidationException : Exception
{
    internal PlanValidationException(string reasonCode) : base(reasonCode) => ReasonCode = reasonCode;
    internal string ReasonCode { get; }
}

internal sealed record CorpusSelection(string Path, string Sha256, string Version, string EvaluationSplit);
internal sealed record AnnotationSelection(string Path, string Sha256);
internal sealed record RuntimeSelection(string Root, string ManifestPath, string ManifestSha256, string Executable, string? RuntimeDirectory, string ArchiveLabel);
internal sealed record ModelSelection(string Path, string Sha256, long Bytes, string Quantization);
internal sealed record MachineSelection(string Id, string HardwareTier);
internal sealed record ProviderSelection(string Language, int Device, int ThreadCount);
internal sealed record LimitSelection(int ItemDeadlineMs, int TeardownDeadlineMs, decimal MaxFeedLatenessMs, long MaxOutputBytes);
internal sealed record PrimerSelection(string AudioPath, string Sha256, bool Consent);
internal sealed record ParsedPlan(int SchemaVersion, string Adapter, string Mode, string Lifetime, CorpusSelection Corpus,
    AnnotationSelection Annotations, RuntimeSelection Runtime, ModelSelection Model, MachineSelection Machine,
    ProviderSelection Provider, LimitSelection Limits, string OutputDirectory, PrimerSelection? Primer);
internal sealed record CorpusRecord(string Id, string AudioPath, string Reference, string Category, bool Consent, string Sha256);
internal sealed record AnnotationRecord(string Id, long? SpeechEndSample, string Method, string ReviewStatus);
internal sealed record AnnotationDocument(int SchemaVersion, string CorpusSha256, string Revision, IReadOnlyList<AnnotationRecord> Items);
internal sealed record RuntimeFileRecord(string Path, long Bytes, string Sha256, string Role);
internal sealed record RuntimeManifest(int SchemaVersion, string SourceCommit, string SourceTreeSha256, IReadOnlyList<RuntimeFileRecord> Files);
internal sealed record PlanEnvelope(string PlanPath, ParsedPlan Plan, string PlanSha256);
internal sealed record ValidatedPlan(ParsedPlan Plan, IReadOnlyList<CorpusRecord> Corpus, AnnotationDocument Annotations,
    RuntimeManifest Manifest, string PlanSha256, string ReadinessCode);

internal static class RunPlanLoader
{
    private static readonly Regex HashPattern = new("^[0-9a-f]{64}$", RegexOptions.CultureInvariant);
    private static readonly Regex CommitPattern = new("^[0-9a-f]{40}$", RegexOptions.CultureInvariant);
    private static readonly HashSet<string> Categories = new(StringComparer.Ordinal)
        { "short", "punctuation", "vocabulary", "technical", "command", "noisy", "long", "silence" };

    internal static ValidatedPlan ValidateMetadata(string planPath)
        => ValidateMetadata(ParsePlanOnly(planPath));

    internal static PlanEnvelope ParsePlanOnly(string planPath)
    {
        try
        {
            PathSafety.RequireAbsoluteLocal(planPath, true, "plan_path_invalid");
            var planBytes = ReadBounded(planPath, 4 * 1024 * 1024, "plan_size_invalid");
            using var planJson = StrictJson.Parse(planBytes, 16, "plan_schema_invalid");
            var p = planJson.RootElement; StrictJson.RequireObject(p, "plan_schema_invalid");
            StrictJson.ExactKeys(p, "plan_schema_invalid", "schema_version", "adapter", "mode", "lifetime", "corpus", "annotations", "runtime", "model", "machine", "provider", "limits", "output_directory", "primer");
            var plan = new ParsedPlan(
                StrictJson.Int32(p, "schema_version", 1, 1, "plan_schema_invalid"),
                LabelEnum(p, "adapter", 256, "plan_schema_invalid", "native-streaming", "whisper-cpp-cli", "nemo-cli"),
                LabelEnum(p, "mode", 256, "plan_schema_invalid", "streamed-realtime-v1", "file-batch-v1"),
                LabelEnum(p, "lifetime", 256, "plan_schema_invalid", "fresh-request-v1", "reused-recognizer-v1"),
                ParseCorpusSelection(p.GetProperty("corpus")), ParseAnnotationsSelection(p.GetProperty("annotations")),
                ParseRuntimeSelection(p.GetProperty("runtime")), ParseModelSelection(p.GetProperty("model")),
                ParseMachineSelection(p.GetProperty("machine")), ParseProviderSelection(p.GetProperty("provider")),
                ParseLimits(p.GetProperty("limits")), AbsolutePath(p, "output_directory", false, "output_path_invalid"),
                ParsePrimer(p.GetProperty("primer")));
            ValidateCombination(plan); ValidatePathRelationships(plan, planPath);
            return new(planPath, plan, Hash(planBytes));
        }
        catch (PlanValidationException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        { throw new PlanValidationException("metadata_unreadable"); }
    }

    internal static ValidatedPlan ValidateMetadata(PlanEnvelope envelope)
    {
        try
        {
            var currentPlanBytes = ReadBounded(envelope.PlanPath, 4 * 1024 * 1024, "plan_size_invalid");
            if (Hash(currentPlanBytes) != envelope.PlanSha256) Fail("plan_hash_mismatch");
            var plan = envelope.Plan;
            var corpusBytes = ReadBounded(plan.Corpus.Path, 32 * 1024 * 1024, "corpus_size_invalid");
            if (Hash(corpusBytes) != plan.Corpus.Sha256) Fail("corpus_hash_mismatch");
            var corpus = ParseCorpus(corpusBytes);
            var annotationBytes = ReadBounded(plan.Annotations.Path, 4 * 1024 * 1024, "annotation_size_invalid");
            if (Hash(annotationBytes) != plan.Annotations.Sha256) Fail("annotation_hash_mismatch");
            var annotations = ParseAnnotations(annotationBytes, plan.Corpus.Sha256, corpus);
            var manifestBytes = ReadBounded(plan.Runtime.ManifestPath, 4 * 1024 * 1024, "runtime_manifest_size_invalid");
            if (Hash(manifestBytes) != plan.Runtime.ManifestSha256) Fail("runtime_manifest_hash_mismatch");
            var manifest = ParseManifest(manifestBytes, plan);
            ValidateCorpusPaths(plan, corpus);
            if (plan.Primer is not null && corpus.Any(x => x.Sha256 == plan.Primer.Sha256)) Fail("primer_in_evaluation");
            return new(plan, corpus, annotations, manifest, envelope.PlanSha256, "payload_verification_pending");
        }
        catch (PlanValidationException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        { throw new PlanValidationException("metadata_unreadable"); }
    }

    private static CorpusSelection ParseCorpusSelection(JsonElement e)
    {
        StrictJson.RequireObject(e, "plan_schema_invalid"); StrictJson.ExactKeys(e, "plan_schema_invalid", "path", "sha256", "version", "evaluation_split");
        return new(AbsolutePath(e, "path", true, "corpus_path_invalid"), HashValue(e, "sha256", "plan_schema_invalid"), Label(e, "version", 256, "plan_schema_invalid"), Label(e, "evaluation_split", 256, "plan_schema_invalid"));
    }
    private static AnnotationSelection ParseAnnotationsSelection(JsonElement e)
    {
        StrictJson.RequireObject(e, "plan_schema_invalid"); StrictJson.ExactKeys(e, "plan_schema_invalid", "path", "sha256");
        return new(AbsolutePath(e, "path", true, "annotation_path_invalid"), HashValue(e, "sha256", "plan_schema_invalid"));
    }
    private static RuntimeSelection ParseRuntimeSelection(JsonElement e)
    {
        StrictJson.RequireObject(e, "plan_schema_invalid"); StrictJson.ExactKeys(e, "plan_schema_invalid", "root", "manifest_path", "manifest_sha256", "executable", "runtime_directory", "archive_label");
        string? runtimeDirectory = e.GetProperty("runtime_directory").ValueKind == JsonValueKind.Null ? null : AbsolutePath(e, "runtime_directory", false, "runtime_path_invalid");
        return new(AbsolutePath(e, "root", true, "runtime_path_invalid"), AbsolutePath(e, "manifest_path", true, "runtime_path_invalid"), HashValue(e, "manifest_sha256", "plan_schema_invalid"), AbsolutePath(e, "executable", false, "runtime_path_invalid"), runtimeDirectory, Label(e, "archive_label", 128, "plan_schema_invalid"));
    }
    private static ModelSelection ParseModelSelection(JsonElement e)
    {
        StrictJson.RequireObject(e, "plan_schema_invalid"); StrictJson.ExactKeys(e, "plan_schema_invalid", "path", "sha256", "bytes", "quantization");
        return new(AbsolutePath(e, "path", false, "model_path_invalid"), HashValue(e, "sha256", "plan_schema_invalid"), StrictJson.Int64(e, "bytes", 1, 34_359_738_368, "plan_schema_invalid"), Label(e, "quantization", 128, "plan_schema_invalid"));
    }
    private static MachineSelection ParseMachineSelection(JsonElement e)
    {
        StrictJson.RequireObject(e, "plan_schema_invalid"); StrictJson.ExactKeys(e, "plan_schema_invalid", "id", "hardware_tier"); return new(Label(e, "id", 256, "plan_schema_invalid"), Label(e, "hardware_tier", 256, "plan_schema_invalid"));
    }
    private static ProviderSelection ParseProviderSelection(JsonElement e)
    {
        StrictJson.RequireObject(e, "plan_schema_invalid"); StrictJson.ExactKeys(e, "plan_schema_invalid", "language", "device", "thread_count");
        return new(LabelEnum(e, "language", 128, "plan_schema_invalid", "en"), StrictJson.Int32(e, "device", -1, 63, "plan_schema_invalid"), StrictJson.Int32(e, "thread_count", 0, 1024, "plan_schema_invalid"));
    }
    private static LimitSelection ParseLimits(JsonElement e)
    {
        StrictJson.RequireObject(e, "plan_schema_invalid"); StrictJson.ExactKeys(e, "plan_schema_invalid", "item_deadline_ms", "teardown_deadline_ms", "max_feed_lateness_ms", "max_output_bytes");
        var raw = e.GetProperty("max_feed_lateness_ms");
        decimal lateness = 0;
        if (raw.ValueKind != JsonValueKind.Number || !Regex.IsMatch(raw.GetRawText(), "^[0-9]+(?:\\.[0-9]{1,6})?$") || !decimal.TryParse(raw.GetRawText(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out lateness) || lateness <= 0 || lateness > 1000) Fail("plan_schema_invalid");
        return new(StrictJson.Int32(e, "item_deadline_ms", 1000, 7_200_000, "plan_schema_invalid"), StrictJson.Int32(e, "teardown_deadline_ms", 100, 10_000, "plan_schema_invalid"), lateness, StrictJson.Int64(e, "max_output_bytes", 16_777_216, 2_147_483_648, "plan_schema_invalid"));
    }
    private static PrimerSelection? ParsePrimer(JsonElement e)
    {
        if (e.ValueKind == JsonValueKind.Null) return null;
        StrictJson.RequireObject(e, "plan_schema_invalid"); StrictJson.ExactKeys(e, "plan_schema_invalid", "audio_path", "sha256", "consent");
        if (e.GetProperty("consent").ValueKind is not JsonValueKind.True) Fail("plan_schema_invalid");
        return new(PathSafety.RequireAbsoluteLocal(StrictJson.String(e, "audio_path", "plan_schema_invalid"), false, "primer_path_invalid"), HashValue(e, "sha256", "plan_schema_invalid"), true);
    }

    private static void ValidateCombination(ParsedPlan p)
    {
        var native = p.Adapter == "native-streaming";
        if (!native && (p.Mode != "file-batch-v1" || p.Lifetime != "fresh-request-v1" || p.Provider.Device != -1 || p.Runtime.RuntimeDirectory is not null)) Fail("plan_combination_invalid");
        if (native && p.Lifetime == "reused-recognizer-v1" && p.Mode != "streamed-realtime-v1") Fail("plan_combination_invalid");
        if (p.Lifetime == "fresh-request-v1" && p.Primer is not null) Fail("plan_combination_invalid");
        if (p.Lifetime == "reused-recognizer-v1" && (!native || p.Primer is null)) Fail("plan_combination_invalid");
        if (native && (p.Provider.ThreadCount != 0 || p.Runtime.RuntimeDirectory is null)) Fail("plan_combination_invalid");
        if (p.Adapter == "nemo-cli" && p.Provider.ThreadCount != 0) Fail("plan_combination_invalid");
    }

    private static IReadOnlyList<CorpusRecord> ParseCorpus(byte[] bytes)
    {
        var records = new List<CorpusRecord>(); var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in StrictJson.DecodeUtf8(bytes, "corpus_schema_invalid").Split('\n'))
        {
            var line = raw.EndsWith('\r') ? raw[..^1] : raw; if (string.IsNullOrWhiteSpace(line)) continue;
            if (Encoding.UTF8.GetByteCount(line) > 1024 * 1024) Fail("corpus_record_too_large");
            using var doc = StrictJson.Parse(Encoding.UTF8.GetBytes(line), 16, "corpus_schema_invalid"); var e = doc.RootElement;
            StrictJson.RequireObject(e, "corpus_schema_invalid"); StrictJson.ExactKeys(e, "corpus_schema_invalid", "id", "audio_path", "reference", "category", "consent", "sha256");
            var id = Label(e, "id", 256, "corpus_schema_invalid"); if (!ids.Add(id)) Fail("corpus_duplicate_id");
            var audio = StrictJson.String(e, "audio_path", "corpus_schema_invalid"); PathSafety.RequireSafeRelative(audio, "corpus_path_invalid");
            var reference = StrictJson.String(e, "reference", "corpus_schema_invalid"); var category = LabelEnum(e, "category", 128, "corpus_schema_invalid", Categories.ToArray());
            if (e.GetProperty("consent").ValueKind != JsonValueKind.True) Fail("corpus_schema_invalid");
            records.Add(new(id, audio, reference, category, true, HashValue(e, "sha256", "corpus_schema_invalid"))); if (records.Count > 10_000) Fail("corpus_count_invalid");
        }
        if (records.Count is < 1 or > 10_000) Fail("corpus_count_invalid"); return records;
    }

    private static AnnotationDocument ParseAnnotations(byte[] bytes, string corpusSha, IReadOnlyList<CorpusRecord> corpus)
    {
        using var doc = StrictJson.Parse(bytes, 16, "annotation_schema_invalid"); var e = doc.RootElement;
        StrictJson.RequireObject(e, "annotation_schema_invalid"); StrictJson.ExactKeys(e, "annotation_schema_invalid", "schema_version", "corpus_sha256", "revision", "items");
        if (StrictJson.Int32(e, "schema_version", 1, 1, "annotation_schema_invalid") != 1 || HashValue(e, "corpus_sha256", "annotation_schema_invalid") != corpusSha) Fail("annotation_identity_mismatch");
        var revision = Label(e, "revision", 256, "annotation_schema_invalid"); var array = e.GetProperty("items"); if (array.ValueKind != JsonValueKind.Array) Fail("annotation_schema_invalid");
        var items = new List<AnnotationRecord>(); var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var i in array.EnumerateArray())
        {
            StrictJson.RequireObject(i, "annotation_schema_invalid"); StrictJson.ExactKeys(i, "annotation_schema_invalid", "id", "speech_end_sample", "method", "review_status");
            var id = Label(i, "id", 256, "annotation_schema_invalid"); if (!ids.Add(id)) Fail("annotation_duplicate_id");
            var endpointElement = i.GetProperty("speech_end_sample"); long? endpoint = endpointElement.ValueKind == JsonValueKind.Null ? null : StrictJson.Int64(endpointElement, 1, 28_800_000, "annotation_schema_invalid");
            items.Add(new(id, endpoint, Label(i, "method", 128, "annotation_schema_invalid"), LabelEnum(i, "review_status", 128, "annotation_schema_invalid", "reviewed", "unreviewed")));
        }
        if (items.Count != corpus.Count || corpus.Any(c => !ids.Contains(c.Id))) Fail("annotation_population_mismatch");
        var map = items.ToDictionary(x => x.Id, StringComparer.Ordinal); if (corpus.Any(c => c.Category == "silence" && map[c.Id].SpeechEndSample is not null)) Fail("annotation_schema_invalid");
        return new(1, corpusSha, revision, items);
    }

    private static RuntimeManifest ParseManifest(byte[] bytes, ParsedPlan plan)
    {
        using var doc = StrictJson.Parse(bytes, 16, "runtime_manifest_schema_invalid"); var e = doc.RootElement;
        StrictJson.RequireObject(e, "runtime_manifest_schema_invalid"); StrictJson.ExactKeys(e, "runtime_manifest_schema_invalid", "schema_version", "source_commit", "source_tree_sha256", "files");
        StrictJson.Int32(e, "schema_version", 1, 1, "runtime_manifest_schema_invalid"); var commit = StrictJson.String(e, "source_commit", "runtime_manifest_schema_invalid"); if (!CommitPattern.IsMatch(commit)) Fail("runtime_manifest_schema_invalid");
        var tree = HashValue(e, "source_tree_sha256", "runtime_manifest_schema_invalid"); var array = e.GetProperty("files"); if (array.ValueKind != JsonValueKind.Array) Fail("runtime_manifest_schema_invalid");
        var files = new List<RuntimeFileRecord>(); var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase); long aggregate = 0;
        foreach (var f in array.EnumerateArray())
        {
            StrictJson.RequireObject(f, "runtime_manifest_schema_invalid"); StrictJson.ExactKeys(f, "runtime_manifest_schema_invalid", "path", "bytes", "sha256", "role");
            var path = StrictJson.String(f, "path", "runtime_manifest_schema_invalid"); PathSafety.RequireManifestRelative(path, "runtime_manifest_schema_invalid"); if (!names.Add(path)) Fail("runtime_manifest_duplicate_path");
            var length = StrictJson.Int64(f, "bytes", 0, 34_359_738_368, "runtime_manifest_schema_invalid"); checked { aggregate += length; } if (aggregate > 68_719_476_736) Fail("runtime_manifest_size_invalid");
            files.Add(new(path, length, HashValue(f, "sha256", "runtime_manifest_schema_invalid"), LabelEnum(f, "role", 128, "runtime_manifest_schema_invalid", "executable", "runtime", "metadata")));
        }
        if (files.Count is < 1 or > 512 || files.Count(x => x.Role == "executable") != 1) Fail("runtime_manifest_schema_invalid");
        var executableRel = Path.GetRelativePath(plan.Runtime.Root, plan.Runtime.Executable).Replace('\\','/');
        if (!files.Any(x => x.Role == "executable" && string.Equals(x.Path, executableRel, StringComparison.OrdinalIgnoreCase))) Fail("runtime_manifest_identity_invalid");
        if (plan.Adapter == "native-streaming")
        {
            var runtimeRel = Path.GetRelativePath(plan.Runtime.Root, plan.Runtime.RuntimeDirectory!).Replace('\\','/').TrimEnd('/') + "/";
            if (!files.Any(x => x.Role == "runtime" && x.Path.StartsWith(runtimeRel, StringComparison.OrdinalIgnoreCase)) || !files.Any(x => x.Role == "metadata")) Fail("runtime_manifest_identity_invalid");
        }
        return new(1, commit, tree, files);
    }

    private static void ValidatePathRelationships(ParsedPlan p, string planPath)
    {
        if (File.Exists(p.OutputDirectory) || Directory.Exists(p.OutputDirectory)) Fail("output_collision");
        if (!PathSafety.IsWithin(p.Runtime.Executable, p.Runtime.Root) || (p.Runtime.RuntimeDirectory is not null && !PathSafety.IsWithin(p.Runtime.RuntimeDirectory, p.Runtime.Root))) Fail("runtime_path_invalid");
        if (PathSafety.IsWithin(p.OutputDirectory, Path.GetDirectoryName(p.Corpus.Path)!) || PathSafety.IsWithin(p.OutputDirectory, p.Runtime.Root)) Fail("output_path_invalid");
        foreach (var input in new[] { planPath, p.Corpus.Path, p.Annotations.Path, p.Runtime.ManifestPath, p.Runtime.Executable, p.Model.Path })
            if (PathSafety.IsWithin(input, p.OutputDirectory) || string.Equals(Path.GetFullPath(input), Path.GetFullPath(p.OutputDirectory), StringComparison.OrdinalIgnoreCase)) Fail("output_path_invalid");
    }
    private static void ValidateCorpusPaths(ParsedPlan p, IReadOnlyList<CorpusRecord> corpus)
    {
        var root = Path.GetDirectoryName(p.Corpus.Path)!;
        foreach (var record in corpus) if (!PathSafety.IsWithin(Path.GetFullPath(Path.Combine(root, record.AudioPath)), root)) Fail("corpus_path_invalid");
    }
    private static string AbsolutePath(JsonElement e, string name, bool mustExist, string reason) => PathSafety.RequireAbsoluteLocal(StrictJson.String(e, name, "plan_schema_invalid"), mustExist, reason);
    private static string Label(JsonElement e, string name, int max, string reason) => ValidateLabel(StrictJson.String(e, name, reason), max, reason);
    private static string LabelEnum(JsonElement e, string name, int max, string reason, params string[] values) { var value = Label(e, name, max, reason); if (!values.Contains(value, StringComparer.Ordinal)) Fail(reason); return value; }
    private static string ValidateLabel(string value, int max, string reason) { if (value.Length is < 1 || value.Length > max || value.Any(char.IsControl)) Fail(reason); return value; }
    private static string HashValue(JsonElement e, string name, string reason) { var value = StrictJson.String(e, name, reason); if (!HashPattern.IsMatch(value)) Fail(reason); return value; }
    private static byte[] ReadBounded(string path, int max, string reason) { var info = new FileInfo(path); if (!info.Exists || info.Length > max) Fail(reason); var bytes = File.ReadAllBytes(path); if (bytes.Length > max) Fail(reason); return bytes; }
    internal static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static void Fail(string reason) => throw new PlanValidationException(reason);
}

internal static class PathSafety
{
    internal static string RequireAbsoluteLocal(string path, bool mustExist, string reason)
    {
        if (string.IsNullOrEmpty(path) || path.Length > 32760 || path.StartsWith("\\\\", StringComparison.Ordinal) || !Path.IsPathFullyQualified(path) || path.Length < 3 || path[1] != ':' || path.IndexOf(':', 2) >= 0 || HasParentSegment(path)) Fail(reason);
        string full; try { full = Path.GetFullPath(path); } catch { Fail(reason); throw; }
        if (!string.Equals(full.TrimEnd('\\'), path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) Fail(reason);
        if (mustExist && !File.Exists(full) && !Directory.Exists(full)) Fail(reason); RejectReparseComponents(full, mustExist, reason); return full;
    }
    internal static void RequireSafeRelative(string path, string reason) { if (string.IsNullOrEmpty(path) || path.Length > 32760 || Path.IsPathRooted(path) || path.Contains(':') || HasParentSegment(path)) Fail(reason); }
    internal static void RequireManifestRelative(string path, string reason) { if (path.Contains('\\') || path.StartsWith('/') || path.EndsWith('/') || path.Split('/').Any(s => s is "" or "." or "..") || path.Contains(':') || path.Length > 32760) Fail(reason); }
    internal static bool IsWithin(string child, string parent) { var p = Path.GetFullPath(parent).TrimEnd('\\') + "\\"; return Path.GetFullPath(child).StartsWith(p, StringComparison.OrdinalIgnoreCase); }
    private static bool HasParentSegment(string path) => path.Replace('/','\\').Split('\\').Any(s => s is "." or "..");
    private static void RejectReparseComponents(string path, bool finalMustExist, string reason)
    {
        var root = Path.GetPathRoot(path)!; var relative = path[root.Length..]; var current = root; var segments = relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        for (var i=0;i<segments.Length;i++) { current = Path.Combine(current, segments[i]); if (!File.Exists(current) && !Directory.Exists(current)) { if (i < segments.Length-1 || finalMustExist) Fail(reason); break; } if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) Fail(reason); }
    }
    private static void Fail(string reason) => throw new PlanValidationException(reason);
}
