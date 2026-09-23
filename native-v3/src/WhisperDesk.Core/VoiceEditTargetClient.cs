using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace WhisperDesk.Core;

public enum VoiceEditTargetOutcome { Captured, Applied, Undone, Revoked, Closed, NoSelection, Stale, Invalid, Limit, Unavailable, OutcomeUnknown }

public sealed class VoiceEditSelection
{
    private readonly byte[] _token;
    private int _used;
    internal VoiceEditSelection(Guid owner, byte[] token, string text) { Owner = owner; _token = token.ToArray(); Text = text; }
    internal Guid Owner { get; }
    public string Text { get; }
    internal byte[]? Consume(Guid owner) => Owner == owner && Interlocked.Exchange(ref _used, 1) == 0 ? _token.ToArray() : null;
    public override string ToString() => "VoiceEditSelection([redacted])";
}

public sealed class VoiceEditUndo
{
    private readonly byte[] _token;
    private int _used;
    internal VoiceEditUndo(Guid owner, byte[] token) { Owner = owner; _token = token.ToArray(); }
    internal Guid Owner { get; }
    internal byte[]? Consume(Guid owner) => Owner == owner && Interlocked.Exchange(ref _used, 1) == 0 ? _token.ToArray() : null;
    public override string ToString() => "VoiceEditUndo([redacted])";
}

public sealed class VoiceEditCaptureResult
{
    internal VoiceEditCaptureResult(VoiceEditTargetOutcome outcome, VoiceEditSelection? selection = null) { Outcome = outcome; Selection = selection; }
    public VoiceEditTargetOutcome Outcome { get; }
    public VoiceEditSelection? Selection { get; }
    public override string ToString() => $"VoiceEditCaptureResult({Outcome})";
}

public sealed class VoiceEditApplyResult
{
    internal VoiceEditApplyResult(VoiceEditTargetOutcome outcome, VoiceEditUndo? undo = null) { Outcome = outcome; Undo = undo; }
    public VoiceEditTargetOutcome Outcome { get; }
    public VoiceEditUndo? Undo { get; }
    public override string ToString() => $"VoiceEditApplyResult({Outcome})";
}

/// <summary>Explicit caller-pinned executable, held against mutation through the owned target lifetime.</summary>
public sealed class VoiceEditTargetArtifacts : IDisposable
{
    private readonly FileStream _lease;
    private VoiceEditTargetArtifacts(string path, FileStream lease) { ExecutablePath = path; _lease = lease; }
    public string ExecutablePath { get; }
    internal void EnsureOpen() { if (!_lease.CanRead) throw new ObjectDisposedException(nameof(VoiceEditTargetArtifacts)); }
    public static async Task<VoiceEditTargetArtifacts> OpenAsync(string path, long bytes, string sha256, CancellationToken token = default)
    {
        if (!LocalEditDeveloperBuild.IsAbsoluteLocal(path) || bytes <= 0 || sha256 is not { Length: 64 } ||
            sha256.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new InvalidDataException("Invalid Voice Edit target artifact identity.");
        var full = Path.GetFullPath(path);
        if (Path.GetFileName(full) != "voice-edit-target.exe") throw new InvalidDataException("Unexpected target executable name.");
        for (var directory = new DirectoryInfo(Path.GetDirectoryName(full)!); directory is not null; directory = directory.Parent)
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Linked target artifacts are unavailable.");
        if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Linked target executable is unavailable.");
        var lease = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (lease.Length != bytes || Convert.ToHexString(await SHA256.HashDataAsync(lease, token).ConfigureAwait(false)).ToLowerInvariant() != sha256)
                throw new InvalidDataException("Voice Edit target artifact identity differs.");
            return new(full, lease);
        }
        catch { lease.Dispose(); throw; }
    }
    public void Dispose() => _lease.Dispose();
}

