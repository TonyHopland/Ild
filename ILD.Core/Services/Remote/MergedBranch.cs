using ILD.Core.Services.Interfaces;
using ILD.Data.Enums;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Remote;

/// <summary>
/// The source branch of a pull request that has just been merged, by a person
/// or by ILD, as the Merge permission allows.
/// </summary>
public static class MergedBranch
{
    /// <summary>
    /// Delete the branch, best effort: the merge already happened, so a branch
    /// left behind holds nothing up. A failure is recorded on the run as
    /// <see cref="EventType.BranchDeleteFailed"/> and returned as the warning to
    /// show; null when the branch is gone.
    /// </summary>
    public static async Task<string?> TryDeleteAsync(
        IRemoteProvider remote, IWorkItemClaims? claims, IEventLogService? events, ILogger logger,
        string workItemId, Guid runId, string repoUrl, string branch)
    {
        var why = claims is null ? null : await claims.ConfirmAsync(workItemId, runId) switch
        {
            ClaimCheck.Refused refused => refused.Reason,
            ClaimCheck.NoAnswer => "the WorkItem Server did not answer",
            _ => null,
        };
        if (why is not null)
            return await WarnAsync($"PR merged, but the branch '{branch}' was not deleted: {why}.");

        bool deleted;
        try
        {
            deleted = await remote.DeleteBranchAsync(repoUrl, branch);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not delete branch {Branch} of run {RunId}", branch, runId);
            deleted = false;
        }
        if (deleted)
            return null;

        return await WarnAsync($"PR merged, but the branch '{branch}' could not be deleted.");

        async Task<string> WarnAsync(string warning)
        {
            await events.TryAppendAsync(runId, EventType.BranchDeleteFailed, warning, logger);
            return warning;
        }
    }
}
