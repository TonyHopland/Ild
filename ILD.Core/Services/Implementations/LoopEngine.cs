using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores;
using ILD.Data.Stores.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations;

/// <summary>
/// Sole state-machine for loop runs. Drives <see cref="INodeExecutor"/>
/// generators, performs all persistence (LoopRun, LoopRunNode, EventLog),
/// fires SignalR notifications, and routes via outgoing edges. Executors
/// are pure I/O — they yield <see cref="NodeOutcome"/> values; the engine
/// interprets them.
/// </summary>
public sealed partial class LoopEngine : ILoopEngine
{
    private readonly IServiceProvider _sp;
    private readonly INodeExecutorRegistry _registry;
    private readonly IRunNotifier _notifier;
    private readonly IRunProgressBuffer _progressBuffer;
    private readonly IWorkItemNotifier _workItemNotifier;
    private readonly IShutdownState _shutdown;
    private readonly IMaintenanceState _maintenance;
    private readonly BootstrapCredentials _instance;
    private readonly ILogger<LoopEngine> _logger;

    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _runCts = new();
    private readonly ConcurrentDictionary<Guid, Task> _runTasks = new();
    // The runs whose item is moving to Done. A pass that finds the item Done before its run is Completed must not cancel the run.
    private readonly ConcurrentDictionary<Guid, bool> _completing = new();
    private readonly Channel<QueuedChange> _changes = Channel.CreateUnbounded<QueuedChange>(new UnboundedChannelOptions { SingleReader = true });
    private int _changePublisherStarted;

    /// <summary>Upper bound for a crash/fail reason persisted to
    /// <c>LoopRun.HumanFeedbackReason</c>, whose column is <c>varchar(512)</c>
    /// (see <see cref="LoopRun.HumanFeedbackReason"/>'s <c>[MaxLength(512)]</c>).
    /// A reason longer than this — e.g. a flattened inner-exception chain — must
    /// be truncated before it reaches the store, otherwise the crash handler's
    /// own <c>SaveChanges</c> throws and the run is left stuck as Running.</summary>
    public const int MaxHumanFeedbackReasonLength = 512;

    public LoopEngine(
        IServiceProvider sp,
        INodeExecutorRegistry registry,
        IRunNotifier notifier,
        BootstrapCredentials instance,
        ILogger<LoopEngine> logger,
        IWorkItemNotifier? workItemNotifier = null,
        IRunProgressBuffer? progressBuffer = null,
        IShutdownState? shutdown = null,
        IMaintenanceState? maintenance = null)
    {
        _sp = sp;
        _registry = registry;
        _notifier = notifier;
        _instance = instance;
        _logger = logger;
        _workItemNotifier = workItemNotifier ?? new NoopWorkItemNotifier();
        _progressBuffer = progressBuffer ?? new RunProgressBuffer();
        // Defaulting to a never-signalled flag keeps an engine constructed
        // without one behaving exactly as it did before draining existed.
        _shutdown = shutdown ?? ShutdownState.NeverStopping;
        _maintenance = maintenance ?? MaintenanceState.Never;
    }

    /// <summary>A run as the actor of its work item's changes, named by its step when it is on one.</summary>
    private WorkItemActor RunActor(Guid runId, string workItemId, string? nodeLabel = null)
        => WorkItemActor.Agent(_instance.Username, runId, nodeLabel, workItemId);

    /// <summary>A start that never made a run: the scheduler asked for it, and nothing else acted.</summary>
    private WorkItemActor SchedulerActor => WorkItemActor.System(_instance.Username, "scheduler");

