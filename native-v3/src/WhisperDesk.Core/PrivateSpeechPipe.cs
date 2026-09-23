namespace WhisperDesk.Core;

internal sealed class PrivateSpeechPipe : IDisposable
{
    private readonly OwnedChildPrivatePipe _inner;
    private PrivateSpeechPipe(OwnedChildPrivatePipe inner) => _inner = inner;
    internal string Name => _inner.Name;
    internal System.IO.Pipes.NamedPipeServerStream Stream => _inner.Stream;

    internal static PrivateSpeechPipe Create()
    {
        try { return new(OwnedChildPrivatePipe.Create("whisperdesk-")); }
        catch (OwnedChildPrivatePipeValidationException) { throw SpeechWire.Invalid(); }
    }

    internal void Authenticate(int ownedProcessId)
    {
        try { _inner.Authenticate(ownedProcessId); }
        catch (OwnedChildPrivatePipeValidationException) { throw SpeechWire.Invalid(); }
    }
    public void Dispose() => _inner.Dispose();
}
