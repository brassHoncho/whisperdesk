using System.Runtime.Versioning;
using WhisperDesk.Core;
using Xunit;

namespace WhisperDesk.VadClient.Tests;

[SupportedOSPlatform("windows")]
public sealed class SyntheticPeerTests
{
    [Theory]
    [InlineData("wire-crash")]
    [InlineData("wire-fault")]
    [InlineData("wire-hang")]
    [InlineData("wire-late")]
    [InlineData("wire-malformed")]
    [InlineData("wire-noisy")]
    public async Task Stateful_fault_peer_uses_real_client_pipe_and_owned_process(string mode)
    {
        var root = PrivateStageFixture.CreateHelper(); var bindings = new HelperBindings(root, mode);
        var client = new IsolatedVadClient(ManifestTests.Approved(), bindings);
        try
        {
            var open = await client.TryOpenAsync(Guid.NewGuid()); Assert.Equal(VadClientStatus.Opened, open.Status);
            var prediction = await open.Session!.PredictAsync(new float[512], 512);
            if (mode == "wire-noisy")
            {
                Assert.Equal(VadClientStatus.Succeeded, prediction.Status); Assert.Equal(0.25f, prediction.Probability);
                Assert.Equal(VadClientStatus.Succeeded, await open.Session.EndAsync());
            }
            else
            {
                Assert.Null(prediction.Probability);
                if (mode is "wire-hang" or "wire-late") Assert.Equal(VadClientStatus.TimedOut, prediction.Status);
                // OS fatal-error handling can outlast the inference budget; that must also fail closed.
                else Assert.Contains(prediction.Status, new[] { VadClientStatus.Closing, VadClientStatus.ProtocolError, VadClientStatus.Unavailable, VadClientStatus.TimedOut });
                Assert.Equal(VadClientStatus.Closing, (await open.Session.PredictAsync(new float[512], 512)).Status);
            }
        }
        finally
        {
            client.RequestShutdown(); Assert.True(await client.ObserveShutdownAsync(TimeSpan.FromSeconds(30)));
        }
        Assert.Equal(string.Empty, (await bindings.Owner!.Completion).StandardError);
        Assert.Equal(1, bindings.Lease.Releases);
    }

    [Theory]
    [InlineData("output")]
    [InlineData("contained-output")]
    [InlineData("managed-fault")]
    [InlineData("crash")]
    [InlineData("hang")]
    public async Task Existing_one_byte_helper_modes_remain_unchanged(string mode)
    {
        var root = PrivateStageFixture.CreateHelper(); using var pipe = OwnedChildPrivatePipe.Create("whisperdesk-vad-");
        await using var child = WindowsOwnedProcess.Create(new ProcessRequest(Path.Combine(root, "WhisperDesk.VadHost.TestHelper.exe"), [mode, pipe.Name]), root, OwnedProcessOutputMode.DiscardBytes);
        try
        {
            var connection = pipe.Stream.WaitForConnectionAsync(); var start = await child.StartAsync();
            Assert.Equal(OwnedProcessStartStatus.Started, start.Status);
            await connection.WaitAsync(TimeSpan.FromSeconds(5)); pipe.Authenticate(start.ProcessId);
            var ready = new byte[1]; await pipe.Stream.ReadExactlyAsync(ready).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, ready[0]); await pipe.Stream.WriteAsync(new byte[] { 1 });
            if (mode == "hang") child.RequestStop();
            var exit = await child.ParentExit.WaitAsync(TimeSpan.FromSeconds(10));
            if (mode is "output" or "contained-output") Assert.Equal(0, exit.ExitCode); else Assert.NotEqual(0, exit.ExitCode);
        }
        finally { child.RequestStop(); Assert.Equal(OwnedRetirementObservationKind.Confirmed, (await child.ObserveRetirementAsync(TimeSpan.FromSeconds(30))).Kind); }
        Assert.Equal(string.Empty, (await child.Completion).StandardError);
    }
    // Explicit substitution: NO actual-host admission claim. The lease is fake and the executable
    // is the test-only peer; parent client/wire, authentication and process ownership stay real.
    private sealed class HelperBindings(string root, string mode) : IVadWindowsBindings
    {
        private readonly VadWindowsBindings _real = new();
        internal readonly FakeLease Lease = new();
        internal WindowsOwnedProcess? Owner;
        public IVadRuntimeLease CreateLease(VadRuntimeDescriptor descriptor) => Lease;
        public IVadPipePort CreatePipe() => _real.CreatePipe();
        public IVadChildPort CreateChild(VadRuntimeDescriptor descriptor, string pipeName)
        {
            Owner = WindowsOwnedProcess.Create(new ProcessRequest(Path.Combine(root, "WhisperDesk.VadHost.TestHelper.exe"), [mode, pipeName]), root, OwnedProcessOutputMode.DiscardBytes);
            return new Child(Owner);
        }
        private sealed class Child(WindowsOwnedProcess child) : IVadChildPort
        {
            public Task<OwnedProcessStartResult> StartAsync(CancellationToken token) => child.StartAsync(token);
            public Task<OwnedParentExit> ParentExit => child.ParentExit;
            public Task<OwnedProcessRetirement> RetirementConfirmed => child.RetirementConfirmed;
            public void RequestStop() => child.RequestStop();
            public ValueTask DisposeAsync() => child.DisposeAsync();
        }
    }
}