    public async Task StartRunAsync(string workItemId, long? claimNumber = null, CancellationToken cancellationToken = default)
    {
        using var scope = _sp.CreateScope();
        var sp = scope.ServiceProvider;
        var loopRunStore = sp.GetRequiredService<ILoopRunStore>();
        var workItems = sp.GetRequiredService<IWorkItemManager>();
        var templateStore = sp.GetRequiredService<ILoopTemplateStore>();

        var wi = await workItems.GetWorkItemAsync(workItemId)
            ?? throw new InvalidOperationException($"WorkItem '{workItemId}' not found");

        // At-most-one-active-run invariant: never start a second run while one is
        // already alive (Running or parked WaitingHuman) for this work item. A
        // duplicate would drive the same work item — and its worktree/branch —
        // concurrently. This is the safety net for races where the same item is
        // claimed twice (e.g. the stale-heartbeat reclaimer flipping a parked
        // run's item back to Ready after a human resumes it). The existing run
        // already owns the item, so this is a silent no-op.
        var existingActive = await loopRunStore.GetActiveByWorkItemAsync(workItemId);
        if (existingActive is not null)
        {
            _logger.LogWarning(
                "StartRunAsync skipped for work item {WorkItemId}: run {RunId} is already active ({Status})",
                workItemId, existingActive.Id, existingActive.Status);
            return;
        }

        // A start that cannot make a run parks the item with a reason of its own:
        // there is no run to carry it, and an earlier run of the item is not
        // what the reason is about.
        if (wi.StartBlock is { } block)
        {
            await workItems.ParkWithoutRunAsync(SchedulerActor, workItemId, block.Reason);
            return;
        }
        // By its stored name alone: a tag that happens to name another loop here never picks that one (ADR-0058).
        var names = await sp.GetRequiredService<ILocalNameBook>().ReadAsync(cancellationToken);
        var (loop, loopBlock) = WorkItemMatch.Loop(names, wi.LoopName, wi.Tags);
        if (loop is null)
        {
            await workItems.ParkWithoutRunAsync(SchedulerActor, workItemId, loopBlock!.Reason);
            return;
        }
        // Park instead of throwing for a broken template: an exception here
        // leaves the work item claimed as Running on the server with no run
        // driving it — stuck and holding a concurrency slot forever.
        var template = await templateStore.GetByIdAsync(loop.Id);
        var version = await templateStore.GetLatestVersionAsync(loop.Id);
        if (version is null)
        {
            await workItems.ParkWithoutRunAsync(SchedulerActor, workItemId, "Matched loop template has no version. Save the loop in the loop editor, then start the work item again.");
            return;
        }
        var startNode = await loopRunStore.GetStartNodeAsync(version.Id);
        if (startNode is null)
        {
            await workItems.ParkWithoutRunAsync(SchedulerActor, workItemId, "Matched loop template has no Start node");
            return;
        }

        // A work item with a custom branch name opts out of per-run naming, so
        // its branch may already exist: on origin, where the run continues it,
        // or held by an earlier run or another item. Settle that before the run
        // exists: an override needs no run id, so the answer is known early
        // enough to park the item without leaving a LoopRun row, a worktree, or
        // a held concurrency slot behind. See ADR-0008.
        var branchOverride = BranchNameRules.Normalize(wi.BranchNameOverride);
        var useExistingBranch = false;
        if (branchOverride is not null)
        {
            var branchNames = sp.GetRequiredService<IBranchNameOverrideService>();
            var verdict = await branchNames.InspectAsync(
                branchOverride, wi.RepositoryId, workItemId, wi.BaseBranchOverride, cancellationToken);
            var problem = verdict.Problem ?? (verdict.State == RemoteBranchState.Unknown
                ? verdict.UnknownReason
                    ?? $"Could not ask origin about branch `{branchOverride}`, so no run was started. Check the repository's connection and start the work item again."
                : null);
            if (problem is not null)
            {
                await workItems.ParkWithoutRunAsync(SchedulerActor, workItemId, problem);
                return;
            }
            useExistingBranch = verdict.State == RemoteBranchState.Existing;
        }

        var run = new LoopRun
        {
            Id = Guid.NewGuid(),
            WorkItemId = workItemId,
            LoopTemplateVersionId = version.Id,
            Status = LoopRunStatus.Running,
            StartedAt = DateTime.UtcNow,
            CurrentNodeId = startNode.Id,
            RepositoryId = wi.RepositoryId,
            ClaimNumber = claimNumber,
            // Pinned on the run, so a later edit to the work item's override
            // never renames the branch this run is already on.
            BranchName = branchOverride,
            // Pinned for the same reason, and because two nodes read it at very
            // different times: the Start node builds the worktree from this ref
            // and the PR node targets it, possibly hours later. Re-reading the
            // work item there would let an edit in between open a PR against a
            // branch the run was never rebased onto.
            BaseBranchOverride = BranchNameRules.Normalize(wi.BaseBranchOverride),
            // Decided once, from the remote's answer above: the Start and PR
            // nodes and the branch rename all go by it.
            UseExistingBranch = useExistingBranch,
            // The per-template setting controls crash recovery; pin it on the
            // run the same way the template version is pinned.
            RecoveryPolicy = template?.RecoveryPolicy ?? RecoveryPolicy.AutoResume,
        };
        try
        {
            await loopRunStore.CreateRunAsync(run);
        }
        catch (DbUpdateException)
        {
            // Another start inserted its run between the check above and this
            // insert, and the one-live-run index refused this one. The same
            // silent no-op as finding it there in the first place.
            if (await loopRunStore.GetActiveByWorkItemAsync(workItemId) is not { } winner) throw;
            _logger.LogWarning(
                "StartRunAsync skipped for work item {WorkItemId}: run {RunId} became active first",
                workItemId, winner.Id);
            return;
        }

        var eventLog = sp.GetRequiredService<IEventLogService>();
        try
        {
            await TrySafe(run.Id, () => eventLog.AppendAsync(run.Id, EventType.LoopRunStarted,
                $"Run started from loop {template?.Name ?? "(unknown)"}"));
            await workItems.TransitionAsync(RunActor(run.Id, workItemId), workItemId, RemoteWorkItemStatus.Running,
                reason: $"Run started from loop {template?.Name ?? "(unknown)"}", currentLoopRunId: run.Id);
            await loopRunStore.ClearWorkItemStatusReasonAsync(workItemId);
            await _notifier.RunStateChangedAsync(run.Id, LoopRunStatus.Running, LoopRunStatus.Running);
        }
        catch (Exception ex)
        {
            // Nothing will ever drive this run, so it must not stay alive: it
            // would hold the item's one live-run slot with nobody behind it.
            await TrySafe(run.Id, () => FailStartedRunAsync(run, loopRunStore, eventLog, DescribeException(ex)));
            throw;
        }

        _ = LaunchAsync(run.Id);
    }

