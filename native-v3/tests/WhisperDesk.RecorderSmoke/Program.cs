using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;
using WhisperDesk.Core;

// Explicit developer-only synthetic fixture. No Windows source, device enumeration, UI or microphone.
if (args.Length == 6 && args[5] == "--recovery-cpu") return await RecoveryCpuSmoke.RunAsync(args);
if (args.Length == 6 && args[5] == "--seed-recovery") return await RecoveryCpuSmoke.RunAsync(args, seedOnly: true);
if (args.Length != 5) return 2; // host runtime model synthetic WAV unique sessions directory
Directory.CreateDirectory(args[4]);
var descriptor = ModelCatalog.NemotronEnglish06BQ8Preview;
var configuration = new RecorderConfiguration("NemoNative", "", args[2], descriptor.Sha256, args[0], args[1], descriptor.ExpectedSize, -1);
await using var cache = new RecorderProviderCache();
var provider = await cache.GetAsync(configuration, true);
var source = new SyntheticSource(); var saves = 0;
await using var recorder = new LiveRecorderCoordinator(args[4], () => source, (row, token) =>
{
    var normalized = Regex.Replace(row.Text.ToLowerInvariant(), "[^a-z0-9 ]", "").Trim();
    if (normalized != "this is a local dictation test my voice stays on this computer") throw new InvalidOperationException("Synthetic phrase mismatch.");
    saves++; return Task.CompletedTask;
});
try
{
    await recorder.StartAsync(new(configuration, "synthetic-source", "general", [], provider, (IStreamingTranscriptionProvider)provider));
    await source.FeedAsync(args[3]);
    await recorder.StopAsync().WaitAsync(TimeSpan.FromMinutes(5));
    var snapshot = recorder.Snapshot;
    if (snapshot.State != SessionState.Completed || saves != 1 || !source.Stopped || snapshot.Capture is not null)
        throw new InvalidOperationException("Synthetic recorder integration did not complete.");
    if (((NativeStreamingProvider)provider).Metadata is not { RequestedDevice: -1, ActualBackend: null }) throw new InvalidOperationException("Metadata mismatch.");
    Console.WriteLine($"PASS synthetic recorder -> canonical spool -> private CPU bridge: {snapshot.AcceptedSamples} samples, final phrase matched, one history save, audio deleted by verified handle; actual backend unavailable.");
    return 0;
}
catch { Console.WriteLine("FAIL synthetic recorder integration; no private paths, PCM or transcript logged."); return 1; }
finally
{
    await recorder.CancelAsync();
    await recorder.DisposeAsync();
    if (!Directory.EnumerateFileSystemEntries(args[4]).Any()) Directory.Delete(args[4]);
}

sealed class SyntheticSource : IRecorderSource
{
    private CaptureSamples? _sink;
    public bool Stopped;
    public Task StartAsync(string selectedDevice, CaptureSamples samples, Action fault, CancellationToken token)
    { _sink = samples; return Task.CompletedTask; }
    public async Task FeedAsync(string path, Action<byte[]>? pcmConsumer = null)
    {
        using var stream = File.OpenRead(path); using var reader = new BinaryReader(stream);
        string Tag() => Encoding.ASCII.GetString(reader.ReadBytes(4));
        if (Tag() != "RIFF") throw new IOException(); reader.ReadUInt32(); if (Tag() != "WAVE") throw new IOException();
        while (stream.Position + 8 <= stream.Length)
        {
            var tag = Tag(); var bytes = reader.ReadUInt32(); var next = stream.Position + bytes + bytes % 2;
            if (tag == "data")
            {
                for (long remaining = bytes; remaining > 0;)
                {
                    var count = (int)Math.Min(2560, remaining); var pcm = reader.ReadBytes(count);
                    if (pcmConsumer is not null) pcmConsumer(pcm);
                    else
                    {
                        var samples = new float[pcm.Length / 2];
                        for (var i = 0; i < samples.Length; i++) samples[i] = BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(i * 2, 2)) / 32768f;
                        _sink!(samples);
                    }
                    remaining -= count;
                    await Task.Delay(10); // small deterministic producer pace; not a microphone/performance claim
                }
                return;
            }
            stream.Position = next;
        }
        throw new IOException();
    }
    public Task StopAsync() { Stopped = true; return Task.CompletedTask; }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
