using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using WhisperDesk.Core;

[assembly: SupportedOSPlatform("windows")]

return await CompositionSmoke.RunAsync(args);

[SupportedOSPlatform("windows")]
internal static class CompositionSmoke
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    internal static async Task<int> RunAsync(string[] args)
    {
#if !WHISPERDESK_VAD_ENGINEERING_PREVIEW
        Console.Error.WriteLine("engineering-preview-api=omitted");
        return 2;
#else
        if (args.Length != 2 || args[0] is not ("missing-source" or "approved-source"))
            return Fail("usage: WhisperDesk.CompositionSmoke <missing-source|approved-source> <absolute-scenario-root>");
        if (!Path.IsPathFullyQualified(args[1])) return Fail("scenario-root-must-be-absolute");
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64) return Fail("process-architecture-is-not-x64");
        var processPath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(processPath) || !IsBelow(processPath, AppContext.BaseDirectory))
            return Fail("real-apphost-is-not-under-app-base");

        var scenario = args[0];
        var root = Path.GetFullPath(args[1]);
        var sessionDirectory = Path.Combine(root, "sessions");
        var runtimeParent = Path.Combine(root, "runtime");
        if (Directory.Exists(sessionDirectory) || Directory.Exists(runtimeParent))
            return Fail("scenario-output-must-start-absent");

        var source = new SyntheticRecorderSource();
        var provider = new DeterministicSyntheticProvider();
        var saved = new List<TranscriptRecord>();
        var firstChanceDiagnostics = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        EventHandler<FirstChanceExceptionEventArgs>? firstChanceHandler = null;
        if (scenario == "approved-source")
        {
            firstChanceHandler = (_, eventArgs) =>
            {
                if (firstChanceDiagnostics.Count >= 64) return;
                var method = eventArgs.Exception.TargetSite;
                var methodName = method is null
                    ? "unknown"
                    : $"{method.DeclaringType?.FullName ?? "unknown"}.{method.Name}";
                firstChanceDiagnostics.TryAdd($"{eventArgs.Exception.GetType().FullName}@{methodName}", 0);
            };
            AppDomain.CurrentDomain.FirstChanceException += firstChanceHandler;
        }
        var composition = NativeRecorderComposition.CreateEngineeringPreviewCurrentApplication(
            sessionDirectory,
            runtimeParent,
            () => source,
            (record, _) =>
            {
                saved.Add(record);
                return Task.CompletedTask;
            });
        try
        {
            Require(composition.VadAvailability.State == NativeVadAvailabilityState.NotPrepared, "factory-not-inert");
            Require(!Directory.Exists(sessionDirectory) && !Directory.Exists(runtimeParent), "factory-created-output");
            Require(source.Starts == 0 && provider.Calls == 0 && saved.Count == 0, "factory-started-work");
            Console.WriteLine($"scenario={scenario} inert=true apphost={Path.GetFileName(processPath)} architecture=x64");
            Directory.CreateDirectory(sessionDirectory);

            if (scenario == "missing-source")
            {
                Require(!Directory.Exists(Path.Combine(AppContext.BaseDirectory, "WhisperDesk.VadPreview")), "missing-source-is-present");
                await RunRecordingAsync(composition, source, provider, enabled: true, expectedStartVad: RecorderVadStatus.Unavailable, sequence: 1);
                Require(composition.VadAvailability.State == NativeVadAvailabilityState.Unavailable, "missing-source-availability");
                Require(!Directory.Exists(runtimeParent), "missing-source-wrote-runtime-fallback");
                Require(saved.Count == 1 && saved[0].Text == "synthetic transcript 1", "missing-source-save");
                Console.WriteLine("missing-source manual-fallback=true runtime-writes=false vad=Unavailable");
            }
            else
            {
                Require(Directory.Exists(Path.Combine(AppContext.BaseDirectory, "WhisperDesk.VadPreview")), "approved-source-is-missing");
                await RunRecordingAsync(composition, source, provider, enabled: false, expectedStartVad: RecorderVadStatus.Disabled, sequence: 1);
                Require(composition.VadAvailability.State == NativeVadAvailabilityState.NotPrepared, "disabled-recording-prepared-vad");
                Require(!Directory.Exists(runtimeParent), "disabled-recording-wrote-runtime");

                Directory.CreateDirectory(runtimeParent);
                await RunRecordingAsync(composition, source, provider, enabled: true, expectedStartVad: RecorderVadStatus.Active, sequence: 2);
                await Task.Delay(250);
                await RunRecordingAsync(composition, source, provider, enabled: true, expectedStartVad: RecorderVadStatus.Active, sequence: 3);
                Require(saved.Count == 3, "approved-source-save-count");
                Require(composition.VadAvailability.State == NativeVadAvailabilityState.Ready, "approved-source-not-ready");
                Console.WriteLine("approved-source disabled-inert=true enabled-1=Complete enabled-2=Complete same-composition=true");
            }

            composition.RequestShutdown();
            var shutdownTask = composition.ShutdownCompletion;
            composition.RequestShutdown();
            Require(ReferenceEquals(shutdownTask, composition.ShutdownCompletion), "shutdown-task-not-stable");
            var shutdown = await shutdownTask.WaitAsync(Limit);
            Require(shutdown.State == NativeRecorderShutdownState.Closed, "shutdown-not-closed");
            Require(composition.VadAvailability.State == NativeVadAvailabilityState.Closed, "availability-not-closed");
            var materializationArea = Path.Combine(runtimeParent, "vad-materialization");
            Require(!Directory.Exists(materializationArea) || !Directory.EnumerateFileSystemEntries(materializationArea).Any(),
                "materialization-not-exactly-cleaned");
            Require(!Directory.Exists(sessionDirectory) || !Directory.EnumerateFileSystemEntries(sessionDirectory).Any(),
                "session-artifacts-remain");
            Console.WriteLine($"shutdown=Closed materialization-empty=true source-starts={source.Starts} provider-calls={provider.Calls} saves={saved.Count}");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"failure={exception.GetType().Name}:{exception.Message}");
            foreach (var diagnostic in firstChanceDiagnostics.Keys.Order(StringComparer.Ordinal))
                Console.Error.WriteLine($"first-chance={diagnostic}");
            composition.RequestShutdown();
            try
            {
                var settled = await composition.ShutdownCompletion.WaitAsync(Limit);
                Console.Error.WriteLine($"failure-shutdown={settled.State}");
            }
            catch (Exception shutdownError)
            {
                Console.Error.WriteLine($"failure-shutdown={shutdownError.GetType().Name}:{shutdownError.Message}");
            }
            return 1;
        }
        finally
        {
            await composition.DisposeAsync();
            if (firstChanceHandler is not null)
                AppDomain.CurrentDomain.FirstChanceException -= firstChanceHandler;
        }
