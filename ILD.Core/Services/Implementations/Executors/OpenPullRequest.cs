using ILD.Core.Services.Remote;
using ILD.Data.DTOs;
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.DependencyInjection;

namespace ILD.Core.Services.Implementations.Executors;

/// <summary>
/// What linking a run to the pull request already open for its branch takes,
/// for the Start node and the PR node.
/// </summary>
internal static class OpenPullRequest
{
    public static bool Targets(RemotePrResult pullRequest, string target)
        => pullRequest.TargetBranch is not { Length: > 0 } openTarget || openTarget == target;

    /// <summary>
    /// Read before the pull request is looked up or created, so the window cannot start after a comment posted
    /// meanwhile. Back-dated by the skew allowance: this stamp is ILD's clock and what it is compared against is the forge's.
    /// </summary>
    public static DateTime WatchStart() => DateTime.UtcNow - PrCommentLedger.ClockSkewAllowance;

    /// <summary>
    /// Without this the first heartbeat treats everything already on the pull request as seen, so what was said
    /// between the run getting it and that poll is never handed over. A ledger the run already has is kept.
    /// </summary>
    public static async Task WatchFromAsync(IServiceProvider sp, Guid runId, DateTime watchStart)
    {
        if (sp.GetService<ILoopRunStore>() is { } runs)
        {
            await PrCommentLedgerWriter.MutateAsync(runs, runId, state =>
                state ?? PrCommentLedger.Empty with { WatchedFrom = watchStart });
        }
    }
}
