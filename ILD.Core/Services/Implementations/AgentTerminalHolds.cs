namespace ILD.Core.Services.Implementations;

/// <summary>An agent terminal is open for the run, so nothing may advance it until the terminal is closed.</summary>
public sealed class AgentTerminalOpenException() : Exception(Text)
{
    public const string Code = "agent-terminal-open";
    public const string Text = "An agent terminal is open for this run. Close it, then try again.";
}

/// <summary>
/// Which runs have an agent terminal open, and which are being advanced right now: the two exclude each other. Kept in memory
/// only, as a terminal does not outlive the process that bridges it, so a restart leaves no run held.
/// </summary>
public sealed class AgentTerminalHolds
{
    /// <summary>How long ending a terminal is waited for before what needs it gone goes ahead.</summary>
    public static readonly TimeSpan EndLimit = TimeSpan.FromSeconds(30);

    private readonly object _lock = new();
    private readonly Dictionary<Guid, Terminal> _open = new();
    private readonly Dictionary<Guid, int> _advancing = new();

    public bool AnyOpen
    {
        get { lock (_lock) return _open.Count > 0; }
    }

    public bool IsOpen(Guid runId)
    {
        lock (_lock) return _open.ContainsKey(runId);
    }

    /// <summary>Claims the run for a terminal; null while one is open or the run is being advanced.</summary>
    public Terminal? TryOpen(Guid runId)
    {
        lock (_lock)
        {
            if (_open.ContainsKey(runId) || _advancing.ContainsKey(runId)) return null;
            return _open[runId] = new Terminal(this, runId);
        }
    }

    /// <summary>Claims the run for as long as something advances it; null while a terminal is open. Several may advance at once.</summary>
    public IDisposable? TryAdvance(Guid runId)
    {
        lock (_lock)
        {
            if (_open.ContainsKey(runId)) return null;
            _advancing[runId] = _advancing.GetValueOrDefault(runId) + 1;
            return new Advance(this, runId);
        }
    }

    /// <summary>
    /// Ends the run's terminal as <see cref="EndAsync(Guid, TimeSpan)"/> does, and keeps another from opening until the claim is
    /// disposed: for what removes the run's files.
    /// </summary>
    public async Task<IDisposable> EndAndClaimAsync(Guid runId, TimeSpan limit)
    {
        Terminal? terminal;
        lock (_lock)
        {
            _advancing[runId] = _advancing.GetValueOrDefault(runId) + 1;
            _open.TryGetValue(runId, out terminal);
        }
        var claim = new Advance(this, runId);
        if (terminal is not null) await EndAsync([terminal], limit);
        return claim;
    }

    /// <summary>Runs <paramref name="action"/> once the run's terminal has closed; at once when none is open.</summary>
    public void WhenClosed(Guid runId, Action action)
    {
        lock (_lock)
        {
            if (_open.TryGetValue(runId, out var terminal))
            {
                terminal.OnClosed.Add(action);
                return;
            }
        }
        action();
    }

    /// <summary>Ends the run's terminal, if one is open, and waits for it to close, for at most <paramref name="limit"/>.</summary>
    public Task EndAsync(Guid runId, TimeSpan limit)
    {
        Terminal? terminal;
        lock (_lock) _open.TryGetValue(runId, out terminal);
        return terminal is null ? Task.CompletedTask : EndAsync([terminal], limit);
    }

    /// <summary>As <see cref="EndAsync(Guid, TimeSpan)"/>, for every open terminal.</summary>
    public Task EndAllAsync(TimeSpan limit)
    {
        Terminal[] terminals;
        lock (_lock) terminals = _open.Values.ToArray();
        return EndAsync(terminals, limit);
    }

    private static async Task EndAsync(Terminal[] terminals, TimeSpan limit)
    {
        foreach (var terminal in terminals) terminal.End();
        await Task.WhenAny(Task.WhenAll(terminals.Select(t => t.Closed)), Task.Delay(limit));
    }

    /// <summary>A run's claim by its terminal; disposing it lets the run advance again.</summary>
    public sealed class Terminal(AgentTerminalHolds holds, Guid runId) : IDisposable
    {
        private readonly CancellationTokenSource _ending = new();
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal List<Action> OnClosed { get; } = [];
        internal Task Closed => _closed.Task;

        /// <summary>Cancelled when the terminal has to close: the run is stopped or cleaned up, or ILD is shutting down.</summary>
        public CancellationToken Ending => _ending.Token;

        // Never disposed: a timer-less source holds nothing, and End may be called as the terminal closes.
        internal void End() => _ending.Cancel();

        public void Dispose()
        {
            lock (holds._lock)
            {
                if (!holds._open.TryGetValue(runId, out var current) || current != this) return;
                holds._open.Remove(runId);
            }
            _closed.TrySetResult();
            foreach (var action in OnClosed) action();
        }
    }

    private sealed class Advance(AgentTerminalHolds holds, Guid runId) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            lock (holds._lock)
            {
                if (holds._advancing[runId] == 1) holds._advancing.Remove(runId);
                else holds._advancing[runId]--;
            }
        }
    }
}