#endif
    }

#if WHISPERDESK_VAD_ENGINEERING_PREVIEW
    private static async Task RunRecordingAsync(
        NativeRecorderComposition composition,
        SyntheticRecorderSource source,
        DeterministicSyntheticProvider provider,
        bool enabled,
        RecorderVadStatus expectedStartVad,
        int sequence)
    {
        var request = new RecorderRequest(
            new("SyntheticCompositionSmoke", "deterministic", "none", new string('a', 64), "none", "none", 0, -1),
            "synthetic-no-device",
            "general",
            [],
            provider,
            vadOptions: enabled ? new RecorderVadOptions(enabled: true, autoStop: false) : RecorderVadOptions.Disabled,
            origin: RecordingOrigin.Manual);
        await composition.Coordinator.StartAsync(request).WaitAsync(Limit);
        var started = composition.Coordinator.Snapshot;
        Require(started.State == SessionState.Recording,
            $"recording-{sequence}-not-started actual-state={started.State} actual-vad={started.VadStatus} availability={composition.VadAvailability.State} message={started.Message ?? "none"}");
        Require(started.VadStatus == expectedStartVad,
            $"recording-{sequence}-unexpected-start-vad actual-vad={started.VadStatus} availability={composition.VadAvailability.State} message={started.Message ?? "none"}");

        var sampleCount = enabled ? 8192 : 1024;
        for (var offset = 0; offset < sampleCount; offset += 512)
        {
            var frame = new float[512];
            for (var index = 0; index < frame.Length; index++)
                frame[index] = (float)(0.2 * Math.Sin((offset + index) * 2 * Math.PI * 440 / 16000));
            source.Emit(frame);
            await Task.Yield();
        }
        await composition.Coordinator.StopAsync().WaitAsync(Limit);
        var snapshot = composition.Coordinator.Snapshot;
        Require(snapshot.State == SessionState.Completed, $"recording-{sequence}-not-completed");
        Require(snapshot.FinalText == $"synthetic transcript {sequence}", $"recording-{sequence}-transcript");
        Require(snapshot.AcceptedSamples == sampleCount, $"recording-{sequence}-sample-count");
        Require(snapshot.VadStatus == (enabled && expectedStartVad == RecorderVadStatus.Active
            ? RecorderVadStatus.Complete
            : expectedStartVad), $"recording-{sequence}-unexpected-terminal-vad");
        Console.WriteLine($"recording={sequence} enabled={enabled} start-vad={expectedStartVad} terminal-vad={snapshot.VadStatus} samples={sampleCount} state=Completed");
    }

    private static bool IsBelow(string path, string parent)
    {
        var fullPath = Path.GetFullPath(path);
        var fullParent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent));
        return fullPath.StartsWith(fullParent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
#endif

    private static int Fail(string message)
    {
        Console.Error.WriteLine(message);
        return 2;
    }
}

internal sealed class SyntheticRecorderSource : IRecorderSource
{
    private CaptureSamples? _capture;
    internal int Starts { get; private set; }

    public Task StartAsync(string selectedDevice, CaptureSamples samples, Action fault, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (selectedDevice != "synthetic-no-device") throw new InvalidOperationException("unexpected synthetic source selector");
        Starts++;
        _capture = samples;
        return Task.CompletedTask;
    }

    internal void Emit(float[] samples) => (_capture ?? throw new InvalidOperationException("synthetic source is not started"))(samples);
    public Task StopAsync() { _capture = null; return Task.CompletedTask; }
    public ValueTask DisposeAsync() { _capture = null; return ValueTask.CompletedTask; }
}

internal sealed class DeterministicSyntheticProvider : ITranscriptionProvider
{
    private int _calls;
    internal int Calls => Volatile.Read(ref _calls);
    public ProviderCapabilities Capabilities { get; } = new(
        "composition-smoke-synthetic", "composition-smoke-synthetic", ProviderDestination.Local,
        true, false, new HashSet<string> { "en" });

    public Task<TranscriptionResult> TranscribeAsync(TranscriptionRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!File.Exists(request.AudioPath) || new FileInfo(request.AudioPath).Length <= 44)
            throw new InvalidOperationException("synthetic capture artifact is unavailable");
        var sequence = Interlocked.Increment(ref _calls);
        return Task.FromResult(new TranscriptionResult(
            request.SessionId, $"synthetic transcript {sequence}", "composition-smoke-synthetic", 0));
    }
}