/// <summary>One authenticated cooperative editor. Never discovers or writes to another application's windows.</summary>
public sealed class VoiceEditTargetClient : IAsyncDisposable
{
    private static readonly byte[] EmptyToken = new byte[16];
    private readonly Guid _identity = Guid.NewGuid();
    private readonly OwnedChildPrivatePipe _pipe;
    private readonly WindowsOwnedProcess _process;
    private readonly SemaphoreSlim _calls = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly object _disposeGate = new();
    private Task? _disposeTask;
    private ulong _sequence;
    private volatile bool _faulted;
    private volatile bool _disposed;
    private readonly bool _contractMode;
    private VoiceEditTargetClient(OwnedChildPrivatePipe pipe, WindowsOwnedProcess process, bool contractMode)
    { _pipe = pipe; _process = process; _contractMode = contractMode; }
    public Task Exited => _process.ParentExit;
    public bool IsAvailable => !_faulted && !_disposed && !_process.ParentExit.IsCompleted;
    public static Task<VoiceEditTargetClient> StartAsync(VoiceEditTargetArtifacts artifacts, CancellationToken token = default) => StartCoreAsync(artifacts, null, token);
    internal static Task<VoiceEditTargetClient> StartContractAsync(VoiceEditTargetArtifacts artifacts, bool dropApplyResponse = false, CancellationToken token = default) =>
        StartCoreAsync(artifacts, dropApplyResponse ? "--headless-contract-drop-apply-response" : "--headless-contract", token);
    private static async Task<VoiceEditTargetClient> StartCoreAsync(VoiceEditTargetArtifacts artifacts, string? mode, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(artifacts); artifacts.EnsureOpen();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token); deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var pipe = OwnedChildPrivatePipe.Create("whisperdesk-edit-");
        WindowsOwnedProcess? process = null;
        var connected = pipe.Stream.WaitForConnectionAsync(deadline.Token);
        try
        {
            var arguments = new List<string> { pipe.Name, Environment.ProcessId.ToString(CultureInfo.InvariantCulture) };
            if (mode is not null) arguments.Add(mode);
            process = await WindowsOwnedProcess.LaunchAsync(new ProcessRequest(artifacts.ExecutablePath, arguments),
                cancellationToken: deadline.Token).ConfigureAwait(false);
            await connected.ConfigureAwait(false); pipe.Authenticate(process.ProcessId);
            var hello = await ReadAsync(pipe, deadline.Token).ConfigureAwait(false);
            var payload = hello.Payload;
            using var actual = Process.GetProcessById(process.ProcessId);
            if (hello.Opcode != VoiceEditTargetOpcode.Hello || hello.Status != VoiceEditTargetStatus.Ready ||
                BinaryPrimitives.ReadUInt32LittleEndian(payload) != process.ProcessId ||
                BinaryPrimitives.ReadUInt64LittleEndian(payload.AsSpan(4)) != (ulong)actual.StartTime.ToUniversalTime().ToFileTimeUtc() ||
                payload[12] != (mode is null ? 0 : 1) || process.ParentExit.IsCompleted)
                throw new InvalidDataException("Voice Edit target greeting identity differs.");
            return new(pipe, process, mode is not null);
        }
        catch
        {
            deadline.Cancel(); pipe.Dispose(); try { await connected.ConfigureAwait(false); } catch { }
            if (process is not null) await process.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
    public async Task<VoiceEditCaptureResult> CaptureAsync(CancellationToken token = default)
    {
        var reply = await CallAsync(VoiceEditTargetOpcode.Capture, EmptyToken, [], token).ConfigureAwait(false);
        return reply.Status == VoiceEditTargetStatus.Captured
            ? new(VoiceEditTargetOutcome.Captured, new VoiceEditSelection(_identity, reply.Token, VoiceEditTargetWire.GetTextStrict(reply.Payload)))
            : new(Map(reply.Status));
    }
    public async Task<VoiceEditApplyResult> ApplyAsync(VoiceEditSelection selection, string candidate, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(selection);
        if (string.IsNullOrEmpty(candidate)) return new(VoiceEditTargetOutcome.Invalid);
        if (candidate.Length > 16384) return new(VoiceEditTargetOutcome.Limit);
        byte[] payload;
        try { payload = new UTF8Encoding(false, true).GetBytes(candidate); _ = VoiceEditTargetWire.GetTextStrict(payload); if (payload.Length > 16384) return new(VoiceEditTargetOutcome.Limit); }
        catch (Exception exception) when (exception is ArgumentException or InvalidDataException) { return new(VoiceEditTargetOutcome.Invalid); }
        var authority = selection.Consume(_identity); if (authority is null) return new(VoiceEditTargetOutcome.Stale);
        var reply = await CallAsync(VoiceEditTargetOpcode.Apply, authority, payload, token).ConfigureAwait(false);
        return reply.Status == VoiceEditTargetStatus.Applied ? new(VoiceEditTargetOutcome.Applied, new VoiceEditUndo(_identity, reply.Token)) : new(Map(reply.Status));
    }
    public async Task<VoiceEditTargetOutcome> UndoAsync(VoiceEditUndo undo, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(undo);var authority = undo.Consume(_identity);
        return authority is null ? VoiceEditTargetOutcome.Stale : Map((await CallAsync(VoiceEditTargetOpcode.Undo, authority, [], token).ConfigureAwait(false)).Status);
    }
    public async Task<VoiceEditTargetOutcome> RevokeAsync(CancellationToken token = default) => Map((await CallAsync(VoiceEditTargetOpcode.Revoke, EmptyToken, [], token).ConfigureAwait(false)).Status);
    public async Task<VoiceEditTargetOutcome> CloseAsync(CancellationToken token = default) => Map((await CallAsync(VoiceEditTargetOpcode.Close, EmptyToken, [], token).ConfigureAwait(false)).Status);
    internal async Task<VoiceEditTargetOutcome> SetContractDocumentAsync(string text, CancellationToken token = default)
    {
        if (!_contractMode) return VoiceEditTargetOutcome.Unavailable;
        return Map((await CallAsync(VoiceEditTargetOpcode.TestDocument, EmptyToken, new UTF8Encoding(false, true).GetBytes(text), token).ConfigureAwait(false)).Status);
    }
    internal async Task<VoiceEditTargetOutcome> SetContractSelectionAsync(uint start, uint end, CancellationToken token = default)
    {
        if (!_contractMode) return VoiceEditTargetOutcome.Unavailable;
        var payload = new byte[8];BinaryPrimitives.WriteUInt32LittleEndian(payload, start);BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(4), end);
        return Map((await CallAsync(VoiceEditTargetOpcode.TestSelection, EmptyToken, payload, token).ConfigureAwait(false)).Status);
    }
    private async Task<VoiceEditTargetMessage> CallAsync(VoiceEditTargetOpcode opcode, byte[] authority, byte[] payload, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, _stop.Token);deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var entered = false;var writeStarted = false;
        try
        {
            await _calls.WaitAsync(deadline.Token).ConfigureAwait(false);entered = true;
            if (!IsAvailable) return Failure(opcode, VoiceEditTargetStatus.Unsupported);
            var sequence = checked(++_sequence);
            var frame = VoiceEditTargetWire.Encode(opcode, sequence, VoiceEditTargetStatus.Request, authority, payload);
            writeStarted = true;
            await _pipe.Stream.WriteAsync(frame, deadline.Token).ConfigureAwait(false);
            var reply = await ReadAsync(_pipe, deadline.Token).ConfigureAwait(false);
            if (reply.Opcode != opcode || reply.Sequence != sequence || reply.Status == VoiceEditTargetStatus.Request)
                throw new InvalidDataException("Voice Edit target response identity differs.");
            if (reply.Status == VoiceEditTargetStatus.OutcomeUnknown) { _faulted = true; _pipe.Dispose(); }
            return reply;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or OperationCanceledException or InvalidOperationException or OverflowException)
        {
            if (entered) { _faulted = true;_pipe.Dispose(); }
            return Failure(opcode, writeStarted && opcode is VoiceEditTargetOpcode.Apply or VoiceEditTargetOpcode.Undo
                ? VoiceEditTargetStatus.OutcomeUnknown : VoiceEditTargetStatus.Unsupported);
        }
        finally { if (entered) _calls.Release(); }
    }
    private static VoiceEditTargetMessage Failure(VoiceEditTargetOpcode opcode, VoiceEditTargetStatus status) => new(opcode, 1, status, EmptyToken, []);
    private static async Task<VoiceEditTargetMessage> ReadAsync(OwnedChildPrivatePipe pipe, CancellationToken token)
    {
        var prefix = new byte[4];await pipe.Stream.ReadExactlyAsync(prefix, token).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadUInt32LittleEndian(prefix);
        if (length is < 40 or > 16424) throw new InvalidDataException("Invalid Voice Edit target response size.");
        var frame = new byte[4 + (int)length];prefix.CopyTo(frame, 0);
        await pipe.Stream.ReadExactlyAsync(frame.AsMemory(4), token).ConfigureAwait(false);
        return VoiceEditTargetWire.Decode(frame);
    }
    private static VoiceEditTargetOutcome Map(VoiceEditTargetStatus status) => status switch
    {
        VoiceEditTargetStatus.Captured => VoiceEditTargetOutcome.Captured, VoiceEditTargetStatus.Applied => VoiceEditTargetOutcome.Applied,
        VoiceEditTargetStatus.Undone => VoiceEditTargetOutcome.Undone, VoiceEditTargetStatus.Revoked => VoiceEditTargetOutcome.Revoked,
        VoiceEditTargetStatus.Closed => VoiceEditTargetOutcome.Closed, VoiceEditTargetStatus.NoSelection => VoiceEditTargetOutcome.NoSelection,
        VoiceEditTargetStatus.Stale => VoiceEditTargetOutcome.Stale, VoiceEditTargetStatus.InvalidRequest => VoiceEditTargetOutcome.Invalid,
        VoiceEditTargetStatus.Limit => VoiceEditTargetOutcome.Limit, VoiceEditTargetStatus.OutcomeUnknown => VoiceEditTargetOutcome.OutcomeUnknown,
        _ => VoiceEditTargetOutcome.Unavailable
    };
    public ValueTask DisposeAsync()
    {
        lock (_disposeGate) return new(_disposeTask ??= DisposeCoreAsync());
    }
    private async Task DisposeCoreAsync()
    {
        _disposed = true;_stop.Cancel();_pipe.Dispose();
        await _calls.WaitAsync().ConfigureAwait(false);
        try { await _process.DisposeAsync().ConfigureAwait(false); }
        finally { _calls.Release(); }
    }
}
