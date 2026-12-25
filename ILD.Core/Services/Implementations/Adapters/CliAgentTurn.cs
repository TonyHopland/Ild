using System.Diagnostics;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts;
using ILD.Data.DTOs;

namespace ILD.Core.Services.Implementations.Adapters;

/// <summary>What one launch of a CLI is started with.</summary>
/// <param name="Environment">What the adapter sets for the launch; a null value unsets.</param>
/// <param name="Home">The <c>HOME</c> in place of ILD's own on its machine; setting the variable there has no effect.</param>
public sealed record AgentLaunch(
    ProcessStartInfo StartInfo,
    IReadOnlyDictionary<string, string?>? Environment = null,
    string? Home = null);

/// <summary>What a clean exit is when the output was not an event stream and was blank.</summary>
public enum BlankOutput
{
    /// <summary>The blank output is passed on as the answer.</summary>
    Answer,

    /// <summary>The turn succeeds, and a note that there was no answer (with what stderr said) stands in for it.</summary>
    Diagnostic,

    /// <summary>The turn fails with that note.</summary>
    Failure,
}

/// <summary>What one launch's standard output says, in the terms every CLI's stream is read into.</summary>
/// <param name="Text">What the agent answered, as the CLI's stream carried it.</param>
/// <param name="SessionId">The session the stream named, if it did.</param>
/// <param name="ProviderError">The provider's own message when the stream reported a failed turn, apart from the agent's narration.</param>
/// <param name="SawJsonEvents">Whether the output was an event stream at all; when it was not, the raw output stands in for a missing answer.</param>
/// <param name="RawStdout">The whole of standard output.</param>
/// <param name="Truncation">The error to fail with when the CLI ended its stream before its turn did, which a clean exit cannot make up for; null when it did not.</param>
public sealed record StreamResult(
    string Text,
    string? SessionId,
    string? ProviderError,
    bool SawJsonEvents,
    string RawStdout,
    string? Truncation = null);

/// <summary>
/// What is particular to one CLI in one agent turn: how it is launched, how its output reads, and where its session lives.
/// <see cref="CliAgentAdapterBase.ExecuteAsync"/> drives it, and owns everything every CLI shares: the worktree check, the model
/// gateway, starting the process, the timeouts and the kill, the processes the agent left running, the managed session (fork,
/// restore, save) and what a finished turn is classified as.
/// </summary>
public abstract class CliAgentTurn : IAsyncDisposable
{
    /// <summary>The CLI being started, named when it cannot be.</summary>
    public abstract string BinaryPath { get; }

    /// <summary>The files in the agent read root that the turn wrote for its CLI and that its launch points at.</summary>
    public LaunchFiles Files { get; } = new();

    /// <summary>What has to be in place before the launch: config files. The session is the base's (see <see cref="RestoreSessionAsync"/>).</summary>
    public virtual Task PrepareAsync() => Task.CompletedTask;

    // What each session's stamp was when nothing more of it needed storing.
    private readonly Dictionary<string, long?> _saved = new(StringComparer.Ordinal);

    // What each session's stamp was when the agent terminal opened.
    private readonly Dictionary<string, long?> _opened = new(StringComparer.Ordinal);

    /// <summary>What tells the entries of an agent terminal's sessions from those they held or copied.</summary>
    protected AdapterUsageParser.TerminalEntries Terminal { get; private set; } = new(DateTimeOffset.UtcNow);

    /// <summary>
    /// Notes what the sessions hold before an agent terminal opens, to tell what it gained. The one it is opened on is not
    /// noted: it is stored once even if the terminal adds nothing to it, as no step may have got to store it.
    /// </summary>
    public async Task PrepareInteractiveAsync(string? openedOn, CancellationToken ct)
    {
        Terminal = new(DateTimeOffset.UtcNow);
        foreach (var (sessionId, stamp) in await SessionStampsAsync(ct))
        {
            _opened[sessionId] = stamp;
            if (sessionId != openedOn) _saved[sessionId] = stamp;
        }
    }

