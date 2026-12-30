using System.Collections.Concurrent;

namespace ILD.Core.Services.Implementations;

/// <summary>
/// The managed agent installs ILD has queued or running now, for a step that needs one of them to wait on, and
/// why each agent's last install failed, for Settings to show.
/// </summary>
public sealed class AgentInstallsUnderWay
{
    private readonly Lock _gate = new();
    // A null key stands for any agent: ILD has not yet said which ones it will install.
    private readonly List<(string? Key, bool Installs)> _keys = [];
    private TaskCompletionSource _ended = NewSignal();
    private readonly ConcurrentDictionary<string, string> _failures = new();

    /// <summary>Counts an install of <paramref name="agentKey"/> as under way until the result is disposed.</summary>
    public IDisposable Begin(string agentKey) => Add(agentKey, installs: true);

    /// <summary>
    /// Has a waiting step wait for <paramref name="agentKey"/>, or for any agent (null), until the result is disposed:
    /// it may turn out to need no install, so it is not reported as installing.
    /// </summary>
    public IDisposable Expect(string? agentKey) => Add(agentKey, installs: false);

    private Ending Add(string? agentKey, bool installs)
    {
        lock (_gate) _keys.Add((agentKey, installs));
        return new Ending(this, agentKey, installs);
    }

    public bool Covers(string agentKey)
    {
        lock (_gate) return _keys.Any(entry => entry.Key is null || entry.Key == agentKey);
    }

    /// <summary>Whether an install of this very agent is queued or running; unlike <see cref="Covers"/>, one only expected does not count.</summary>
    public bool IsInstalling(string agentKey)
    {
        lock (_gate) return _keys.Contains((agentKey, true));
    }

    public void RecordFailure(string agentKey, string error) => _failures[agentKey] = error;

    public void ClearFailure(string agentKey) => _failures.TryRemove(agentKey, out _);

    public string? FailureOf(string agentKey) => _failures.GetValueOrDefault(agentKey);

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

    private void End(string? agentKey, bool installs)
    {
        TaskCompletionSource ended;
        lock (_gate)
        {
            _keys.Remove((agentKey, installs));
            (ended, _ended) = (_ended, NewSignal());
        }
        ended.SetResult();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Ending(AgentInstallsUnderWay owner, string? agentKey, bool installs) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0) owner.End(agentKey, installs);
        }
    }
}
