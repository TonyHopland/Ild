using System.Collections.Concurrent;

namespace ILD.Core.Services.Implementations;

/// <summary>Which open connections belong to which sign-in, so signing a session out closes them.</summary>
public sealed class SessionConnections
{
    // A closed session keeps its cancelled source: a connection that authenticated just before the sign-out
    // and registers just after it is then aborted at once.
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _sessions = new();

    /// <summary>Disposing the registration waits for a running <paramref name="abort"/>, so it never reaches a connection that has moved on.</summary>
    public CancellationTokenRegistration Register(Guid sessionId, Action abort)
        => Session(sessionId).Token.Register(abort);

    public void Close(Guid sessionId) => Session(sessionId).Cancel();

    private CancellationTokenSource Session(Guid sessionId) => _sessions.GetOrAdd(sessionId, _ => new CancellationTokenSource());
}
