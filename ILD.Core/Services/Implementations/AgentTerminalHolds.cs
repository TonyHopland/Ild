namespace ILD.Core.Services.Implementations;

/// <summary>An agent terminal is open for the run, so nothing may advance it until the terminal is closed.</summary>
public sealed class AgentTerminalOpenException() : Exception(Text)
{
    public const string Code = "agent-terminal-open";
    public const string Text = "An agent terminal is open for this run. Close it, then try again.";
}

/// <summary>The run's files are being removed, so nothing may advance it: the run is as good as gone.</summary>
public sealed class RunBeingRemovedException() : HumanFeedbackRefusedException("This run is being removed.");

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
    private readonly Dictionary<Guid, Removal> _removing = new();

    private sealed class Removal
    {
        public int Claims;
        public List<Action> Waiting { get; } = [];
    }

    public bool AnyOpen
    {
        get { lock (_lock) return _open.Count > 0; }
    }

    public bool IsOpen(Guid runId)
    {
        lock (_lock) return _open.ContainsKey(runId);
    }

    /// <summary>Whether the run's files are being removed.</summary>
    public bool IsBeingRemoved(Guid runId)
    {
        lock (_lock) return _removing.ContainsKey(runId);
    }

    /// <summary>Whether an agent terminal or the removal of its files holds the run, so automatic progress passes it over for now.</summary>
    public bool IsHeld(Guid runId)
    {
        lock (_lock) return _open.ContainsKey(runId) || _removing.ContainsKey(runId);
    }

    /// <summary>Claims the run for a terminal; null while one is open or the run is being advanced.</summary>
    public Terminal? TryOpen(Guid runId)
    {
        lock (_lock)
        {
            if (_open.ContainsKey(runId) || _advancing.ContainsKey(runId) || _removing.ContainsKey(runId)) return null;
            return _open[runId] = new Terminal(this, runId);
        }
    }

    /// <summary>
    /// Claims the run for as long as something advances it; null while a terminal is open or the run's files are being removed.
    /// Several may advance at once.
    /// </summary>
    public IDisposable? TryAdvance(Guid runId)
    {
        lock (_lock)
        {
            if (_open.ContainsKey(runId) || _removing.ContainsKey(runId)) return null;
            _advancing[runId] = _advancing.GetValueOrDefault(runId) + 1;
            return new Advance(this, runId);
        }
    }

    /// <summary>As <see cref="TryAdvance"/>, for an act that is refused rather than passed over: the refusal says what holds the run.</summary>
    public IDisposable AdvanceOrRefuse(Guid runId)
    {
        lock (_lock)
        {
            return TryAdvance(runId)
                ?? throw (_removing.ContainsKey(runId) ? new RunBeingRemovedException() : new AgentTerminalOpenException());
        }
    }

    /// <summary>
    /// Ends the run's terminal as <see cref="EndAsync(Guid, TimeSpan)"/> does, and until the claim is disposed keeps another from
    /// opening, the run from advancing and what waited for the terminal from running: for what removes the run's files.
    /// </summary>
    public async Task<IDisposable> EndAndClaimAsync(Guid runId, TimeSpan limit)
    {
        Terminal? terminal;
        lock (_lock)
        {
            if (!_removing.TryGetValue(runId, out var removal)) _removing[runId] = removal = new Removal();
            removal.Claims++;
            _open.TryGetValue(runId, out terminal);
        }
        var claim = new Claim(this, runId);
        if (terminal is not null) await EndAsync([terminal], limit);
        return claim;
    }

    /// <summary>
    /// Runs <paramref name="action"/> once the run's terminal has closed and nothing is removing its files; at once when neither
    /// holds it.
    /// </summary>
    public void WhenClosed(Guid runId, Action action)
    {
        lock (_lock)
        {
            if (_open.TryGetValue(runId, out var terminal))
            {
                terminal.OnClosed.Add(action);
                return;
            }
            if (_removing.TryGetValue(runId, out var removal))
            {
                removal.Waiting.Add(action);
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
            Action[] due = [];
            lock (holds._lock)
            {
                if (!holds._open.TryGetValue(runId, out var current) || current != this) return;
                holds._open.Remove(runId);
                if (holds._removing.TryGetValue(runId, out var removal)) removal.Waiting.AddRange(OnClosed);
                else due = [.. OnClosed];
            }
            _closed.TrySetResult();
            foreach (var action in due) action();
        }
    }

    private sealed class Claim(AgentTerminalHolds holds, Guid runId) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            Action[] due;
            lock (holds._lock)
            {
                var removal = holds._removing[runId];
                if (--removal.Claims > 0) return;
                holds._removing.Remove(runId);
                // A terminal that outlived the wait for it keeps what waits for it.
                if (holds._open.TryGetValue(runId, out var terminal))
                {
                    terminal.OnClosed.AddRange(removal.Waiting);
                    return;
                }
                due = [.. removal.Waiting];
            }
            foreach (var action in due) action();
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
