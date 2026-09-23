using System.Threading.Channels;

namespace WhisperDesk.Core.Tests;

internal sealed class FakeLocalEditPeerFactory : ILocalEditPeerFactory
{
    private readonly Queue<FakeLocalEditAttemptOwner> _owners = new();

    internal int CreateCount { get; private set; }
    internal List<LocalEditAttemptIdentity> Identities { get; } = [];
    internal Action? DuringCreate { get; set; }
    internal bool FailCreate { get; set; }

    internal void Enqueue(FakeLocalEditAttemptOwner owner) => _owners.Enqueue(owner);

    public ILocalEditAttemptOwner CreateOwner(LocalEditAttemptIdentity identity)
    {
        CreateCount++;
        Identities.Add(identity);
        if (FailCreate) throw new InvalidOperationException("secret-factory-diagnostic");
        var owner = _owners.Count == 0 ? new FakeLocalEditAttemptOwner() : _owners.Dequeue();
        DuringCreate?.Invoke();
        return owner;
    }
}

internal sealed class FakeLocalEditAttemptOwner : ILocalEditAttemptOwner
{
    private readonly TaskCompletionSource<LocalEditConnection> _open = NewSource<LocalEditConnection>();
    private readonly TaskCompletionSource<LocalEditPeerExit> _exit = NewSource<LocalEditPeerExit>();
    private readonly TaskCompletionSource _retirement = NewSource();
    private int _retireCount;

    internal FakeLocalEditAttemptOwner(bool holdOpen = false, bool autoConfirmRetirement = true)
    {
        HoldOpen = holdOpen;
        AutoConfirmRetirement = autoConfirmRetirement;
        if (!holdOpen) _open.TrySetResult(new LocalEditConnection(Stream));
    }

    internal FakeDuplexStream Stream { get; } = new();
    internal bool HoldOpen { get; }
    internal bool AutoConfirmRetirement { get; }
    internal int OpenCount { get; private set; }
    internal int RetirementRequestCount => Volatile.Read(ref _retireCount);
    internal TaskCompletionSource OpenCalled { get; } = NewSource();
    internal TaskCompletionSource RetirementRequested { get; } = NewSource();
    internal TaskCompletionSource RetirementConfirmationObserved { get; } = NewSource();
    internal Action? OnRetirementConfirmationGet { get; set; }

    public Task<LocalEditConnection> OpenAsync()
    {
        OpenCount++;
        OpenCalled.TrySetResult();
        return _open.Task;
    }

    public Task<LocalEditPeerExit> Exit => _exit.Task;

    public void RequestRetirement()
    {
        if (Interlocked.Increment(ref _retireCount) == 1)
        {
            RetirementRequested.TrySetResult();
            if (AutoConfirmRetirement) _retirement.TrySetResult();
        }
    }

    public Task RetirementConfirmed
    {
        get
        {
            RetirementConfirmationObserved.TrySetResult();
            OnRetirementConfirmationGet?.Invoke();
            return _retirement.Task;
        }
    }

    internal void CompleteOpen() => _open.TrySetResult(new LocalEditConnection(Stream));
    internal void FailOpen() => _open.TrySetException(new InvalidOperationException("secret-open-diagnostic"));
    internal void CompleteExit(int code = 0) => _exit.TrySetResult(new LocalEditPeerExit(code));
    internal void CompleteRetirement() => _retirement.TrySetResult();

    private static TaskCompletionSource NewSource() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static TaskCompletionSource<T> NewSource<T>() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);
}

internal sealed class FakeDuplexStream : Stream
{
    private readonly Channel<byte[]> _reads = Channel.CreateUnbounded<byte[]>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false, AllowSynchronousContinuations = false });
    private readonly MemoryStream _writes = new();
    private readonly Channel<int> _readProgress = Channel.CreateUnbounded<int>();
    private byte[]? _current;
    private int _offset;
    private int _totalRead;
    private readonly object _writeGate = new();

    internal TaskCompletionSource WriteObserved { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource ReadWaiting { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource EofReturned { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal bool IgnoreReadCancellation { get; set; }

    internal byte[] Written
    {
        get { lock (_writeGate) return _writes.ToArray(); }
    }

    internal void Feed(params byte[][] chunks)
    {
        foreach (var chunk in chunks) _reads.Writer.TryWrite(chunk.ToArray());
    }

    internal void CompleteReads() => _reads.Writer.TryComplete();

    internal async Task WaitForBytesReadAsync(int minimum, CancellationToken cancellationToken = default)
    {
        while (Volatile.Read(ref _totalRead) < minimum)
            await _readProgress.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (_current is null || _offset == _current.Length)
        {
            if (!_reads.Reader.TryRead(out _current))
            {
                ReadWaiting.TrySetResult();
                var effectiveToken = IgnoreReadCancellation ? CancellationToken.None : cancellationToken;
                if (!await _reads.Reader.WaitToReadAsync(effectiveToken).ConfigureAwait(false))
                {
                    EofReturned.TrySetResult();
                    return 0;
                }
                if (!_reads.Reader.TryRead(out _current)) continue;
            }
            _offset = 0;
        }
        var count = Math.Min(buffer.Length, _current.Length - _offset);
        _current.AsMemory(_offset, count).CopyTo(buffer);
        _offset += count;
        var total = Interlocked.Add(ref _totalRead, count);
        _readProgress.Writer.TryWrite(total);
        return count;
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_writeGate) _writes.Write(buffer.Span);
        WriteObserved.TrySetResult();
        return ValueTask.CompletedTask;
    }

    public override void Flush() { }
    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
