namespace WhisperDesk.Core;

internal readonly struct LocalEditAttemptIdentity
{
    internal LocalEditAttemptIdentity(Guid sessionId, Guid attemptId)
    {
        if (sessionId == Guid.Empty || attemptId == Guid.Empty)
            throw new ArgumentException("The local edit attempt identity is invalid.");
        SessionId = sessionId;
        AttemptId = attemptId;
    }

    internal Guid SessionId { get; }
    internal Guid AttemptId { get; }
    internal bool IsValid => SessionId != Guid.Empty && AttemptId != Guid.Empty;
}

internal interface ILocalEditPeerFactory
{
    ILocalEditAttemptOwner CreateOwner(LocalEditAttemptIdentity identity);
}

internal interface ILocalEditAttemptOwner
{
    Task<LocalEditConnection> OpenAsync();
    Task<LocalEditPeerExit> Exit { get; }
    void RequestRetirement();
    Task RetirementConfirmed { get; }
}

internal sealed class LocalEditConnection
{
    internal LocalEditConnection(Stream duplex)
    {
        ArgumentNullException.ThrowIfNull(duplex);
        if (!duplex.CanRead || !duplex.CanWrite)
            throw new ArgumentException("The local edit connection is invalid.", nameof(duplex));
        Duplex = duplex;
    }

    internal Stream Duplex { get; }
}

internal sealed class LocalEditPeerExit
{
    internal LocalEditPeerExit(int exitCode) => ExitCode = exitCode;
    internal int ExitCode { get; }
}
