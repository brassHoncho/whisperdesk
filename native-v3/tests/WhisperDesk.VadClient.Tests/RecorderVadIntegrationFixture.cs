using System.Runtime.CompilerServices;
using System.Reflection;
using WhisperDesk.Core;

namespace WhisperDesk.VadClient.Tests;

internal sealed class RecorderVadIntegrationFixture : IDisposable
{
    internal static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    internal readonly string Directory;
    internal readonly RecorderSource Source = new();
    internal readonly RecorderProvider Provider = new();
    internal int Saves;

    internal RecorderVadIntegrationFixture(string? directory = null)
    {
        Directory = directory ?? Path.Combine(Path.GetTempPath(), "WhisperDeskRecorderVad", Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(Directory);
    }

    internal LiveRecorderCoordinator Create(
        IsolatedVadClient? client,
        Func<Guid, CancellationToken, Task<CaptureSpool>>? createSpool = null)
        => new(
            Directory,
            () => Source,
            (_, _) => { Saves++; return Task.CompletedTask; },
            createSpool ?? ((id, token) => CaptureSpool.CreateAsync(id, Directory, cancellationToken: token)),
            client);

    internal RecorderRequest Request(
        RecorderVadOptions? options = null,
        RecordingOrigin origin = RecordingOrigin.Manual,
        bool streaming = false) =>
        new(
            new("NemoNative", "cli", "model", new string('a', 64), "host", "runtime", 123, -1),
            "selected-mic",
            "general",
            [],
            Provider,
            streaming ? Provider : null,
            options,
            origin);

    internal static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var deadline = new CancellationTokenSource(Limit);
        while (!condition()) await Task.Delay(1, deadline.Token);
    }

    internal static RecorderOperationObservation? ObserveCurrentOperation(LiveRecorderCoordinator recorder)
    {
        var coordinatorType = typeof(LiveRecorderCoordinator);
        var gate = coordinatorType.GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(recorder)!;
        lock (gate)
        {
            var operation = coordinatorType.GetField("_operation", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(recorder);
            if (operation is null) return null;
            var operationType = operation.GetType();
            return new RecorderOperationObservation(
                (Guid)operationType.GetField("RecordingId", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(operation)!,
                (bool)operationType.GetField("RetainNoSpeechAudio", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(operation)!,
                (CaptureResult?)operationType.GetField("Capture", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(operation),
                (RecordingVadSession?)operationType.GetField("Vad", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(operation));
        }
    }

    internal static T WithCoordinatorGate<T>(LiveRecorderCoordinator recorder, Func<T> action)
    {
        var gate = typeof(LiveRecorderCoordinator)
            .GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(recorder)!;
        Monitor.Enter(gate);
        try { return action(); }
        finally { Monitor.Exit(gate); }
    }

    public void Dispose()
    {
        foreach (var file in System.IO.Directory.GetFiles(Directory)) File.Delete(file);
        System.IO.Directory.Delete(Directory);
    }
}

internal sealed record RecorderOperationObservation(
    Guid RecordingId,
    bool RetainNoSpeechAudio,
    CaptureResult? Capture,
    RecordingVadSession? Vad);

internal sealed class RecorderSource : IRecorderSource
{
    private CaptureSamples? _samples;
    private Action? _fault;
    internal int Starts;
    internal int Stops;
    internal int Disposes;
    internal bool FailStart;
    internal bool FailStop;
    internal bool FailDispose;
    internal bool FaultOnDispose;

    public Task StartAsync(string selectedDevice, CaptureSamples samples, Action fault, CancellationToken cancellationToken)
    {
        Starts++;
        _samples = samples;
        _fault = fault;
        if (FailStart) throw new IOException("private source start failure");
        return Task.CompletedTask;
    }

    internal void Emit(float[] samples) => _samples!(samples);
    internal void Fault() => _fault!();
    public Task StopAsync()
    {
        Stops++;
        if (FailStop) throw new IOException("private source stop failure");
        return Task.CompletedTask;
    }
    public ValueTask DisposeAsync()
    {
        Disposes++;
        if (FaultOnDispose) _fault!();
        if (FailDispose) throw new IOException("private source dispose failure");
        return ValueTask.CompletedTask;
    }
}

internal sealed class RecorderProvider : ITranscriptionProvider, IStreamingTranscriptionProvider
{
    internal int FileCalls;
    internal int StreamCalls;
    internal int StreamBytes;
    internal byte[]? StreamPcmBytes;
    internal byte[]? FilePcmBytes;
    internal bool FailStream;
    internal string Text = "ordinary transcript";
    internal TaskCompletionSource? FileEntered;
    internal TaskCompletionSource? ReleaseFile;
    internal TaskCompletionSource? StreamDrained;
    internal TaskCompletionSource? FinalWaitEntered;
    internal TaskCompletionSource? ReleaseFinal;

    public ProviderCapabilities Capabilities { get; } = new(
        "recorder-test", "recorder-test", ProviderDestination.Local, true, false, new HashSet<string> { "en" });

    public async Task<TranscriptionResult> TranscribeAsync(TranscriptionRequest request, CancellationToken token)
    {
        FileCalls++;
        await using var wav = CanonicalWav.Open(request.AudioPath);
        using var pcm = new MemoryStream();
        await foreach (var frame in wav.Frames(token)) await pcm.WriteAsync(frame, token);
        FilePcmBytes = pcm.ToArray();
        FileEntered?.TrySetResult();
        if (ReleaseFile is not null) await ReleaseFile.Task.WaitAsync(token);
        return new TranscriptionResult(request.SessionId, Text, "recorder-test", 0);
    }

    public async IAsyncEnumerable<StreamingRevision> StreamAsync(
        StreamingRequest request,
        IAsyncEnumerable<ReadOnlyMemory<byte>> frames,
        [EnumeratorCancellation] CancellationToken token = default)
    {
        StreamCalls++;
        using var pcm = new MemoryStream();
        await foreach (var frame in frames.WithCancellation(token))
        {
            StreamBytes += frame.Length;
            await pcm.WriteAsync(frame, token);
        }
        StreamPcmBytes = pcm.ToArray();
        StreamDrained?.TrySetResult();
        if (ReleaseFinal is not null)
        {
            FinalWaitEntered?.TrySetResult();
            await ReleaseFinal.Task.WaitAsync(token);
        }
        if (FailStream) throw new IOException("private streaming failure");
        yield return new StreamingRevision(request.SessionId, Text, true);
    }
}
