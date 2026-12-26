using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.Entities;

namespace ILD.Tests.Fakes;

/// <summary>Claims that answer what the test says, until it says something else. A refusal does not end the run, as the real ones do.</summary>
internal sealed class FakeClaims : IWorkItemClaims, IRemoteRetryDelay
{
    public static readonly ClaimCheck Held = new ClaimCheck.Held();
    public static readonly ClaimCheck NoAnswer = new ClaimCheck.NoAnswer();
    public static readonly ClaimCheck Refused = new ClaimCheck.Refused("Claimed by Laptop", "Laptop");

    /// <summary>The two answers after which nothing may be changed, for a theory.</summary>
    public static ClaimCheck Not(bool refused) => refused ? Refused : NoAnswer;

    public static Type ThrownFor(bool refused) => refused ? typeof(WorkItemClaimedException) : typeof(WorkItemServerNoAnswerException);

    public ClaimCheck Answer { get; set; } = Held;

    public int Waits { get; private set; }

    /// <summary>What happens in the time a run waits; by default the server answers again.</summary>
    public Action? DuringWait { get; set; }

    public Task<ClaimCheck> ConfirmAsync(string workItemId, Guid? runId, CancellationToken ct = default) => Task.FromResult(Answer);

    public Task DelayAsync(TimeSpan delay, CancellationToken ct)
    {
        Waits++;
        if (DuringWait is null) Answer = Held;
        else DuringWait();
        ct.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task<ClaimSweep> SettleAllAsync(WorkItemServerOptions opts, CancellationToken ct = default) => throw new NotSupportedException();

    public IReadOnlyList<Guid> DrainTakenBack() => throw new NotSupportedException();

    public async Task<ClaimCheck> RenameBranchAsync(LoopRun run, string branch, Func<Task<bool>> rename, CancellationToken ct = default)
    {
        if (Answer is ClaimCheck.Held { BranchInUse: false }) await rename();
        return Answer;
    }

    public Task<ClaimCheck> TakeBackAsync(LoopRun endedRun, RemoteWorkItemStatus status, CancellationToken ct = default) => Task.FromResult(Answer);

    public bool OfAnotherServer { get; set; }

    public Task<bool> IsOfAnotherServerAsync(LoopRun run, CancellationToken ct = default) => Task.FromResult(OfAnotherServer);

    public string? ServerProblem => null;
}
