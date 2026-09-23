using System.Security.Cryptography;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using WhisperDesk.Vad.Protocol;

namespace WhisperDesk.Vad;

/// <summary>
/// Pinned Silero v6.2.1 CPU inference for the isolated VAD host, not the App process.
/// The host actor owns inference, reset and disposal; errors propagate to that actor.
/// Parent Core owns fallback, endpoint and recording policy, not this host adapter.
/// </summary>
public sealed class SileroVadSession : IVadProbabilitySession
{
    // Compiled trust pins are authoritative; the distribution manifest is provenance only.
    private static class ModelIdentity
    {
        internal const int Context = 64, StateElements = 256;
        internal static readonly string[] Inputs = ["input", "state", "sr"];
        internal static readonly string[] Outputs = ["output", "stateN"];
        internal static readonly long[] InputShape = [1, Context + VadModelIdentity.WindowSamples];
        internal static readonly long[] StateShape = [2, 1, 128];
        internal static readonly long[] RateShape = [];
        internal static readonly long[] ProbabilityShape = [1, 1];
    }

    private readonly InferenceSession _session;
    private readonly float[] _state = new float[ModelIdentity.StateElements];
    private readonly float[] _context = new float[ModelIdentity.Context];
    private bool _disposed;

    private SileroVadSession(InferenceSession session) => _session = session;

    public static SileroVadSession Open(string modelPath)
    {
        // Single bounded open/read. ORT receives these same verified bytes, never the path.
        var bytes = ReadVerifiedModel(modelPath);
        // Official Windows ORT enables telemetry by default. Suppress its events before
        // creating a session; this is not proof about initialization or OS telemetry.
        // OrtEnv is process-wide and is not owned/disposed by an individual session.
        OrtEnv.Instance().DisableTelemetryEvents();
        using var options = new SessionOptions
        {
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            IntraOpNumThreads = 1,
            InterOpNumThreads = 1,
        };
        options.AppendExecutionProvider_CPU();
        var session = new InferenceSession(bytes, options);
        try
        {
            ValidateModelContract(session);
            return new SileroVadSession(session);
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    private static byte[] ReadVerifiedModel(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length != VadModelIdentity.ModelBytes)
            throw new InvalidDataException("The Silero model has an unexpected size.");
        var bytes = new byte[VadModelIdentity.ModelBytes];
        var offset = 0;
        while (offset < bytes.Length)
        {
            var read = file.Read(bytes.AsSpan(offset));
            if (read == 0) throw new InvalidDataException("The Silero model is truncated.");
            offset += read;
        }
        if (file.ReadByte() != -1)
            throw new InvalidDataException("The Silero model exceeds its pinned size.");
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes), Convert.FromHexString(VadModelIdentity.Sha256)))
            throw new InvalidDataException("The Silero model does not match its pinned SHA-256.");
        return bytes;
    }

    public float Predict(ReadOnlySpan<float> samples)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (samples.Length != VadModelIdentity.WindowSamples)
            throw new ArgumentException("Silero requires exactly 512 samples at 16 kHz.", nameof(samples));
        foreach (var sample in samples)
            if (!float.IsFinite(sample))
                throw new ArgumentException("Silero samples must be finite.", nameof(samples));

        // Scratch tensors isolate stored context/state from a failed or malformed run.
        var input = new float[ModelIdentity.Context + VadModelIdentity.WindowSamples];
        _context.CopyTo(input, 0);
        samples.CopyTo(input.AsSpan(ModelIdentity.Context));
        var stateInput = (float[])_state.Clone();
        using var inputValue = OrtValue.CreateTensorValueFromMemory(input, ModelIdentity.InputShape);
        using var stateValue = OrtValue.CreateTensorValueFromMemory(stateInput, ModelIdentity.StateShape);
        using var rateValue = OrtValue.CreateTensorValueFromMemory(new[] { (long)VadModelIdentity.SampleRate }, ModelIdentity.RateShape);
        using var runOptions = new RunOptions();
        using var results = _session.Run(runOptions, ModelIdentity.Inputs,
            new[] { inputValue, stateValue, rateValue }, ModelIdentity.Outputs);
        if (results.Count != ModelIdentity.Outputs.Length)
            throw new InvalidDataException("Silero returned unexpected outputs.");
        var probabilityValue = results[0];
        var nextStateValue = results[1];
        ValidateOutput(probabilityValue, ModelIdentity.ProbabilityShape);
        ValidateOutput(nextStateValue, ModelIdentity.StateShape);
        var probability = probabilityValue.GetTensorDataAsSpan<float>()[0];
        var nextState = nextStateValue.GetTensorDataAsSpan<float>();
        if (!float.IsFinite(probability) || probability is < 0 or > 1)
            throw new InvalidDataException("Silero returned an invalid probability.");
        foreach (var value in nextState)
            if (!float.IsFinite(value))
                throw new InvalidDataException("Silero returned nonfinite recurrent state.");

        // Accept both only after validating every result. No model output is clamped.
        nextState.CopyTo(_state);
        input.AsSpan(input.Length - ModelIdentity.Context).CopyTo(_context);
        return probability;
    }

    public void Reset()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Array.Clear(_state);
        Array.Clear(_context);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _session.Dispose(); }
        finally { Array.Clear(_state); Array.Clear(_context); }
    }

    private static void ValidateModelContract(InferenceSession session)
    {
        if (session.InputMetadata.Count != ModelIdentity.Inputs.Length || session.OutputMetadata.Count != ModelIdentity.Outputs.Length)
            throw new InvalidDataException("Silero tensor names do not match the pinned contract.");
        ValidateNode(session.InputMetadata, ModelIdentity.Inputs[0], TensorElementType.Float, ModelIdentity.InputShape);
        ValidateNode(session.InputMetadata, ModelIdentity.Inputs[1], TensorElementType.Float, ModelIdentity.StateShape);
        ValidateNode(session.InputMetadata, ModelIdentity.Inputs[2], TensorElementType.Int64, ModelIdentity.RateShape);
        ValidateNode(session.OutputMetadata, ModelIdentity.Outputs[0], TensorElementType.Float, ModelIdentity.ProbabilityShape);
        ValidateNode(session.OutputMetadata, ModelIdentity.Outputs[1], TensorElementType.Float, ModelIdentity.StateShape);
    }

    private static void ValidateNode(IReadOnlyDictionary<string, NodeMetadata> nodes, string name,
        TensorElementType type, long[] shape)
    {
        if (!nodes.TryGetValue(name, out var node) || !node.IsTensor || node.ElementDataType != type || node.Dimensions.Length != shape.Length)
            throw new InvalidDataException("Silero tensor metadata does not match the pinned contract.");
        for (var i = 0; i < shape.Length; i++)
            if (node.Dimensions[i] >= 0 && node.Dimensions[i] != shape[i])
                throw new InvalidDataException("Silero tensor dimensions do not match the pinned contract.");
    }

    private static void ValidateOutput(OrtValue value, long[] shape)
    {
        var info = value.GetTensorTypeAndShape();
        if (info.ElementDataType != TensorElementType.Float || !info.Shape.AsSpan().SequenceEqual(shape))
            throw new InvalidDataException("Silero output type or shape does not match the pinned contract.");
    }
}
