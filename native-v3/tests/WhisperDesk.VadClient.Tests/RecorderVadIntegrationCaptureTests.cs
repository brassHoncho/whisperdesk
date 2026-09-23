using WhisperDesk.Core;
using WhisperDesk.Vad.Protocol;

namespace WhisperDesk.VadClient.Tests;

public sealed class RecorderVadIntegrationCaptureTests
{
    [Fact]
    public async Task Enabled_and_disabled_capture_keep_identical_canonical_pcm_and_vad_receives_original_reused_samples()
    {
        var original = Enumerable.Range(0, 1537).Select(i => ((i % 31) - 15) / 100f).ToArray();
        var expectedPcm = CapturePcm16.Convert(original);
        byte[]? disabledPcm;

        using (var disabled = new RecorderVadIntegrationFixture())
        {
            var unusedClient = new ClientFixture();
            await using var recorder = disabled.Create(unusedClient.Client());
            await recorder.StartAsync(disabled.Request(RecorderVadOptions.Disabled));
            EmitIrregular(disabled.Source, original);
            await recorder.StopAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
            disabledPcm = disabled.Provider.FilePcmBytes;
            Assert.Equal(0, unusedClient.Creates);
        }

        using var enabled = new RecorderVadIntegrationFixture();
        var clientFixture = new ClientFixture();
        var client = clientFixture.Client();
        await using var enabledRecorder = enabled.Create(client);
        try
        {
            await enabledRecorder.StartAsync(enabled.Request(new RecorderVadOptions()));
            EmitIrregular(enabled.Source, original);
            await enabledRecorder.StopAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);

            Assert.Equal(expectedPcm, disabledPcm);
            Assert.Equal(expectedPcm, enabled.Provider.FilePcmBytes);
            var inference = clientFixture.Pipe.Stream.Requests.OfType<VadInferMessage>().ToArray();
            Assert.Equal(4, inference.Length);
            Assert.Equal(original.Take(512), inference[0].Samples);
            Assert.Equal(original.Skip(512).Take(512), inference[1].Samples);
            Assert.Equal(original.Skip(1024).Take(512), inference[2].Samples);
            Assert.Equal(original[1536], inference[3].Samples[0]);
            Assert.All(inference[3].Samples.Skip(1), sample => Assert.Equal(0f, sample));
        }
        finally
        {
            clientFixture.Retire();
            await client.ObserveCurrentRetirementAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
        }
    }

    private static void EmitIrregular(RecorderSource source, float[] original)
    {
        var first = original[..17].ToArray();
        var second = original[17..1418].ToArray();
        var third = original[1418..].ToArray();
        source.Emit(first); Array.Fill(first, -0.99f);
        source.Emit(second); Array.Fill(second, -0.99f);
        source.Emit(third); Array.Fill(third, -0.99f);
    }
}
