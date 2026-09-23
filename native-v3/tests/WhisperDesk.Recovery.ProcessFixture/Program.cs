using System.IO.Pipes;
using System.Text;
using WhisperDesk.Core;

if (args.Length < 3) return 64;
var mode = args[0];
var root = args[1];
var pipeName = args[^1];
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
await pipe.ConnectAsync(timeout.Token);

var paths = new AppPaths(root);
var store = new NativeStore(paths);
if (mode == "register-hold") await store.InitializeAsync(timeout.Token);
var service = new RecoveryService(store, paths);

if (mode == "register-hold")
{
    var recordingId = Guid.Parse(args[2]);
    var spool = await CaptureSpool.CreateAsync(recordingId, paths.Sessions, cancellationToken: timeout.Token);
    CaptureResult capture;
    try
    {
        spool.Append(recordingId, new byte[] { 1, 0, 2, 0, 3, 0, 4, 0 });
        capture = await spool.StopAsync(timeout.Token);
    }
    finally { await spool.DisposeAsync(); }
    var request = new RecorderRequest(
        new RecorderConfiguration("WhisperCpp", "unused", "unused", new string('a', 64)), "", "default",
        [new VocabularyEntry(7, "default", "code x", "Codex")], new FixtureProvider());
    await using var session = service.CreateLiveOwner(recordingId, new DateTimeOffset(2025, 1, 2, 3, 4, 5, TimeSpan.Zero), request, capture);
    var result = await session.RegisterCompleteAsync(timeout.Token);
    await SendAsync(pipe, $"REGISTER {result.Code} PID={Environment.ProcessId} RECORDING={session.Descriptor?.RecordingId:D} REVISION={session.Descriptor?.Revision:D} STATE={session.Descriptor?.State} LEAF={session.Descriptor?.WavLeaf}", timeout.Token);
    if (result.Code != RecoveryResultCode.Success) return 2;
    if (await ReceiveAsync(pipe, timeout.Token) != "release") return 3;
    await SendAsync(pipe, $"RELEASED PID={Environment.ProcessId}", timeout.Token);
    return 0;
}

if (args.Length < 6) return 65;
var selection = new RecoverySelection(Guid.Parse(args[2]), Guid.Parse(args[3]), Enum.Parse<RecoveryState>(args[4], ignoreCase: false));
var opened = await service.OpenSelectedAsync(selection, timeout.Token);
if (mode == "probe")
{
    await SendAsync(pipe, $"OPEN {opened.Code} PID={Environment.ProcessId}", timeout.Token);
    if (opened.Session is not null) await opened.Session.DisposeAsync();
    return opened.Code is RecoveryResultCode.Success or RecoveryResultCode.Busy ? 0 : 4;
}
if (opened.Session is null)
{
    await SendAsync(pipe, $"OPEN {opened.Code} PID={Environment.ProcessId}", timeout.Token);
    return 5;
}
await using var owned = opened.Session;
if (mode == "hold-open")
{
    await SendAsync(pipe, $"OPEN {opened.Code} PID={Environment.ProcessId}", timeout.Token);
    if (await ReceiveAsync(pipe, timeout.Token) != "release") return 6;
    await SendAsync(pipe, $"RELEASED PID={Environment.ProcessId}", timeout.Token);
    return 0;
}
if (mode == "history-hold")
{
    var read = await owned.OpenReadAsync(timeout.Token);
    var commit = read.Code == RecoveryResultCode.Success
        ? await owned.CommitTranscriptAsync("process committed final", timeout.Token)
        : new RecoveryResult(read.Code, read.Message);
    await SendAsync(pipe, $"COMMIT {commit.Code} PID={Environment.ProcessId} STATE={commit.State} HISTORY={commit.HistoryCommitted}", timeout.Token);
    if (commit.Code != RecoveryResultCode.Success) return 7;
    if (await ReceiveAsync(pipe, timeout.Token) != "release") return 8;
    return 0;
}
if (mode == "cleanup-block")
{
    await SendAsync(pipe, $"CLEANUP_READY PID={Environment.ProcessId}", timeout.Token);
    var cleanup = await owned.CompleteCleanupAsync(timeout.Token);
    await SendAsync(pipe, $"CLEANUP {cleanup.Code} PID={Environment.ProcessId}", timeout.Token);
    return cleanup.Code == RecoveryResultCode.Success ? 0 : 9;
}
return 66;

static async Task SendAsync(PipeStream pipe, string message, CancellationToken ct)
{
    var bytes = Encoding.UTF8.GetBytes(message + "\n");
    await pipe.WriteAsync(bytes, ct);
    await pipe.FlushAsync(ct);
}

static async Task<string> ReceiveAsync(PipeStream pipe, CancellationToken ct)
{
    using var buffer = new MemoryStream();
    var one = new byte[1];
    while (true)
    {
        if (await pipe.ReadAsync(one, ct) != 1) throw new EndOfStreamException();
        if (one[0] == (byte)'\n') return Encoding.UTF8.GetString(buffer.ToArray()).TrimEnd('\r');
        if (buffer.Length == 4096) throw new InvalidDataException("Pipe message exceeds its bound.");
        buffer.WriteByte(one[0]);
    }
}

sealed class FixtureProvider : ITranscriptionProvider
{
    public ProviderCapabilities Capabilities { get; } = new("local-provider", "Local", ProviderDestination.Local, false, true, new HashSet<string> { "en" });
    public Task<TranscriptionResult> TranscribeAsync(TranscriptionRequest request, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("The recovery process fixture never invokes a provider.");
}