    /// <summary>
    /// Reads what a session has used since the agent terminal opened, as the CLI's own files say it; null where they say
    /// nothing. Called for each session that changed since then, before the sessions are stored. What it returns is asked
    /// after all sessions are read and stored, and says what the session used.
    /// </summary>
    /// <param name="opened">The session's stamp when the terminal opened; null when it did not exist then.</param>
    protected virtual Task<Func<TokenUsage?>?> InteractiveUsageAsync(string sessionId, long? opened, CancellationToken ct)
        => Task.FromResult<Func<TokenUsage?>?>(null);

    /// <summary>
    /// Stores the sessions an agent terminal's CLI has written since they were last stored: the one it was opened on, and any
    /// other it started or continued, as the CLI's own commands for that do. Called while it runs and after it ended.
    /// </summary>
    /// <returns>What each session used since the terminal opened, and what could not be stored or read.</returns>
    public async Task<(IReadOnlyList<SessionUsage> Used, IReadOnlyList<Exception> Failures)> SaveInteractiveSessionsAsync(CancellationToken ct)
    {
        var failures = new List<Exception>();
        var stamps = await SessionStampsAsync(ct);

        // Read first: storing may run out of the time both share.
        var reads = new List<(string SessionId, Func<TokenUsage?> Used)>();
        foreach (var (sessionId, stamp) in stamps)
        {
            long? opened = null;
            if (_opened.TryGetValue(sessionId, out var held))
            {
                // Without its stamp, what it held already cannot be told from what it gained.
                if (held is null || held == stamp) continue;
                opened = held;
            }
            try
            {
                if (await InteractiveUsageAsync(sessionId, opened, ct) is { } read)
                    reads.Add((sessionId, read));
            }
            catch (Exception ex) { failures.Add(ex); }
        }

        foreach (var (sessionId, stamp) in stamps)
        {
            if (_saved.TryGetValue(sessionId, out var saved) && saved == stamp) continue;
            // One that cannot be saved leaves the others to save.
            try
            {
                if (await SaveInteractiveSessionAsync(sessionId, ct)) _saved[sessionId] = stamp;
            }
            catch (Exception ex) { failures.Add(ex); }
        }

        var used = new List<SessionUsage>();
        foreach (var (sessionId, read) in reads)
            if (read() is { } usage)
                used.Add(new SessionUsage(sessionId, usage));
        return (used, failures);
    }

    /// <summary>The CLI's sessions, each with a number that changes when it gains something, such as its length.</summary>
    protected abstract Task<IReadOnlyDictionary<string, long?>> SessionStampsAsync(CancellationToken ct);

    /// <summary>Stores a session an agent terminal wrote. In a home other work shares, one of another worktree is left alone.</summary>
    /// <returns>False when it is still to be stored, so the next save tries again.</returns>
    protected abstract Task<bool> SaveInteractiveSessionAsync(string sessionId, CancellationToken ct);

    /// <summary>
    /// The session the CLI is launched to resume, or null for a new one: what <see cref="ReadSessionAsync"/> made of the
    /// execution's session once it was forked and restored. Set by the base before the launch.
    /// </summary>
    public string? ResumeSessionId { get; internal set; }

    /// <summary>Whether <paramref name="sessionId"/> may be looked up and stored; a CLI whose ids become part of a file name refuses what would not be one.</summary>
    public virtual bool IsSessionId(string sessionId) => true;

    /// <summary>Brings the stored session back to where the CLI resumes it from, once it was forked. Runs for a managed session only.</summary>
    /// <returns>False when there is nothing to resume, so the CLI starts a new session. A failure that must end the turn throws <see cref="Failed"/>.</returns>
    public virtual Task<bool> RestoreSessionAsync(string sessionId) => Task.FromResult(true);

    /// <summary>
    /// Reads what the turn needs of the session it resumes (the total to count on from, whether the CLI has it), after the fork and
    /// the restore. Runs for every turn, with null when there is no session to resume.
    /// </summary>
    /// <returns>The session to launch the CLI on: <paramref name="sessionId"/>, or null when the CLI cannot resume it.</returns>
    public virtual Task<string?> ReadSessionAsync(string? sessionId) => Task.FromResult(sessionId);

