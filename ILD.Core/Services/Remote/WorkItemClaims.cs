using System.Text.Json;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Remote;

/// <remarks>
/// A singleton, since the heartbeat, the scheduler and every action of a person ask at the same time and only one of them may
/// take a lapsed item back. Each answer is applied in a scope of its own.
/// </remarks>
public sealed class WorkItemClaims(
    IServiceScopeFactory scopes, BootstrapCredentials instance, ILogger<WorkItemClaims>? logger = null) : IWorkItemClaims
{
    public const string ServerTooOld = "The WorkItem Server is older than this ILD. Update it first.";
    public const string MovedOn = "The work item was moved while this ILD was away";
    public const string Deleted = "The work item was deleted";

    // Shorter than the client's own: after a sleep the first call may go out on a connection that no longer exists.
    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(20);

    private readonly WorkItemActor _actor = WorkItemActor.System(instance.Username, "recovery");
    private readonly SemaphoreSlim _turn = new(1, 1);
    private volatile string? _serverProblem;

    public string? ServerProblem => _serverProblem;

    public async Task<ClaimSweep> SettleAllAsync(WorkItemServerOptions opts, CancellationToken ct = default)
    {
        using var scope = scopes.CreateScope();
        var sp = scope.ServiceProvider;
        var runs = await sp.GetRequiredService<ILoopRunStore>().GetActiveRunsAsync();
        if (await SettleAsync(sp, opts, runs, ct) is not { } outcomes) return new ClaimSweep(false, [], []);
        return new ClaimSweep(true,
            outcomes.Where(o => o.TakenBack).Select(o => o.Run.Id).ToList(),
            outcomes.Where(o => o.Check is ClaimCheck.Refused).Select(o => o.Run.Id).ToList());
    }

    public async Task<ClaimCheck> ConfirmAsync(string workItemId, Guid? runId, CancellationToken ct = default)
    {
        using var scope = scopes.CreateScope();
        var sp = scope.ServiceProvider;
        if (await OptionsAsync(sp, workItemId, ct) is not { } opts) return new ClaimCheck.Held();
        var runs = sp.GetRequiredService<ILoopRunStore>();
        var run = runId is { } id ? await runs.GetByIdAsync(id) : await runs.GetActiveByWorkItemAsync(workItemId);
        return await AnsweredAsync(async () =>
        {
            if (run is not null && IsAlive(run))
                return await SettleAsync(sp, opts, [run], ct) is [var outcome] ? outcome.Check : new ClaimCheck.Held();
            return await CheckHolderAsync(sp, opts, workItemId, ct);
        }, ct);
    }

    public async Task<ClaimCheck> TakeBackAsync(LoopRun endedRun, RemoteWorkItemStatus status, CancellationToken ct = default)
    {
        using var scope = scopes.CreateScope();
        var sp = scope.ServiceProvider;
        if (await OptionsAsync(sp, endedRun.WorkItemId, ct) is not { } opts) return new ClaimCheck.Held();
        return await AnsweredAsync(async () =>
        {
            var client = sp.GetRequiredService<IWorkItemServerClient>();
            // Settles whether the server knows claims at all; an older one lets any caller move the item.
            if (await WithinAsync(t => client.HeartbeatAsync(opts, [], _actor, t), ct) is null) return new ClaimCheck.Held();
            var resumed = await WithinAsync(t => client.ResumeClaimAsync(opts, endedRun.WorkItemId, new RemoteResumeClaimRequest
            {
                Number = endedRun.ClaimNumber ?? 0,
                Status = status,
                Reason = "ILD took the item back to retry its run",
            }, _actor, t), ct);
            if (resumed.Success) return new ClaimCheck.Held();
            if (resumed.ClaimedBy is { } claimedBy) return ClaimedBy(claimedBy);
            return new ClaimCheck.Refused(resumed.Reason ?? "The work item was moved on, so this run can no longer be retried", null);
        }, ct);
    }

    private static async Task<WorkItemServerOptions?> OptionsAsync(IServiceProvider sp, string workItemId, CancellationToken ct)
    {
        try
        {
            return await sp.GetRequiredService<IWorkItemServerOptionsResolver>().ResolveForWorkItemAsync(workItemId, ct);
        }
        catch (InvalidOperationException)
        {
            // No server is configured, so there is no board to share.
            return null;
        }
    }

    private async Task<ClaimCheck> CheckHolderAsync(IServiceProvider sp, WorkItemServerOptions opts, string workItemId, CancellationToken ct)
    {
        var item = await WithinAsync(t => sp.GetRequiredService<IWorkItemServerClient>().GetAsync(opts, workItemId, t), ct);
        if (item is null) return new ClaimCheck.Refused(Deleted, null);
        return item.Claim?.Holder is { IsYou: false } holder ? ClaimedBy(holder.Name) : new ClaimCheck.Held();
    }

    private static ClaimCheck.Refused ClaimedBy(string? name)
    {
        name ??= "another ILD";
        return new ClaimCheck.Refused($"Claimed by {name}", name);
    }

    /// <summary>Whether a call to the server failed without telling what it did.</summary>
    internal static bool IsNoAnswer(Exception ex, CancellationToken ct)
        => ex is HttpRequestException or IOException or JsonException || (ex is OperationCanceledException && !ct.IsCancellationRequested);

    private async Task<ClaimCheck> AnsweredAsync(Func<Task<ClaimCheck>> ask, CancellationToken ct)
    {
        try
        {
            return await ask();
        }
        catch (Exception ex) when (IsNoAnswer(ex, ct))
        {
            logger?.LogWarning(ex, "The WorkItem Server did not say whether this ILD still holds a work item");
            return new ClaimCheck.NoAnswer();
        }
    }

    private sealed record Outcome(LoopRun Run, RemoteHeldItemState State, ClaimCheck Check, bool TakenBack);

    /// <summary>Null when the server is older than claims.</summary>
    private async Task<IReadOnlyList<Outcome>?> SettleAsync(IServiceProvider sp, WorkItemServerOptions opts, IReadOnlyList<LoopRun> runs, CancellationToken ct)
    {
        var outcomes = new List<Outcome>();
        await _turn.WaitAsync(ct);
        try
        {
            if (await AskAsync(sp, opts, runs, ct) is not { } states) return null;
            foreach (var run in runs)
            {
                if (!states.TryGetValue(run.WorkItemId, out var state)) continue;
                outcomes.Add(state.State == RemoteClaimStates.Lapsed
                    ? await TakeLapsedBackAsync(sp, opts, run, state, ct)
                    : new Outcome(run, state, CheckOf(state), TakenBack: false));
            }
        }
        finally
        {
            _turn.Release();
        }

        // Outside the turn: ending a run removes its worktree, and no other run's heartbeat may wait for that.
        foreach (var lost in outcomes.Where(o => o.Check is ClaimCheck.Refused))
            await EndAsync(sp, lost, ((ClaimCheck.Refused)lost.Check).Reason);
        return outcomes;
    }

    private async Task<Dictionary<string, RemoteHeldItemState>?> AskAsync(
        IServiceProvider sp, WorkItemServerOptions opts, IReadOnlyList<LoopRun> runs, CancellationToken ct)
    {
        var held = runs.Select(r => new RemoteHeldItem(r.WorkItemId, r.ClaimNumber ?? 0)).ToList();
        var answer = await WithinAsync(t => sp.GetRequiredService<IWorkItemServerClient>().HeartbeatAsync(opts, held, _actor, t), ct);
        var problem = answer is null ? ServerTooOld : null;
        if (problem != _serverProblem)
        {
            _serverProblem = problem;
            if (problem is not null) logger?.LogWarning("{Problem} Until then this ILD takes no new work", problem);
            if (sp.GetService<ISchedulerSettingsService>() is { } settings)
                await sp.GetRequiredService<IWorkItemNotifier>().SchedulerStateChangedAsync(await settings.GetIsPausedAsync(ct), await settings.GetMaxConcurrentAsync(ct));
        }
        return answer?.Items.DistinctBy(s => s.Id).ToDictionary(s => s.Id, StringComparer.Ordinal);
    }

    private static ClaimCheck CheckOf(RemoteHeldItemState state) => state.State switch
    {
        RemoteClaimStates.Lost => ClaimedBy(state.ClaimedBy),
        RemoteClaimStates.Moved => new ClaimCheck.Refused(MovedOn, null),
        RemoteClaimStates.Gone => new ClaimCheck.Refused(Deleted, null),
        _ => new ClaimCheck.Held(),
    };

    private async Task<Outcome> TakeLapsedBackAsync(
        IServiceProvider sp, WorkItemServerOptions opts, LoopRun run, RemoteHeldItemState lapsed, CancellationToken ct)
    {
        var runs = sp.GetRequiredService<ILoopRunStore>();
        // A run that ended since it was read gave its claim up itself; the item must not be held for it again.
        await runs.ReloadAsync(run);
        if (!IsAlive(run)) return new Outcome(run, lapsed, new ClaimCheck.Held(), TakenBack: false);

        var client = sp.GetRequiredService<IWorkItemServerClient>();
        var place = await PlaceOfAsync(sp, runs, run);
        var resumed = await WithinAsync(t => client.ResumeClaimAsync(opts, run.WorkItemId, new RemoteResumeClaimRequest
        {
            Number = run.ClaimNumber ?? 0,
            Status = place.Status,
            Actions = place.Actions,
            Reason = place.Reason,
        }, _actor, t), ct);
        if (!resumed.Success)
        {
            var now = await AskAsync(sp, opts, [run], ct) is { } states ? states.GetValueOrDefault(run.WorkItemId, lapsed) : lapsed;
            // Still nobody's, but not to be had either, such as when another item now works on its branch.
            var check = now.State == RemoteClaimStates.Lapsed
                ? new ClaimCheck.Refused(resumed.Reason ?? "The WorkItem Server did not give the work item back", null)
                : CheckOf(now);
            return new Outcome(run, now, check, TakenBack: false);
        }

        logger?.LogInformation("Took work item {WorkItemId} back for run {RunId} as {Status}", run.WorkItemId, run.Id, place.Status);
        await sp.GetRequiredService<IWorkItemNotifier>().WorkItemStateChangedAsync(run.WorkItemId, lapsed.Status ?? place.Status, place.Status);
        return new Outcome(run, lapsed with { State = RemoteClaimStates.Held, Status = place.Status }, new ClaimCheck.Held(), TakenBack: true);
    }

    /// <summary>Where the item of a live run belongs, whatever the timeout made of it.</summary>
    private static async Task<(RemoteWorkItemStatus Status, string? Reason, string? Actions)> PlaceOfAsync(IServiceProvider sp, ILoopRunStore runs, LoopRun run)
    {
        if (run.Status == LoopRunStatus.WaitingHuman && !run.IsShutdownHalted)
        {
            var reason = run.HumanFeedbackReason ?? "The run waits for a person";
            var actions = ParkedNode.WaitingVisitOf(run, await runs.GetRunNodesAsync(run.Id)) is { } visit
                ? ParkedNode.Actions(await ParkedNode.AnswersAtAsync(runs, run, visit.LoopNodeId, reason))
                : null;
            return (RemoteWorkItemStatus.HumanFeedback, reason, actions);
        }
        if (run.HumanFeedbackReason == HumanFeedbackReasons.RecoveryRequiresReview)
            return (RemoteWorkItemStatus.HumanFeedback, run.HumanFeedbackReason, null);

        const string takenBack = "ILD took the item back to continue its run";
        return await IsWaitingForCapacityAsync(sp, runs, run)
            ? (RemoteWorkItemStatus.WaitingForIld, takenBack, null)
            : (RemoteWorkItemStatus.Running, takenBack, null);
    }

    // The capacity gate parks a run before it starts the node, so such a run is still Running with nobody driving it, no
    // execution under way and no question asked.
    private static async Task<bool> IsWaitingForCapacityAsync(IServiceProvider sp, ILoopRunStore runs, LoopRun run)
        => run.Status == LoopRunStatus.Running
            && !(await sp.GetRequiredService<ILoopEngine>().GetActiveRunIdsAsync()).Contains(run.Id)
            && await runs.GetRunningNodeIdAsync(run.Id) is null
            && await ParkedNode.UnfinishedWaitAsync(runs, run) is null;

    private async Task EndAsync(IServiceProvider sp, Outcome lost, string reason)
    {
        logger?.LogInformation("Run {RunId} lost work item {WorkItemId} and is ended: {Reason}", lost.Run.Id, lost.Run.WorkItemId, reason);
        await sp.GetRequiredService<ILoopEngine>().StopRunAsync(lost.Run.Id, reason);
        var notifier = sp.GetRequiredService<IWorkItemNotifier>();
        if (lost.State.State == RemoteClaimStates.Gone)
            await notifier.WorkItemDeletedAsync(lost.Run.WorkItemId, []);
        else if (lost.State.Status is { } status)
            await notifier.WorkItemStateChangedAsync(lost.Run.WorkItemId, status, status);
    }

    private static bool IsAlive(LoopRun run) => run.Status is LoopRunStatus.Running or LoopRunStatus.WaitingHuman;

    private static async Task<T> WithinAsync<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(AnswerTimeout);
        return await call(timeout.Token);
    }
}
