using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace WhisperDesk.AsrMeasure;

internal sealed record RunHeader(int SchemaVersion, string ProtocolVersion, string PlanSha256, string AnnotationSha256,
    string RuntimeSha256, string CorpusSha256, string CorpusVersion, string EvaluationSplit, string PostprocessingSha256,
    string MachineId, string HardwareTier, string Pacing, string ModelSha256, string Quantization, string RequestedBackend,
    string Clock, string? ClockResolutionMs, IReadOnlyList<string> ExpectedIds, string Completeness = "incomplete", string FinalizationOrigin = "pending",
    string? ActualBackend = null, string? LoadRequestMs = null, string LoadReason = "no_public_load_boundary", string? StablePartialMs = null,
    string StablePartialReason = "unsupported_provider_signal", string? RunnerAssemblySha256 = null, string? CoreAssemblySha256 = null,
    int ItemDeadlineMs = 0, int TeardownDeadlineMs = 0, string? MaxFeedLatenessMs = null, long MaxOutputBytes = 0, long ClockFrequency = 0);

internal sealed record RunFinalHeader(int SchemaVersion, string ProtocolVersion, string Completeness, string FinalizationOrigin,
    string AcquisitionCompleteness, string InitialHeaderSha256, string PairedRunSha256, string EvidenceSha256, RunHeader FrozenHeader);

internal sealed record ItemMeasurement(string Id, string Status, string? ReasonCode, string? Text, string? SpeechEndToFinalMs,
    Guid? SessionId, string? ProviderId, long? ProviderElapsedMs, long? TotalSamples, long? SpeechEndSample,
    string AnnotationStatus, string TimingEligibility, long? CallTicks, long? ReadyTicks, string? AcousticNumeratorTicks,
    long? AcousticDenominator, string? FileNumeratorTicks, long? FileDenominator, long? InputExhaustedTicks,
    long? FirstPartialTicks, long? FinalTicks, long? SettledTicks, long? TeardownTicks, string CleanupStatus,
    IReadOnlyList<FrameObservation>? Frames, bool? ReusedRecognizer = null, string? LifecycleDetail = null, string? HeaderSha256 = null,
    PacingSummary? PacingSummary = null, NativeLoadEvidence? NativeLoad = null, OwnedProcessResourceEvidence? OwnedProcessResources = null);

