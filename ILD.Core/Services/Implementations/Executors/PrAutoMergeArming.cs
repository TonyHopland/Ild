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
    /// <summary>The run states in which the provider may hold an auto-merge that a switch of Merge to Ask has to cancel.</summary>
    public static readonly IReadOnlyCollection<PrAutoMerge> MayBeArmedAtProvider =
        [PrAutoMerge.Native, PrAutoMerge.IldPendingUnconfirmed, PrAutoMerge.Disarming];

    /// <summary>
    /// Arms the pull request, then reads the Merge permission again: a switch away from Allow saved while the provider was
    /// being called found nothing armed for its own disarm, so it is honoured here, also when another writer changed the
    /// run's state meanwhile and this arming could not record its own. A switch saved after this read finds the run armed
    /// and disarms it itself, so whichever finishes last, the pull request ends disarmed, or, when the provider refuses the
    /// cancel, a person is asked to cancel it there.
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

        PrAutoMerge armed;
        try { armed = await remote.EnablePullRequestAutoMergeAsync(cloneUrl, prNumber) ? PrAutoMerge.Native : PrAutoMerge.IldPending; }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogWarning(ex, "Turning on auto-merge for {PrUrl} got no answer; ILD will merge it and cancels it at the provider on Ask", prUrl);
            armed = PrAutoMerge.IldPendingUnconfirmed;
        }

        var recorded = runs is null || await runs.TrySetPrAutoMergeAsync(runId, expected, armed);
        // ILD's own merge reads the permission when it merges, so only the provider's needs the second look.
        if (armed == PrAutoMerge.IldPending)
            return;

        var allowed = await ReadMergeAllowedAsync(mergeAllowed, logger, prUrl, ct);
        if (allowed == true)
            return;

        if (!recorded)
        {
            // The run's state belongs to the writer that changed it; only what this call turned on at the provider is
            // undone, and only when Merge is known not to be Allow, since that writer may have armed it for Allow.
            if (allowed == false && !await remote.DisablePullRequestAutoMergeAsync(cloneUrl, prNumber))
                await AskToCancelAsync(events, logger, runId, prUrl, PrAutoMerge.Disarmed);
            return;
        }

        // Not known to be Allow: the provider's merge goes. A permission that could not be read is left to ILD's own
        // merge, which reads it again before it merges; one that is no longer Allow is disarmed like any switch to Ask.
        await DisarmAsync(remote, runs, events, logger, runId, armed, cloneUrl, prUrl,
            allowed == false ? PrAutoMerge.Disarmed : PrAutoMerge.IldPending, mergeAllowed, ct);
    }

    /// <summary>
    /// Cancels the auto-merge the provider may hold for a run in state <paramref name="from"/>, so it does not merge what a
    /// person now has to decide, and records <paramref name="next"/> on the run. The cancel is claimed on the run first
    /// (<see cref="PrAutoMerge.Disarming"/>), so of two disarms at once only one can ask a person; a disarm that finds the
    /// claim already taken (<paramref name="from"/> is <see cref="PrAutoMerge.Disarming"/>, say after a restart) cancels
    /// again but asks nobody. A cancel the provider refuses is left for a person, who is asked in the run's event log and
    /// on the work item. Once disarmed, <paramref name="mergeAllowed"/> is read again: a switch back to Allow saved while
    /// the cancel was under way found the run still disarming and left the arming to this call.
    /// </summary>
    public static async Task DisarmAsync(
        IRemoteProvider remote, ILoopRunStore? runs, IEventLogService? events, ILogger logger, Guid runId, PrAutoMerge from,
        string cloneUrl, string prUrl, PrAutoMerge next = PrAutoMerge.Disarmed, Func<Task<bool>>? mergeAllowed = null,
        CancellationToken ct = default)
    {
        var claimed = from != PrAutoMerge.Disarming;
        if (claimed && runs is not null && !await runs.TrySetPrAutoMergeAsync(runId, from, PrAutoMerge.Disarming))
            return;

        var prNumber = RemotePrUrl.ExtractPrNumber(prUrl);
        var disarmed = !string.IsNullOrEmpty(prNumber) && !string.IsNullOrEmpty(cloneUrl)
            && await remote.DisablePullRequestAutoMergeAsync(cloneUrl, prNumber);

        if (!disarmed)
        {
            if (!claimed)
                return;
            if (runs is not null)
                await runs.TrySetPrAutoMergeAsync(runId, PrAutoMerge.Disarming, from, "The provider did not cancel it.");
            await AskToCancelAsync(events, logger, runId, prUrl, next);
            return;
        }

        if (runs is not null && !await runs.TrySetPrAutoMergeAsync(runId, PrAutoMerge.Disarming, next))
            return;
        if (next == PrAutoMerge.Disarmed && mergeAllowed is not null
            && await ReadMergeAllowedAsync(mergeAllowed, logger, prUrl, ct) == true)
            await ArmAsync(remote, runs, events, logger, runId, PrAutoMerge.Disarmed, cloneUrl, prUrl, mergeAllowed, ct);
    }

    private static async Task<bool?> ReadMergeAllowedAsync(Func<Task<bool>> mergeAllowed, ILogger logger, string prUrl, CancellationToken ct)
    {
        try { return await mergeAllowed(); }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogWarning(ex, "Could not read the Merge permission again for the auto-merge of {PrUrl}", prUrl);
            return null;
        }
    }

    private static async Task AskToCancelAsync(IEventLogService? events, ILogger logger, Guid runId, string prUrl, PrAutoMerge next)
    {
        logger.LogWarning("The provider did not cancel the auto-merge of {PrUrl} on run {RunId}", prUrl, runId);
        await events.TryAppendAsync(runId, EventType.PrMergeFailed, next == PrAutoMerge.Disarmed
            ? $"Merge is now Ask, but ILD could not cancel the auto-merge on {prUrl}. Please cancel it at the provider."
            : $"ILD could not confirm that Merge is still Allow, and could not cancel the auto-merge on {prUrl}. "
              + "Please cancel it at the provider unless Merge is Allow.", logger);
    }
}