    private async Task FailStartedRunAsync(LoopRun run, ILoopRunStore store, IEventLogService eventLog, string reason)
    {
        if (!await store.TryChangeRunAsync(run, r => r.Status == LoopRunStatus.Running, r =>
            {
                r.Status = LoopRunStatus.Failed;
                r.CompletedAt = DateTime.UtcNow;
                r.HumanFeedbackReason = HumanFeedbackReasons.RunCrashed;
            }))
            return;
        await TrySafe(run.Id, () => eventLog.AppendAsync(run.Id, EventType.LoopRunFailed, reason));
        if (_sp.GetService<IRunChecks>() is { } checks)
            await TrySafe(run.Id, () => checks.CancelRunAsync(run.Id));
        await _notifier.RunStateChangedAsync(run.Id, LoopRunStatus.Running, LoopRunStatus.Failed);
        QueueChange(new WorkItemChange(run.WorkItemId, run.Id, WorkItemChangeKind.Failed, reason));
    }

    private AgentTerminalHolds Holds => _sp.GetRequiredService<AgentTerminalHolds>();

    // Held while the run is advanced, so no agent terminal opens on it in between; refused while one is open or the run is removed.
    private IDisposable Advancing(Guid runId) => Holds.AdvanceOrRefuse(runId);

    public Task ResumeRecoveredRunAsync(Guid runId)
    {
        using var advancing = Holds.TryAdvance(runId);
        if (advancing is null) return Task.CompletedTask;
        // If a loop already owns this run, recovery must be a no-op: re-driving
        // would corrupt a live execution, and relaunching is already blocked by
        // the single-owner gate. This is what makes the periodic scheduler's
        // WaitingForIld resume calls — and the stuck-run watchdog — safe to
        // invoke against a run that may genuinely be mid-node.
        if (_runCts.ContainsKey(runId))
        {
            _logger.LogDebug("ResumeRecoveredRunAsync skipped for run {RunId}: already owned", runId);
            return Task.CompletedTask;
        }
        // Stale Running nodes left by the previous (dead) driver are interrupted
        // by RunUntilParkAsync at the start of the drive this relaunch schedules,
        // so recovery no longer needs to clear them here (issue #39).
        _ = LaunchAfterAwaitAsync(runId);
        return Task.CompletedTask;
    }

