using System.Diagnostics;
using System.Runtime.Versioning;
using WhisperDesk.Core;

namespace WhisperDesk.VadClient.Tests;

[SupportedOSPlatform("windows")]
public sealed class RecorderVadIntegrationActualTests
{
    [Fact]
    public async Task Approved_private_host_and_real_coordinator_complete_nonzero_synthetic_no_speech_and_fully_retire()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var stage = new PrivateStageFixture();
        var bindings = new ObservedWindowsBindings();
        var client = new IsolatedVadClient(stage.Descriptor, bindings);
        using var fixture = new RecorderVadIntegrationFixture(PrivateStageFixture.CreatePrivateEmptyRoot());
        await using var recorder = fixture.Create(client);
        var observations = new List<string>
        {
            "Task16e2 actual production LiveRecorderCoordinator + RecordingVadSession + IsolatedVadClient",
            "SYNTHETIC AUDIO only; not microphone or corpus-accuracy evidence",
            "STAGE " + stage.Root,
            "CAPTURE_ROOT " + fixture.Directory,
            "MANIFEST SHA256=" + ManifestTests.Pin,
            "REVIEW " + ManifestTests.Review
        };
        try
        {
            await recorder.StartAsync(fixture.Request(new RecorderVadOptions(), RecordingOrigin.Manual))
                .WaitAsync(deadline.Token);
            var samples = Enumerable.Range(0, 8192).Select(i => i % 2 == 0 ? 0.0005f : -0.0005f).ToArray();
            for (var offset = 0; offset < samples.Length; offset += 997)
                fixture.Source.Emit(samples[offset..Math.Min(samples.Length, offset + 997)]);
            await recorder.StopAsync().WaitAsync(deadline.Token);

            var snapshot = recorder.Snapshot;
            Assert.Equal(SessionState.Completed, snapshot.State);
            Assert.Equal(RecorderCompletionReason.NoSpeech, snapshot.CompletionReason);
            Assert.Equal(RecorderVadStatus.Complete, snapshot.VadStatus);
            Assert.Equal(8192, snapshot.Capture!.AcceptedSamples);
            Assert.Equal(8192, snapshot.Capture.CommittedSamples);
            Assert.Equal(CapturePcm16.Convert(samples), (await File.ReadAllBytesAsync(snapshot.Capture.Artifact.Path, deadline.Token))[44..]);
            Assert.Equal(0, fixture.Provider.FileCalls);
            Assert.Equal(0, fixture.Saves);
            Assert.DoesNotContain(Process.GetCurrentProcess().Modules.Cast<ProcessModule>(),
                module => string.Equals(module.ModuleName, "onnxruntime.dll", StringComparison.OrdinalIgnoreCase));

            observations.Add("PID " + bindings.ProcessId);
            observations.Add($"COORDINATOR state={snapshot.State} reason={snapshot.CompletionReason} vad={snapshot.VadStatus}");
            observations.Add($"CANONICAL accepted={snapshot.Capture.AcceptedSamples} committed={snapshot.Capture.CommittedSamples}");
            observations.Add("PARENT ORT module absent (observed process-module snapshot)");
            await client.ObserveCurrentRetirementAsync().WaitAsync(TimeSpan.FromSeconds(30), deadline.Token);
            observations.Add("FULL HOST RETIREMENT confirmed after coordinator logical completion");
            await recorder.CancelAsync().WaitAsync(deadline.Token);
        }
        finally
        {
            client.RequestShutdown();
            var retired = await client.ObserveShutdownAsync(TimeSpan.FromSeconds(30), deadline.Token);
            observations.Add("APPLICATION CLIENT SHUTDOWN retirement=" + retired);
            PrivateStageFixture.WriteEvidence(string.Join(Environment.NewLine, observations));
            Assert.True(retired);
        }
    }
}