internal sealed class PrivateRunWriter : IAsyncDisposable
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly long _cap; private long _accounted; private FileStream? _journal; private string? _headerSha256; private int _version;
    private readonly List<ItemMeasurement> _resourceRows = [];
    private readonly DirectoryIdentity _directoryIdentity; private readonly DirectoryIdentity _scratchIdentity; private readonly Dictionary<string,DirectoryIdentity> _scratchChildren=new(StringComparer.OrdinalIgnoreCase);
    private PrivateRunWriter(string directory, long cap, long accounted = 0) { DirectoryPath = directory; _cap = cap; _accounted = accounted; _directoryIdentity=DirectoryIdentity.Open(directory); _scratchIdentity=DirectoryIdentity.Open(Path.Combine(directory,"scratch")); }
    internal string DirectoryPath { get; }
    internal string ScratchDirectory => Path.Combine(DirectoryPath, "scratch");
    internal Action<string>? FinalizationCheckpointForTests { get; set; }
    internal string CreateScratchChild()
    { if (!OperatingSystem.IsWindows()) throw new PlanValidationException("windows_required"); _scratchIdentity.Revalidate(); var path = Path.Combine(ScratchDirectory, Guid.NewGuid().ToString("N")); CreatePrivateDirectory(path); VerifyPrivateDirectory(path); _scratchChildren.Add(path,DirectoryIdentity.Open(path)); return path; }
    internal string CompleteScratchChild(string path)
    {
        try
        {
            if(!_scratchChildren.Remove(path,out var identity))return "scratch_cleanup_unknown"; identity.Revalidate();
            if(Directory.EnumerateFileSystemEntries(path).Any()){_scratchChildren.Add(path,identity);return "scratch_residual";}
            identity.Dispose();Directory.Delete(path,false);return "confirmed";
        }
        catch{return "scratch_cleanup_unknown";}
    }

    internal static PrivateRunWriter Create(ParsedPlan plan)
    {
        if (!OperatingSystem.IsWindows()) throw new PlanValidationException("windows_required");
        var path = PathSafety.RequireAbsoluteLocal(plan.OutputDirectory, false, "output_path_invalid");
        if (Directory.Exists(path) || File.Exists(path)) throw new PlanValidationException("output_collision");
        var root = Path.GetPathRoot(path)!; var drive = new DriveInfo(root);
        if (drive.DriveType is DriveType.Network or DriveType.Unknown or DriveType.NoRootDirectory || !drive.IsReady) throw new PlanValidationException("output_volume_invalid");
        var parent = Path.GetDirectoryName(path)!; PathSafety.RequireAbsoluteLocal(parent, true, "output_parent_invalid");
        CreatePrivateDirectory(path); VerifyPrivateDirectory(path); CreatePrivateDirectory(Path.Combine(path, "scratch")); VerifyPrivateDirectory(Path.Combine(path, "scratch"));
        return new(path, plan.Limits.MaxOutputBytes);
    }

    internal async Task InitializeAsync(RunHeader header, CancellationToken cancellationToken)
    {
        ValidateRecoveredHeader(header); _version = header.SchemaVersion;
        var headerBytes = JsonSerializer.SerializeToUtf8Bytes(header, Json); _headerSha256 = RunPlanLoader.Hash(headerBytes);
        var reserve = (long)headerBytes.Length + header.ExpectedIds.Sum(x => (long)SerializeItem(NotAttempted(x) with { HeaderSha256=_headerSha256 }, _version).Length + 1);
        if (reserve > _cap) throw new PlanValidationException("output_cap_admission_failed");
        await WriteNewAsync("run-header.json", headerBytes, cancellationToken); _journal = OpenNew("journal.jsonl");
    }

    internal async Task AppendAsync(ItemMeasurement item, CancellationToken cancellationToken)
    {
        if (_journal is null) throw new InvalidOperationException("writer_not_initialized");
        item = item with { HeaderSha256 = _headerSha256 }; var bytes = SerializeItem(item, _version); if (bytes.Length + 1L + _accounted > _cap) throw new PlanValidationException("output_cap_exceeded");
        if (_version == 3) OwnedProcessResourceEvidence.ValidateLifecycle(_resourceRows.Append(item));
        await _journal.WriteAsync(bytes, cancellationToken); await _journal.WriteAsync(new byte[] { (byte)'\n' }, cancellationToken); await _journal.FlushAsync(cancellationToken); _accounted += bytes.Length + 1;
        if (_version == 3) _resourceRows.Add(item with { Text = null, Frames = null });
    }

    internal async Task FinalizeAsync(RunHeader header, IReadOnlyList<ItemMeasurement> items, string origin, string runnerSha, string coreSha, long? providerTeardownTicks, CancellationToken cancellationToken, bool acquisitionAborted = false)
    {
        ValidateRecoveredHeader(header);
        if (_version != header.SchemaVersion) throw new PlanValidationException("header_identity_mismatch");
        var projectedItems = items.Select(x => ProjectItem(x, _version)).ToArray();
        if (_version == 3) OwnedProcessResourceEvidence.ValidateLifecycle(items);
        if (_journal is not null) { await _journal.FlushAsync(cancellationToken); await _journal.DisposeAsync(); _journal = null; }
        if (items.Count != header.ExpectedIds.Count || items.Select(x => x.Id).Distinct(StringComparer.Ordinal).Count() != items.Count || header.ExpectedIds.Where((id,index) => items[index].Id != id).Any()) throw new PlanValidationException("finalization_population_invalid");
        EnsureFinalOutputsAbsent(allowComplete: false);
        await using var initialLease = OpenRecoveryInput(Path.Combine(DirectoryPath, "run-header.json"), 16L * 1024 * 1024, "header_size_invalid");
        await using var journalLease = OpenRecoveryInput(Path.Combine(DirectoryPath, "journal.jsonl"), _cap, "output_cap_exceeded");
        if (checked(initialLease.Length + journalLease.Length) != _accounted) throw new PlanValidationException("output_identity_changed");
        var initialHeaderBytes = await ReadBoundedAsync(initialLease, 16L * 1024 * 1024, "header_size_invalid", cancellationToken).ConfigureAwait(false);
        var initialHeaderSha = RunPlanLoader.Hash(initialHeaderBytes); if (_headerSha256 is not null && initialHeaderSha != _headerSha256) throw new PlanValidationException("header_identity_mismatch");
        using var frozenDocument = StrictJson.Parse(initialHeaderBytes, 16, "header_schema_invalid");
        if (!JsonElement.DeepEquals(frozenDocument.RootElement, JsonSerializer.SerializeToElement(header, Json))) throw new PlanValidationException("header_identity_mismatch");
        var acquisitionCompleteness = origin == "recovered" || acquisitionAborted || items.Any(x => x.ReasonCode == "not_attempted") ? "incomplete" : "complete";
        var predictions = items.Select(x => new Dictionary<string, object?> { ["id"] = x.Id, ["status"] = x.Status, ["text"] = x.Status == "success" ? x.Text : null, ["speech_end_to_final_ms"] = x.Status == "success" ? RawNumber(x.SpeechEndToFinalMs) : null }).ToArray();
        var metadata = new Dictionary<string, object?>
        {
            ["corpus_version"] = header.CorpusVersion, ["corpus_sha256"] = header.CorpusSha256, ["evaluation_split"] = header.EvaluationSplit,
            ["postprocessing_sha256"] = header.PostprocessingSha256, ["machine_id"] = header.MachineId, ["hardware_tier"] = header.HardwareTier,
            ["pacing"] = header.Pacing, ["model_sha256"] = header.ModelSha256, ["runtime_sha256"] = header.RuntimeSha256,
            ["quantization"] = header.Quantization, ["requested_backend"] = header.RequestedBackend, ["actual_backend"] = null,
            ["timing"] = header.ClockResolutionMs is null ? null : new Dictionary<string, object?> { ["definition"] = "annotated-speech-end-to-final-v1", ["clock"] = header.Clock, ["resolution_ms"] = RawNumber(header.ClockResolutionMs) }
        };
        var paired = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object?> { ["schema_version"] = 1, ["metadata"] = metadata, ["predictions"] = predictions }, Json);
        var evidenceValues = new Dictionary<string, object?>
        {
            ["schema_version"] = header.SchemaVersion, ["protocol_version"] = header.ProtocolVersion, ["completeness"] = "complete", ["finalization_origin"] = origin, ["acquisition_completeness"] = acquisitionCompleteness,
            ["initial_header_sha256"] = initialHeaderSha,
            ["frozen"] = new { header.PlanSha256, header.AnnotationSha256, header.RuntimeSha256, header.CorpusSha256 },
            ["builds"] = new { runner_assembly_sha256 = runnerSha, core_assembly_sha256 = coreSha }, ["provider_teardown_ticks"] = providerTeardownTicks, ["actual_backend"] = null,
            ["unavailable"] = header.SchemaVersion == 1 ? (object)new { actual_backend = "no_observed_backend_signal", load_request_ms = "no_public_load_boundary", stable_partial_ms = "unsupported_provider_signal" } : new { actual_backend = "no_observed_backend_signal", stable_partial_ms = "unsupported_provider_signal" },
            ["limitations"] = new[] { "manifest_declared_files_not_dependency_closure", "source_labels_not_build_attestation", "local_dacl_not_same_user_or_privileged_code_boundary", "provider_owned_text_trimming" },
            ["items"] = projectedItems
        };
        if (header.SchemaVersion is 2 or 3) evidenceValues["native_load_definition"] = new
        {
            definition = "native-load-request-to-validated-loaded-v1", clock = "TimeProvider.System.GetTimestamp",
            includes = new[] { "managed_serialization_ipc_scheduling", "native_file_verification_and_recognizer_creation_when_performed", "reply_transit_and_validation" },
            excludes = new[] { "host_startup_hello", "start_audio_transcription_teardown", "primer_acquisition" },
            limitations = new[] { "reuse_handshake_not_isolated_native_initialization", "preflight_hashing_can_warm_filesystem_cache", "not_os_cache_cold_warm", "no_memory_backend_inference", "independent_core_clock_epoch", "per_item_only_no_aggregate" }
        };
        if (header.SchemaVersion == 3) evidenceValues["owned_process_resource_definition"] = new
        {
            definition = "owned-direct-child-boundaries-v1", cpu_api = "GetProcessTimes", memory_api = "K32GetProcessMemoryInfo",
            clock = "TimeProvider.System.GetTimestamp", normalization = "one_core", descendants = false,
            limitations = new[] { "fixed_event_boundaries_not_periodic", "working_set_is_resident_ram", "private_commit_is_not_resident_ram",
                "boundary_maxima_not_transient_item_private_peaks", "peak_working_set_is_os_process_lifetime_including_prior_sessions_and_primer",
                "load_deltas_not_isolated_model_size", "preflight_hashing_can_warm_filesystem_cache", "not_os_cache_cold",
                "native_settlement_excludes_later_teardown", "no_primer_resource_record", "cli_wall_includes_exit_detection_delay",
                "cpu_memory_queries_have_separate_clock_brackets", "direct_child_not_job_tree", "no_resource_aggregates" }
        };
        var evidence = JsonSerializer.SerializeToUtf8Bytes(evidenceValues, Json);
        var finalHeader = new RunFinalHeader(header.SchemaVersion, header.ProtocolVersion, "complete", origin, acquisitionCompleteness, initialHeaderSha,
            RunPlanLoader.Hash(paired), RunPlanLoader.Hash(evidence), header);
        var finalHeaderBytes = JsonSerializer.SerializeToUtf8Bytes(finalHeader, Json);
        EnsureFinalBudget(_cap, _accounted, paired.Length, evidence.Length, finalHeaderBytes.Length);
        FinalizationCheckpointForTests?.Invoke("paired-run.json"); await WriteAtomicNewAsync("paired-run.json", paired, cancellationToken);
        FinalizationCheckpointForTests?.Invoke("evidence.json"); await WriteAtomicNewAsync("evidence.json", evidence, cancellationToken);
        FinalizationCheckpointForTests?.Invoke("run-final-header.json"); await WriteAtomicNewAsync("run-final-header.json", finalHeaderBytes, cancellationToken);
    }

    internal static async Task FinalizeRecoveredAsync(string runDirectory, CancellationToken cancellationToken, int? recordLimitForTests = null)
    {
        if (!OperatingSystem.IsWindows()) throw new PlanValidationException("windows_required");
        var directory = PathSafety.RequireAbsoluteLocal(runDirectory, true, "run_directory_invalid"); VerifyPrivateDirectory(directory);
        EnsureRecoveryLayout(directory);
        await using var headerLease = OpenRecoveryInput(Path.Combine(directory, "run-header.json"), 16L * 1024 * 1024, "header_size_invalid");
        var headerBytes = await ReadBoundedAsync(headerLease, 16L * 1024 * 1024, "header_size_invalid", cancellationToken).ConfigureAwait(false); using var headerDoc = StrictJson.Parse(headerBytes, 16, "header_schema_invalid");
        StrictJson.RequireObject(headerDoc.RootElement,"header_schema_invalid"); StrictJson.ExactKeys(headerDoc.RootElement,"header_schema_invalid","schema_version","protocol_version","plan_sha256","annotation_sha256","runtime_sha256","corpus_sha256","corpus_version","evaluation_split","postprocessing_sha256","machine_id","hardware_tier","pacing","model_sha256","quantization","requested_backend","clock","clock_resolution_ms","expected_ids","completeness","finalization_origin","actual_backend","load_request_ms","load_reason","stable_partial_ms","stable_partial_reason","runner_assembly_sha256","core_assembly_sha256","item_deadline_ms","teardown_deadline_ms","max_feed_lateness_ms","max_output_bytes","clock_frequency");
        var header = JsonSerializer.Deserialize<RunHeader>(headerBytes, Json) ?? throw new PlanValidationException("header_schema_invalid");
        ValidateRecoveredHeader(header); var headerSha=RunPlanLoader.Hash(headerBytes);
        await using var journalLease = OpenRecoveryInput(Path.Combine(directory, "journal.jsonl"), header.MaxOutputBytes, "output_cap_exceeded");
        var existingBytes = CheckedAdd(headerLease.Length, journalLease.Length, "output_cap_exceeded"); if (existingBytes > header.MaxOutputBytes) throw new PlanValidationException("output_cap_exceeded");
        var frozenJournalLength = journalLease.Length;
        var reader = new BoundedLineReader(journalLease); var records = new List<ItemMeasurement>(); long consumed = 0;
        while (true)
        {
            var remaining = header.MaxOutputBytes - headerLease.Length - consumed; var rowLimit = Math.Min(recordLimitForTests ?? 64 * 1024 * 1024, remaining);
            var line = await reader.ReadAsync(rowLimit, cancellationToken).ConfigureAwait(false); if (line is null) break; consumed = CheckedAdd(consumed, line.Value.ConsumedBytes, "output_cap_exceeded");
            if (line.Value.Bytes.Length == 0) continue;
            try
            {
                if (records.Count >= header.ExpectedIds.Count) throw new PlanValidationException("journal_population_invalid");
                using var itemDoc=StrictJson.Parse(line.Value.Bytes,16,"journal_schema_invalid"); StrictJson.RequireObject(itemDoc.RootElement,"journal_schema_invalid");
                string[] itemKeys = ["id","status","reason_code","text","speech_end_to_final_ms","session_id","provider_id","provider_elapsed_ms","total_samples","speech_end_sample","annotation_status","timing_eligibility","call_ticks","ready_ticks","acoustic_numerator_ticks","acoustic_denominator","file_numerator_ticks","file_denominator","input_exhausted_ticks","first_partial_ticks","final_ticks","settled_ticks","teardown_ticks","cleanup_status","frames","reused_recognizer","lifecycle_detail","header_sha256","pacing_summary"];
                StrictJson.ExactKeys(itemDoc.RootElement,"journal_schema_invalid",header.SchemaVersion == 3 ? [..itemKeys,"native_load","owned_process_resources"] : header.SchemaVersion == 2 ? [..itemKeys,"native_load"] : itemKeys);
                if (header.SchemaVersion is 2 or 3) NativeLoadEvidence.ValidateJson(itemDoc.RootElement.GetProperty("native_load"));
                if (header.SchemaVersion == 3) OwnedProcessResourceEvidence.ValidateJson(itemDoc.RootElement.GetProperty("owned_process_resources"));
                if(itemDoc.RootElement.GetProperty("frames").ValueKind==JsonValueKind.Array){var frames=itemDoc.RootElement.GetProperty("frames");if(frames.GetArrayLength()>22500)throw new PlanValidationException("journal_schema_invalid");foreach(var frame in frames.EnumerateArray()){StrictJson.RequireObject(frame,"journal_schema_invalid");StrictJson.ExactKeys(frame,"journal_schema_invalid","pull_ticks","target_ticks","release_ticks","next_pull_ticks","cumulative_samples");}}
                if(itemDoc.RootElement.GetProperty("pacing_summary").ValueKind==JsonValueKind.Object)StrictJson.ExactKeys(itemDoc.RootElement.GetProperty("pacing_summary"),"journal_schema_invalid","frame_count","sum_release_lateness_ticks","max_release_lateness_ticks","sum_backpressure_ticks","max_backpressure_ticks","clock_order_valid");
                var item = JsonSerializer.Deserialize<ItemMeasurement>(line.Value.Bytes, Json) ?? throw new JsonException(); ValidateRecoveredItem(item,headerSha); _ = ProjectItem(item, header.SchemaVersion); records.Add(item);
            }
            catch (PlanValidationException ex) when (ex.ReasonCode == "journal_schema_invalid" && !line.Value.Terminated && reader.EndOfStream && !HasCompleteJsonSyntax(line.Value.Bytes)) { break; }
            catch (PlanValidationException) { throw; }
            catch (JsonException) { throw new PlanValidationException("journal_schema_invalid"); }
        }
        if (journalLease.Length != frozenJournalLength || consumed != frozenJournalLength) throw new PlanValidationException("output_identity_changed");
        var expected = new HashSet<string>(header.ExpectedIds, StringComparer.Ordinal); var seen = new HashSet<string>(StringComparer.Ordinal);
        if (records.Any(x => !expected.Contains(x.Id) || !seen.Add(x.Id))) throw new PlanValidationException("journal_population_invalid");
        foreach (var id in header.ExpectedIds.Where(x => !seen.Contains(x))) records.Add(NotAttempted(id));
        records = header.ExpectedIds.Select(id => records.Single(x => x.Id == id)).ToList();
        await using var writer = new PrivateRunWriter(directory, header.MaxOutputBytes, existingBytes); writer._headerSha256 = headerSha; writer._version = header.SchemaVersion;
        await writer.FinalizeAsync(header, records, "recovered", header.RunnerAssemblySha256!, header.CoreAssemblySha256!, null, cancellationToken, acquisitionAborted: true);
    }

    internal static ItemMeasurement NotAttempted(string id) => new(Id: id, Status: "failure", ReasonCode: "not_attempted", Text: null,
        SpeechEndToFinalMs: null, SessionId: null, ProviderId: null, ProviderElapsedMs: null, TotalSamples: null, SpeechEndSample: null,
        AnnotationStatus: "unavailable", TimingEligibility: "unavailable", CallTicks: null, ReadyTicks: null, AcousticNumeratorTicks: null,
        AcousticDenominator: null, FileNumeratorTicks: null, FileDenominator: null, InputExhaustedTicks: null, FirstPartialTicks: null,
        FinalTicks: null, SettledTicks: null, TeardownTicks: null, CleanupStatus: "not_started", Frames: null);
    private static void ValidateRecoveredHeader(RunHeader h)
    {
        bool Label(string? value,int max)=>value is not null&&value.Length is >0&&value.Length<=max&&!value.Any(char.IsControl); bool Hash(string? value)=>value is not null&&System.Text.RegularExpressions.Regex.IsMatch(value,"^[0-9a-f]{64}$");
        if(!((h.SchemaVersion==1&&h.ProtocolVersion=="whisperdesk-asr-measure-v1"&&h.LoadReason=="no_public_load_boundary")||(h.SchemaVersion==2&&h.ProtocolVersion=="whisperdesk-asr-measure-v2"&&h.LoadReason=="per_item_native_load_observation")||(h.SchemaVersion==3&&h.ProtocolVersion=="whisperdesk-asr-measure-v3"&&h.LoadReason=="per_item_native_load_observation"))||h.Completeness!="incomplete"||h.FinalizationOrigin!="pending"||h.ActualBackend is not null||h.LoadRequestMs is not null||h.StablePartialMs is not null||h.StablePartialReason!="unsupported_provider_signal"||
            h.ExpectedIds.Count is <1 or >10000||h.ExpectedIds.Distinct(StringComparer.Ordinal).Count()!=h.ExpectedIds.Count||h.ExpectedIds.Any(x=>!Label(x,256))||!Hash(h.PlanSha256)||!Hash(h.AnnotationSha256)||!Hash(h.RuntimeSha256)||!Hash(h.CorpusSha256)||!Hash(h.PostprocessingSha256)||!Hash(h.ModelSha256)||!Hash(h.RunnerAssemblySha256)||!Hash(h.CoreAssemblySha256)||
            !Label(h.CorpusVersion,256)||!Label(h.EvaluationSplit,256)||!Label(h.MachineId,256)||!Label(h.HardwareTier,256)||!Label(h.Pacing,32760)||!Label(h.Quantization,128)||!Label(h.RequestedBackend,256)||!Label(h.Clock,256)||h.ClockFrequency<=0||h.ItemDeadlineMs is <1000 or >7200000||h.TeardownDeadlineMs is <100 or >10000||h.MaxOutputBytes is <16777216 or >2147483648||!decimal.TryParse(h.MaxFeedLatenessMs,System.Globalization.NumberStyles.AllowDecimalPoint,System.Globalization.CultureInfo.InvariantCulture,out var late)||late is <=0 or >1000) throw new PlanValidationException("header_schema_invalid");
    }
    private static void ValidateRecoveredItem(ItemMeasurement item,string headerSha)
    {
        if(item.Id.Length is <1 or >256||item.Id.Any(char.IsControl)||item.HeaderSha256!=headerSha||item.Status is not ("success" or "failure")||item.Frames?.Count>22500)throw new PlanValidationException("journal_schema_invalid");
        if(item.Status=="success"&&(item.Text is null||item.Text.Length>8*1024*1024||item.ReasonCode is not null)||item.Status=="failure"&&(item.Text is not null||item.SpeechEndToFinalMs is not null||string.IsNullOrEmpty(item.ReasonCode)))throw new PlanValidationException("journal_schema_invalid");
        if(item.SpeechEndToFinalMs is not null&&(!decimal.TryParse(item.SpeechEndToFinalMs,System.Globalization.NumberStyles.AllowDecimalPoint,System.Globalization.CultureInfo.InvariantCulture,out var timing)||timing<0))throw new PlanValidationException("journal_schema_invalid");
        var recomputed = PacingSummary.Create(item.Frames, item.ReadyTicks, item.InputExhaustedTicks);
        if (recomputed != item.PacingSummary) throw new PlanValidationException("journal_schema_invalid");
    }
    internal static void EnsureFinalBudget(long cap, long existingBytes, params int[] materialLengths)
    {
        if (cap < 0 || existingBytes < 0 || materialLengths.Any(x => x < 0)) throw new PlanValidationException("output_cap_exceeded");
        var total = (BigInteger)existingBytes + materialLengths.Aggregate(BigInteger.Zero, (sum, length) => sum + (BigInteger)length * 2);
        if (total > cap) throw new PlanValidationException("output_cap_exceeded");
    }
    internal static byte[] SerializeItem(ItemMeasurement item, int version) => JsonSerializer.SerializeToUtf8Bytes(ProjectItem(item, version), Json);
    private static Dictionary<string, JsonElement> ProjectItem(ItemMeasurement item, int version)
    {
        if (version is 1 or 2 && item.OwnedProcessResources is not null) throw new PlanValidationException("journal_schema_invalid");
        if (version == 1)
        {
            if (item.NativeLoad is not null) throw new PlanValidationException("journal_schema_invalid");
        }
        else if (version is 2 or 3)
        {
            item = item with { NativeLoad = item.NativeLoad ?? NativeLoadEvidence.Unavailable(item.SessionId is null ? "not_attempted" : "observation_missing") };
            NativeLoadEvidence.Validate(item.NativeLoad, item.SessionId, item.ReusedRecognizer, item.Status);
        }
        else throw new PlanValidationException("header_schema_invalid");
        if (version == 3)
        {
            item = item with { OwnedProcessResources = item.OwnedProcessResources ?? OwnedProcessResourceEvidence.Unavailable(item.SessionId is null ? "not_attempted" : "observation_missing") };
            OwnedProcessResourceEvidence.Validate(item.OwnedProcessResources, item);
        }
        var projection = JsonSerializer.SerializeToElement(item, Json).EnumerateObject().ToDictionary(x => x.Name, x => x.Value);
        if (version == 1) projection.Remove("native_load");
        if (version is 1 or 2) projection.Remove("owned_process_resources");
        return projection;
    }
    private void EnsureFinalOutputsAbsent(bool allowComplete) => EnsureFinalOutputsAbsent(DirectoryPath, allowComplete);
    private static void EnsureFinalOutputsAbsent(string directory, bool allowComplete)
    {
        var finals = new[] { "paired-run.json", "evidence.json", "run-final-header.json" };
        var pending = finals.Select(x => x + ".pending").ToArray();
        var finalExists = finals.Select(x => File.Exists(Path.Combine(directory, x)) || Directory.Exists(Path.Combine(directory, x))).ToArray();
        if (allowComplete && finalExists.All(x => x) && pending.All(x => !File.Exists(Path.Combine(directory, x)) && !Directory.Exists(Path.Combine(directory, x)))) throw new PlanValidationException("already_finalized");
        if (finalExists.Any(x => x) || pending.Any(x => File.Exists(Path.Combine(directory, x)) || Directory.Exists(Path.Combine(directory, x)))) throw new PlanValidationException("final_output_collision");
    }
    private static void EnsureRecoveryLayout(string directory)
    {
        EnsureFinalOutputsAbsent(directory, allowComplete: true);
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "run-header.json", "journal.jsonl", "scratch" };
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory, "*", SearchOption.TopDirectoryOnly))
        {
            var attributes = File.GetAttributes(entry); if ((attributes & FileAttributes.ReparsePoint) != 0) throw new PlanValidationException("output_reparse_invalid");
            if (!allowed.Contains(Path.GetFileName(entry))) throw new PlanValidationException("unexpected_output");
        }
        var scratch = Path.Combine(directory, "scratch");
        if (!Directory.Exists(scratch) || File.Exists(scratch)) throw new PlanValidationException("unexpected_output"); VerifyPrivateDirectory(scratch);
        if (Directory.EnumerateFileSystemEntries(scratch, "*", SearchOption.TopDirectoryOnly).Any()) throw new PlanValidationException("unexpected_output");
        if (!File.Exists(Path.Combine(directory, "run-header.json")) || !File.Exists(Path.Combine(directory, "journal.jsonl"))) throw new PlanValidationException("unexpected_output");
    }
    private static FileStream OpenRecoveryInput(string path, long maximumBytes, string reason)
    {
        PathSafety.RequireAbsoluteLocal(path, true, reason); var attributes = File.GetAttributes(path);
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) throw new PlanValidationException(reason);
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (!GetFileInformationByHandle(stream.SafeFileHandle, out var identity) || (identity.FileAttributes & 0x400) != 0 || stream.Length > maximumBytes)
        { stream.Dispose(); throw new PlanValidationException(reason); }
        return stream;
    }
    private static async Task<byte[]> ReadBoundedAsync(FileStream stream, long maximumBytes, string reason, CancellationToken cancellationToken)
    {
        if (stream.Length > maximumBytes || stream.Length > int.MaxValue) throw new PlanValidationException(reason);
        var bytes = new byte[(int)stream.Length]; stream.Position = 0; var offset = 0;
        while (offset < bytes.Length) { var read = await stream.ReadAsync(bytes.AsMemory(offset), cancellationToken).ConfigureAwait(false); if (read == 0) throw new PlanValidationException("output_identity_changed"); offset += read; }
        if (stream.Length != bytes.Length) throw new PlanValidationException("output_identity_changed"); return bytes;
    }
    private static long CheckedAdd(long left, long right, string reason)
    { try { return checked(left + right); } catch (OverflowException) { throw new PlanValidationException(reason); } }
    private static bool HasCompleteJsonSyntax(ReadOnlySpan<byte> bytes)
    {
        try
        {
            var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow, MaxDepth = 16 });
            while (reader.Read()) { }
            return true;
        }
        catch (JsonException) { return false; }
    }
    private static object? RawNumber(string? value) => value is null ? null : JsonSerializer.Deserialize<JsonElement>(value);
    private async Task WriteNewAsync(string name, byte[] bytes, CancellationToken cancellationToken)
    { if (_accounted + bytes.Length > _cap) throw new PlanValidationException("output_cap_exceeded"); await using var stream = OpenNew(name); await stream.WriteAsync(bytes, cancellationToken); await stream.FlushAsync(cancellationToken); _accounted += bytes.Length; }
    private async Task WriteAtomicNewAsync(string name, byte[] bytes, CancellationToken cancellationToken)
    {
        if (_accounted + bytes.Length * 2L > _cap) throw new PlanValidationException("output_cap_exceeded"); var pending = name + ".pending";
        await using (var stream = OpenNew(pending)) { await stream.WriteAsync(bytes, cancellationToken); await stream.FlushAsync(cancellationToken); }
        _accounted += bytes.Length; _directoryIdentity.Revalidate(); File.Move(Path.Combine(DirectoryPath, pending), Path.Combine(DirectoryPath, name), false); _accounted += bytes.Length;
    }
    private FileStream OpenNew(string name) { _directoryIdentity.Revalidate(); return new(Path.Combine(DirectoryPath, name), FileMode.CreateNew, FileAccess.Write, FileShare.Read, 4096, FileOptions.Asynchronous | FileOptions.WriteThrough); }
    public async ValueTask DisposeAsync() { if (_journal is not null) await _journal.DisposeAsync(); _journal = null; foreach(var identity in _scratchChildren.Values)identity.Dispose();_scratchChildren.Clear();_scratchIdentity.Dispose();_directoryIdentity.Dispose(); }

    private readonly record struct BoundedLine(byte[] Bytes, bool Terminated, long ConsumedBytes);
    private sealed class BoundedLineReader(FileStream stream)
    {
        private readonly byte[] _buffer = new byte[64 * 1024]; private int _offset, _count; private bool _end;
        internal bool EndOfStream => _end && _offset == _count;
        internal async ValueTask<BoundedLine?> ReadAsync(long maximumBytes, CancellationToken cancellationToken)
        {
            var writer = new ArrayBufferWriter<byte>(); long consumed = 0;
            while (true)
            {
                if (_offset == _count)
                {
                    _count = await stream.ReadAsync(_buffer, cancellationToken).ConfigureAwait(false); _offset = 0;
                    if (_count == 0) { _end = true; return writer.WrittenCount == 0 ? null : new(writer.WrittenSpan.ToArray(), false, consumed); }
                }
                var available = _buffer.AsSpan(_offset, _count - _offset); var newline = available.IndexOf((byte)'\n'); var take = newline >= 0 ? newline : available.Length;
                if ((BigInteger)writer.WrittenCount + take > maximumBytes) throw new PlanValidationException("journal_record_too_large");
                writer.Write(available[..take]); _offset += take; consumed += take;
                if (newline >= 0) { _offset++; consumed++; return new(writer.WrittenSpan.ToArray(), true, consumed); }
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static byte[] SecurityDescriptor()
    {
        using var identity = WindowsIdentity.GetCurrent(); var current = identity.User ?? throw new PlanValidationException("output_identity_unavailable");
        var security = new DirectorySecurity(); security.SetOwner(current); security.SetAccessRuleProtection(true, false);
        foreach (var principal in new[] { current, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) })
            security.AddAccessRule(new FileSystemAccessRule(principal, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        return security.GetSecurityDescriptorBinaryForm();
    }
    [SupportedOSPlatform("windows")]
    private static void CreatePrivateDirectory(string path)
    {
        var descriptor = SecurityDescriptor(); var pinned = GCHandle.Alloc(descriptor, GCHandleType.Pinned);
        try { var attributes = new SecurityAttributes { Length = (uint)Marshal.SizeOf<SecurityAttributes>(), SecurityDescriptor = pinned.AddrOfPinnedObject() }; if (!CreateDirectoryW(path, ref attributes)) throw new PlanValidationException(Marshal.GetLastWin32Error() == 183 ? "output_collision" : "output_create_failed"); }
        finally { pinned.Free(); }
    }
    [SupportedOSPlatform("windows")]
    internal static void VerifyPrivateDirectory(string path)
    {
        if (!OperatingSystem.IsWindows()) throw new PlanValidationException("windows_required");
        PathSafety.RequireAbsoluteLocal(path, true, "output_path_invalid"); using var identity = WindowsIdentity.GetCurrent(); var current = identity.User ?? throw new PlanValidationException("output_identity_unavailable");
        var security = FileSystemAclExtensions.GetAccessControl(new DirectoryInfo(path), AccessControlSections.Owner | AccessControlSections.Access);
        if (!current.Equals(security.GetOwner(typeof(SecurityIdentifier))) || !security.AreAccessRulesProtected) throw new PlanValidationException("output_acl_invalid");
        var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { current.Value, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null).Value };
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
        if (rules.Length != 2 || rules.Any(rule => rule.IsInherited || rule.AccessControlType != AccessControlType.Allow || rule.FileSystemRights != FileSystemRights.FullControl || rule.InheritanceFlags != (InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit) || rule.PropagationFlags != PropagationFlags.None || !expected.Remove(((SecurityIdentifier)rule.IdentityReference).Value)) || expected.Count != 0) throw new PlanValidationException("output_acl_invalid");
    }
    [StructLayout(LayoutKind.Sequential)] private struct SecurityAttributes { internal uint Length; internal nint SecurityDescriptor; internal int InheritHandle; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CreateDirectoryW(string path, ref SecurityAttributes attributes);

    private sealed class DirectoryIdentity : IDisposable
    {
        private readonly string _path; private readonly SafeFileHandle _handle; private readonly uint _volume,_high,_low;
        private DirectoryIdentity(string path,SafeFileHandle handle,ByHandleFileInformation info){_path=path;_handle=handle;_volume=info.VolumeSerialNumber;_high=info.FileIndexHigh;_low=info.FileIndexLow;}
        internal static DirectoryIdentity Open(string path)
        {
            var handle=CreateFileW(path,0x00020080,3,nint.Zero,3,0x02200000,nint.Zero);if(handle.IsInvalid){handle.Dispose();throw new PlanValidationException("output_identity_unavailable");}
            if(!GetFileInformationByHandle(handle,out var info)||(info.FileAttributes&0x400)!=0){handle.Dispose();throw new PlanValidationException("output_reparse_invalid");}return new(path,handle,info);
        }
        internal void Revalidate(){using var current=CreateFileW(_path,0x00020080,3,nint.Zero,3,0x02200000,nint.Zero);if(current.IsInvalid||!GetFileInformationByHandle(current,out var info)||info.VolumeSerialNumber!=_volume||info.FileIndexHigh!=_high||info.FileIndexLow!=_low||(info.FileAttributes&0x400)!=0)throw new PlanValidationException("output_identity_changed");}
        public void Dispose()=>_handle.Dispose();
    }
    [StructLayout(LayoutKind.Sequential)] private struct FileTimeNative{internal uint LowDateTime,HighDateTime;}
    [StructLayout(LayoutKind.Sequential)] private struct ByHandleFileInformation{internal uint FileAttributes;internal FileTimeNative CreationTime,LastAccessTime,LastWriteTime;internal uint VolumeSerialNumber,FileSizeHigh,FileSizeLow,NumberOfLinks,FileIndexHigh,FileIndexLow;}
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] private static extern SafeFileHandle CreateFileW(string path,uint desiredAccess,uint shareMode,nint securityAttributes,uint creationDisposition,uint flagsAndAttributes,nint templateFile);
    [DllImport("kernel32.dll",SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)] private static extern bool GetFileInformationByHandle(SafeFileHandle handle,out ByHandleFileInformation information);
}
