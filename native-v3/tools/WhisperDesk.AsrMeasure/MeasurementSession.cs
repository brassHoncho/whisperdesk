using WhisperDesk.Core;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace WhisperDesk.AsrMeasure;

internal static class MeasurementProtocol
{
    internal static async Task<ItemMeasurement> StreamAsync(string id, Guid sessionId, IMeasureProvider provider, IAsyncEnumerable<ReadOnlyMemory<byte>> frames,
        long totalSamples, long? speechEndSample, string reviewStatus, IMeasureClock clock, decimal maxLatenessMs, CancellationToken cancellationToken, StreamingModel model)
    {
        var call = clock.GetTimestamp(); var paced = new PacedFrames(frames, clock, maxLatenessMs); string? finalText = null; long? final = null, firstPartial = null, settled = null; var sawFinal = false; string? failure = null; var events = 0;
        try
        {
            await foreach (var revision in provider.StreamAsync(new(sessionId, model), paced.Frames(cancellationToken), cancellationToken).WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                var observed = clock.GetTimestamp(); events++; if (events > 22_500 || revision.Text.Length > 8 * 1024 * 1024) { failure = "output_limit_exceeded"; break; }
                if (revision.SessionId != sessionId) { failure = "session_mismatch"; break; }
                if (sawFinal) { failure = revision.IsFinal ? "duplicate_final" : "revision_after_final"; break; }
                if (revision.IsFinal) { sawFinal = true; final = observed; finalText = revision.Text; }
                else firstPartial ??= observed;
            }
            settled = clock.GetTimestamp();
        }
        catch (OperationCanceledException) { failure = "cancelled"; settled = clock.GetTimestamp(); }
        catch { failure = "provider_settlement_failed"; settled = clock.GetTimestamp(); }
        if (failure is null && !sawFinal) failure = "final_missing";
        if (failure is null && (paced.InputExhaustedTicks is null || final < paced.InputExhaustedTicks)) failure = "final_before_input_exhaustion";
        if (speechEndSample is > 0 && speechEndSample > totalSamples) failure = "annotation_out_of_range";
        var origin = paced.ReadyTicks; string? acousticNumerator = null, fileNumerator = null; const long denominator = 16_000;
        if (origin is not null)
        {
            acousticNumerator = speechEndSample is null ? null : ((BigInteger)origin.Value * denominator + (BigInteger)speechEndSample.Value * clock.Frequency).ToString(System.Globalization.CultureInfo.InvariantCulture);
            fileNumerator = ((BigInteger)origin.Value * denominator + (BigInteger)totalSamples * clock.Frequency).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        string? timing = null; string eligibility;
        if (failure is not null) eligibility = failure;
        else if (speechEndSample is null) eligibility = "annotation_missing";
        else if (reviewStatus != "reviewed") eligibility = "annotation_unreviewed";
        else if (!paced.TimingEligible) eligibility = paced.ClockOrderValid ? "feed_lateness_exceeded" : "clock_order_invalid";
        else if (origin is null || final is null || settled < final || paced.InputExhaustedTicks < origin) eligibility = "clock_order_invalid";
        else
        {
            var numerator = ((BigInteger)(final.Value - origin.Value) * denominator) - (BigInteger)speechEndSample.Value * clock.Frequency;
            timing = ExactTime.RationalMilliseconds(numerator, (BigInteger)denominator * clock.Frequency, out var reason); eligibility = reason ?? "eligible";
        }
        var status = failure is null ? "success" : "failure";
        return new(Id: id, Status: status, ReasonCode: failure, Text: status == "success" ? finalText : null,
            SpeechEndToFinalMs: status == "success" ? timing : null, SessionId: sessionId, ProviderId: provider.Capabilities.Id, ProviderElapsedMs: null,
            TotalSamples: totalSamples, SpeechEndSample: speechEndSample, AnnotationStatus: reviewStatus, TimingEligibility: eligibility,
            CallTicks: call, ReadyTicks: origin, AcousticNumeratorTicks: acousticNumerator, AcousticDenominator: acousticNumerator is null ? null : denominator,
            FileNumeratorTicks: fileNumerator, FileDenominator: fileNumerator is null ? null : denominator, InputExhaustedTicks: paced.InputExhaustedTicks,
            FirstPartialTicks: firstPartial, FinalTicks: final, SettledTicks: settled, TeardownTicks: null, CleanupStatus: "pending", Frames: paced.Observations,
            PacingSummary: paced.Summary);
    }
}

internal sealed class MeasurementRunner(IMeasureProviderFactory factory, IMeasureClock clock)
{
    private static readonly string PostprocessingSha256 = RunPlanLoader.Hash(Encoding.UTF8.GetBytes("whisperdesk-asr-measure/identity-provider-text-v1"));

