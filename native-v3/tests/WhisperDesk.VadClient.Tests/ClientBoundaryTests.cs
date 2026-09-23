using WhisperDesk.Core;
using Xunit;

namespace WhisperDesk.VadClient.Tests;

public sealed class ClientBoundaryTests
{
    [Fact]
    public void Built_client_assembly_does_not_reference_host_adapter_or_inference_runtime()
    {
        var references = typeof(IsolatedVadClient).Assembly.GetReferencedAssemblies().Select(a => a.Name).ToArray();
        Assert.Contains("WhisperDesk.Vad.Protocol", references);
        Assert.DoesNotContain("WhisperDesk.Vad", references);
        Assert.DoesNotContain("WhisperDesk.VadHost", references);
        Assert.DoesNotContain(references, name => name!.Contains("OnnxRuntime", StringComparison.OrdinalIgnoreCase));
    }
}
