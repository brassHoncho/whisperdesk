using System.Buffers.Binary;
using System.Threading.Channels;
using WhisperDesk.Core;
using WhisperDesk.Vad.Protocol;

namespace WhisperDesk.VadClient.Tests;

internal static class Signals
{
    internal static TaskCompletionSource New() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal static TaskCompletionSource<T> New<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}

internal sealed class ClientFixture : IVadWindowsBindings
{
    internal readonly FakeLease Lease = new();
    internal readonly FakePipe Pipe = new();
    internal readonly FakeChild Child = new();
    internal Func<IVadRuntimeLease>? LeaseFactory;
    internal Func<IVadPipePort>? PipeFactory;
    internal Func<IVadChildPort>? ChildFactory;
    internal int Creates;
    public IVadRuntimeLease CreateLease(VadRuntimeDescriptor descriptor) { Interlocked.Increment(ref Creates); return LeaseFactory?.Invoke() ?? Lease; }
    public IVadPipePort CreatePipe() => PipeFactory?.Invoke() ?? Pipe;
    public IVadChildPort CreateChild(VadRuntimeDescriptor descriptor, string pipeName) => ChildFactory?.Invoke() ?? Child;
    internal IsolatedVadClient Client(TimeProvider? time = null) => new(ManifestTests.Approved(), this, time);
    internal void Retire() { Child.Exit.TrySetResult(new OwnedParentExit(0)); Child.Retired.TrySetResult(OwnedProcessRetirement.Create(OwnedRetirementKind.CreatedChildTreeExited)); }
}

internal sealed class FakeLease : IVadRuntimeLease
{
    internal Func<CancellationToken, Task> Verify = _ => Task.CompletedTask;
    internal Action? Rechecking, Releasing;
    internal int Releases;
    public Task VerifyAsync(CancellationToken token) => Verify(token);
    public void Recheck() => Rechecking?.Invoke();
    public void Dispose() { Interlocked.Increment(ref Releases); Releasing?.Invoke(); }
}
internal sealed class FakePipe : IVadPipePort
{
    internal readonly PeerStream Stream = new();
    internal Func<CancellationToken, Task> Connect = _ => Task.CompletedTask;
    internal Action? Releasing;
    internal int Releases, Authenticated;
    public string Name => "whisperdesk-vad-test";
    public Stream Duplex => Stream;
    public Task WaitForConnectionAsync(CancellationToken token) => Connect(token);
    public void Authenticate(int processId) { if (processId != 123) throw new IOException(); Authenticated++; }
    public void Dispose() { Interlocked.Increment(ref Releases); Releasing?.Invoke(); Stream.Dispose(); }
}
internal sealed class FakeChild : IVadChildPort
{
    internal readonly TaskCompletionSource<OwnedParentExit> Exit = Signals.New<OwnedParentExit>();
    internal readonly TaskCompletionSource<OwnedProcessRetirement> Retired = Signals.New<OwnedProcessRetirement>();
    internal readonly TaskCompletionSource Stopped = Signals.New();
    internal Func<CancellationToken, Task<OwnedProcessStartResult>> Start = _ => Task.FromResult(OwnedProcessStartResult.Started(123));
    internal Func<ValueTask>? Releasing;
    internal Func<Task<OwnedParentExit>>? ExitGetter;
    internal Func<Task<OwnedProcessRetirement>>? RetirementGetter;
    internal int Stops, Releases;
    public Task<OwnedProcessStartResult> StartAsync(CancellationToken token) => Start(token);
    public Task<OwnedParentExit> ParentExit => ExitGetter?.Invoke() ?? Exit.Task;
    public Task<OwnedProcessRetirement> RetirementConfirmed => RetirementGetter?.Invoke() ?? Retired.Task;
    public void RequestStop() { Interlocked.Increment(ref Stops); Stopped.TrySetResult(); }
    public ValueTask DisposeAsync() { Interlocked.Increment(ref Releases); return Releasing?.Invoke() ?? ValueTask.CompletedTask; }
}

// Independent in-memory transport boundary. It decodes real frames, not a mocked client.
internal sealed class PeerStream : Stream
{
    private readonly Channel<byte[]> _responses = Channel.CreateUnbounded<byte[]>();
    private readonly MemoryStream _written = new();
    private byte[]? _current;
    private int _offset;
    internal Func<VadMessage, Task<VadMessage?>>? Reply;
    internal readonly List<VadMessage> Requests = [];
    internal bool IgnoreCancellation, IgnoreDispose;
    internal readonly TaskCompletionSource InferSeen = Signals.New();
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
    {
        _written.Write(buffer.Span);
        if (_written.Length < 4) return;
        var bytes = _written.ToArray();
        var length = BinaryPrimitives.ReadInt32LittleEndian(bytes);
        if (bytes.Length < length + 4) return;
        if (bytes.Length != length + 4) throw new IOException();
        _written.SetLength(0);
        var request = VadWire.Decode(bytes.AsSpan(4));
        Requests.Add(request);
        if (request.Kind == VadMessageKind.Infer) InferSeen.TrySetResult();
        var response = Reply is null ? NormalReply(request) : await Reply(request);
        if (response is not null) Send(response);
    }
    internal static VadMessage NormalReply(VadMessage request) => request switch
    {
        VadIdentityMessage i => new VadIdentityMessage(VadMessageKind.Ready, i.RequestId, i.SessionId, i.ModelBytes, i.Hash, i.SampleRate, i.WindowSamples),
        VadInferMessage i => new VadResultMessage(i.RequestId, i.SessionId, i.FrameSequence, i.SampleOffset, i.RealSamples, 0.25f),
        VadEndMessage e => new VadEndMessage(VadMessageKind.Ended, e.RequestId, e.SessionId, e.RealSampleCount),
        _ => new VadSignalMessage(request.Kind == VadMessageKind.Start ? VadMessageKind.Started : VadMessageKind.Bye, request.RequestId, request.SessionId)
    };
    internal void Send(VadMessage response)
    {
        var body = VadWire.Encode(response);
        var frame = new byte[body.Length + 4];
        BinaryPrimitives.WriteInt32LittleEndian(frame, body.Length); body.CopyTo(frame, 4);
        _responses.Writer.TryWrite(frame);
    }
    internal void Eof() => _responses.Writer.TryComplete();
    internal void Raw(byte[] bytes) => _responses.Writer.TryWrite(bytes);
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
    {
        if (_current is null || _offset == _current.Length)
        {
            if (!await _responses.Reader.WaitToReadAsync(IgnoreCancellation ? default : token)) return 0;
            _current = await _responses.Reader.ReadAsync(); _offset = 0;
        }
        var take = Math.Min(buffer.Length, _current.Length - _offset);
        _current.AsMemory(_offset, take).CopyTo(buffer); _offset += take; return take;
    }
    protected override void Dispose(bool disposing) { if (!IgnoreDispose) Eof(); base.Dispose(disposing); }
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override Task FlushAsync(CancellationToken token) => Task.CompletedTask;
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
