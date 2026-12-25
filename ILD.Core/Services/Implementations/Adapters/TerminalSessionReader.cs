using ILD.Core.Services.RunHosts;

namespace ILD.Core.Services.Implementations.Adapters;

/// <summary>
/// Follows the session files one agent terminal writes: each read takes only the whole lines added since the last one,
/// into the session's tally.
/// </summary>
internal sealed class TerminalSessionReader
{
    private readonly Dictionary<string, (long Read, AdapterUsageParser.SessionTally Tally)> _sessions = new(StringComparer.Ordinal);

    public async Task<AdapterUsageParser.SessionTally?> ReadAsync(
        IRunFiles files, int pieceBytes, string sessionId, string path, long from,
        Func<Task<AdapterUsageParser.SessionTally?>> open, CancellationToken ct)
    {
        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            if (await open() is not { } tally) return null;
            // Kept before the read: what a failed one had already added is the tally's, and it is read again.
            _sessions[sessionId] = session = (from, tally);
        }

        var length = await files.GetFileLengthAsync(path, ct) ?? session.Read;
        var end = await SessionFileReader.WholeLinesEndAsync(files, path, session.Read, length, pieceBytes, ct);
        if (end > session.Read)
        {
            using var lines = new StreamReader(SessionFileReader.OpenRange(files, path, session.Read, end - session.Read, pieceBytes));
            while (await lines.ReadLineAsync(ct) is { } line)
                session.Tally.AddLine(line);
        }
        _sessions[sessionId] = (Math.Max(end, session.Read), session.Tally);
        return session.Tally;
    }
}