    internal async Task<int> RunAsync(ValidatedPlan validated, PrivateRunWriter writer, CancellationToken cancellationToken)
    {
        PayloadLease? payload = null; IMeasureProvider? warmProvider = null; var retain = false; long? providerTeardownTicks = null; var rows = new List<ItemMeasurement>();
        try
        {
            payload = await PayloadLease.AcquireAsync(validated, cancellationToken).ConfigureAwait(false);
            var header = BuildHeader(validated, clock) with { RunnerAssemblySha256=payload.RunnerAssemblySha256, CoreAssemblySha256=payload.CoreAssemblySha256 }; await writer.InitializeAsync(header, cancellationToken).ConfigureAwait(false);
            if (validated.Plan.Lifetime == "reused-recognizer-v1")
            {
                warmProvider = factory.Create(validated.Plan, writer.ScratchDirectory); DemandCapabilities(warmProvider, streaming: true);
                var primer = await CorpusInput.OpenAbsoluteAsync(validated.Plan.Primer!.AudioPath, validated.Plan.Primer.Sha256, cancellationToken).ConfigureAwait(false);
                var primerId = Guid.NewGuid(); ItemMeasurement primerResult;
                try { primerResult = await RunBoundedAsync(token => MeasurementProtocol.StreamAsync("primer", primerId, warmProvider, primer.Wav.Frames(token), primer.TotalSamples, null, "primer", clock, validated.Plan.Limits.MaxFeedLatenessMs, token, SelectedModel(validated.Plan)), validated.Plan.Limits, cancellationToken).ConfigureAwait(false); }
                catch (UnsettledProviderException ex) { retain=true; PendingOwnership.Retain(ex.Pending,warmProvider,primer,payload,writer); return 1; }
                finally { if (!retain) await primer.DisposeAsync().ConfigureAwait(false); }
                primerResult = CaptureAfterSettlement(primerResult, primerId, warmProvider, true, false);
                if (primerResult.Status != "success") throw new PlanValidationException("warm_primer_failed");
            }

            var annotations = validated.Annotations.Items.ToDictionary(x => x.Id, StringComparer.Ordinal); var abort = false;
            foreach (var record in validated.Corpus)
            {
                if (abort || cancellationToken.IsCancellationRequested) { var missing = PrivateRunWriter.NotAttempted(record.Id); rows.Add(missing); await writer.AppendAsync(missing, CancellationToken.None); continue; }
                IMeasureProvider? provider = warmProvider; CorpusInput? input = null; string? scratch = null; Guid? session = null; ItemMeasurement item = PrivateRunWriter.NotAttempted(record.Id);
                try
                {
                    input = await CorpusInput.OpenAsync(validated, record, cancellationToken).ConfigureAwait(false);
                    var annotation = annotations[record.Id]; if (annotation.SpeechEndSample > input.TotalSamples) throw new PlanValidationException("annotation_out_of_range");
                    if (provider is null)
                    {
                        scratch = validated.Plan.Adapter == "native-streaming" ? null : writer.CreateScratchChild();
                        provider = factory.Create(validated.Plan, scratch ?? writer.ScratchDirectory); DemandCapabilities(provider, validated.Plan.Mode == "streamed-realtime-v1");
                    }
                    session = Guid.NewGuid();
                    if (validated.Plan.Mode == "streamed-realtime-v1")
                        item = await RunBoundedAsync(token => MeasurementProtocol.StreamAsync(record.Id, session.Value, provider, input.Wav.Frames(token), input.TotalSamples, annotation.SpeechEndSample, annotation.ReviewStatus, clock, validated.Plan.Limits.MaxFeedLatenessMs, token, SelectedModel(validated.Plan)), validated.Plan.Limits, cancellationToken).ConfigureAwait(false);
                    else item = await RunBoundedAsync(token => FileItemAsync(record.Id, session.Value, provider, input, annotation, clock, token), validated.Plan.Limits, cancellationToken).ConfigureAwait(false);
                    if (validated.Plan.Lifetime == "reused-recognizer-v1" && item.Status != "success") abort = true;
                }
                catch (UnsettledProviderException ex)
                {
                    retain = true; PendingOwnership.Retain(ex.Pending, provider, input, payload, writer); item = PrivateRunWriter.NotAttempted(record.Id) with { ReasonCode = "deadline_unsettled" }; abort = true;
                }
                catch (OperationCanceledException) { item = PrivateRunWriter.NotAttempted(record.Id) with { ReasonCode = "cancelled" }; abort = true; }
                catch (PlanValidationException ex) { item = PrivateRunWriter.NotAttempted(record.Id) with { ReasonCode = ex.ReasonCode }; if (validated.Plan.Lifetime == "reused-recognizer-v1") abort = true; }
                catch (TranscriptionException ex) { item = PrivateRunWriter.NotAttempted(record.Id) with { ReasonCode = Map(ex.Code) }; if (validated.Plan.Lifetime == "reused-recognizer-v1") abort = true; }
                catch { item = PrivateRunWriter.NotAttempted(record.Id) with { ReasonCode = "provider_failed" }; if (validated.Plan.Lifetime == "reused-recognizer-v1") abort = true; }
                finally
                {
                    if (!retain)
                    {
                        if (session is { } invoked && provider is not null)
                        {
                            item = CaptureAfterSettlement(item, invoked, provider, validated.Plan.Adapter == "native-streaming", validated.Plan.Lifetime == "reused-recognizer-v1")
                                with { LifecycleDetail = MeasureProviderFactory.Describe(validated.Plan).LifecycleDetail };
                            if (validated.Plan.Lifetime == "reused-recognizer-v1" && item.Status != "success") abort = true;
                        }
                        if (provider is not null && warmProvider is null)
                        {
                            try { await DisposeBoundedAsync(provider, validated.Plan.Limits.TeardownDeadlineMs).ConfigureAwait(false); providerTeardownTicks = clock.GetTimestamp(); item = item with { TeardownTicks = providerTeardownTicks }; }
                            catch (UnsettledProviderException ex) { retain=true; abort=true; item=Fail(item,"teardown_unconfirmed"); PendingOwnership.Retain(ex.Pending,provider,input,payload,writer); }
                            catch { abort=true; item=Fail(item,"teardown_failed"); }
                        }
                        if (input is not null && !retain) await input.DisposeAsync().ConfigureAwait(false);
                    }
                }
                if (scratch is not null && !retain)
                {
                    var cleanup=writer.CompleteScratchChild(scratch);if(cleanup!="confirmed"){item=Fail(item,cleanup);abort=true;}
                }
                item = item with { CleanupStatus = abort && item.Status == "failure" ? "failed_or_unknown" : "confirmed" };
                rows.Add(item); await writer.AppendAsync(item, CancellationToken.None).ConfigureAwait(false);
            }
            if (retain) return 1;
            if (warmProvider is not null)
            {
                try { await DisposeBoundedAsync(warmProvider, validated.Plan.Limits.TeardownDeadlineMs).ConfigureAwait(false); providerTeardownTicks = clock.GetTimestamp(); warmProvider = null; }
                catch (UnsettledProviderException ex) { retain=true; PendingOwnership.Retain(ex.Pending,warmProvider,payload,writer); return 1; }
            }
            await writer.FinalizeAsync(header, rows, "live", payload.RunnerAssemblySha256, payload.CoreAssemblySha256, providerTeardownTicks, CancellationToken.None).ConfigureAwait(false);
            return rows.All(x => x.Status == "success") ? 0 : 1;
        }
        finally
        {
            if (!retain)
            {
                if (warmProvider is not null)
                {
                    try { await DisposeBoundedAsync(warmProvider, validated.Plan.Limits.TeardownDeadlineMs).ConfigureAwait(false); }
                    catch (UnsettledProviderException ex) { retain = true; PendingOwnership.Retain(ex.Pending, warmProvider, payload, writer); }
                    catch { retain = true; PendingOwnership.Retain(warmProvider, payload, writer); }
                }
                if (!retain)
                {
                    if (payload is not null) await payload.DisposeAsync().ConfigureAwait(false);
                    await writer.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
    }

    internal static RunHeader BuildHeader(ValidatedPlan v, IMeasureClock clock)
    {
        var p = v.Plan; var pacing = p.Mode == "file-batch-v1" ? "file-batch-v1/fresh-request-v1" :
            $"streamed-realtime-v1/frame1280/absolute-frame-end-ceiling-v1/lateness={p.Limits.MaxFeedLatenessMs.ToString(System.Globalization.CultureInfo.InvariantCulture)}ms/annotations={p.Annotations.Sha256}/lifetime={p.Lifetime}/primer={p.Primer?.Sha256 ?? "none"}";
        var resolution = p.Mode == "streamed-realtime-v1" ? ExactTime.Milliseconds(1, clock.Frequency, out _) : null;
        var requested = p.Adapter == "native-streaming" ? $"native-device-{p.Provider.Device.ToString(System.Globalization.CultureInfo.InvariantCulture)}" : "cpu";
        var syntheticHash=new string('0',64);
        return new(3, "whisperdesk-asr-measure-v3", v.PlanSha256, p.Annotations.Sha256, p.Runtime.ManifestSha256, p.Corpus.Sha256, p.Corpus.Version, p.Corpus.EvaluationSplit,
            PostprocessingSha256, p.Machine.Id, p.Machine.HardwareTier, pacing, p.Model.Sha256, p.Model.Quantization, requested, "Stopwatch.GetTimestamp", resolution, v.Corpus.Select(x => x.Id).ToArray(),
            LoadReason:"per_item_native_load_observation",RunnerAssemblySha256:syntheticHash,CoreAssemblySha256:syntheticHash,ItemDeadlineMs:p.Limits.ItemDeadlineMs,TeardownDeadlineMs:p.Limits.TeardownDeadlineMs,MaxFeedLatenessMs:p.Limits.MaxFeedLatenessMs.ToString(System.Globalization.CultureInfo.InvariantCulture),MaxOutputBytes:p.Limits.MaxOutputBytes,ClockFrequency:clock.Frequency);
    }
    private static StreamingModel SelectedModel(ParsedPlan plan) => new(plan.Model.Path, plan.Model.Sha256, plan.Model.Bytes, plan.Provider.Device);
    // Only call once invocation has settled; copied immutable diagnostics survive provider disposal.
    internal static ItemMeasurement CaptureAfterSettlement(ItemMeasurement item, Guid session, IMeasureProvider provider, bool native, bool expectedReuse)
    {
        item = item with { SessionId = session };
        if (!native)
        {
            var cliLoad = NativeLoadEvidence.Unavailable("unsupported_provider_signal");
            return item with { NativeLoad = cliLoad, OwnedProcessResources = OwnedProcessResourceEvidence.Capture(provider.ResourceObservation, session, false, cliLoad) };
        }
        var metadata = provider.Metadata; var observation = provider.LoadObservation;
        var correlated = metadata?.SessionId == session;
        var evidence = NativeLoadEvidence.Capture(observation, session);
        if (item.Status == "success")
        {
            if (!correlated) item = Fail(item, "native_metadata_session_mismatch");
            else if (metadata!.ReusedRecognizer != expectedReuse) item = Fail(item, "recognizer_reuse_mismatch");
        }
        if (correlated && evidence.Observation?.ReusedRecognizer is { } reused && reused != metadata!.ReusedRecognizer)
        {
            if (item.Status == "success") item = Fail(item, "native_load_reuse_mismatch");
            evidence = NativeLoadEvidence.Unavailable("observation_reuse_mismatch");
        }
        return item with { ReusedRecognizer = correlated ? metadata!.ReusedRecognizer : null, NativeLoad = evidence,
            OwnedProcessResources = OwnedProcessResourceEvidence.Capture(provider.ResourceObservation, session, true, evidence) };
    }
    private static async Task<ItemMeasurement> FileItemAsync(string id, Guid session, IMeasureProvider provider, CorpusInput input, AnnotationRecord annotation, IMeasureClock clock, CancellationToken token)
    {
        var call = clock.GetTimestamp(); var result = await provider.TranscribeAsync(new(session, input.Path, "en", null), token).ConfigureAwait(false); var settled = clock.GetTimestamp();
        if (result.SessionId != session || result.ProviderId != provider.Capabilities.Id) return PrivateRunWriter.NotAttempted(id) with { ReasonCode = "result_identity_mismatch" };
        if (result.Text.Length > 8 * 1024 * 1024) return PrivateRunWriter.NotAttempted(id) with { ReasonCode = "output_limit_exceeded" };
        return new(Id:id, Status:"success", ReasonCode:null, Text:result.Text, SpeechEndToFinalMs:null, SessionId:session, ProviderId:result.ProviderId, ProviderElapsedMs:result.ElapsedMs,
            TotalSamples:input.TotalSamples, SpeechEndSample:annotation.SpeechEndSample, AnnotationStatus:annotation.ReviewStatus, TimingEligibility:"file_mode_unavailable", CallTicks:call, ReadyTicks:null,
            AcousticNumeratorTicks:null, AcousticDenominator:null, FileNumeratorTicks:null, FileDenominator:null, InputExhaustedTicks:null, FirstPartialTicks:null, FinalTicks:null, SettledTicks:settled,
            TeardownTicks:null, CleanupStatus:"pending", Frames:null);
    }
    private static void DemandCapabilities(IMeasureProvider provider, bool streaming)
    {
        var c = provider.Capabilities; if (c.Destination != ProviderDestination.Local || !c.Languages.Contains("en") || (streaming && !c.SupportsStreaming)) throw new PlanValidationException("provider_capabilities_invalid");
    }
    private static ItemMeasurement Fail(ItemMeasurement item, string reason) => item with { Status="failure", ReasonCode=reason, Text=null, SpeechEndToFinalMs=null, TimingEligibility=reason };
    private static string Map(TranscriptionErrorCode code) => code switch { TranscriptionErrorCode.ModelMissing => "model_missing", TranscriptionErrorCode.ModelHashMismatch => "model_hash_mismatch", TranscriptionErrorCode.RuntimeMissing => "runtime_missing", TranscriptionErrorCode.AudioInvalid => "audio_invalid", TranscriptionErrorCode.Cancelled => "cancelled", TranscriptionErrorCode.PrivacyDenied => "privacy_denied", _ => "provider_failed" };
    private static async Task<T> RunBoundedAsync<T>(Func<CancellationToken, Task<T>> action, LimitSelection limits, CancellationToken outer)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(outer);
        var token = cancellation.Token;
        var deadline = Task.Delay(limits.ItemDeadlineMs, outer);
        // Own the whole invocation, including a synchronous provider/query prefix.
        // The unwrapped task is also the work retained if cancellation cannot settle it.
        var task = Task.Run(() => action(token), CancellationToken.None);
        if (await Task.WhenAny(task, deadline).ConfigureAwait(false) == task) return await task.ConfigureAwait(false); await cancellation.CancelAsync().ConfigureAwait(false);
        if (await Task.WhenAny(task, Task.Delay(limits.TeardownDeadlineMs)).ConfigureAwait(false) != task) throw new UnsettledProviderException(task);
        try { _ = await task.ConfigureAwait(false); } catch { }
        throw new PlanValidationException(outer.IsCancellationRequested ? "cancelled" : "item_deadline_exceeded");
    }
    private static async Task DisposeBoundedAsync(IMeasureProvider provider, int deadlineMs)
    {
        var deadline = Task.Delay(deadlineMs);
        var task = Task.Run(async () => await provider.DisposeAsync().ConfigureAwait(false));
        if (await Task.WhenAny(task, deadline).ConfigureAwait(false) != task) throw new UnsettledProviderException(task);
        await task.ConfigureAwait(false);
    }
}

internal sealed class UnsettledProviderException(Task pending) : Exception { internal Task Pending { get; } = pending; }
internal static class PendingOwnership
{
    private static readonly List<object?> Retained = [];
    internal static void Retain(params object?[] values) { lock (Retained) Retained.AddRange(values); }
}
