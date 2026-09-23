using Windows.Devices.Enumeration;
using Windows.Media;
using Windows.Media.Audio;
using Windows.Media.Capture;
using Windows.Media.Devices;
using Windows.Media.MediaProperties;
using Windows.Media.Render;
using Windows.Foundation;
using WhisperDesk.Core;

namespace WhisperDesk.Windows;

public sealed record MicrophoneChoice(string Id, string Name);

/// <summary>One selected input, one frame output, no device/speaker output node.</summary>
public sealed class AudioGraphRecorderSource : IRecorderSource
{
    internal AudioGraphCallbackState CallbackState { get; } = new();
    private AudioGraph? _graph;
    private AudioDeviceInputNode? _input;
    private AudioFrameOutputNode? _output;
    private DeviceWatcher? _watcher;
    private CaptureSamples? _samples;
    private string? _device;
    private bool _teardownFailed;

    public static async Task<IReadOnlyList<MicrophoneChoice>> ListAsync() =>
        (await DeviceInformation.FindAllAsync(MediaDevice.GetAudioCaptureSelector())).Select(x => new MicrophoneChoice(x.Id, x.Name)).ToArray();

    public async Task StartAsync(string selectedDevice, CaptureSamples samples, Action fault, CancellationToken cancellationToken)
    {
        _samples = samples; _device = selectedDevice;
        CallbackState.Monitor(fault);
        if (string.IsNullOrWhiteSpace(selectedDevice)) throw Unavailable();
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var devices = await DeviceInformation.FindAllAsync(MediaDevice.GetAudioCaptureSelector());
            cancellationToken.ThrowIfCancellationRequested();
            var device = devices.FirstOrDefault(x => x.Id == selectedDevice && x.IsEnabled) ?? throw Unavailable();
            var encoding = AudioEncodingProperties.CreatePcm(16000, 1, 32);
            encoding.Subtype = MediaEncodingSubtypes.Float;
            var result = await AudioGraph.CreateAsync(new AudioGraphSettings(AudioRenderCategory.Speech)
            {
                EncodingProperties = encoding,
                QuantumSizeSelectionMode = QuantumSizeSelectionMode.ClosestToDesired,
                DesiredSamplesPerQuantum = 1280
            });
            _graph = result.Graph; // acquire before cancellation check: late native resources still have an owner
            cancellationToken.ThrowIfCancellationRequested();
            if (result.Status != AudioGraphCreationStatus.Success || _graph is null) throw Unavailable();
            Verify(_graph.EncodingProperties);
            CreateAudioDeviceInputNodeResult inputResult;
            try { inputResult = await _graph.CreateDeviceInputNodeAsync(MediaCategory.Speech, encoding, device); }
            catch (Exception error)
            { throw AudioGraphMicrophoneFailure.FromInputFailure(AudioDeviceNodeCreationStatus.UnknownFailure, error); }
            _input = inputResult.DeviceInputNode;
            cancellationToken.ThrowIfCancellationRequested();
            if (inputResult.Status != AudioDeviceNodeCreationStatus.Success || _input is null)
                throw AudioGraphMicrophoneFailure.FromInputFailure(inputResult.Status);
            Verify(_input.EncodingProperties);
            _output = _graph.CreateFrameOutputNode(encoding); Verify(_output.EncodingProperties);
            _input.AddOutgoingConnection(_output);
            _graph.QuantumStarted += QuantumStarted;
            _graph.UnrecoverableErrorOccurred += UnrecoverableError;
            _watcher = DeviceInformation.CreateWatcher(MediaDevice.GetAudioCaptureSelector());
            _watcher.Removed += DeviceRemoved;
            _watcher.Updated += DeviceUpdated;
            _watcher.Start();
            cancellationToken.ThrowIfCancellationRequested();
            CallbackState.OpenFrameAdmission();
            _graph.Start();
        }
        catch (Exception error)
        {
            try { await DisposeAsync(); }
            catch { _teardownFailed = true; }
            if (cancellationToken.IsCancellationRequested) throw new OperationCanceledException(cancellationToken);
            if (error is TranscriptionException { Code: TranscriptionErrorCode.MicrophoneAccessDenied }) throw;
            throw Unavailable();
        }
    }
    private static void Verify(AudioEncodingProperties encoding)
    {
        if (encoding.SampleRate != 16000 || encoding.ChannelCount != 1 || encoding.BitsPerSample != 32 || encoding.Subtype != MediaEncodingSubtypes.Float)
            throw Unavailable();
    }
    private void QuantumStarted(AudioGraph sender, object args)
    {
        CallbackState.ProcessFrame(ReadFrame);
    }
    private void ReadFrame() { using var frame = _output!.GetFrame(); AudioFrameExtraction.Read(frame, _samples!); }
    private void UnrecoverableError(AudioGraph sender, AudioGraphUnrecoverableErrorOccurredEventArgs args) => SignalFault();
    private void DeviceRemoved(DeviceWatcher sender, DeviceInformationUpdate update) { if (update.Id == _device) SignalFault(); }
    private void DeviceUpdated(DeviceWatcher sender, DeviceInformationUpdate update)
    { if (update.Id == _device && update.Properties.TryGetValue("System.Devices.InterfaceEnabled", out var value) && value is false) SignalFault(); }
    private void SignalFault() => CallbackState.SignalFault();

    public Task StopAsync()
    {
        // Closing admission under this gate also waits for borrowed frame access to finish.
        CallbackState.CloseFrameAdmission();
        _graph?.Stop();
        return Task.CompletedTask;
    }
    public ValueTask DisposeAsync()
    {
        CallbackState.CloseFrameAdmission();
        var failed = false;
        void Attempt(Action action) { try { action(); } catch { failed = true; } }
        if (_watcher is not null)
        {
            Attempt(() => _watcher.Removed -= DeviceRemoved); Attempt(() => _watcher.Updated -= DeviceUpdated);
            Attempt(() => { if (_watcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted) _watcher.Stop(); });
            _watcher = null;
        }
        if (_graph is not null)
        { Attempt(() => _graph.QuantumStarted -= QuantumStarted); Attempt(() => _graph.UnrecoverableErrorOccurred -= UnrecoverableError); }
        Attempt(() => _graph?.Stop()); Attempt(() => _input?.Dispose()); Attempt(() => _output?.Dispose()); Attempt(() => _graph?.Dispose());
        _input = null; _output = null; _graph = null;
        CallbackState.CompleteTeardown();
        _teardownFailed |= failed;
        if (_teardownFailed) throw Unavailable();
        return ValueTask.CompletedTask;
    }
    private static TranscriptionException Unavailable() => new(TranscriptionErrorCode.MicrophoneUnavailable,
        "The selected microphone could not start in mono 16 kHz float format. Check Windows microphone permission and device availability.");
}
