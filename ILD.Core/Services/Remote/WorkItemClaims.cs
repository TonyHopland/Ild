using System.Collections.Concurrent;
using System.Text.Json;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.Executors;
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
    IServiceScopeFactory scopes, BootstrapCredentials instance, ILogger<WorkItemClaims>? logger = null, TimeProvider? time = null) : IWorkItemClaims
{
    public const string ServerTooOld = "The WorkItem Server is older than this ILD. Update it first.";
    public const string MovedOn = "The work item was moved while this ILD was away";
    public const string Deleted = "The work item was deleted";
    public const string OnAnotherServer = "The run's work item is on another WorkItem Server";
    public const string KeyRefused = "The WorkItem Server refused this ILD's API key. Check it in Settings, under WorkItem Server.";

    // For everything one question takes, the wait for its turn included. Shorter than the client's own: after a sleep the first call may go out on a connection that no longer exists.
    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(20);

    private readonly WorkItemActor _actor = WorkItemActor.System(instance.Username, "recovery");
    private readonly SemaphoreSlim _turn = new(1, 1);
    private int _unanswered;
    private volatile string? _serverProblem;
    private readonly ConcurrentDictionary<string, byte> _sharedBranches = new(StringComparer.Ordinal);
    private volatile IReadOnlySet<Guid> _elsewhere = new HashSet<Guid>();
    private readonly ConcurrentDictionary<Guid, byte> _takenBack = new();
    // By work item: the branch its run is being given, null for a generated one. Every heartbeat says it meanwhile, or one sent
    // while git renames would hand the new name back.
    private readonly ConcurrentDictionary<string, string?> _renaming = new(StringComparer.Ordinal);

    public string? ServerProblem => _serverProblem;

    public async Task<ClaimSweep> SettleAllAsync(WorkItemServerOptions opts, CancellationToken ct = default)
    {
        using var scope = scopes.CreateScope();
        var sp = scope.ServiceProvider;
        // The heartbeat always asks for itself, with the full time from when its turn comes. The runs are read then too, so what
        // changed while it waited, such as a branch, is not told as it was.
        var settled = await InTurnAsync(async () =>
        {
            var store = sp.GetRequiredService<ILoopRunStore>();
            var live = await store.GetActiveRunsAsync();
            LoopRun[] asked = [.. live, .. await CancelledStillHeldAsync(store, live)];
            return await WithinAsync(t => SettleAsync(sp, opts, asked, t), ct);
        }, sharesNoAnswer: false, ct, ct);
        var runOutcomes = settled?.Where(o => !o.Run.ItemToMove).ToList();
        await EndLostAsync(sp, runOutcomes);
        if (settled is null || runOutcomes is null) return new ClaimSweep(false, []);
        await MoveCancelledAsync(sp, opts, settled.Where(o => o.Run.ItemToMove).ToList(), ct);
        await MoveToWhereTheyBelongAsync(sp, opts, runOutcomes, ct);
        return new ClaimSweep(true, runOutcomes.Where(IsOver).Select(o => o.Run.Id).ToList());
    }

    /// <summary>The cancelled runs whose item this ILD still has to move. A newer run of the item supersedes the move.</summary>
    private static async Task<IReadOnlyList<LoopRun>> CancelledStillHeldAsync(ILoopRunStore store, IReadOnlyList<LoopRun> live)
    {
        var owed = new List<LoopRun>();
        foreach (var run in (await store.GetRunsWithItemToMoveAsync()).Where(r => !IsAlive(r)).OrderByDescending(r => r.CompletedAt))
        {
            if (live.Concat(owed).Any(r => r.WorkItemId == run.WorkItemId))
                await store.SetItemToMoveAsync(run.Id, false);
            else
                owed.Add(run);
        }
        return owed;
    }

    private async Task MoveCancelledAsync(IServiceProvider sp, WorkItemServerOptions opts, IReadOnlyList<Outcome> cancelled, CancellationToken ct)
    {
        foreach (var (run, state, _, _) in cancelled)
        {
            if (state.State == RemoteClaimStates.Elsewhere) continue;
            try
            {
                if (state.State is RemoteClaimStates.Held or RemoteClaimStates.Lapsed)
                {
                    var moved = await WithinAsync(t => sp.GetRequiredService<IWorkItemServerClient>().TransitionAsync(opts, run.WorkItemId, new RemoteTransitionRequest
                    {
                        TargetStatus = RemoteWorkItemStatus.HumanFeedback,
                        Reason = HumanFeedbackReasons.RunCancelled,
                        Release = true,
                        ClaimNumber = run.ClaimNumber ?? 0,
                        ServerId = run.ServerId,
                        Branch = RunWorktreeNaming.ClaimedBranchOf(run),
                    }, _actor, t), ct);
                    // A refusal may be a proxy's 404; the next answer says whether the item is still ours to move.
                    if (!moved.Success) continue;
                    await sp.GetRequiredService<IWorkItemNotifier>().WorkItemStateChangedAsync(run.WorkItemId, state.Status ?? moved.ActualStatus, moved.ActualStatus);
                }
                await sp.GetRequiredService<ILoopRunStore>().SetItemToMoveAsync(run.Id, false);
            }
            catch (Exception ex) when (IsNoAnswer(ex, ct))
            {
                logger?.LogWarning(ex, "Run {RunId} is cancelled, but work item {WorkItemId} could not be moved to Needs you", run.Id, run.WorkItemId);
            }
        }
    }

    public async Task<bool> IsOfAnotherServerAsync(LoopRun run, CancellationToken ct = default)
    {
        using var scope = scopes.CreateScope();
        return run.ServerId is { } server
            && await SettingAsync(scope.ServiceProvider, AppSettingKeys.WorkItemServerId, ct) is { } current
            && current != server.ToString();
    }

    public IReadOnlyList<Guid> DrainTakenBack() => _takenBack.Keys.Where(id => _takenBack.TryRemove(id, out _)).ToList();

    public async Task<ClaimCheck> ConfirmAsync(string workItemId, Guid? runId, CancellationToken ct = default)
    {
        using var scope = scopes.CreateScope();
        var sp = scope.ServiceProvider;
        if (await OptionsAsync(sp, workItemId, ct) is not { } opts) return new ClaimCheck.Held();
        var runs = sp.GetRequiredService<ILoopRunStore>();
        var run = runId is { } id ? await runs.GetByIdAsync(id) : await runs.GetActiveByWorkItemAsync(workItemId);
        if (run is not null && await IsOfAnotherServerAsync(run, ct)) return new ClaimCheck.Refused(OnAnotherServer, null);
        return await AnsweredAsync(async () =>
        {
            if (run is null || !IsAlive(run)) return await CheckHolderAsync(sp, opts, workItemId, ct);
            var settled = await WithinAsync(t => InTurnAsync(() => SettleAsync(sp, opts, [run], t), sharesNoAnswer: true, ct, t), ct);
            await EndLostAsync(sp, settled);
            return settled switch
            {
                null => new ClaimCheck.Held(),
                [var outcome] => outcome.Check,
                _ => new ClaimCheck.NoAnswer(_serverProblem),
            };
        }, ct);
    }

    public async Task<ClaimCheck> RenameBranchAsync(LoopRun run, string branch, Func<Task<bool>> rename, CancellationToken ct = default)
    {
        var (claimed, renamed) = (false, false);
        _renaming[run.WorkItemId] = branch == RunWorktreeNaming.BranchFor(run.WorkItemId, run.Id) ? null : branch;
        try
        {
            var check = await ConfirmAsync(run.WorkItemId, run.Id, ct);
            claimed = check is ClaimCheck.Held { BranchInUse: false };
            if (claimed) renamed = await rename();
            return check;
        }
        finally
        {
            _renaming.TryRemove(run.WorkItemId, out _);
            // Without an answer the next heartbeat says it.
            if (claimed && !renamed) await ConfirmAsync(run.WorkItemId, run.Id, CancellationToken.None);
        }
    }

    public async Task<ClaimCheck> TakeBackAsync(LoopRun endedRun, RemoteWorkItemStatus status, CancellationToken ct = default)
    {
        using var scope = scopes.CreateScope();
        var sp = scope.ServiceProvider;
        if (await OptionsAsync(sp, endedRun.WorkItemId, ct) is not { } opts) return new ClaimCheck.Held();
        return await AnsweredAsync(() => WithinAsync<ClaimCheck>(async t =>
        {
            var client = sp.GetRequiredService<IWorkItemServerClient>();
            // Settles whether the server knows claims at all; an older one lets any caller move the item.
            if (await HeartbeatAsync(sp, opts, [], t) is null) return new ClaimCheck.Held();
            var resumed = await client.ResumeClaimAsync(opts, endedRun.WorkItemId, new RemoteResumeClaimRequest
            {
                Number = endedRun.ClaimNumber ?? 0,
                ServerId = endedRun.ServerId,
                Branch = RunWorktreeNaming.ClaimedBranchOf(endedRun),
                Status = status,
                Reason = "ILD took the item back to retry its run",
            }, _actor, t);
            if (resumed.Success) return new ClaimCheck.Held();
            if (resumed.ClaimedBy is { } claimedBy) return ClaimedBy(claimedBy);
            return new ClaimCheck.Refused(resumed.Reason ?? "The work item was moved on, so this run can no longer be retried", null);
        }, ct), ct);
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
        => ex is HttpRequestException or IOException or JsonException || (ex is OperationCanceledException and not RunLostItemException && !ct.IsCancellationRequested);

    private async Task<ClaimCheck> AnsweredAsync(Func<Task<ClaimCheck>> ask, CancellationToken ct)
    {
        try
        {
            return await ask();
        }
        catch (Exception ex) when (IsNoAnswer(ex, ct))
        {
            logger?.LogWarning(ex, "The WorkItem Server did not say whether this ILD still holds a work item");
            return new ClaimCheck.NoAnswer(_serverProblem);
        }
    }

    private sealed record Outcome(LoopRun Run, RemoteHeldItemState State, ClaimCheck Check, bool TakenBack);

    /// <summary>
    /// Asks when nobody else does. With <paramref name="sharesNoAnswer"/>, a question that got no answer while this one waited
    /// counts for this one too: a server that hangs would otherwise cost each in the queue the full time after the one before.
    /// </summary>
    /// <param name="caller">Cancelled only by who asks, not by the time that is up, which <paramref name="ct"/> may be.</param>
    private async Task<T> InTurnAsync<T>(Func<Task<T>> ask, bool sharesNoAnswer, CancellationToken caller, CancellationToken ct)
    {
        var before = Volatile.Read(ref _unanswered);
        await _turn.WaitAsync(ct);
        try
        {
            if (sharesNoAnswer && before != _unanswered) throw new HttpRequestException("The WorkItem Server did not answer the question before this one");
            try
            {
                return await ask();
            }
            catch (Exception ex) when (IsNoAnswer(ex, caller))
            {
                Interlocked.Increment(ref _unanswered);
                throw;
            }
        }
        finally
        {
            _turn.Release();
        }
    }

    /// <summary>Null when the server is older than claims.</summary>
    private async Task<IReadOnlyList<Outcome>?> SettleAsync(IServiceProvider sp, WorkItemServerOptions opts, IReadOnlyList<LoopRun> runs, CancellationToken ct)
    {
        if (await AskAsync(sp, opts, runs, ct) is not { } states) return null;
        var outcomes = new List<Outcome>();
        foreach (var run in runs)
        {
            if (!states.TryGetValue(run.WorkItemId, out var state)) continue;
            var outcome = state.State == RemoteClaimStates.Lapsed
                ? await TakeLapsedBackAsync(sp, opts, run, state, ct)
                : new Outcome(run, state, CheckOf(state), TakenBack: false);
            if (outcome.TakenBack)
            {
                _takenBack[run.Id] = 0;
                // It came back with the branch the item names, and the one asked for counts only while the item is held.
                if (_renaming.ContainsKey(run.WorkItemId) && await SettleAsync(sp, opts, [run], ct) is [var again]) outcome = again;
            }
            outcomes.Add(outcome);
        }
        return outcomes;
    }

    // Outside the turn: ending a run may wait for its loop, and no other run's heartbeat may wait for that.
    private async Task EndLostAsync(IServiceProvider sp, IReadOnlyList<Outcome>? outcomes)
    {
        foreach (var lost in outcomes?.Where(IsOver) ?? [])
            await EndAsync(sp, lost, ((ClaimCheck.Refused)lost.Check).Reason);
    }

    // A run whose item is on another server is left as it is.
    private static bool IsOver(Outcome outcome)
        => outcome.Check is ClaimCheck.Refused && outcome.State.State != RemoteClaimStates.Elsewhere;

    private async Task<Dictionary<string, RemoteHeldItemState>?> AskAsync(
        IServiceProvider sp, WorkItemServerOptions opts, IReadOnlyList<LoopRun> runs, CancellationToken ct)
    {
        var held = runs.Select(r => new RemoteHeldItem(r.WorkItemId, r.ClaimNumber ?? 0, BranchToClaim(r), r.ServerId)).ToList();
        var answer = await HeartbeatAsync(sp, opts, held, ct);
        foreach (var item in answer?.Items ?? [])
            WarnOfSharedBranch(item, held);
        // A run from before runs named their server is of the one that answers first.
        var unnamed = runs.Where(r => r.ServerId is null).Select(r => r.Id).ToList();
        if (answer is not null && unnamed.Count > 0)
            await sp.GetRequiredService<ILoopRunStore>().SetRunsServerAsync(answer.ServerId, unnamed);
        return answer?.Items.DistinctBy(s => s.Id).ToDictionary(s => s.Id, StringComparer.Ordinal);
    }

    /// <summary>The heartbeat, and what its answer says of the server. Null when the server is older than claims.</summary>
    private async Task<RemoteHeartbeatResponse?> HeartbeatAsync(
        IServiceProvider sp, WorkItemServerOptions opts, IReadOnlyList<RemoteHeldItem> held, CancellationToken ct)
    {
        RemoteHeartbeatResponse? answer;
        try
        {
            answer = await sp.GetRequiredService<IWorkItemServerClient>().HeartbeatAsync(opts, held, _actor, ct);
            // A server that has answered one is not older than claims: the 404 is a proxy's, say, while the server is down.
            if (answer is null && await SettingAsync(sp, AppSettingKeys.WorkItemServerAnsweredUrl, ct) == opts.BaseUrl)
                throw new HttpRequestException("The WorkItem Server did not answer the heartbeat, though it has before");
        }
        catch (HttpRequestException ex) when (ProblemOf(ex) is { } refusal)
        {
            await SetServerProblemAsync(sp, refusal, ct);
            throw;
        }
        if (answer is not null) await RememberServerAsync(sp, opts, answer.ServerId, ct);
        await SetServerProblemAsync(sp, answer is null ? ServerTooOld : null, ct);
        return answer;
    }

    private static string? ProblemOf(HttpRequestException ex) => ex.StatusCode switch
    {
        System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden => KeyRefused,
        >= System.Net.HttpStatusCode.InternalServerError => $"The WorkItem Server answers with an error ({(int)ex.StatusCode}). Check its log.",
        _ => null,
    };

    private static async Task<string?> SettingAsync(IServiceProvider sp, string key, CancellationToken ct)
        => sp.GetService<IAppSettingStore>() is { } settings ? (await settings.GetByKeyAsync(key, ct))?.Value : null;

    private static async Task RememberServerAsync(IServiceProvider sp, WorkItemServerOptions opts, Guid serverId, CancellationToken ct)
    {
        if (sp.GetService<IAppSettingStore>() is not { } settings) return;
        var known = await SettingAsync(sp, AppSettingKeys.WorkItemServerId, ct);
        // The first answer ever: every run there is, ended ones too, is of this server.
        if (known is null) await sp.GetRequiredService<ILoopRunStore>().SetRunsServerAsync(serverId);
        if (known != serverId.ToString()) await settings.UpsertAsync(AppSettingKeys.WorkItemServerId, serverId.ToString(), ct);
        if (await SettingAsync(sp, AppSettingKeys.WorkItemServerAnsweredUrl, ct) != opts.BaseUrl)
            await settings.UpsertAsync(AppSettingKeys.WorkItemServerAnsweredUrl, opts.BaseUrl, ct);
    }

    private async Task SetServerProblemAsync(IServiceProvider sp, string? problem, CancellationToken ct)
    {
        if (problem == _serverProblem) return;
        _serverProblem = problem;
        if (problem is not null) logger?.LogWarning("{Problem} Until then this ILD takes no new work", problem);
        if (sp.GetService<ISchedulerSettingsService>() is { } settings)
            await sp.GetRequiredService<IWorkItemNotifier>().SchedulerStateChangedAsync(await settings.GetIsPausedAsync(ct), await settings.GetMaxConcurrentAsync(ct));
    }

    private string? BranchToClaim(LoopRun run)
        => _renaming.TryGetValue(run.WorkItemId, out var renamedTo) ? renamedTo : RunWorktreeNaming.CustomBranchOf(run);

    private void WarnOfSharedBranch(RemoteHeldItemState item, IReadOnlyList<RemoteHeldItem> held)
    {
        if (!item.BranchInUse || _renaming.ContainsKey(item.Id)) _sharedBranches.TryRemove(item.Id, out _);
        else if (_sharedBranches.TryAdd(item.Id, 0))
            logger?.LogWarning("The run of work item {WorkItemId} works on branch {Branch}, and so does the run of another claimed item",
                item.Id, held.FirstOrDefault(h => h.Id == item.Id)?.Branch);
    }

    /// <summary>
    /// Moves items that are not where their runs are, because the server did not answer when the run moved on: to Needs
    /// you for a run that waits for a person, and out of it for one that was answered, which is driven if nobody does.
    /// Only one found so by two passes in a row, as the run's own move may be on its way.
    /// </summary>
    private async Task MoveToWhereTheyBelongAsync(IServiceProvider sp, WorkItemServerOptions opts, IReadOnlyList<Outcome> outcomes, CancellationToken ct)
    {
        var elsewhere = outcomes.Where(o => o.State is { State: RemoteClaimStates.Held, Status: { } status }
            && (status != RemoteWorkItemStatus.HumanFeedback ? WaitsForAPerson(o.Run) : WasAnswered(o.Run))).ToList();
        var before = _elsewhere;
        _elsewhere = elsewhere.Select(o => o.Run.Id).ToHashSet();
        foreach (var outcome in elsewhere.Where(o => before.Contains(o.Run.Id)))
        {
            try
            {
                if (WaitsForAPerson(outcome.Run)) await MoveToNeedsYouAsync(sp, opts, outcome, ct);
                else await MoveOutOfNeedsYouAsync(sp, opts, outcome, ct);
            }
            catch (Exception ex) when (IsNoAnswer(ex, ct))
            {
                logger?.LogWarning(ex, "Work item {WorkItemId} could not be moved to where its run {RunId} is", outcome.Run.WorkItemId, outcome.Run.Id);
            }
        }
    }

    private static bool WasAnswered(LoopRun run)
        => run is { Status: LoopRunStatus.Running, IsPaused: false, HumanFeedbackReason: null };

    private async Task MoveOutOfNeedsYouAsync(IServiceProvider sp, WorkItemServerOptions opts, Outcome outcome, CancellationToken ct)
    {
        var run = outcome.Run;
        var runs = sp.GetRequiredService<ILoopRunStore>();
        var driven = (await sp.GetRequiredService<ILoopEngine>().GetActiveRunIdsAsync()).Contains(run.Id);
        await runs.ReloadAsync(run);
        // One stopped half way into or out of a wait is the recovery's, which leaves its item in Needs you.
        if (!WasAnswered(run) || (!driven && await ParkedNode.UnfinishedWaitAsync(runs, run) is not null)) return;
        if (!await MoveAsRunAsync(sp, opts, run, RemoteWorkItemStatus.Running, "The run was answered", null, ct)) return;
        await sp.GetRequiredService<IWorkItemNotifier>().WorkItemStateChangedAsync(run.WorkItemId, RemoteWorkItemStatus.HumanFeedback, RemoteWorkItemStatus.Running);
        if (!driven && sp.GetService<IRecoveryManager>() is { } recovery) await recovery.RecoverRunAsync(run.Id);
    }

    private async Task<bool> MoveAsRunAsync(IServiceProvider sp, WorkItemServerOptions opts, LoopRun run,
        RemoteWorkItemStatus target, string? reason, string? actions, CancellationToken ct)
        => (await WithinAsync(t => sp.GetRequiredService<IWorkItemServerClient>().TransitionAsync(opts, run.WorkItemId, new RemoteTransitionRequest
        {
            TargetStatus = target,
            Actions = actions,
            Reason = reason,
            ClaimNumber = run.ClaimNumber ?? 0,
            ServerId = run.ServerId,
            Branch = RunWorktreeNaming.ClaimedBranchOf(run),
        }, _actor, t), ct)).Success;

    private async Task MoveToNeedsYouAsync(IServiceProvider sp, WorkItemServerOptions opts, Outcome outcome, CancellationToken ct)
    {
        var run = outcome.Run;
        if ((await sp.GetRequiredService<ILoopEngine>().GetActiveRunIdsAsync()).Contains(run.Id)) return;
        var runs = sp.GetRequiredService<ILoopRunStore>();
        var moved = false;
        // Under the run's lock, which an answer takes too: an answer given meanwhile moves the item to Running after this, never before.
        await runs.UnderRunLockAsync(run.Id, async () =>
        {
            await runs.ReloadAsync(run);
            if (!WaitsForAPerson(run)) return;
            var place = await PlaceOfAsync(sp, runs, run);
            moved = await MoveAsRunAsync(sp, opts, run, place.Status, place.Reason, place.Actions, ct);
        });
        if (moved)
            await sp.GetRequiredService<IWorkItemNotifier>().WorkItemStateChangedAsync(run.WorkItemId, outcome.State.Status!.Value, RemoteWorkItemStatus.HumanFeedback);
    }

    private static bool WaitsForAPerson(LoopRun run) => run.Status == LoopRunStatus.WaitingHuman && !run.IsShutdownHalted;

    private static ClaimCheck CheckOf(RemoteHeldItemState state) => state.State switch
    {
        RemoteClaimStates.Lost => ClaimedBy(state.ClaimedBy),
        RemoteClaimStates.Moved => new ClaimCheck.Refused(MovedOn, null),
        RemoteClaimStates.Gone => new ClaimCheck.Refused(Deleted, null),
        RemoteClaimStates.Elsewhere => new ClaimCheck.Refused(OnAnotherServer, null),
        _ => new ClaimCheck.Held(state.BranchInUse),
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
        var resumed = await client.ResumeClaimAsync(opts, run.WorkItemId, new RemoteResumeClaimRequest
        {
            Number = run.ClaimNumber ?? 0,
            ServerId = run.ServerId,
            // Its own branch, not the one a rename asks for: a busy one would cost the run its item.
            Branch = RunWorktreeNaming.ClaimedBranchOf(run),
            Status = place.Status,
            Actions = place.Actions,
            Reason = place.Reason,
        }, _actor, ct);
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
        if (WaitsForAPerson(run))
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
        await sp.GetRequiredService<ILoopEngine>().EndLostRunAsync(lost.Run.Id, reason, lost.State.Status);
        var notifier = sp.GetRequiredService<IWorkItemNotifier>();
        if (lost.State.State == RemoteClaimStates.Gone)
            await notifier.WorkItemDeletedAsync(lost.Run.WorkItemId, []);
        else if (lost.State.Status is { } status)
            await notifier.WorkItemStateChangedAsync(lost.Run.WorkItemId, status, status);
    }

    private static bool IsAlive(LoopRun run) => run.Status is LoopRunStatus.Running or LoopRunStatus.WaitingHuman;

    private async Task<T> WithinAsync<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        using var timeout = new CancellationTokenSource(AnswerTimeout, time ?? TimeProvider.System);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        return await call(either.Token);
    }
}
