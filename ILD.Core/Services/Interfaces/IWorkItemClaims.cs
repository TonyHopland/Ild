using ILD.Core.Services.Remote;
using ILD.Data.Entities;

namespace ILD.Core.Services.Interfaces;

/// <summary>Whether this ILD may act on a work item now, as the WorkItem Server says.</summary>
public abstract record ClaimCheck
{
    private ClaimCheck() { }

    /// <summary>This ILD holds the item, or nobody does and no run here needs to.</summary>
    /// <param name="BranchInUse">Another claimed item works on the branch that was asked for, so this one kept the branch it had.</param>
    public sealed record Held(bool BranchInUse = false) : ClaimCheck;

    /// <param name="Reason">What a person or agent is told, such as "Claimed by Gaming PC".</param>
    /// <param name="ClaimedBy">The ILD that holds the item, when one does.</param>
    public sealed record Refused(string Reason, string? ClaimedBy) : ClaimCheck;

    /// <summary>The server did not answer, so nothing may be changed yet.</summary>
    /// <param name="Problem">What is wrong with the server, when it answered at all, such as refusing the API key.</param>
    public sealed record NoAnswer(string? Problem = null) : ClaimCheck;
}

/// <param name="ServerKnowsClaims">False from a server that is older than claims, which said nothing about any run.</param>
/// <param name="Ended">The runs that lost their item and were ended.</param>
public sealed record ClaimSweep(bool ServerKnowsClaims, IReadOnlyList<Guid> Ended);

/// <summary>
/// This ILD's claims on work items. A run may go on only while the server still holds its item for this ILD under the
/// number the run was started with; a run that lost its item is ended here and the item is left as it is.
/// </summary>
public interface IWorkItemClaims
{
    /// <summary>
    /// Asks the server before something is changed on or for the item. A live run of the item here takes a lapsed claim
    /// back on the way, and is ended when it lost the item. <paramref name="runId"/> names the run when one acts or is
    /// acted on; null means the item's live run here, if any. An item nobody holds is not refused.
    /// </summary>
    Task<ClaimCheck> ConfirmAsync(string workItemId, Guid? runId, CancellationToken ct = default);

    /// <summary>
    /// The heartbeat of every live run, and what follows from its answer: a lapsed item is taken back in the status its
    /// run is in, a run whose item is lost, moved on or gone is ended. Throws when the server does not answer, and then
    /// ends nothing.
    /// </summary>
    Task<ClaimSweep> SettleAllAsync(WorkItemServerOptions opts, CancellationToken ct = default);

    /// <summary>
    /// The runs whose lapsed item became this ILD's again since this was last called, whoever took it back and whether or not
    /// that pass got to its end. Nothing resumed them.
    /// </summary>
    IReadOnlyList<Guid> DrainTakenBack();

    /// <summary>
    /// Claims <paramref name="branch"/> for the item of a live run and only then calls <paramref name="rename"/>, which gives
    /// the run that branch and answers whether it did; if not, the claim gets the run's own branch again. Not called for any
    /// answer but <see cref="ClaimCheck.Held"/> with the branch free.
    /// </summary>
    Task<ClaimCheck> RenameBranchAsync(LoopRun run, string branch, Func<Task<bool>> rename, CancellationToken ct = default);

    /// <summary>Takes the item of a run that has ended back into <paramref name="status"/>, for the run to be opened again.</summary>
    Task<ClaimCheck> TakeBackAsync(LoopRun endedRun, RemoteWorkItemStatus status, CancellationToken ct = default);

    /// <summary>Whether the run's item is on a server other than the one in use, whose item of that number is not this one.</summary>
    Task<bool> IsOfAnotherServerAsync(LoopRun run, CancellationToken ct = default);

    /// <summary>Why this ILD takes no new work from the server it uses, or null when it does.</summary>
    string? ServerProblem { get; }
}

public static class WorkItemClaimsExtensions
{
    /// <summary>
    /// <see cref="IWorkItemClaims.ConfirmAsync"/> for what a person, a chat or an agent asked for: throws
    /// <see cref="WorkItemClaimedException"/> or <see cref="WorkItemServerNoAnswerException"/> unless it may go on.
    /// </summary>
    public static async Task RequireAsync(this IWorkItemClaims claims, string workItemId, Guid? runId = null, CancellationToken ct = default)
        => (await claims.ConfirmAsync(workItemId, runId, ct)).Require();

    /// <summary>As <see cref="RequireAsync"/>, except that an item that no longer exists is left to the caller, which has an answer of its own for it.</summary>
    public static async Task RequireUnlessGoneAsync(this IWorkItemClaims claims, string workItemId, Guid? runId = null, CancellationToken ct = default)
    {
        var check = await claims.ConfirmAsync(workItemId, runId, ct);
        if (check is not ClaimCheck.Refused { Reason: WorkItemClaims.Deleted }) check.Require();
    }

    public static void Require(this ClaimCheck check)
    {
        switch (check)
        {
            case ClaimCheck.Refused refused: throw new WorkItemClaimedException(refused.Reason, refused.ClaimedBy);
            case ClaimCheck.NoAnswer: throw new WorkItemServerNoAnswerException();
        }
    }
}