    public async Task<bool> ApplyPendingBranchRenameAsync(Guid runId)
    {
        if (_shutdown.IsStopping || _maintenance.IsActive) return false;
        using var advancing = Holds.TryAdvance(runId);
        if (advancing is null)
        {
            // Applied as the terminal closes: a parked run may reach no other boundary.
            Holds.WhenClosed(runId, () => _ = TrySafe(runId, () => ApplyPendingBranchRenameAsync(runId)));
            return false;
        }
        // Owned like a drive, so a resume that lands meanwhile (LaunchAfterAwaitAsync) waits for it, and a cancel that lands
        // meanwhile has the worktree removed as the rename lets the run go.
        var owned = TryOwnRun(runId, async ct =>
        {
            using var scope = _sp.CreateScope();
            var runs = scope.ServiceProvider.GetRequiredService<ILoopRunStore>();
            if (await runs.GetByIdAsync(runId) is not { } run) return false;
            await runs.ReloadAsync(run);
            if (run.Status != LoopRunStatus.WaitingHuman || run.PendingBranchName is null) return false;
            await scope.ServiceProvider.GetRequiredService<IRunBranchRenameService>().ApplyPendingAsync(runId, ct);
            return true;
        });
        return owned is not null && await owned;
    }

    /// <summary>
    /// Claims the run's single-owner gate and runs <paramref name="work"/> in the background as the run's owner; null, with nothing
    /// run, when another owner holds it. The <see cref="CancellationTokenSource"/> entry IS the ownership token: whoever wins the
    /// atomic TryAdd owns the run until the task's finally removes it, so a concurrent caller can never start a second loop on
    /// the same run. Two concurrent loops would otherwise produce duplicated LoopRunNode rows and corrupt visit counts. A prior
    /// check-then-add on _runTasks left a TOCTOU window between the check and this add; folding both into the single atomic
    /// TryAdd removes it. Pause, stop and a lost pod cancel the token passed to <paramref name="work"/>.
    /// </summary>
    private Task<T>? TryOwnRun<T>(Guid runId, Func<CancellationToken, Task<T>> work)
    {
        var cts = new CancellationTokenSource();
        if (!_runCts.TryAdd(runId, cts))
        {
            cts.Dispose();
            return null;
        }
        var task = Task.Run(async () =>
        {
            try
            {
                return await work(cts.Token);
            }
            finally
            {
                // Remove the task handle first, then release ownership: a
                // relaunch awaiting this task (LaunchAfterAwaitAsync) only
                // re-claims after the CTS entry is gone, so its new loop can
                // never overlap this one.
                _runTasks.TryRemove(runId, out _);
                _runCts.TryRemove(runId, out _);
                cts.Dispose();
                // Only now that no loop owns the run may its worktree go: a cancel that landed meanwhile left it to the owner.
                await TrySafe(runId, () => RemoveLocalStateIfEndedAsync(runId));
            }
        });
        _runTasks[runId] = task;
        return task;
    }

