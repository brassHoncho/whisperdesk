using WhisperDesk.Core;
using WhisperDesk.Vad;
using WhisperDesk.Vad.Protocol;
using System.Text.Json;

namespace WhisperDesk.Vad.Tests;

public sealed class SileroVadSessionTests
{
    [Fact]
    public void ProductionVadRestoredGraphExcludesCoreDatabaseAndCryptoDependencies()
    {
        using var graph = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "vad-production-assets.json")));
        var dependencies = graph.RootElement.GetProperty("libraries").EnumerateObject().Select(item => item.Name.Split('/')[0]).ToArray();
        Assert.Contains("Microsoft.ML.OnnxRuntime", dependencies);
        Assert.DoesNotContain(dependencies, name => name is "WhisperDesk.Core" or "NSec.Cryptography" or "libsodium" ||
            name.StartsWith("Microsoft.Data.Sqlite", StringComparison.Ordinal) || name.StartsWith("SQLitePCLRaw", StringComparison.Ordinal));
    }

    [Fact]
    public void BuiltAssembliesKeepNativeOrtOutsideCore()
    {
        var references = typeof(RecorderConfiguration).Assembly.GetReferencedAssemblies();
        Assert.DoesNotContain(references, reference => reference.Name!.StartsWith("Microsoft.ML.OnnxRuntime", StringComparison.Ordinal));
        Assert.DoesNotContain(references, reference => reference.Name == "WhisperDesk.Vad");
        Assert.Equal("WhisperDesk.Vad", typeof(SileroVadSession).Assembly.GetName().Name);
        var adapterReferences = typeof(SileroVadSession).Assembly.GetReferencedAssemblies();
        Assert.DoesNotContain(adapterReferences, reference => reference.Name == "WhisperDesk.Core");
        var protocol = typeof(VadMessage).Assembly;
        Assert.Equal("WhisperDesk.Vad.Protocol", protocol.GetName().Name);
        Assert.DoesNotContain(protocol.GetReferencedAssemblies(), reference => reference.Name is "WhisperDesk.Core" or "WhisperDesk.Vad" ||
            reference.Name!.StartsWith("Microsoft.ML.OnnxRuntime", StringComparison.Ordinal));
    }

    private static string ModelPath => Path.Combine(AppContext.BaseDirectory, "silero-v6.2.1.onnx");

    // Catches a default result, wrong sample rate/output binding and lost recurrent state.
    [Fact]
    public void ZeroWindowsMatchIndependentOfficialContractReference()
    {
        using var session = SileroVadSession.Open(ModelPath);
        float[] expected = [0.0016697943210601807f, 0.006883859634399414f, 0.008910685777664185f];
        foreach (var probability in expected)
            Assert.InRange(session.Predict(new float[512]), probability - 1e-5f, probability + 1e-5f);
    }

    // Independent Python ORT 1.23.2 reference. Catches lost 64-sample context or state,
    // wrong binding/rate and nonfinite results. Synthetic data is not speech accuracy.
    [Fact]
    public void NonzeroWindowsMatchIndependentReference()
    {
        using var session = SileroVadSession.Open(ModelPath);
        float[] expected = [0.0016697943210601807f, 0.006883859634399414f,
            0.4681791365146637f, 0.4521200656890869f, 0.3112974762916565f,
            0.17354285717010498f, 0.12875783443450928f, 0.11217767000198364f,
            0.05935776233673096f, 0.04460388422012329f, 0.011129438877105713f,
            0.01681464910507202f];
        for (var window = 0; window < expected.Length; window++)
        {
            var actual = session.Predict(Window(window));
            Assert.True(float.IsFinite(actual));
            Assert.InRange(actual, 0, 1);
            Assert.InRange(actual, expected[window] - 1e-5f, expected[window] + 1e-5f);
        }
    }

    // Catches forgetting either context or recurrent-state reset and cross-instance state.
    [Fact]
    public void ResetRepeatsFreshSequenceExactly()
    {
        using var session = SileroVadSession.Open(ModelPath);
        using var fresh = SileroVadSession.Open(ModelPath);
        // Stop on a nonzero tail: ending with silence would not catch a missing context reset.
        var first = Enumerable.Range(0, 9).Select(i => session.Predict(Window(i))).ToArray();
        session.Reset();
        for (var i = 0; i < first.Length; i++)
        {
            Assert.Equal(first[i], session.Predict(Window(i)));
            Assert.Equal(first[i], fresh.Predict(Window(i)));
        }
    }

    // Catches partial-window acceptance and mutation before length/finite validation.
    [Theory]
    [InlineData(0)]
    [InlineData(511)]
    [InlineData(513)]
    public void WrongLengthDoesNotContaminateNextWindow(int length)
    {
        AssertRejectedInputDoesNotContaminate(new float[length]);
    }

    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(float.NegativeInfinity)]
    public void NonfiniteLastSampleDoesNotContaminateNextWindow(float invalid)
    {
        var samples = Window(5);
        samples[^1] = invalid;
        AssertRejectedInputDoesNotContaminate(samples);
    }

    private static void AssertRejectedInputDoesNotContaminate(float[] invalid)
    {
        using var session = SileroVadSession.Open(ModelPath);
        using var untouched = SileroVadSession.Open(ModelPath);
        for (var i = 0; i < 5; i++)
            Assert.Equal(untouched.Predict(Window(i)), session.Predict(Window(i)));
        Assert.Throws<ArgumentException>(() => session.Predict(invalid));
        for (var i = 5; i < 12; i++)
            Assert.Equal(untouched.Predict(Window(i)), session.Predict(Window(i)));
    }

    // Catches fallback/path probing that silently accepts a missing artifact.
    [Fact]
    public void MissingArtifactIsRejected()
    {
        using var fixture = new ArtifactFixture();
        Assert.Throws<FileNotFoundException>(() => SileroVadSession.Open(fixture.Path));
    }

    // Catches removed size limits and a native-parse exception replacing trust rejection.
    [Theory]
    [InlineData(0)]
    [InlineData(2327523)]
    [InlineData(2327525)]
    [InlineData(10000000)]
    public void IncorrectArtifactSizeIsRejectedBeforeInference(long size)
    {
        using var fixture = new ArtifactFixture();
        using (var file = File.Create(fixture.Path)) file.SetLength(size);
        Assert.Throws<InvalidDataException>(() => SileroVadSession.Open(fixture.Path));
    }

    // Catches removing compiled hash admission; same-sized bytes must not reach ORT.
    [Fact]
    public void SameSizedCorruptArtifactIsRejectedBeforeInference()
    {
        using var fixture = new ArtifactFixture();
        var bytes = File.ReadAllBytes(ModelPath);
        bytes[^1] ^= 1;
        File.WriteAllBytes(fixture.Path, bytes);
        Assert.Throws<InvalidDataException>(() => SileroVadSession.Open(fixture.Path));
    }

    // Catches lazy later pathname loading; inference owns its already-verified model.
    [Fact]
    public void OpenedSessionSurvivesRemovalOfOriginalPath()
    {
        using var fixture = new ArtifactFixture();
        File.Copy(ModelPath, fixture.Path);
        using var session = SileroVadSession.Open(fixture.Path);
        File.Delete(fixture.Path);
        Assert.InRange(session.Predict(new float[512]), 0.0016597943f, 0.0016797943f);
    }

    // Catches use-after-dispose and double native-disposal failures.
    [Fact]
    public void DisposeIsIdempotentAndFurtherCallsFailClearly()
    {
        var session = SileroVadSession.Open(ModelPath);
        session.Dispose();
        session.Dispose();
        Assert.Throws<ObjectDisposedException>(() => session.Predict(new float[512]));
        Assert.Throws<ObjectDisposedException>(() => session.Reset());
    }

    private static float[] Window(int window)
    {
        var samples = new float[512];
        if (window is >= 2 and < 9)
            for (var i = 0; i < samples.Length; i++)
                samples[i] = ((i + window * 512) % 97 - 48) / 256f;
        return samples;
    }

    private sealed class ArtifactFixture : IDisposable
    {
        private readonly string _directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "whisperdesk-vad-" + Guid.NewGuid().ToString("N"));
        public string Path => System.IO.Path.Combine(_directory, "model.onnx");
        public ArtifactFixture() => Directory.CreateDirectory(_directory);
        public void Dispose() => Directory.Delete(_directory, recursive: true);
    }
}
