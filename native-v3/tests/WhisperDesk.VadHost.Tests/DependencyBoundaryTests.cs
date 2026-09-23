using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using WhisperDesk.Core;

namespace WhisperDesk.VadHost.Tests;

public sealed class DependencyBoundaryTests
{
    [Fact]
    public void CurrentProductionHostGraphExcludesCoreDatabaseAndCrypto()
    {
        using var graph = JsonDocument.Parse(File.ReadAllText(ActualHostTests.Repo + "/.tools/task-16c-publish/WhisperDesk.VadHost.deps.json"));
        var libraries = graph.RootElement.GetProperty("libraries").EnumerateObject().Select(p => p.Name).ToArray();
        Assert.Contains("Microsoft.ML.OnnxRuntime/1.30.0", libraries);
        Assert.DoesNotContain(libraries, p => p.Contains("WhisperDesk.Core") || p.Contains("Sqlite", StringComparison.OrdinalIgnoreCase) || p.Contains("NSec") || p.Contains("sodium"));
        var references = typeof(RecorderConfiguration).Assembly.GetReferencedAssemblies().Select(a => a.Name).ToArray();
        Assert.DoesNotContain(references, p => p is "WhisperDesk.VadHost" or "WhisperDesk.Vad" || p!.StartsWith("Microsoft.ML.OnnxRuntime", StringComparison.Ordinal));
        using var core = JsonDocument.Parse(File.ReadAllText(ActualHostTests.Repo + "/.tools/task-16c-artifacts/obj/WhisperDesk.Core/project.assets.json"));
        Assert.DoesNotContain(core.RootElement.GetProperty("libraries").EnumerateObject(), p => p.Name.Contains("onnxruntime", StringComparison.OrdinalIgnoreCase) || p.Name.StartsWith("WhisperDesk.Vad/", StringComparison.Ordinal));
    }

    [Fact]
    public void NewlyProducedHostGraphExcludesCoreDatabaseAndCryptoAndCoreDoesNotGainVad()
    {
        var publish = ActualHostTests.Repo + "/.tools/task-16c-p2h/green/publish";
        using var graph = JsonDocument.Parse(File.ReadAllText(publish + "/WhisperDesk.VadHost.deps.json"));
        var libraries = graph.RootElement.GetProperty("libraries").EnumerateObject().Select(property => property.Name).ToArray();
        Assert.Contains("Microsoft.ML.OnnxRuntime/1.30.0", libraries);
        Assert.DoesNotContain(libraries, IsForbiddenHostDependency);

        var references = AssemblyReferences(publish + "/WhisperDesk.VadHost.dll");
        Assert.DoesNotContain(references, IsForbiddenHostDependency);

        using var core = JsonDocument.Parse(File.ReadAllText(ActualHostTests.Repo +
            "/.tools/task-16c-p2h/green/system-cwd/artifacts-test/obj/WhisperDesk.Core/project.assets.json"));
        Assert.DoesNotContain(core.RootElement.GetProperty("libraries").EnumerateObject(), property =>
            property.Name.Contains("onnxruntime", StringComparison.OrdinalIgnoreCase) ||
            property.Name.StartsWith("WhisperDesk.Vad/", StringComparison.Ordinal) ||
            property.Name.StartsWith("WhisperDesk.VadHost/", StringComparison.Ordinal));
    }

    private static bool IsForbiddenHostDependency(string name) =>
        name.Contains("WhisperDesk.Core", StringComparison.Ordinal) ||
        name.Contains("Sqlite", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("NSec", StringComparison.Ordinal) ||
        name.Contains("sodium", StringComparison.OrdinalIgnoreCase);

    private static string[] AssemblyReferences(string path)
    {
        using var stream = File.OpenRead(path);
        using var pe = new PEReader(stream);
        var metadata = pe.GetMetadataReader();
        return metadata.AssemblyReferences.Select(handle => metadata.GetString(metadata.GetAssemblyReference(handle).Name)).ToArray();
    }
}