    public async Task<LoopRunStatus?> GetRunStatusAsync(Guid runId)
    {
        using var scope = _sp.CreateScope();
        var run = await scope.ServiceProvider.GetRequiredService<ILoopRunStore>().GetByIdAsync(runId);
        return run?.Status;
    }

    // Report liveness off _runCts, not _runTasks: the CTS entry is the
    // ownership token (added before the driving task is scheduled, removed
    // last in its finally), so "active" here means exactly "owned by a live
    // loop". Keying off _runTasks instead would leave a window — between the
    // ownership claim and the task handle being stored, and again between the
    // two removals in finally — where a genuinely-driven run looks inactive.
    // The stuck-run watchdog relies on this equivalence to never recover a run
    // that a loop still owns.
    public Task<IEnumerable<Guid>> GetActiveRunIdsAsync() =>
        Task.FromResult<IEnumerable<Guid>>(_runCts.Keys.ToArray());

    public async Task CleanupRunAsync(Guid runId)
    {
        using var scope = _sp.CreateScope();
        var sp = scope.ServiceProvider;
        var loopRunStore = sp.GetRequiredService<ILoopRunStore>();
        var templateStore = sp.GetRequiredService<ILoopTemplateStore>();
        var run = await loopRunStore.GetByIdAsync(runId);
        if (run is null) return;
        var nodes = await templateStore.GetNodesForVersionAsync(run.LoopTemplateVersionId);
        var cleanup = nodes.FirstOrDefault(n => n.NodeType == NodeType.Cleanup);
        if (cleanup is null) return;
        await RequireClaimAsync(sp, run);
        await loopRunStore.TryChangeRunAsync(run, _ => true, r => r.CurrentNodeId = cleanup.Id);
        await ExecuteSingleNodeAsync(run, cleanup, sp, CancellationToken.None);
        await TrySafe(runId, () => RemoveLocalStateIfEndedAsync(runId));
    }

    private Task RemoveLocalStateIfEndedAsync(Guid runId)
        => _sp.GetService<IFinishedRunCleaner>()?.RemoveLocalStateAsync(runId) ?? Task.CompletedTask;

    // ----- Core loop -----

    private async Task LaunchAfterAwaitAsync(Guid runId)
    {
        // If a previous loop is still finalising (e.g. a Pause→Resume race or
        // a webhook firing on the trailing edge of a parked run), wait for it
        // to exit before starting a new one. This avoids duplicate LoopRunNode
        // rows when two loops would otherwise race on the same run.
        if (_runTasks.TryGetValue(runId, out var existing) && !existing.IsCompleted)
        {
            try { await existing.ConfigureAwait(false); } catch { }
        }
        await LaunchAsync(runId).ConfigureAwait(false);
    }

    /// <summary>The task driving the run in the background, or null when none is stored.</summary>
    internal Task? DriveOf(Guid runId) => _runTasks.TryGetValue(runId, out var drive) ? drive : null;

