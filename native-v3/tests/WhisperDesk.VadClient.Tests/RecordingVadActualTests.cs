using System.Runtime.Versioning;
using WhisperDesk.Core;

namespace WhisperDesk.VadClient.Tests;

[SupportedOSPlatform("windows")]
public sealed class RecordingVadActualTests
{
    [Fact]
    public async Task Production_worker_uses_approved_private_stage_for_two_zero_windows_and_authoritatively_retires()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var stage = new PrivateStageFixture();
        var bindings = new ObservedWindowsBindings();
        var client = new IsolatedVadClient(stage.Descriptor, bindings);
        var recordingId = Guid.NewGuid();
        var candidates = new List<RecordingVadEndpointCandidate>();
        var worker = new RecordingVadSession(client, recordingId, RecordingOrigin.Toggle,
            new RecorderVadOptions(autoStop: true), candidates.Add);
        var observations = new List<string>
        {
            "Task16e1 actual production RecordingVadSession + IsolatedVadClient",
            "STAGE " + stage.Root,
            "MANIFEST SHA256=" + ManifestTests.Pin,
            "REVIEW " + ManifestTests.Review
        };

        try
        {
            worker.Start(deadline.Token);
            Assert.Equal(RecordingVadReadiness.Healthy, await worker.Readiness.WaitAsync(deadline.Token));
            Assert.True(worker.TryAppend(0, new float[13]));
            Assert.True(worker.TryAppend(13, new float[499]));
            Assert.True(worker.TryAppend(512, new float[127]));
            Assert.True(worker.TryAppend(639, new float[385]));
            worker.CompleteInput();

            var evidence = await worker.Completion.WaitAsync(deadline.Token);
            Assert.Equal(recordingId, evidence.RecordingId);
            Assert.Equal(1024, evidence.AdmittedSamples);
            Assert.Equal(1024, evidence.AnalyzedSamples);
            Assert.Equal(2, evidence.CompleteWindowsAnalyzed);
            Assert.False(evidence.HasPartialTail);
            Assert.True(evidence.EnergyCoverageComplete);
            Assert.True(evidence.ModelCoverageComplete);
            Assert.Equal(0d, evidence.Rms);
            Assert.InRange(evidence.MinimumProbability!.Value, 0.0016597943f, 0.0016797943f);
            Assert.InRange(evidence.MaximumProbability!.Value, 0.0068738596f, 0.0068938596f);
            Assert.InRange(evidence.LatestProbability!.Value, 0.0068738596f, 0.0068938596f);
            Assert.Empty(candidates);
            observations.Add($"PID {bindings.ProcessId}");
            observations.Add($"PROBABILITY_RANGE {evidence.MinimumProbability:R} {evidence.MaximumProbability:R}");
            observations.Add($"COVERAGE admitted={evidence.AdmittedSamples} analyzed={evidence.AnalyzedSamples} complete={evidence.ModelCoverageComplete}");
            observations.Add("END/SHUTDOWN completed through worker");
        }
        finally
        {
            worker.RequestAbort();
            await worker.Completion.WaitAsync(deadline.Token);
            client.RequestShutdown();
            var retired = await client.ObserveShutdownAsync(TimeSpan.FromSeconds(30), deadline.Token);
            observations.Add("FULL AUTHORITATIVE RETIREMENT " + retired);
            PrivateStageFixture.WriteEvidence(string.Join(Environment.NewLine, observations));
            Assert.True(retired);
        }
    }
}
