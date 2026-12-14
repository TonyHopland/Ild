using ILD.Core.Services.Interfaces;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations.Executors;

/// <summary>
/// Turns on the merge a work item's Merge = Allow stands for: the provider's own auto-merge where it can be had, otherwise
/// ILD's single attempt once CI is green. Which of the two was chosen is recorded on the run, so ILD never races the
/// provider's merge. Neither outcome is an error.
/// </summary>
public static class PrAutoMergeArming
{
    /// <param name="expected">What the run's auto-merge is now: null for a pull request that was never armed.</param>
    public static async Task ArmAsync(
        IRemoteProvider remote, ILoopRunStore? runs, ILogger? logger, Guid runId, PrAutoMerge? expected, string cloneUrl, string prUrl)
    {
        var prNumber = RemotePrUrl.ExtractPrNumber(prUrl);
        if (string.IsNullOrEmpty(prNumber))
            return;

        var native = false;
        try { native = await remote.EnablePullRequestAutoMergeAsync(cloneUrl, prNumber); }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Could not turn on auto-merge for {PrUrl}; ILD will merge it", prUrl);
        }

        if (runs is not null)
            await runs.TrySetPrAutoMergeAsync(runId, expected, native ? PrAutoMerge.Native : PrAutoMerge.IldPending);
    }
}
