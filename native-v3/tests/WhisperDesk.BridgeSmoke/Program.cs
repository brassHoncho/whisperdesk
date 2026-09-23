using System.Diagnostics;
using System.Text.Json;
using WhisperDesk.Core;

// Explicit synthetic-only harness. Every report is created exclusively.
if (args.Length != 6) return 2; // host runtime model synthetic-WAV unique-report mode
var report = new StreamWriter(new FileStream(args[4], FileMode.CreateNew, FileAccess.Write, FileShare.Read));
await using var reportOwner = report;
var model = new StreamingModel(args[2], "d9a01898d2a611c8764e23a1c2f45e70bbd5a425dc4de93692ac951dd603812d", 699872960, -1);
await using var provider = new NativeStreamingProvider(new(args[0], args[1], "nemo-cpu-0.1.0"), model);
using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
try
{
    if (args[5] == "real")
    {
        var wav = await File.ReadAllBytesAsync(args[3], timeout.Token);
        var data = FindPcm(wav);
        for (var sessionIndex = 1; sessionIndex <= 2; sessionIndex++)
        {
            var id = Guid.NewGuid(); int partials = 0, finals = 0; bool sentEnd = false; long fed = 0; var watch = Stopwatch.StartNew();
            async IAsyncEnumerable<ReadOnlyMemory<byte>> Frames()
            {
                for (var offset = 0; offset < data.Length; offset += 2560)
                { var count = Math.Min(2560, data.Length-offset); fed += count/2; yield return data.AsMemory(offset,count); await Task.CompletedTask; }
                sentEnd = true;
            }
            await foreach (var revision in provider.StreamAsync(new(id,model), Frames(), timeout.Token))
            {
                if (!revision.IsFinal && !sentEnd && revision.Text.Length > 0) partials++;
                if (revision.IsFinal)
                {
                    finals++;
                    var normalized = System.Text.RegularExpressions.Regex.Replace(revision.Text.ToLowerInvariant(), "[^a-z0-9 ]", "").Trim();
                    if (normalized != "this is a local dictation test my voice stays on this computer") throw new Exception("Synthetic phrase mismatch");
                }
                await report.WriteLineAsync(JsonSerializer.Serialize(new { sessionIndex, revision.IsFinal, beforeFinish = !sentEnd, fed, elapsedMs = watch.ElapsedMilliseconds, revision.Text, actualBackend = (string?)null }));
            }
            if (partials == 0 || finals != 1) throw new Exception("Missing genuine pre-finish partial or unique final");
            if (provider.Metadata is not { ActualBackend: null, RequestedDevice: -1 } || provider.Metadata.ReusedRecognizer != (sessionIndex==2)) throw new Exception("Warm recognizer metadata mismatch");
            Console.WriteLine($"PASS real CPU private pipe session {sessionIndex}: {partials} pre-finish partials, one final");
        }
    }
    else
    {
        var mode = args[5]; var root = args[1];
        var expected = Enumerable.Range(0,2000).Select(i => (byte)(i%256)).ToArray(); int produced=0, accepted=0;
        async IAsyncEnumerable<ReadOnlyMemory<byte>> Frames()
        { for(var offset=0;offset<expected.Length;offset+=100) { produced++; yield return expected.AsMemory(offset,100); await Task.CompletedTask; } }
        using var cancel = new CancellationTokenSource(mode is "connect" or "greeting" or "load" or "decode" ? TimeSpan.FromMilliseconds(500) : TimeSpan.FromSeconds(10));
        var watch = Stopwatch.StartNew();
        try
        {
            await foreach(var revision in provider.StreamAsync(new(Guid.NewGuid(),model),Frames(),cancel.Token))
            {
                accepted++;
                if(mode=="slow"&&accepted==1){await Task.Delay(100);if(produced>3)throw new Exception("Unbounded input pressure");}
                if(mode is "stale" or "correlation")throw new Exception("Accepted stale/correlation result");
                if(mode=="duplicate-final"&&revision.IsFinal)throw new Exception("Accepted duplicate terminal success");
                if(mode=="dispose")
                {
                    if(revision.IsFinal)throw new Exception("Stale final after disposal");
                    await Task.WhenAll(Enumerable.Range(0,16).Select(_=>Task.Run(async()=>await provider.DisposeAsync()))).WaitAsync(TimeSpan.FromSeconds(5));
                }
            }
            if(mode!="slow")throw new Exception("Expected terminal failure");
            if(!(await File.ReadAllBytesAsync(Path.Combine(root,"received.pcm"))).SequenceEqual(expected))throw new Exception("PCM changed");
        }
        catch(OperationCanceledException) when(mode is "connect" or "greeting" or "load" or "decode" or "dispose") {if(watch.Elapsed>TimeSpan.FromSeconds(5))throw new Exception("Cancellation bound");}
        catch(TranscriptionException) when(mode is "crash" or "stale" or "correlation" or "offset" or "duplicate-final" or "restart") { }
        if(mode=="restart")
        {
            var firstPid=int.Parse(await File.ReadAllTextAsync(Path.Combine(root,"pid")));
            await File.WriteAllTextAsync(Path.Combine(root,"mode"),"slow");
            var finals=0;
            await foreach(var revision in provider.StreamAsync(new(Guid.NewGuid(),model),Frames(),timeout.Token)) if(revision.IsFinal)finals++;
            var nextPid=int.Parse(await File.ReadAllTextAsync(Path.Combine(root,"pid")));
            if(finals!=1||firstPid==nextPid)throw new Exception("Explicit restart failed");
        }
        await provider.DisposeAsync();
        var pid = int.Parse(await File.ReadAllTextAsync(Path.Combine(root,"pid")));
        try{using var process=Process.GetProcessById(pid);if(!process.HasExited)throw new Exception("Owned helper survived");}catch(ArgumentException){}
        Console.WriteLine($"PASS {mode}: bounded terminal cleanup; {produced} frames, {accepted} revisions");
    }
    await provider.DisposeAsync();
    return 0;
}
catch(Exception error){Console.Error.WriteLine(error.GetType().Name+": "+error.Message);return 1;}

static byte[] FindPcm(byte[] wav)
{
    for(var offset=12;offset+8<=wav.Length;)
    { var count=BitConverter.ToInt32(wav,offset+4);if(count<0||offset+8L+count>wav.Length)throw new Exception("Invalid synthetic fixture");if(System.Text.Encoding.ASCII.GetString(wav,offset,4)=="data")return wav.AsSpan(offset+8,count).ToArray();offset+=8+count+count%2; }
    throw new Exception("Synthetic PCM absent");
}
