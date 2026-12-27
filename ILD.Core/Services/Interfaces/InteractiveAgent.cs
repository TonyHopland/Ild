using ILD.Core.Services.RunHosts;
using ILD.Data.DTOs;

namespace ILD.Core.Services.Interfaces;

/// <summary>Why an agent's CLI is not opened in a terminal, said to the person who asked for it.</summary>
public sealed class AgentTerminalRefusedException(string message) : Exception(message);

/// <summary>What one session has used since an agent terminal opened.</summary>
public sealed record SessionUsage(string SessionId, TokenUsage Used);

/// <summary>
/// An agent's CLI made ready to be opened in a terminal. Disposing it releases what was opened for the launch (its model
/// gateway token and files), so it lives as long as the terminal.
/// </summary>
public sealed class InteractiveAgent(
    RunCommand command, string notStartedHelp, Func<CancellationToken, Task<IReadOnlyList<SessionUsage>>> saveSessions, Func<ValueTask> dispose) : IAsyncDisposable
{
    public RunCommand Command { get; } = command;

    /// <summary>What to do about a CLI that cannot be started.</summary>
    public string NotStartedHelp { get; } = notStartedHelp;

    /// <summary>
    /// Stores what the CLI has written of its sessions so far, and says what each of them has used since the terminal
    /// opened, where the CLI says. Never fails the terminal.
    /// </summary>
    public Task<IReadOnlyList<SessionUsage>> SaveSessionsAsync(CancellationToken ct) => saveSessions(ct);

    public ValueTask DisposeAsync() => dispose();
}
