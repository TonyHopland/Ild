using ILD.Core.Services.Interfaces;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations.Executors;

/// <summary>
/// Turns on the merge a work item's Merge = Allow stands for: the provider's own auto-merge where it can be had, otherwise
/// ILD's single attempt once CI is green. Which of the two was chosen is recorded on the run, so ILD never races the
/// provider's merge. Neither outcome is an error. Also turns the provider's auto-merge off again when Merge leaves Allow.
/// </summary>
public static class PrAutoMergeArming
{
    /// <summary>
    /// Arms the pull request, then reads the Merge permission again: a switch away from Allow saved while the provider was
    /// being called found nothing armed for its own disarm, so it is honoured here. A switch saved after this read finds the
    /// run armed and disarms it itself, so whichever finishes last, the pull request ends disarmed, or, when the provider
    /// refuses the cancel, a person is asked to cancel it there.
    /// </summary>
    /// <param name="expected">What the run's auto-merge is now: null for a pull request that was never armed.</param>
    /// <param name="mergeAllowed">Reads whether the Merge permission is Allow now.</param>
    /// <param name="ct">Cancels the caller's work; a read cancelled by it is not taken for an outage.</param>
    public static async Task ArmAsync(
        IRemoteProvider remote, ILoopRunStore? runs, IEventLogService? events, ILogger logger, Guid runId, PrAutoMerge? expected,
        string cloneUrl, string prUrl, Func<Task<bool>> mergeAllowed, CancellationToken ct = default)
    {
        var prNumber = RemotePrUrl.ExtractPrNumber(prUrl);
        if (string.IsNullOrEmpty(prNumber))
            return;

        var native = false;
        try { native = await remote.EnablePullRequestAutoMergeAsync(cloneUrl, prNumber); }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not turn on auto-merge for {PrUrl}; ILD will merge it", prUrl);
        }

        var recorded = runs is null
            || await runs.TrySetPrAutoMergeAsync(runId, expected, native ? PrAutoMerge.Native : PrAutoMerge.IldPending);
        // ILD's own merge reads the permission when it merges, so only the provider's needs the second look.
        if (!native || !recorded)
            return;

        bool? allowed;
        try { allowed = await mergeAllowed(); }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogWarning(ex, "Could not read the Merge permission again after turning on auto-merge for {PrUrl}", prUrl);
            allowed = null;
        }
        if (allowed == true)
            return;

        // Not known to be Allow: the provider's merge goes. A permission that could not be read is left to ILD's own
        // merge, which reads it again before it merges; one that is no longer Allow is disarmed like any switch to Ask.
        await DisarmAsync(remote, runs, events, logger, runId, cloneUrl, prUrl,
            allowed == false ? PrAutoMerge.Disarmed : PrAutoMerge.IldPending);
    }

    /// <summary>
    /// Cancels the auto-merge the provider holds for an armed (<see cref="PrAutoMerge.Native"/>) run, so it does not merge what
    /// a person now has to decide, and records <paramref name="next"/> on the run. A cancel the provider refuses is left for a
    /// person, who is asked in the run's event log and on the work item.
    /// </summary>
    public static async Task DisarmAsync(
        IRemoteProvider remote, ILoopRunStore? runs, IEventLogService? events, ILogger logger, Guid runId,
        string cloneUrl, string prUrl, PrAutoMerge next = PrAutoMerge.Disarmed)
    {
        var prNumber = RemotePrUrl.ExtractPrNumber(prUrl);
        var disarmed = !string.IsNullOrEmpty(prNumber) && !string.IsNullOrEmpty(cloneUrl)
            && await remote.DisablePullRequestAutoMergeAsync(cloneUrl, prNumber);

        if (disarmed)
        {
            if (runs is not null)
                await runs.TrySetPrAutoMergeAsync(runId, PrAutoMerge.Native, next);
            return;
        }

        // A run no longer armed was disarmed by another caller meanwhile: the provider has nothing left to cancel.
        if (runs is not null && !await runs.TrySetPrAutoMergeAsync(runId, PrAutoMerge.Native, PrAutoMerge.Native, "The provider did not cancel it."))
            return;
        logger.LogWarning("The provider did not cancel the auto-merge of {PrUrl} on run {RunId}", prUrl, runId);
        await events.TryAppendAsync(runId, EventType.PrMergeFailed, next == PrAutoMerge.Disarmed
            ? $"Merge is now Ask, but ILD could not cancel the auto-merge on {prUrl}. Please cancel it at the provider."
            : $"ILD could not confirm that Merge is still Allow, and could not cancel the auto-merge on {prUrl}. "
              + "Please cancel it at the provider unless Merge is Allow.", logger);
    }
}
