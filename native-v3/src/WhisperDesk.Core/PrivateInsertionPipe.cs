namespace WhisperDesk.Core;

internal sealed class PrivateInsertionPipe : IDisposable
{
    private readonly OwnedChildPrivatePipe _inner;
    private PrivateInsertionPipe(OwnedChildPrivatePipe inner) => _inner = inner;
    internal string Name => _inner.Name;
    internal System.IO.Pipes.NamedPipeServerStream Stream => _inner.Stream;

    internal static PrivateInsertionPipe Create()
    {
        try { return new(OwnedChildPrivatePipe.Create("whisperdesk-insertion-")); }
        catch (OwnedChildPrivatePipeValidationException) { throw new InsertionProtocolException(); }
    }

    internal void Authenticate(int ownedProcessId)
    {
        try { _inner.Authenticate(ownedProcessId); }
        catch (OwnedChildPrivatePipeValidationException) { throw new InsertionProtocolException(); }
    }

    public void Dispose() => _inner.Dispose();
}
