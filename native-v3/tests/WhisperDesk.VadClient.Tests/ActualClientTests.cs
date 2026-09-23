using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using WhisperDesk.Core;
using Xunit;

namespace WhisperDesk.VadClient.Tests;

[SupportedOSPlatform("windows")]
public sealed class ActualClientTests
{
    [Fact]
    public async Task Approved_private_runtime_performs_two_real_inferences_and_fully_retires()
    {
        var stage = new PrivateStageFixture(); var bindings = new ObservedWindowsBindings();
        var client = new IsolatedVadClient(stage.Descriptor, bindings);
        var evidence = new List<string> { "Task16d actual production client", "STAGE " + stage.Root,
            "MANIFEST SHA256=" + ManifestTests.Pin, "REVIEW " + ManifestTests.Review,
            "ROOT " + stage.Descriptor.RootIdentity };
        try
        {
            var opened = await client.TryOpenAsync(Guid.NewGuid());
            Assert.Equal(VadClientStatus.Opened, opened.Status);
            var first = await opened.Session!.PredictAsync(new float[512], 512);
            Assert.Equal(VadClientStatus.Succeeded, first.Status);
            Assert.InRange(first.Probability!.Value, 0.0016597943f, 0.0016797943f);
            var second = await opened.Session.PredictAsync(new float[512], 512);
            Assert.Equal(VadClientStatus.Succeeded, second.Status);
            Assert.InRange(second.Probability!.Value, 0.0068738596f, 0.0068938596f);
            evidence.Add($"PROBABILITIES {first.Probability:R} {second.Probability:R}");
            using var child = Process.GetProcessById(bindings.ProcessId);
            foreach (var name in new[] { "vcruntime140.dll", "vcruntime140_1.dll", "msvcp140.dll", "msvcp140_1.dll", "onnxruntime_providers_shared.dll", "onnxruntime.dll" })
            {
                var module = child.Modules.Cast<ProcessModule>().Single(m => string.Equals(m.ModuleName, name, StringComparison.OrdinalIgnoreCase));
                Assert.Equal(Path.Combine(stage.Root, "Runtime", "Vad", "native", name), module.FileName, ignoreCase: true);
                evidence.Add("MODULE " + module.FileName + " SHA256=" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(module.FileName))));
            }
            Assert.DoesNotContain(Process.GetCurrentProcess().Modules.Cast<ProcessModule>(), m => string.Equals(m.ModuleName, "onnxruntime.dll", StringComparison.OrdinalIgnoreCase));
            evidence.Add("PARENT ORT module absent (observed process-module snapshot)");
            Assert.Throws<IOException>(() => { using var write = new FileStream(stage.Descriptor.ExecutablePath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete); });
            Assert.Equal(VadClientStatus.Succeeded, await opened.Session.EndAsync());
            evidence.Add("END/SHUTDOWN Succeeded");
        }
        finally
        {
            client.RequestShutdown();
            var retired = await client.ObserveShutdownAsync(TimeSpan.FromSeconds(30));
            evidence.Add("FULL RETIREMENT " + retired);
            PrivateStageFixture.WriteEvidence(string.Join(Environment.NewLine, evidence));
            Assert.True(retired);
        }
        using var released = new FileStream(stage.Descriptor.ExecutablePath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
    }
}

// Observes PID at the child boundary only; all Windows bindings/admission remain production.
internal sealed class ObservedWindowsBindings : IVadWindowsBindings
{
    private readonly VadWindowsBindings _real = new();
    internal int ProcessId;
    public IVadRuntimeLease CreateLease(VadRuntimeDescriptor descriptor) => _real.CreateLease(descriptor);
    public IVadPipePort CreatePipe() => _real.CreatePipe();
    public IVadChildPort CreateChild(VadRuntimeDescriptor descriptor, string pipeName) => new Observed(_real.CreateChild(descriptor, pipeName), this);
    private sealed class Observed(IVadChildPort child, ObservedWindowsBindings bindings) : IVadChildPort
    {
        public async Task<OwnedProcessStartResult> StartAsync(CancellationToken token) { var start = await child.StartAsync(token); bindings.ProcessId = start.ProcessId; return start; }
        public Task<OwnedParentExit> ParentExit => child.ParentExit;
        public Task<OwnedProcessRetirement> RetirementConfirmed => child.RetirementConfirmed;
        public void RequestStop() => child.RequestStop();
        public ValueTask DisposeAsync() => child.DisposeAsync();
    }
}