    /// <summary>Stores the session the CLI left, after a managed turn that exited cleanly. Saving is observational: it never fails the turn.</summary>
    /// <returns>What the stored session says the agent answered, for a CLI whose stream can come without it; otherwise null.</returns>
    public virtual Task<string?> SaveSessionAsync(string sessionId) => Task.FromResult<string?>(null);

    /// <summary>The launch. A failure to build it is reported as a failure to start the CLI.</summary>
    public abstract Task<AgentLaunch> LaunchAsync();

    /// <summary>Writes what the CLI reads from standard input, and closes it where the CLI waits for that.</summary>
    public virtual Task SendInputAsync(IRunProcess process) => Task.CompletedTask;

    /// <summary>
    /// Writes <paramref name="prompt"/> to the CLI's standard input and closes it. A child that closed stdin early (it consumed enough
    /// and exited, or the exec stream dropped) is not an error: its stdout is kept and its exit code and output decide the turn. A write
    /// cut short by <paramref name="ct"/> ends quietly too, without closing stdin (which would wait on the same full pipe), so the
    /// caller's timeout path kills the process.
    /// </summary>
    protected static async Task WritePromptAsync(IRunProcess process, string prompt, CancellationToken ct)
    {
        try
        {
            await process.StandardInput.WriteAsync(prompt.AsMemory(), ct);
            await process.StandardInput.FlushAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or System.Net.WebSockets.WebSocketException)
        {
        }
        try { process.StandardInput.Close(); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or System.Net.WebSockets.WebSocketException) { }
    }

    /// <summary>Reads standard output to its end, keeping what <see cref="ParseStream"/> needs of it.</summary>
    public abstract Task ReadStdoutAsync(StreamReader stdout);

    public virtual Task<string> ReadStderrAsync(StreamReader stderr, CancellationToken ct) => stderr.ReadToEndAsync(ct);

    /// <summary>Called once the CLI was killed for outliving the turn, with the still running read of its standard output.</summary>
    public virtual Task AfterTimeoutAsync(Task stdout) => Task.CompletedTask;

    /// <summary>What <see cref="ReadStdoutAsync"/> kept, in the terms the base classifies the turn from. Called once, after the read.</summary>
    public abstract StreamResult ParseStream();

    /// <summary>What a clean exit whose output was not an event stream and was blank is.</summary>
    public virtual BlankOutput BlankOutput => BlankOutput.Answer;

    /// <summary>
    /// Whether a non-zero exit that gave no answer explains itself in its raw events, so the error ends with their tail
    /// rather than with the plain "no text" note.
    /// </summary>
    public virtual bool RawEventsExplainFailure => false;

    /// <summary>
    /// Whether the provider's error is the whole failure whatever the exit code, so that stderr is not part of the error text
    /// the throttle classifier reads. For a CLI that reports a failed turn as an event and logs its retries to stderr.
    /// </summary>
    public virtual bool ProviderErrorIsTheFailure => false;

    /// <summary>What a turn whose CLI ended by itself reported using, whether it succeeded or failed; null when it does not say.</summary>
    public virtual Task<TokenUsage?> UsageAsync() => Task.FromResult<TokenUsage?>(null);

    /// <summary>
    /// What a turn that did not finish had used until then, from what the CLI reported before its end; null when that is nothing.
    /// Called once the standard output is no longer read. <paramref name="ct"/> limits the read: the turn's own token may be cancelled.
    /// </summary>
    public virtual Task<TokenUsage?> StoppedUsageAsync(CancellationToken ct) => Task.FromResult<TokenUsage?>(null);

    /// <summary>Releases what the turn holds besides its <see cref="Files"/>. Runs however the turn ended, and must not throw.</summary>
    public virtual ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>Ends the turn with <paramref name="error"/> from anywhere in it.</summary>
    protected static AgentTurnFailedException Failed(string error) => new(NodeExecutionResult.Fail(error));
}

/// <summary>Thrown by a <see cref="CliAgentTurn"/> to end the turn with <see cref="Result"/> as it stands.</summary>
public sealed class AgentTurnFailedException(NodeExecutionResult result) : Exception(result.Error)
{
    public NodeExecutionResult Result { get; } = result;
}