    internal Task LaunchAsync(Guid runId)
    {
        // Ahead of the ownership gate below, because a claim, resume or webhook
        // landing mid-shutdown would otherwise spawn a driver the drain has
        // already walked past — one nothing will park and nothing will wait for.
        if (_shutdown.IsStopping)
        {
            _logger.LogDebug("LaunchAsync skipped for run {RunId}: host is stopping", runId);
            return Task.CompletedTask;
        }

        // The backstop for the services that skip their passes during a restore: whatever else
        // reaches a launch (a webhook, a resume) must not start a driver on data being replaced.
        if (_maintenance.IsActive)
        {
            _logger.LogDebug("LaunchAsync skipped for run {RunId}: a restore is replacing the data", runId);
            return Task.CompletedTask;
        }

        // Single-owner gate (TryOwnRun): the loop owns the run for its entire lifetime.
        var drive = TryOwnRun(runId, async ct =>
        {
            try { await RunUntilParkAsync(runId, ct); }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Run {RunId} crashed", runId);
                // Without this the run is left in the DB as Running forever with
                // no task driving it: the work item hangs in the Running column
                // and its Runs tab shows RUNNING even though nothing will ever
                // resume it. Park it for human review instead. (StuckRunWatchdog
                // is the backstop for the exit paths this catch can't see.)
                await TrySafe(runId, () => MarkRunCrashedAsync(runId, DescribeException(ex)));
                // Parked by the crash, the run can take its pending rename now; the drive's own settle ran while it was still Running.
                await TrySafe(runId, () => SettlePendingBranchRenameAsync(runId));
            }
            return true;
        });
        if (drive is null)
            _logger.LogDebug("LaunchAsync skipped for run {RunId}: already owned", runId);
        return Task.CompletedTask;
    }

    internal async Task RunUntilParkAsync(Guid runId, CancellationToken ct)
    {
        // In a finally: a run cancelled mid-node ends this drive with OperationCanceledException, and its request must still be dropped.
        try
        {
            await DriveUntilParkAsync(runId, ct);
        }
        finally
        {
            await TrySafe(runId, () => SettlePendingBranchRenameAsync(runId));
        }
    }

    /// <summary>
    /// A rename asked for while the last node ran is not left pending once the drive stops: a run that parked is renamed now (no
    /// agent runs, and this drive still holds the run's single-owner gate), and one that ended has the request dropped with the
    /// reason. A run that is still Running (paused) keeps it for its next drive.
    /// </summary>
    private async Task SettlePendingBranchRenameAsync(Guid runId)
    {
        using var scope = _sp.CreateScope();
        var runs = scope.ServiceProvider.GetRequiredService<ILoopRunStore>();
        if (await runs.GetByIdAsync(runId) is not { } run) return;
        await runs.ReloadAsync(run);
        if (run.PendingBranchName is null || run.Status == LoopRunStatus.Running) return;
        await scope.ServiceProvider.GetRequiredService<IRunBranchRenameService>().ApplyPendingAsync(runId, CancellationToken.None);
    }

    internal async Task DriveUntilParkAsync(Guid runId, CancellationToken ct)
    {
        using var scope = _sp.CreateScope();
        var sp = scope.ServiceProvider;
        var loopRunStore = sp.GetRequiredService<ILoopRunStore>();
        var templateStore = sp.GetRequiredService<ILoopTemplateStore>();

        // Any LoopRunNode still marked Running as a new drive begins is stale: its
        // executor died with the previous driver, and the single-owner gate in
        // LaunchAsync guarantees this loop is now the sole driver. Clear them
        // before executing so a re-drive (retry, halt-resume, signal, crash
        // recovery) can never leave two nodes Running at once — the invalid
        // concurrent-running state (issue #39). On a clean start there are none.
        foreach (var stale in await loopRunStore.InterruptRunningNodesAsync(runId))
            await _notifier.NodeStateChangedAsync(runId, stale.LoopNodeId,
                LoopRunNodeStatus.Running, LoopRunNodeStatus.Interrupted);
        // What an earlier drive waited for says nothing about this one.
        await loopRunStore.SetServerWaitAsync(runId, null);

        while (!ct.IsCancellationRequested)
        {
            var run = await loopRunStore.GetByIdAsync(runId);
            if (run is null) return;
            // On repeat iterations GetByIdAsync returns the already-tracked
            // instance with its in-memory values (EF identity resolution), so
            // pause/cancel/pin written by other scopes since the previous
            // iteration would be invisible without an explicit reload.
            try { await loopRunStore.ReloadAsync(run); } catch { return; }
            if (run.Status != LoopRunStatus.Running || run.IsPaused) return;
            if (run.CurrentNodeId is null) return;
            // The item with this number on the server that answers now is not the run's, which is left as it is.
            if (sp.GetService<IWorkItemClaims>() is { } claims && await claims.IsOfAnotherServerAsync(run, ct)) return;

            // A branch rename someone asked for while an agent could be at work waits for here: between nodes nothing is
            // running in the worktree. It is applied before the next node reads the branch name, and may drop itself
            // (the branch was pushed meanwhile), which it writes on the run.
            // Required, not optional: a run holding a request with no service to apply it would otherwise go on under the old name.
            if (run.PendingBranchName is not null)
            {
                await new RunClaim(sp, run, ct).WaitUntilHeldAsync();
                await sp.GetRequiredService<IRunBranchRenameService>().ApplyPendingAsync(runId, ct);
                await loopRunStore.ReloadAsync(run);
                if (run.Status != LoopRunStatus.Running || run.IsPaused) return;
            }

            var nodes = await templateStore.GetNodesForVersionAsync(run.LoopTemplateVersionId);
            var node = nodes.FirstOrDefault(n => n.Id == run.CurrentNodeId.Value);
            if (node is null) { _logger.LogError("Node {Id} missing", run.CurrentNodeId); return; }

            if (await ParkIfAiBudgetSpentAsync(run, node, loopRunStore, sp) is ParkResult.Stop) return;
            if (await ParkIfGlobalVariablesMissingAsync(run, node, loopRunStore, sp) is ParkResult.Stop) return;

            var park = await ExecuteSingleNodeAsync(run, node, sp, ct);
            if (park is ParkResult.Stop) return;
        }
    }

    private enum ParkResult { Continue, Stop }

    /// <summary>
    /// Refill both counters that measure how far the run has got without a
    /// person: the AI traversal budget (ADR-0018) and the streak of automatic
    /// throttle resumes. They are refilled together everywhere because they
    /// answer the same question — a human touched this run, or reached a gate
    /// only a human opens — and one left behind would silently shorten the
    /// other's budget on a run that had in fact been steered.
    /// </summary>
    private static void ResetUnattendedCounters(LoopRun run)
    {
        run.AiTraversalCount = 0;
        run.ThrottleAutoResumeCount = 0;
    }

    private static bool IsAlive(LoopRunStatus status)
        => status is LoopRunStatus.Running or LoopRunStatus.WaitingHuman;

    /// <summary>
    /// Run a step whose failure must not stop the run, such as recording an
    /// event, and log it when it fails. A conversation event refused because
    /// the run has already ended is expected after a stop, so it is only noted.
    /// </summary>
    private async Task TrySafe(Guid runId, Func<Task> f, [CallerArgumentExpression(nameof(f))] string what = "")
    {
        try
        {
            await f();
        }
        catch (RunClosedException ex)
        {
            _logger.LogInformation(ex, "Run {RunId}: not recorded, the run has ended: {What}", runId, what);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Run {RunId}: failed and skipped: {What}", runId, what);
        }
    }

    /// <summary>
    /// Cap <paramref name="value"/> at <paramref name="max"/> characters, marking
    /// a cut with a trailing ellipsis so the truncation is visible. Returns the
    /// input unchanged when it already fits.
    /// </summary>
    public static string Truncate(string value, int max)
        => value.Length <= max ? value : value[..(max - 1)] + "…";

    /// <summary>
    /// Flatten an exception and its inner-exception chain into a single
    /// diagnostic line for the run's failure event and <c>HumanFeedbackReason</c>.
    /// EF Core's <c>DbUpdateException</c> carries only the
    /// generic "An error occurred while saving the entity changes. See the inner
    /// exception for details." message; the real cause — the database driver's
    /// constraint/column violation — lives one level down. Surfacing the whole
    /// chain turns an opaque crash reason into an actionable one without ILD.Core
    /// having to reference any specific database provider's exception type. Blank
    /// and consecutive-duplicate messages are dropped so the line stays readable.
    /// </summary>
    public static string DescribeException(Exception ex)
    {
        var messages = new List<string>();
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            var text = e.Message?.Trim();
            if (!string.IsNullOrEmpty(text)
                && (messages.Count == 0 || !string.Equals(messages[^1], text, StringComparison.Ordinal)))
                messages.Add(text);
        }
        return messages.Count == 0 ? ex.GetType().Name : string.Join(" → ", messages);
    }
}
