namespace ILD.Core.Services.Implementations;

/// <summary>The managed agent installs ILD has queued or running now, for a step that needs one of them to wait on.</summary>
public sealed class AgentInstallsUnderWay
{
    private readonly Lock _gate = new();
    // A null key stands for any agent: ILD has not yet said which ones it will install.
    private readonly List<string?> _keys = [];
    private TaskCompletionSource _ended = NewSignal();

    /// <summary>Counts the install of <paramref name="agentKey"/>, or of an agent not yet known (null), as under way until the result is disposed.</summary>
    public IDisposable Begin(string? agentKey)
    {
        lock (_gate) _keys.Add(agentKey);
        return new Ending(this, agentKey);
    }

    public bool Covers(string agentKey)
    {
        lock (_gate) return _keys.Any(key => key is null || key == agentKey);
    }

    /// <summary>Returns once no install of <paramref name="agentKey"/> is under way, however it ended.</summary>
    public async Task WaitAsync(string agentKey, CancellationToken ct)
    {
        while (true)
        {
            Task ended;
            lock (_gate)
            {
                if (!Covers(agentKey)) return;
                ended = _ended.Task;
            }
            await ended.WaitAsync(ct);
        }
    }

    private void End(string? agentKey)
    {
        TaskCompletionSource ended;
        lock (_gate)
        {
            _keys.Remove(agentKey);
            (ended, _ended) = (_ended, NewSignal());
        }
        ended.SetResult();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Ending(AgentInstallsUnderWay installs, string? agentKey) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0) installs.End(agentKey);
        }
    }
}
