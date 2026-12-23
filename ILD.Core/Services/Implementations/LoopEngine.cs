using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using ILD.Core.Services.Implementations.Executors;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts;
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
    private readonly Channel<QueuedChange> _changes = Channel.CreateUnbounded<QueuedChange>(new UnboundedChannelOptions { SingleReader = true });
    private int _changePublisherStarted;

    /// <summary>Upper bound for a crash/fail reason persisted to
    /// <c>LoopRun.HumanFeedbackReason</c>, whose column is <c>varchar(512)</c>
    /// (see <see cref="LoopRun.HumanFeedbackReason"/>'s <c>[MaxLength(512)]</c>).
    /// A reason longer than this — e.g. a flattened inner-exception chain — must
    /// be truncated before it reaches the store, otherwise the crash handler's
    /// own <c>SaveChanges</c> throws and the run is left stuck as Running.</summary>
    public const int MaxHumanFeedbackReasonLength = 512;

    /// <summary>ANSI SGR sequence (bold cyan) that wraps the <c>[Ild: &lt;label&gt;]</c>
    /// node transition marker so the xterm live view renders node hand-offs in a
    /// distinct colour from ordinary output, making node changes easy to spot.</summary>
    private const string NodeMarkerColor = "\u001b[1;36m";

    /// <summary>ANSI SGR reset, closing <see cref="NodeMarkerColor"/> so only the
    /// marker itself is coloured and the following output stays default-styled.</summary>
    private const string AnsiReset = "\u001b[0m";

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

    public async Task StartRunAsync(string workItemId, CancellationToken cancellationToken = default)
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
        var resolver = sp.GetRequiredService<Remote.ILoopTemplateResolver>();
        var resolution = resolver.Resolve(wi.Tags);
        if (resolution.Kind != Remote.LoopTemplateResolutionKind.Single || resolution.TemplateId is null)
        {
            var reason = resolution.Kind == Remote.LoopTemplateResolutionKind.None
                ? "No loop found for existing tags"
                : $"Multiple loop templates match tags: {string.Join(", ", resolution.MatchingTemplateNames)}";
            await workItems.ParkWithoutRunAsync(SchedulerActor, workItemId, reason);
            return;
        }
        // Park instead of throwing for a broken template: an exception here
        // leaves the work item claimed as Running on the server with no run
        // driving it — stuck and holding a concurrency slot forever.
        var template = await templateStore.GetByIdAsync(resolution.TemplateId.Value);
        var version = await templateStore.GetLatestVersionAsync(resolution.TemplateId.Value);
        if (version is null)
        {
            await workItems.ParkWithoutRunAsync(SchedulerActor, workItemId, "Matched loop template has no version");
            return;
        }
        var startNode = await loopRunStore.GetStartNodeAsync(version.Id);
        if (startNode is null)
        {
            await workItems.ParkWithoutRunAsync(SchedulerActor, workItemId, "Matched loop template has no Start node");
            return;
        }

        // A work item with a custom branch name opts out of per-run naming, so
        // its branch is not unique per run and could already be taken — by an
        // earlier run of this item, by another item, or on origin. Settle that
        // before the run exists: an override needs no run id, so the answer is
        // known early enough to park the item without leaving a LoopRun row, a
        // worktree, or a held concurrency slot behind. See ADR-0008.
        var branchOverride = BranchNameRules.Normalize(wi.BranchNameOverride);
        if (branchOverride is not null)
        {
            var branchNames = sp.GetRequiredService<IBranchNameOverrideService>();
            var verdict = await branchNames.InspectAsync(
                branchOverride, wi.RepositoryId, workItemId, wi.UseExistingBranch, cancellationToken);
            if (!verdict.IsUsable)
            {
                await workItems.ParkWithoutRunAsync(SchedulerActor, workItemId, verdict.Problem!);
                return;
            }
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
            // Pinned on the run, so a later edit to the work item's override
            // never renames the branch this run is already on.
            BranchName = branchOverride,
            // Pinned for the same reason, and because two nodes read it at very
            // different times: the Start node builds the worktree from this ref
            // and the PR node targets it, possibly hours later. Re-reading the
            // work item there would let an edit in between open a PR against a
            // branch the run was never rebased onto.
            BaseBranchOverride = BranchNameRules.Normalize(wi.BaseBranchOverride),
            // Pinned like the name it qualifies, and only when there is a name.
            UseExistingBranch = branchOverride is not null && wi.UseExistingBranch,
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

    /// <summary>
    /// Tell the change feed (ADR-0043) what happened to the run's work item. Best effort: the run is already committed,
    /// so the change is queued and published in order by one background reader, and a slow subscriber (the chats recorder
    /// reads the work item server) holds up only a completing run, which waits for what it queued before it moves to Done.
    /// </summary>
    private void QueueChange(WorkItemChange change)
    {
        _changes.Writer.TryWrite(new QueuedChange(change, null));
        EnsureChangePublisher();
    }

    /// <summary>Completes once every change queued before the call has been handed to the feed.</summary>
    internal Task FlushPublishedChangesAsync()
    {
        var flushed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _changes.Writer.TryWrite(new QueuedChange(null, flushed));
        EnsureChangePublisher();
        return flushed.Task;
    }

    private void EnsureChangePublisher()
    {
        if (Interlocked.Exchange(ref _changePublisherStarted, 1) == 0)
            _ = Task.Run(PublishQueuedChangesAsync);
    }

    private async Task PublishQueuedChangesAsync()
    {
        await foreach (var (change, flushed) in _changes.Reader.ReadAllAsync())
        {
            if (change is not null)
                await TrySafe(change.RunId ?? Guid.Empty, () => _sp.GetService<IWorkItemChangeFeed>()?.PublishAsync(change) ?? Task.CompletedTask);
            flushed?.TrySetResult();
        }
    }

    private readonly record struct QueuedChange(WorkItemChange? Change, TaskCompletionSource? Flushed);

    private async Task FailStartedRunAsync(LoopRun run, ILoopRunStore store, IEventLogService eventLog, string reason)
    {
        run.Status = LoopRunStatus.Failed;
        run.CompletedAt = DateTime.UtcNow;
        run.HumanFeedbackReason = HumanFeedbackReasons.RunCrashed;
        await store.UpdateRunAsync(run);
        await TrySafe(run.Id, () => eventLog.AppendAsync(run.Id, EventType.LoopRunFailed, reason));
        if (_sp.GetService<IRunChecks>() is { } checks)
            await TrySafe(run.Id, () => checks.CancelRunAsync(run.Id));
        await _notifier.RunStateChangedAsync(run.Id, LoopRunStatus.Running, LoopRunStatus.Failed);
        QueueChange(new WorkItemChange(run.WorkItemId, run.Id, WorkItemChangeKind.Failed, reason));
    }

    private AgentTerminalHolds Holds => _sp.GetRequiredService<AgentTerminalHolds>();

    // Held while the run is advanced, so no agent terminal opens on it in between; refused while one is open.
    private IDisposable Advancing(Guid runId)
        => Holds.TryAdvance(runId) ?? throw new AgentTerminalOpenException();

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

    public async Task ResumeRunAsync(Guid runId)
    {
        using var advancing = Advancing(runId);
        using var scope = _sp.CreateScope();
        var loopRunStore = scope.ServiceProvider.GetRequiredService<ILoopRunStore>();
        var workItems = scope.ServiceProvider.GetRequiredService<IWorkItemManager>();
        var run = await loopRunStore.GetByIdAsync(runId);
        if (run is null) return;
        if (run.Status == LoopRunStatus.WaitingHuman && (!run.IsPaused || run.IsHalted)) return; // requires signal; only a pause laid on the wait is lifted here
        run.IsPaused = false;
        await loopRunStore.UpdateRunAsync(run);
        await _notifier.ResumedAsync(runId);
        if (run.Status == LoopRunStatus.Running)
            _ = LaunchAfterAwaitAsync(runId);
    }

    public async Task PauseRunAsync(Guid runId)
    {
        using var scope = _sp.CreateScope();
        var loopRunStore = scope.ServiceProvider.GetRequiredService<ILoopRunStore>();
        var run = await loopRunStore.GetByIdAsync(runId);
        if (run is null) return;
        run.IsPaused = true;
        await loopRunStore.UpdateRunAsync(run);
        if (_runCts.TryGetValue(runId, out var cts))
        {
            try { cts.Cancel(); } catch { }
        }
        await _notifier.PausedAsync(runId);
    }

    public async Task<string?> StopRunAsync(Guid runId, string reason, Guid? actorChatSessionId = null)
    {
        using var scope = _sp.CreateScope();
        var loopRunStore = scope.ServiceProvider.GetRequiredService<ILoopRunStore>();
        var run = await loopRunStore.GetByIdAsync(runId);
        if (run is null) return null;

        // Callers read a run in their own scope and stop it here in another, so
        // the engine can finish it in between. A run that has already ended
        // stays as it ended — relabelling a Completed run Cancelled would lose
        // how it actually turned out, and fire a state change that never
        // happened. The work item id still comes back: its slot is free either
        // way, which is all the caller asked.
        if (run.Status is not (LoopRunStatus.Running or LoopRunStatus.WaitingHuman))
        {
            await EndAgentTerminalAsync(runId);
            return run.WorkItemId;
        }

        var old = run.Status;
        run.Status = LoopRunStatus.Cancelled;
        run.CompletedAt ??= DateTime.UtcNow;
        run.HumanFeedbackReason = reason;
        await loopRunStore.UpdateRunAsync(run);
        // Before anything of the run's is removed: the terminal saves its session as it closes.
        await EndAgentTerminalAsync(runId);
        await StaleHumanInputRequestsAsync(scope.ServiceProvider, run, runNodeId: null);
        _progressBuffer.Clear(runId);
        if (scope.ServiceProvider.GetService<IEventLogService>() is { } eventLog)
            await TrySafe(runId, () => eventLog.AppendAsync(runId, EventType.LoopRunCancelled, reason));

        // A node executing right now is cut off here; one between nodes stops at
        // its next boundary, where the engine reloads this row and finds it no
        // longer Running.
        if (_runCts.TryGetValue(runId, out var cts))
        {
            try { cts.Cancel(); } catch { }
        }
        // A check the run started is its process too: it ends with the run, before the worktree goes.
        if (scope.ServiceProvider.GetService<IRunChecks>() is { } checks)
            await TrySafe(runId, () => checks.CancelRunAsync(runId));
        await _notifier.RunStateChangedAsync(runId, old, LoopRunStatus.Cancelled);
        QueueChange(new WorkItemChange(run.WorkItemId, run.Id, WorkItemChangeKind.StatusChanged, $"Run cancelled: {reason}", ActorChatSessionId: actorChatSessionId));
        // A parked run is cleaned here; one a loop still drives is cleaned as the loop exits.
        await TrySafe(runId, () => RemoveLocalStateIfEndedAsync(runId));
        return run.WorkItemId;
    }

    private Task EndAgentTerminalAsync(Guid runId)
        => Holds.EndAsync(runId, AgentTerminalHolds.EndLimit);

    public async Task CancelRunAsync(Guid runId)
    {
        // Take the work item id from StopRunAsync rather than loading the run.
        // A LoopRun tracked in this scope before that call would still say
        // Running afterwards, and TransitionAsync below re-resolves the run
        // through this same scope — EF identity resolution would hand it that
        // stale instance, and UpdateRunAsync writes every column, putting
        // Running back over the cancel we just performed.
        var workItemId = await StopRunAsync(runId, HumanFeedbackReasons.RunCancelled);
        if (workItemId is null) return;

        // The disposition half, which is this method's whole difference from
        // StopRunAsync: a cancelled run's item is waiting on a human.
        using var scope = _sp.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IWorkItemManager>().TransitionAsync(
            RunActor(runId, workItemId), workItemId, RemoteWorkItemStatus.HumanFeedback,
            reason: HumanFeedbackReasons.RunCancelled, humanFeedbackReason: HumanFeedbackReasons.RunCancelled);
    }

    public async Task HaltRunAsync(Guid runId)
    {
        using var scope = _sp.CreateScope();
        var sp = scope.ServiceProvider;
        var loopRunStore = sp.GetRequiredService<ILoopRunStore>();
        var templateStore = sp.GetRequiredService<ILoopTemplateStore>();
        var workItems = sp.GetRequiredService<IWorkItemManager>();
        var run = await loopRunStore.GetByIdAsync(runId);
        if (run is null) return;

        // Halt only applies to a run actively executing an AI node. The
        // status + node-type checks together no-op the race where the node
        // completes (or the engine advances off the AI node) between the user
        // clicking Halt and this handler running.
        if (run.Status != LoopRunStatus.Running || run.CurrentNodeId is null) return;
        var nodes = await templateStore.GetNodesForVersionAsync(run.LoopTemplateVersionId);
        var node = nodes.FirstOrDefault(n => n.Id == run.CurrentNodeId.Value);
        if (node is null || node.NodeType != NodeType.AI) return;
        // Read before the cancel below, which turns the running execution Interrupted.
        var haltedRunNode = await loopRunStore.GetRunNodeAsync(run.Id, node.Id);
        var haltedRunNodeId = haltedRunNode?.Status == LoopRunNodeStatus.Running ? haltedRunNode.Id : (Guid?)null;

        var old = run.Status;
        run.Status = LoopRunStatus.WaitingHuman;
        run.IsHalted = true;
        run.HumanFeedbackReason = HumanFeedbackReasons.RunHalted;
        await loopRunStore.UpdateRunAsync(run);

        // Cancel the run's CTS to kill the in-flight agent process now. The
        // executor surfaces the cancellation as a Fail/OperationCanceled the
        // engine's existing cancellation path records as an Interrupted node,
        // without routing or clobbering the WaitingHuman status set above.
        if (_runCts.TryGetValue(runId, out var cts))
        {
            try { cts.Cancel(); } catch { }
        }
        if (sp.GetService<IEventLogService>() is { } eventLog)
        {
            if (haltedRunNodeId is not null)
                await TrySafe(runId, () => eventLog.AppendAsync(runId, EventType.NodeInterrupted,
                    HumanFeedbackReasons.RunHalted, node.Id, haltedRunNodeId));
            await TrySafe(runId, () => eventLog.AppendAsync(runId, EventType.RunParked,
                HumanFeedbackReasons.RunHalted, node.Id, haltedRunNodeId));
        }
        await _notifier.RunStateChangedAsync(runId, old, LoopRunStatus.WaitingHuman);
        await _notifier.HaltedAsync(runId);
        await workItems.TransitionAsync(RunActor(run.Id, run.WorkItemId, node.Label), run.WorkItemId, RemoteWorkItemStatus.HumanFeedback,
            reason: HumanFeedbackReasons.RunHalted, humanFeedbackReason: HumanFeedbackReasons.RunHalted,
            currentLoopRunId: run.Id);
    }

    public async Task DrainForShutdownAsync(TimeSpan timeout)
    {
        // Snapshot the owned runs before touching any of them: the cancellations
        // below make each driving loop remove itself from _runCts as it unwinds,
        // so iterating the live keys would race the teardown being driven.
        var owned = _runCts.Keys.ToArray();
        if (owned.Length == 0) return;

        _logger.LogInformation("Shutdown drain: stopping {Count} in-flight run(s)", owned.Length);

        foreach (var runId in owned)
        {
            // A park that failed must not cost the other runs their cancellation
            // — nor leave this one's agent process alive past process exit.
            try { await HaltForShutdownAsync(runId); }
            catch (Exception ex) { _logger.LogError(ex, "Shutdown drain: failed to park run {RunId}", runId); }

            // Cancel whether or not the park applied: a run on a non-AI node is
            // deliberately left Running for ordinary crash recovery, but its
            // in-flight work still has to stop.
            if (_runCts.TryGetValue(runId, out var cts))
            {
                try { cts.Cancel(); } catch { }
            }
        }

        var drivers = owned
            .Select(id => _runTasks.TryGetValue(id, out var t) ? t : null)
            .OfType<Task>()
            .ToArray();
        if (drivers.Length == 0) return;

        // Waiting is the point of the drain, not a courtesy: the park is already
        // written, but each loop still has its interrupted-node bookkeeping to do
        // on the way out, and a process that exited here would leave exactly the
        // half-written state this feature removes.
        var unwound = Task.WhenAll(drivers);
        if (await Task.WhenAny(unwound, Task.Delay(timeout)).ConfigureAwait(false) != unwound)
        {
            _logger.LogWarning(
                "Shutdown drain timed out after {Timeout}: {Count} run(s) were still unwinding and are being abandoned",
                timeout, drivers.Count(d => !d.IsCompleted));
        }
    }

    /// <summary>
    /// <see cref="HaltRunAsync"/> for a host shutdown, differing in exactly three
    /// ways: the halt is stamped <see cref="HaltReason.Shutdown"/> so startup can
    /// tell it from a human's; <c>HumanFeedbackReason</c> is left null, because
    /// that field drives the "human input needed" badge and this park is not
    /// asking anyone for anything; and the work item is not transitioned at all,
    /// since leaving it Running on the server is what lets the startup reconciler
    /// recognise the run as still ours. Same guards and same park-before-cancel
    /// ordering otherwise.
    /// </summary>
    private async Task HaltForShutdownAsync(Guid runId)
    {
        using var scope = _sp.CreateScope();
        var sp = scope.ServiceProvider;
        var loopRunStore = sp.GetRequiredService<ILoopRunStore>();
        var templateStore = sp.GetRequiredService<ILoopTemplateStore>();
        var run = await loopRunStore.GetByIdAsync(runId);
        if (run is null) return;

        if (run.Status != LoopRunStatus.Running || run.CurrentNodeId is null) return;
        var nodes = await templateStore.GetNodesForVersionAsync(run.LoopTemplateVersionId);
        var node = nodes.FirstOrDefault(n => n.Id == run.CurrentNodeId.Value);
        if (node is null || node.NodeType != NodeType.AI) return;

        var old = run.Status;
        run.Status = LoopRunStatus.WaitingHuman;
        run.IsHalted = true;
        run.HaltReason = HaltReason.Shutdown;
        run.HumanFeedbackReason = null;
        await loopRunStore.UpdateRunAsync(run);

        _logger.LogInformation(
            "Shutdown drain: parked run {RunId} at AI node {NodeLabel} (session {SessionId})",
            runId, node.Label, run.CurrentAiSessionId ?? "none");

        await _notifier.RunStateChangedAsync(runId, old, LoopRunStatus.WaitingHuman);
        await _notifier.HaltedAsync(runId);
    }

    public async Task ResumeFromHaltAsync(Guid runId, string? note, ResumeTrigger trigger = ResumeTrigger.Person)
    {
        using var advancing = Advancing(runId);
        using var scope = _sp.CreateScope();
        var sp = scope.ServiceProvider;
        var loopRunStore = sp.GetRequiredService<ILoopRunStore>();
        var workItems = sp.GetRequiredService<IWorkItemManager>();
        var run = await loopRunStore.GetByIdAsync(runId);
        if (run is null) return;
        // Only a halted, parked run can be steered/resumed here.
        if (run.Status != LoopRunStatus.WaitingHuman || !run.IsHalted) return;
        await KillStrayCommandsAsync(sp, runId);
        var old = run.Status;
        // A non-null note (empty allowed) flags the AI node to continue the
        // captured session; the executor consumes and clears it one-shot. Only a
        // missing-global park can sit before another kind of node, which has no
        // agent to steer and would leave the note for a later AI node's prompt;
        // there the note reaches the conversation alone.
        run.SteeringNote = await ParkedBeforeANodeOtherThanAiAsync(run, sp) ? null : note ?? string.Empty;
        run.IsHalted = false;
        if (trigger == ResumeTrigger.ThrottleAuto)
        {
            // Nobody acted, so neither budget is refilled: the traversal cap
            // (ADR-0018) keeps counting the unattended stretch this resume
            // continues, and the automatic resumes spent in that same stretch
            // grow until the sweeper's bound leaves the run parked for a person.
            run.ThrottleAutoResumeCount++;
        }
        else if (trigger == ResumeTrigger.Person)
        {
            // A person just acted, which is what the AI traversal budget counts
            // the absence of. Not optional for a MaxAiTraversals park: without
            // it "just continue" would re-trip the cap on the very next node.
            // A recovery after a restart is ILD's own and leaves the count alone.
            ResetUnattendedCounters(run);
        }
        // Clear the stamp with the halt: left set, the next halt a human presses
        // would look like a shutdown park and be auto-resumed out from under them.
        run.HaltReason = null;
        run.ThrottleResetAt = null;
        run.HumanFeedbackReason = null;
        run.Status = LoopRunStatus.Running;
        await loopRunStore.UpdateRunAsync(run);
        // The steering note is the human's words to the run, so it is part of
        // the conversation the prompt and the UI read. An automatic resume's
        // note is ILD's, not a person's.
        if (trigger == ResumeTrigger.Person && !string.IsNullOrWhiteSpace(note) && sp.GetService<IEventLogService>() is { } eventLog)
            await TrySafe(runId, () => eventLog.AppendAsync(runId, EventType.HumanFeedbackReceived, note));
        await workItems.TransitionAsync(RunActor(run.Id, run.WorkItemId), run.WorkItemId, RemoteWorkItemStatus.Running,
            reason: trigger == ResumeTrigger.ThrottleAuto ? "Run resumed automatically" : "Run resumed", currentLoopRunId: run.Id);
        await _notifier.RunStateChangedAsync(runId, old, LoopRunStatus.Running);
        _ = LaunchAfterAwaitAsync(runId);
    }

    /// <summary>
    /// Before a node runs again: the run host ends anything still running for the run. A disconnect halts the node
    /// (ADR-0017) but may leave its command alive, and a retry must not start beside it. A host that cannot be
    /// reached never holds the retry up; the attempt then meets what is left, as it did before.
    /// </summary>
    private async Task KillStrayCommandsAsync(IServiceProvider sp, Guid runId)
    {
        try
        {
            if (await sp.GetRunCommands().KillAllAsync(runId) is > 0 and var killed)
                _logger.LogInformation("Ended {Count} command(s) still running for run {RunId} before it resumed", killed, runId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not end the commands still running for run {RunId} before it resumed", runId);
        }
    }

    private static async Task<bool> ParkedBeforeANodeOtherThanAiAsync(LoopRun run, IServiceProvider sp)
    {
        if (run.HaltReason != HaltReason.GlobalVariableMissing || run.CurrentNodeId is not { } nodeId) return false;
        var nodes = await sp.GetRequiredService<ILoopTemplateStore>().GetNodesForVersionAsync(run.LoopTemplateVersionId);
        return nodes.FirstOrDefault(n => n.Id == nodeId)?.NodeType is { } type && type != NodeType.AI;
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

    public Task SignalNodeResultAsync(Guid runId, Guid runNodeId, NodeSignal signal)
        => SignalNodeResultAsync(runId, runNodeId, signal, byPerson: false);

    public async Task SignalNodeResultAsync(Guid runId, Guid runNodeId, NodeSignal signal, bool byPerson)
    {
        using var advancing = Advancing(runId);
        using var scope = _sp.CreateScope();
        var loopRunStore = scope.ServiceProvider.GetRequiredService<ILoopRunStore>();
        var workItems = scope.ServiceProvider.GetRequiredService<IWorkItemManager>();
        var run = await loopRunStore.GetByIdAsync(runId);
        if (run is null) return;

        // Under the run's lock, on the rows as they are now, as an answer is: a
        // signal that read the run before an answer committed must not then
        // overwrite it.
        var applied = false;
        await loopRunStore.UnderRunLockAsync(runId, async () =>
        {
            await loopRunStore.ReloadAsync(run);
            if (run.Status != LoopRunStatus.WaitingHuman)
            {
                _logger.LogWarning("SignalNodeResult rejected: run {RunId} not WaitingHuman (status={Status})", runId, run.Status);
                return;
            }
            if (await loopRunStore.GetWaitingHumanLoopNodeIdAsync(runId, runNodeId) is null)
            {
                _logger.LogWarning("SignalNodeResult rejected: runNode {RunNodeId} not a WaitingHuman node for run {RunId}", runNodeId, runId);
                return;
            }
            ApplySignal(run, signal, byPerson);
            await loopRunStore.UpdateRunAsync(run);
            applied = true;
        });
        if (!applied) return;

        var old = LoopRunStatus.WaitingHuman;
        // Move the work item back out of HumanFeedback. The run is resuming to
        // Running here, but unlike the other resume paths this handler had been
        // omitting the transition — stranding the card in HumanFeedback while the
        // run actively executed. Every resume that flips the run to Running pairs
        // it with this transition (run start, ResumeFromHaltAsync, RetryFromNodeAsync).
        await workItems.TransitionAsync(RunActor(run.Id, run.WorkItemId), run.WorkItemId, RemoteWorkItemStatus.Running,
            reason: "Run resumed", currentLoopRunId: run.Id);
        await _notifier.RunStateChangedAsync(runId, old, LoopRunStatus.Running);
        _ = LaunchAfterAwaitAsync(runId);
    }

    public async Task DeliverHumanFeedbackAsync(Guid runId, Guid runNodeId, NodeSignal signal, string feedback, string? edgeName, WorkItemActor? answeredBy)
    {
        using var advancing = Advancing(runId);
        using var scope = _sp.CreateScope();
        var sp = scope.ServiceProvider;
        var loopRunStore = sp.GetRequiredService<ILoopRunStore>();
        var run = await loopRunStore.GetByIdAsync(runId)
            ?? throw new HumanFeedbackRefusedException("The run this answer is for no longer exists.");
        var loopNodeId = EnsureStillWaiting(run, await loopRunStore.GetWaitingHumanLoopNodeIdAsync(runId, runNodeId));

        await sp.GetRequiredService<IEventLogService>().AppendAlongsideAsync(
            runId, EventType.HumanFeedbackReceived, feedback, loopNodeId, runNodeId, edgeName,
            async () =>
            {
                // Under the run's lock, on the rows as they are now: a second
                // answer that read them before the first committed finds the run
                // Running, or already parked again at a later question, here.
                await loopRunStore.ReloadAsync(run);
                EnsureStillWaiting(run, await loopRunStore.GetWaitingHumanLoopNodeIdAsync(runId, runNodeId));
                // An answer from a chat or a grant does not refill the AI traversal budget; only a person's does (ADR-0018).
                ApplySignal(run, signal, byPerson: answeredBy is null || answeredBy.Kind == RemoteWorkItemActorKind.Human);
                await loopRunStore.UpdateRunAsync(run);
            },
            answeredBy?.Kind.ToString() ?? nameof(RemoteWorkItemActorKind.Human));

        await _notifier.RunStateChangedAsync(runId, LoopRunStatus.WaitingHuman, LoopRunStatus.Running);
        await StaleHumanInputRequestsAsync(sp, run, runNodeId);
        try
        {
            await sp.GetRequiredService<IWorkItemManager>().TransitionAsync(
                answeredBy ?? RunActor(run.Id, run.WorkItemId), run.WorkItemId, RemoteWorkItemStatus.Running,
                reason: answeredBy?.Kind == RemoteWorkItemActorKind.Chat ? "A chat answered the run" : "A person answered the run", currentLoopRunId: run.Id);
        }
        catch (Exception ex)
        {
            // The answer is delivered and the run is Running: it is driven either
            // way, and the item catches up on the run's next transition.
            _logger.LogWarning(ex, "Run {RunId} resumed on a human answer, but work item {WorkItemId} could not be moved to Running",
                runId, run.WorkItemId);
        }
        _ = LaunchAfterAwaitAsync(runId);
    }

    /// <summary>
    /// The pending answers to a question the run has left, and the pending ask to open its pull request, can no longer be
    /// delivered: those of the answered visit <paramref name="runNodeId"/>, or of
    /// every question of the run when it is null (cancelled, retried). Best
    /// effort: the move is committed, and an approval that finds one still
    /// pending is refused and marks it stale itself.
    /// </summary>
    private async Task StaleHumanInputRequestsAsync(IServiceProvider sp, LoopRun run, Guid? runNodeId)
    {
        try
        {
            if (sp.GetService<IRequestEvents>() is not { } events) return;
            await events.StaleAsync(
                RequestKinds.AnswerRun, run.WorkItemId,
                r => runNodeId is { } visit
                    ? RequestPayloads.AnswerRun.Read(r.Payload).RunNodeId == visit
                    : RequestPayloads.AnswerRun.Read(r.Payload).RunId == run.Id,
                "The question this answered is no longer open.");
            await events.StaleAsync(
                RequestKinds.OpenPr, run.WorkItemId,
                r => r.RequesterId == run.Id && (runNodeId is not { } visit || r.RunNodeId == visit || r.RunNodeId is null),
                "The run left the question this asked.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Run {RunId} left a question unanswered, but the pending answers to it could not be marked stale", run.Id);
        }
    }

    /// <summary>
    /// Refuse an answer unless its run waits on a person at exactly that node: a
    /// resumed run applies whatever answer it holds to the node it is parked at,
    /// so an answer to one question must never reach another.
    /// </summary>
    private static Guid EnsureStillWaiting(LoopRun run, Guid? waitingLoopNodeId)
    {
        if (run.Status != LoopRunStatus.WaitingHuman || run.IsHalted)
            throw new HumanFeedbackRefusedException("This run is no longer waiting for an answer.");
        if (waitingLoopNodeId is not { } loopNodeId || loopNodeId != run.CurrentNodeId)
            throw new HumanFeedbackRefusedException("The question this answer is for is no longer open.");
        return loopNodeId;
    }

    /// <summary>
    /// Record a parked node's outcome on its run and move the run back to Running. The AI traversal budget is
    /// refilled only when <paramref name="byPerson"/>: an answer a chat or a grant gave, or a pull request event
    /// no person caused, leaves the count where it was (ADR-0018).
    /// </summary>
    private static void ApplySignal(LoopRun run, NodeSignal signal, bool byPerson)
    {
        run.ExternalActionResult = signal.Output ?? signal.Error ?? string.Empty;
        run.ExternalActionResultType = signal.Type;
        run.ExternalActionEdgeName = signal.EdgeName;
        // Clear the parked reason now that the human has responded; otherwise the
        // stale reason keeps the "Human Input Needed" badge visible in the running
        // view (the badge keys off HumanFeedbackReason, not status) until some
        // later transition happens to null it. Mirrors ResumeFromHaltAsync. The
        // field is a transient "currently parked" pointer for display only — its
        // sole reader is WorkItemManager.BuildView; nothing routes on it, the
        // interaction history lives in the EventLog, and the next park writes a
        // fresh reason — so nulling it here loses nothing.
        run.HumanFeedbackReason = null;
        if (byPerson) ResetUnattendedCounters(run);
        run.Status = LoopRunStatus.Running;
    }

    public Task RetryFromNodeAsync(Guid runId, Guid runNodeId) => RetryCoreAsync(runId, runNodeId, resumeSession: false, note: null, onAccepted: null);

    public Task ResumeFromNodeAsync(Guid runId, Guid runNodeId) => RetryCoreAsync(runId, runNodeId, resumeSession: true, note: null, onAccepted: null);

    public async Task<string?> GetResumeUnavailableReasonAsync(Guid runId, Guid runNodeId)
    {
        using var scope = _sp.CreateScope();
        return await ResumeUnavailableReasonAsync(scope.ServiceProvider, runId, runNodeId);
    }

    /// <summary>
    /// Why <paramref name="runNodeId"/> cannot be resumed from its agent session, or null when it can:
    /// it is the failed or interrupted AI attempt the run is on, a session id was recorded for it,
    /// and the agent it ran on can continue a session.
    /// </summary>
    private static async Task<string?> ResumeUnavailableReasonAsync(IServiceProvider sp, Guid runId, Guid runNodeId)
    {
        var store = sp.GetRequiredService<ILoopRunStore>();
        var run = await store.GetByIdAsync(runId);
        var target = await store.GetRunNodeByIdAsync(runNodeId);
        if (run is null || target is null || target.LoopRunId != runId) return "attempt not found";
        var nodes = await sp.GetRequiredService<ILoopTemplateStore>().GetNodesForVersionAsync(run.LoopTemplateVersionId);
        var node = nodes.FirstOrDefault(n => n.Id == target.LoopNodeId);
        if (node?.NodeType != NodeType.AI) return "not an AI node";
        if (target.Status is not (LoopRunNodeStatus.Failed or LoopRunNodeStatus.Interrupted))
            return "only a failed or interrupted attempt can be resumed";
        if ((await store.GetRunNodesAsync(runId)).LastOrDefault()?.Id != runNodeId)
            return "not the attempt the run is parked on";
        if (string.IsNullOrWhiteSpace(target.AiSessionId)) return "no session recorded";

        var wi = await sp.GetRequiredService<IWorkItemManager>().GetWorkItemAsync(run.WorkItemId);
        if (wi is null) return "work item not found";
        var cfg = NodeConfig.Parse<NodeConfig.Ai>(node.Config);
        var (agent, agentError) = await AiNodeProviderResolver.ResolveAsync(
            sp.GetRequiredService<IProviderStore>(), cfg.AiProviderTag, wi.AiProviderOverride, wi.AiProviderOverrideId);
        if (agent is null) return agentError;
        var traits = sp.GetRequiredService<IAgentAdapterRegistry>().GetTraits(agent.AiProvider!.Type);
        return traits.SupportsSessionResume ? null : $"{traits.DisplayName} can't resume sessions";
    }

    /// <param name="onAccepted">Runs once the retry is certain to happen, before the node is launched again.</param>
    private async Task RetryCoreAsync(Guid runId, Guid runNodeId, bool resumeSession, string? note, Func<IServiceProvider, Task>? onAccepted)
    {
        using var advancing = Advancing(runId);
        using var scope = _sp.CreateScope();
        var loopRunStore = scope.ServiceProvider.GetRequiredService<ILoopRunStore>();
        var workItems = scope.ServiceProvider.GetRequiredService<IWorkItemManager>();
        var eventLog = scope.ServiceProvider.GetRequiredService<IEventLogService>();
        var run = await loopRunStore.GetByIdAsync(runId);
        if (run is null) return;
        var outOfMemory = run.HumanFeedbackReason == HumanFeedbackReasons.OutOfMemory;
        var oldStatus = run.Status;
        var ended = !IsAlive(run.Status) || await eventLog.HasRunEndedAsync(runId);
        if (ended && !EndedOnFailedNode(run))
            throw new InvalidOperationException(RetryOfEndedRunRefused);
        if (!ended && run.Status == LoopRunStatus.Running && !run.IsPaused)
            throw new InvalidOperationException("Cannot retry while run is actively executing");
        var target = await loopRunStore.GetRunNodeByIdAsync(runNodeId);
        if (target is null || target.LoopRunId != runId)
        {
            if (ended) throw new InvalidOperationException(RetryOfEndedRunRefused);
            return;
        }

        // Walk the chain to find the predecessor's output to use as PreviousNodeOutput.
        string? prevOutput = null;
        if (target.PreviousNodeId is Guid prevId)
        {
            var prev = await loopRunStore.GetRunNodeByIdAsync(prevId);
            prevOutput = prev?.Output;
        }

        (string SessionId, string Note)? resume = null;
        if (resumeSession)
        {
            if (await ResumeUnavailableReasonAsync(scope.ServiceProvider, runId, runNodeId) is { } why)
                throw new InvalidOperationException($"Cannot resume this attempt: {why}");
            resume = (target.AiSessionId!, WithNote(outOfMemory ? OutOfMemoryNote(target.Error, resumed: true) : ResumeNote(target.Error), note));
        }

        await KillStrayCommandsAsync(scope.ServiceProvider, runId);
        if (ended)
            await ReopenToRetryAsync(run, target, prevOutput, resume, loopRunStore, workItems, eventLog);
        else
        {
            PrepareRetry(run, target, prevOutput, resume);
            var retryNote = resume is not null ? null : WithNote(outOfMemory && await IsAiNodeAsync(scope.ServiceProvider, run, target) ? OutOfMemoryNote(target.Error, resumed: false) : "", note);
            if (!string.IsNullOrWhiteSpace(retryNote))
            {
                run.SteeringNote = retryNote;
                run.CurrentAiSessionId = null;
            }
            await loopRunStore.UpdateRunAsync(run);
        }
        await StaleHumanInputRequestsAsync(scope.ServiceProvider, run, runNodeId: null);
        if (onAccepted is not null)
            await onAccepted(scope.ServiceProvider);
        try
        {
            await workItems.TransitionAsync(RunActor(run.Id, run.WorkItemId), run.WorkItemId, RemoteWorkItemStatus.Running,
                reason: $"{(resumeSession ? "Resumed" : "Retried")} from {target.NodeLabel ?? "a step"}", currentLoopRunId: run.Id);
        }
        catch (Exception ex)
        {
            // The run is Running again: it is driven either way, and the item
            // catches up on the run's next transition.
            _logger.LogWarning(ex, "Run {RunId} retried, but work item {WorkItemId} could not be moved to Running",
                runId, run.WorkItemId);
        }
        await _notifier.RunStateChangedAsync(runId, oldStatus, LoopRunStatus.Running);
        _ = LaunchAfterAwaitAsync(runId);
    }

    /// <summary>Point <paramref name="run"/> back at <paramref name="target"/>'s node, with the input it had, and set it Running.</summary>
    private static void PrepareRetry(LoopRun run, LoopRunNode target, string? prevOutput, (string SessionId, string Note)? resume = null)
    {
        run.CurrentNodeId = target.LoopNodeId;
        run.PreviousNodeOutput = prevOutput;
        run.ExternalActionResult = null;
        run.ExternalActionResultType = ExternalActionResultType.Success;
        run.ExternalActionEdgeName = null;
        // Clear any halt state: retrying a node is a different way of restarting a
        // run that may have been parked by a Halt. Without this the steer/resume
        // dialog stays stuck on (it gates on IsHalted + WaitingHuman) the next time
        // the run parks at a genuine human-feedback node. Mirrors ResumeFromHaltAsync.
        run.IsHalted = false;
        run.HaltReason = null;
        run.ThrottleResetAt = null;
        // A resume continues the failed attempt's agent session with a short note; the
        // AI node executor sends only that note, as it does after a halt.
        run.SteeringNote = resume?.Note;
        if (resume is not null) run.CurrentAiSessionId = resume.Value.SessionId;
        run.HumanFeedbackReason = null;
        ResetUnattendedCounters(run);
        run.Status = LoopRunStatus.Running;
        run.IsPaused = false;
    }

    private static string ResumeNote(string? error)
    {
        var reason = AiFailureClassifier.FirstLine(error, 300);
        if (reason.Length == 0) reason = "unknown";
        return $"You were interrupted (reason: {reason}). Continue the task from where you left off.";
    }

    private static string WithNote(string text, string? note)
        => string.IsNullOrWhiteSpace(note) ? text : text.Length == 0 ? note : $"{text}\n\n{note}";

    private static string OutOfMemoryNote(string? error, bool resumed)
    {
        var cause = AiFailureClassifier.FirstLine(error, 300);
        var heavy = "Do not run heavy commands side by side (for example whole test suites at once, or in the background): run them one at a time, and do less at once.";
        return resumed
            ? $"Your previous attempt ran out of memory ({cause}). {heavy} Continue the task from where you left off."
            : $"The previous attempt at this task ran out of memory ({cause}). {heavy}";
    }

    private static async Task<bool> IsAiNodeAsync(IServiceProvider sp, LoopRun run, LoopRunNode target)
        => (await sp.GetRequiredService<ILoopTemplateStore>().GetNodesForVersionAsync(run.LoopTemplateVersionId))
            .FirstOrDefault(n => n.Id == target.LoopNodeId)?.NodeType == NodeType.AI;

    private const string RetryOfEndedRunRefused = "Cannot retry a node of a run that has ended; start a new run instead";

    // The reopen path (ReopenToRetryAsync, EndedOnFailedNode) exists only to
    // revive runs that ended Failed on a failed node before such a failure
    // parked the run; once none of those are left, it can be removed.

    /// <summary>
    /// Reopen a run that ended on a failed node before such a failure parked the
    /// run instead — Failed with "Node Failed" — and set it up to retry
    /// <paramref name="target"/>. Only the work item's latest run, with no other
    /// live run, while the item still waits on a person; any other ended run is
    /// refused and stays ended. The reopen event and the whole retry are written
    /// together under the run's lock, so a concurrent end or second reopen cannot
    /// split them and a run is never left reopened but not retried.
    /// </summary>
    private static async Task ReopenToRetryAsync(LoopRun run, LoopRunNode target, string? prevOutput, (string SessionId, string Note)? resume,
        ILoopRunStore store, IWorkItemManager workItems, IEventLogService eventLog)
    {
        if ((await store.GetLatestByWorkItemAsync(run.WorkItemId))?.Id != run.Id
            || await store.GetActiveByWorkItemAsync(run.WorkItemId) is not null
            || (await workItems.GetWorkItemAsync(run.WorkItemId))?.Status != RemoteWorkItemStatus.HumanFeedback)
            throw new InvalidOperationException(RetryOfEndedRunRefused);

        await eventLog.AppendAlongsideAsync(run.Id, EventType.RunReopened,
            $"Reopened to retry {target.NodeLabel ?? "a step"}", target.LoopNodeId, target.Id, edgeName: null,
            async () =>
            {
                await store.ReloadAsync(run);
                if (!EndedOnFailedNode(run))
                    throw new InvalidOperationException(RetryOfEndedRunRefused);
                PrepareRetry(run, target, prevOutput, resume);
                run.CompletedAt = null;
                await store.UpdateRunAsync(run);
            });
    }

    private static bool EndedOnFailedNode(LoopRun run)
        => run.Status == LoopRunStatus.Failed && run.HumanFeedbackReason == HumanFeedbackReasons.NodeFailed;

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
        run.CurrentNodeId = cleanup.Id;
        await loopRunStore.UpdateRunAsync(run);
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

            // A branch rename someone asked for while an agent could be at work waits for here: between nodes nothing is
            // running in the worktree. It is applied before the next node reads the branch name, and may drop itself
            // (the branch was pushed meanwhile), which it writes on the run.
            // Required, not optional: a run holding a request with no service to apply it would otherwise go on under the old name.
            if (run.PendingBranchName is not null)
            {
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

    private async Task<ParkResult> ExecuteSingleNodeAsync(
        LoopRun run, LoopNode node, IServiceProvider sp, CancellationToken ct)
    {
        var loopRunStore = sp.GetRequiredService<ILoopRunStore>();
        var templateStore = sp.GetRequiredService<ILoopTemplateStore>();
        var workItems = sp.GetRequiredService<IWorkItemManager>();
        var eventLog = sp.GetService<IEventLogService>();
        var executor = _registry.Get(node.NodeType);
        // Status at entry: Running for the normal loop, but CleanupRunAsync
        // drives this method against already-terminal runs too. The reload
        // guard below bails when the status *changed* underneath us.
        var entryStatus = run.Status;
        // On re-entry after signal (ExternalActionResult set), reuse the existing
        // WaitingHuman run node so CompleteRunNodeAsync updates it instead of
        // silently skipping (runNodeId == null).
        Guid? runNodeId = null;
        if (run.ExternalActionResult is not null)
        {
            runNodeId = ParkedNode.WaitingVisit(await loopRunStore.GetRunNodesAsync(run.Id), node.Id)?.Id;
        }

        // Capture the complete live stream into the per-run buffer (which both
        // backs the mid-run replay and assigns the sequence number) before
        // broadcasting each chunk, so the live and backlog views stay in sync.
        // The first chunk a node emits is preceded by an `[Ild: <label>]`
        // transition marker, wrapped in an ANSI colour (see NodeMarkerColor) so
        // the live view renders node hand-offs in a distinct colour and the
        // change between nodes is easy to spot.
        var headerEmitted = 0;
        var ctx = new NodeExecutionContext(run, node, sp, ct,
            async line =>
            {
                if (Interlocked.Exchange(ref headerEmitted, 1) == 0)
                {
                    var header = $"\n{NodeMarkerColor}[Ild: {NodeDisplayName(node)}]{AnsiReset}\n";
                    var headerSeq = _progressBuffer.Append(run.Id, header);
                    await _notifier.NodeProgressAsync(run.Id, node.Id, header, headerSeq);
                }
                var seq = _progressBuffer.Append(run.Id, line);
                await _notifier.NodeProgressAsync(run.Id, node.Id, line, seq);
            },
            async tasks =>
            {
                _progressBuffer.SetBackgroundTasks(run.Id, tasks);
                await _notifier.BackgroundTasksChangedAsync(run.Id, node.Id, tasks);
            });

        async Task EndNodeAsync(LoopRunNodeStatus status, string? output, string? error, ILD.Data.DTOs.TokenUsage? usage = null)
        {
            await CompleteRunNodeAsync(loopRunStore, runNodeId, status, output, error, usage);
            await CheckpointRunAsync(sp, run.Id, node.Id, runNodeId);
        }

        if (entryStatus == LoopRunStatus.Running)
            await LostRunEnvironment.RestoreAsync(sp.GetService<IRunLifecycle>(), eventLog, _logger, run, node.Id, ct);

        IAsyncEnumerator<NodeOutcome>? enumerator = null;
        try
        {
            enumerator = executor.ExecuteAsync(ctx).GetAsyncEnumerator(ct);
            while (true)
            {
                NodeOutcome outcome;
                try
                {
                    if (!await enumerator.MoveNextAsync()) break;
                    outcome = enumerator.Current;
                }
                catch (OperationCanceledException)
                {
                    // Cancellation (e.g. the run was stopped while a process-based
                    // node was executing) is not a node failure. Mark the in-flight
                    // node as interrupted and let the cancellation propagate up to
                    // LaunchAsync, which swallows it cleanly.
                    if (runNodeId is not null)
                    {
                        await EndNodeAsync(LoopRunNodeStatus.Interrupted, null, "Run cancelled");
                        await _notifier.NodeStateChangedAsync(run.Id, node.Id, LoopRunNodeStatus.Running, LoopRunNodeStatus.Interrupted);
                    }
                    throw;
                }
                catch (Exception ex)
                {
                    outcome = new NodeOutcome.Fail(EdgeType.OnFailure, ex.Message);
                }

                // Writing the variables is the node's whole purpose, so a write
                // that fails fails the node rather than being logged and dropped.
                if (outcome is NodeOutcome.VariablesAssigned assigned)
                {
                    if (await TryAssignVariablesAsync(loopRunStore, eventLog, run.Id, node.Id, runNodeId, assigned) is not { } writeFailure)
                        continue;
                    outcome = writeFailure;
                }

                switch (outcome)
                {
                    case NodeOutcome.NodeStarting ns:
                    {
                        if (!await ReloadRunStillCurrentAsync(loopRunStore, run, entryStatus))
                            return ParkResult.Stop;
                        var rn = new LoopRunNode
                        {
                            Id = Guid.NewGuid(),
                            LoopRunId = run.Id,
                            LoopNodeId = node.Id,
                            NodeLabel = node.Label,
                            Status = LoopRunNodeStatus.Running,
                            StartedAt = DateTime.UtcNow,
                            EffectiveInput = ns.EffectiveInput,
                            PreviousNodeId = await FindPreviousRunNodeIdAsync(loopRunStore, run.Id),
                            IncomingEdgeId = run.IncomingEdgeId,
                        };
                        await loopRunStore.CreateRunNodeAsync(rn);
                        runNodeId = rn.Id;
                        run.CurrentNodeId = node.Id;
                        run.IncomingEdgeId = null;
                        run.NodeExecutionCount++;
                        // The AI budget is spent here rather than at the gate that
                        // reads it, so a node the provider capacity gate defers
                        // (WaitingIld, yielded before this point) costs nothing:
                        // it never ran, and the scheduler will re-drive it.
                        if (node.NodeType == NodeType.AI) run.AiTraversalCount++;
                        await loopRunStore.UpdateRunAsync(run);
                        await _notifier.NodeStateChangedAsync(run.Id, node.Id, LoopRunNodeStatus.Pending, LoopRunNodeStatus.Running);
                        // The work item's current step just changed; nudge the
                        // taskboard (which listens on the work-item hub, not the
                        // per-run hub) to refresh the card. Best-effort.
                        await TrySafe(run.Id, () => _workItemNotifier.RunProgressedAsync(run.WorkItemId));
                        if (eventLog is not null)
                            await TrySafe(run.Id, () => eventLog.AppendAsync(run.Id, EventType.NodeStarted, ns.EffectiveInput ?? string.Empty, node.Id, runNodeId: rn.Id));
                        break;
                    }
                    case NodeOutcome.Success ok:
                    {
                        // Reload before persisting: the node may have run for
                        // hours and the user may have paused/cancelled/pinned
                        // the run meanwhile — a stale full-entity write would
                        // silently revert those. Record the node's result
                        // either way (the work happened), but stop without
                        // routing when the run state changed underneath us.
                        var stillCurrent = await ReloadRunStillCurrentAsync(loopRunStore, run, entryStatus);
                        await EndNodeAsync(LoopRunNodeStatus.Succeeded, ok.Output, null, ok.Usage);
                        await _notifier.NodeStateChangedAsync(run.Id, node.Id, LoopRunNodeStatus.Running, LoopRunNodeStatus.Succeeded);
                        if (eventLog is not null && runNodeId is Guid id)
                            await TrySafe(run.Id, () => eventLog.AppendAsync(run.Id, EventType.NodeCompleted, ok.Output ?? string.Empty, node.Id, runNodeId: id));
                        if (!stillCurrent)
                            return ParkResult.Stop;
                        run.PreviousNodeOutput = ok.Output;
                        run.ExternalActionResult = null;
                        run.ExternalActionResultType = ExternalActionResultType.Success;
                        run.ExternalActionEdgeName = null;
                        await loopRunStore.UpdateRunAsync(run);
                        var successEdge = await ResolveNextEdgeAsync(loopRunStore, node.Id, ok.Edge, ok.EdgeName);
                        if (successEdge is null)
                        {
                            // Only a Cleanup node ends a run. Any other node whose result
                            // has no edge leading on from it is a dead end in the template
                            // (a named output with nothing wired from it included): park on it.
                            // A named output's own turn is already recorded, so that park is
                            // not linked to this execution.
                            var named = ok.Edge == EdgeType.Custom && !string.IsNullOrEmpty(ok.EdgeName);
                            await ParkOnDeadEndAsync(run, loopRunStore, sp, node, named ? ok.EdgeName! : ok.Edge.ToString(),
                                named ? null : runNodeId);
                            return ParkResult.Stop;
                        }
                        run.CurrentNodeId = successEdge.TargetNodeId;
                        run.IncomingEdgeId = successEdge.Id;
                        await loopRunStore.UpdateRunAsync(run);
                        // Surface the edge taken so the run timeline/log shows the
                        // edge's name ("true"/"false", "Respond", a custom edge
                        // name) instead of only the node's Succeeded/Failed status.
                        // Best-effort; attributed to the node the edge left.
                        if (eventLog is not null && runNodeId is Guid successFromId)
                            await TrySafe(run.Id, () => eventLog.AppendAsync(run.Id, EventType.EdgeTraversed, EdgeDisplayName(successEdge), node.Id, runNodeId: successFromId));
                        return ParkResult.Continue;
                    }
                    case NodeOutcome.Fail f:
                    {
                        if (ct.IsCancellationRequested)
                        {
                            // The run was stopped while this node was running; the AI
                            // adapter killed the agent and surfaced this as a Fail
                            // (e.g. "claude-code timed out"). Record an interruption
                            // rather than a failure, and stop without traversing the
                            // OnFailure edge into another node.
                            await EndNodeAsync(LoopRunNodeStatus.Interrupted, f.Output, "Run cancelled");
                            if (runNodeId is not null)
                                await _notifier.NodeStateChangedAsync(run.Id, node.Id, LoopRunNodeStatus.Running, LoopRunNodeStatus.Interrupted);
                            return ParkResult.Stop;
                        }
                        // Same stale-write guard as the Success branch.
                        var stillCurrent = await ReloadRunStillCurrentAsync(loopRunStore, run, entryStatus);
                        await EndNodeAsync(LoopRunNodeStatus.Failed, f.Output, f.Reason);
                        await _notifier.NodeStateChangedAsync(run.Id, node.Id, LoopRunNodeStatus.Running, LoopRunNodeStatus.Failed);
                        if (eventLog is not null && runNodeId is Guid endedId && f.Termination is { } ended)
                            await TrySafe(run.Id, () => eventLog.AppendAsync(run.Id, EventType.RunContainerEnded, ended.Describe(), node.Id, runNodeId: endedId));
                        if (eventLog is not null && runNodeId is Guid id)
                            await TrySafe(run.Id, () => eventLog.AppendAsync(run.Id, EventType.NodeFailed, f.Reason, node.Id, runNodeId: id));
                        if (!stillCurrent)
                            return ParkResult.Stop;
                        run.PreviousNodeOutput = f.Output ?? f.Reason;
                        run.ExternalActionResult = null;
                        run.ExternalActionResultType = ExternalActionResultType.Success;
                        run.ExternalActionEdgeName = null;
                        await loopRunStore.UpdateRunAsync(run);
                        var failEdge = await ResolveNextEdgeAsync(loopRunStore, node.Id, f.Edge);
                        if (failEdge is null)
                        {
                            await ParkOnFailedNodeAsync(run, f.Reason, loopRunStore, sp, node, runNodeId, f.Termination?.HumanFeedbackReason ?? HumanFeedbackReasons.NodeFailed);
                            return ParkResult.Stop;
                        }
                        run.CurrentNodeId = failEdge.TargetNodeId;
                        run.IncomingEdgeId = failEdge.Id;
                        await loopRunStore.UpdateRunAsync(run);
                        // Surface the edge taken on the failure route too (see the
                        // Success branch). Best-effort.
                        if (eventLog is not null && runNodeId is Guid failFromId)
                            await TrySafe(run.Id, () => eventLog.AppendAsync(run.Id, EventType.EdgeTraversed, EdgeDisplayName(failEdge), node.Id, runNodeId: failFromId));
                        return ParkResult.Continue;
                    }
                    case NodeOutcome.Interrupted intr:
                    {
                        // The AI provider stopped the node; the agent process has
                        // already exited. Park it exactly where a halt parks
                        // (ADR-0017) so the existing Resume path can pick it up
                        // against the same session — but stamped Throttled, which
                        // startup leaves alone the way it leaves a human's halt
                        // alone. Deliberately NOT HaltRunAsync: that cancels the
                        // run's CTS to kill a live agent, and there is none here.
                        var stillCurrent = await ReloadRunStillCurrentAsync(loopRunStore, run, entryStatus);
                        await EndNodeAsync(LoopRunNodeStatus.Interrupted, intr.Output, intr.Reason);
                        await _notifier.NodeStateChangedAsync(run.Id, node.Id, LoopRunNodeStatus.Running, LoopRunNodeStatus.Interrupted);
                        if (eventLog is not null && runNodeId is Guid interruptedId)
                            await TrySafe(run.Id, () => eventLog.AppendAsync(run.Id, EventType.NodeInterrupted, intr.Reason, node.Id, runNodeId: interruptedId));
                        if (!stillCurrent)
                            return ParkResult.Stop;
                        _logger.LogInformation(
                            "Run {RunId}: AI provider interrupted node {NodeLabel}; parked for a human Resume ({Reason}, resets {ResetAt})",
                            run.Id, node.Label, intr.Reason, intr.ResetAt?.ToString("o") ?? "unstated");
                        // Assigned unconditionally, including back to null: a
                        // reset time left over from an earlier interruption would
                        // hold this one's retry to a deadline that has nothing to
                        // do with it.
                        run.ThrottleResetAt = intr.ResetAt;
                        // HumanFeedback, not WaitingForIld: the scheduler
                        // auto-resumes what it finds waiting on ILD, and this park
                        // is waiting on a person deciding the limit has reset.
                        // CurrentAiSessionId is deliberately left alone — the
                        // provider cut off a node that HAD started, so Resume
                        // should continue that same session.
                        await ParkForHumanAsync(run, node.Id, node.Label, HaltReason.Throttled,
                            HumanFeedbackReasons.AiProviderThrottled, intr.Reason, loopRunStore, workItems, eventLog, runNodeId);
                        return ParkResult.Stop;
                    }
                    case NodeOutcome.WaitingAction wa:
                    {
                        var stillCurrent = await ReloadRunStillCurrentAsync(loopRunStore, run, entryStatus);
                        await EndNodeAsync(LoopRunNodeStatus.WaitingHuman, wa.Output, null);
                        if (!stillCurrent)
                            return ParkResult.Stop;
                        var outEdges = await loopRunStore.GetEdgesForNodeIdsAsync(new[] { node.Id });
                        // Custom edges surface by their name (the Human node's button
                        // labels); default/fallback edges surface by their role name.
                        var versionNodes = await loopRunStore.GetNodesForVersionAsync(run.LoopTemplateVersionId);
                        var connected = ParkedNode.AnswersFor(wa.Reason, node.Id, outEdges, versionNodes);
                        // A fixed list of actions (the ask to open the pull request) only offers what is connected.
                        var fixedActions = wa.Actions?.Split(',');
                        var offered = fixedActions is { Length: > 0 } ? connected.Where(a => fixedActions.Contains(a.Output)).ToList() : connected;
                        var actions = string.Join(",", offered.Select(a => a.Output));
                        var listedOutputs = offered.Select(a => a.ToString()).ToList();
                        // The item waits on a person before the run will take an
                        // answer, so an answer's move back to Running always lands
                        // after this one.
                        await workItems.TransitionAsync(RunActor(run.Id, run.WorkItemId, node.Label), run.WorkItemId, RemoteWorkItemStatus.HumanFeedback,
                            reason: wa.Reason, actions: string.IsNullOrEmpty(actions) ? null : actions,
                            humanFeedbackReason: wa.Reason, currentLoopRunId: run.Id);
                        var oldStatus = run.Status;
                        if (!await ParkAtQuestionAsync(run, entryStatus, wa, node.Id, runNodeId, loopRunStore, eventLog))
                            return ParkResult.Stop;
                        await _notifier.NodeStateChangedAsync(run.Id, node.Id, LoopRunNodeStatus.Running, LoopRunNodeStatus.WaitingHuman);
                        await _notifier.RunStateChangedAsync(run.Id, oldStatus, LoopRunStatus.WaitingHuman);
                        QueueChange(new WorkItemChange(run.WorkItemId, run.Id, WorkItemChangeKind.Parked, wa.Reason,
                            node.Label, node.NodeType.ToString(), wa.Output, listedOutputs));
                        return ParkResult.Stop;
                    }
                    case NodeOutcome.WaitingIld wi:
                    {
                        // Engine has not created a LoopRunNode yet (capacity gate fires before NodeStarting).
                        var transitioned = await workItems.TransitionAsync(RunActor(run.Id, run.WorkItemId, node.Label), run.WorkItemId, RemoteWorkItemStatus.WaitingForIld,
                            reason: wi.Reason, humanFeedbackReason: HumanFeedbackReasons.AiProviderThrottled);
                        if (transitioned && eventLog is not null)
                            await TrySafe(run.Id, () => eventLog.AppendAsync(run.Id, EventType.RunParked, wi.Reason, node.Id));
                        else if (!transitioned)
                            // The scheduler only auto-resumes items the server reports as
                            // WaitingForIld; with the transition lost this run stays parked
                            // until the next restart's reconciliation.
                            _logger.LogWarning(
                                "Failed to mark work item {WorkItemId} WaitingForIld for run {RunId}; run stays parked until restart",
                                run.WorkItemId, run.Id);
                        return ParkResult.Stop;
                    }
                    case NodeOutcome.Terminal t:
                    {
                        var stillCurrent = await ReloadRunStillCurrentAsync(loopRunStore, run, entryStatus);
                        await CompleteRunNodeAsync(loopRunStore, runNodeId, LoopRunNodeStatus.Succeeded, t.Output, null);
                        await _notifier.NodeStateChangedAsync(run.Id, node.Id, LoopRunNodeStatus.Running, LoopRunNodeStatus.Succeeded);
                        if (!stillCurrent)
                            return ParkResult.Stop;
                        await CompleteRunAsync(run, loopRunStore, workItems, eventLog);
                        return ParkResult.Stop;
                    }
                    case NodeOutcome.WorktreeReady wr:
                    {
                        // Record the worktree/branch even if the run was cancelled
                        // mid-node — without these fields on the row the retention
                        // sweeper can never reclaim what was just created.
                        await TrySafe(run.Id, () => loopRunStore.ReloadAsync(run));
                        run.WorktreePath = wr.WorktreePath;
                        run.BranchName = wr.BranchName;
                        await loopRunStore.UpdateRunAsync(run);
                        break;
                    }
                    case NodeOutcome.Retrying retry:
                    {
                        if (eventLog is not null)
                            await TrySafe(run.Id, () => eventLog.AppendAsync(run.Id, EventType.NodeRetrying,
                                $"{NodeDisplayName(node)} failed, retry {retry.Attempt}/{retry.MaxAttempts} in {retry.Delay.TotalSeconds:0}s: {retry.Error}",
                                node.Id, runNodeId: runNodeId));
                        break;
                    }
                    case NodeOutcome.ResumeFellBack fb:
                    {
                        if (eventLog is not null)
                            await TrySafe(run.Id, () => eventLog.AppendAsync(run.Id, EventType.ResumeFellBackToRetry,
                                $"{NodeDisplayName(node)}: could not resume the agent session, ran it from the beginning instead ({fb.Reason})",
                                node.Id, runNodeId: runNodeId));
                        break;
                    }
                    case NodeOutcome.PrCreated pc:
                    {
                        await TrySafe(run.Id, () => loopRunStore.ReloadAsync(run));
                        run.PrUrl = pc.PrUrl;
                        await loopRunStore.UpdateRunAsync(run);
                        // The run row is throwaway; the PR is not. Tell the
                        // work item straight away so the link survives the run
                        // being reclaimed and this instance being reset — the
                        // manager re-reports it on read if this write is lost.
                        await TrySafe(run.Id, () => workItems.RecordPullRequestAsync(
                            RunActor(run.Id, run.WorkItemId, node.Label), run.WorkItemId, pc.PrUrl, run.Id, merged: false, createdAt: run.StartedAt ?? run.CreatedAt));
                        break;
                    }
                    case NodeOutcome.WorktreeDestroyed _:
                    {
                        await TrySafe(run.Id, () => loopRunStore.ReloadAsync(run));
                        run.WorktreePath = null;
                        run.BranchName = null;
                        await loopRunStore.UpdateRunAsync(run);
                        break;
                    }
                    case NodeOutcome.SessionBound sb:
                    {
                        // Still best-effort — a transient write failure must not
                        // fail an AI node that already did its work — but no
                        // longer silent: a lost binding means the next visit
                        // starts a fresh session instead of resuming.
                        try { await loopRunStore.UpsertSessionBindingAsync(run.Id, node.NodeType.ToString(), sb.SessionPlaceholder, sb.SessionId); }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex,
                                "Run {RunId}: failed to persist session binding '{Placeholder}' for node {NodeId}; the next visit will start a fresh session",
                                run.Id, sb.SessionPlaceholder, node.Id);
                        }
                        break;
                    }
                }
            }
        }
        finally
        {
            if (enumerator is not null) await enumerator.DisposeAsync();
            // The launch is over, however it ended (a timeout kills the CLI before it can say its tasks are gone).
            await ClearBackgroundTasksAsync(run.Id, node.Id);
        }
        return ParkResult.Stop;
    }

    /// <summary>
    /// Refresh the engine's (possibly long-held) run instance with the row's
    /// current column values so persisting node results can't clobber
    /// concurrent control-plane writes (pause, cancel, retain-pin) made by
    /// other scopes while the node was executing. Returns false when the
    /// run's status changed underneath the engine — the caller must stop
    /// without routing or overwriting that state.
    /// </summary>
    private static async Task<bool> ReloadRunStillCurrentAsync(ILoopRunStore store, LoopRun run, LoopRunStatus entryStatus)
    {
        try { await store.ReloadAsync(run); }
        catch { return false; }
        return run.Status == entryStatus;
    }

    /// <summary>
    /// Park the run at the question its node asks. The run becomes WaitingHuman
    /// in the commit that records the question, under the run's lock, so an
    /// answer, which re-checks under that lock, never lands before the question
    /// or on a run that moved on. False when the run is no longer in the status
    /// this drive entered with: stopped or ended meanwhile.
    /// </summary>
    private async Task<bool> ParkAtQuestionAsync(LoopRun run, LoopRunStatus entryStatus, NodeOutcome.WaitingAction wa,
        Guid nodeId, Guid? runNodeId, ILoopRunStore store, IEventLogService? eventLog)
    {
        async Task<bool> ParkAsync()
        {
            await store.ReloadAsync(run);
            if (run.Status != entryStatus) return false;
            run.Status = LoopRunStatus.WaitingHuman;
            run.HumanFeedbackReason = wa.Reason;
            // The answer this visit was entered with is spent: a node that parks again
            // (the PR node, after being told to open its pull request) must not hand it
            // to the next answer's visit as if it were that one's.
            run.ExternalActionResult = null;
            run.ExternalActionResultType = ExternalActionResultType.Success;
            run.ExternalActionEdgeName = null;
            // Parking does not refill the AI traversal budget: only a person's answer does (ADR-0018),
            // so a chat or a grant answering stops unattended still reaches the limit.
            // Reset the PR heartbeat baseline so the poller treats a state already
            // true at park time (e.g. CI already red, or a still-red state on a
            // re-park after a fix loop) as a transition and fires on the first poll.
            if (wa.Reason == HumanFeedbackReasons.PrAwaitingMerge)
                run.PrPolledEdgeStates = null;
            await store.UpdateRunAsync(run);
            return true;
        }

        if (eventLog is null)
            return await ParkAsync();
        try
        {
            await eventLog.AppendAlongsideAsync(run.Id, EventType.HumanFeedbackRequested,
                string.IsNullOrEmpty(wa.Output) ? wa.Reason : wa.Output, nodeId, runNodeId, edgeName: null,
                async () =>
                {
                    if (!await ParkAsync()) throw new RunMovedOnException();
                });
            return true;
        }
        catch (Exception ex) when (ex is RunMovedOnException or RunClosedException)
        {
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Run {RunId}: the question it parks at could not be recorded; parking without it", run.Id);
            return await ParkAsync();
        }
    }

    private sealed class RunMovedOnException : Exception;

    /// <summary>
    /// Writes a Set Variable node's assignments in order, in one transaction,
    /// while its execution is running, so each write is recorded against it; once
    /// they are committed, logs a VariableSet event per write. Null when all were
    /// written; otherwise the failure the node fails with, and none was written.
    /// </summary>
    private async Task<NodeOutcome.Fail?> TryAssignVariablesAsync(ILoopRunStore store, IEventLogService? eventLog,
        Guid runId, Guid nodeId, Guid? runNodeId, NodeOutcome.VariablesAssigned assigned)
    {
        IReadOnlyList<VariableWriteEffect> effects;
        try { effects = await store.SetVariablesAsync(runId, assigned.Assignments); }
        catch (Exception ex)
        {
            var names = string.Join(", ", assigned.Assignments.Select(a => $"'{a.Name}'"));
            return new NodeOutcome.Fail(EdgeType.OnFailure, $"Could not set loop variables {names}; none was set: {ex.Message}");
        }
        if (eventLog is not null)
            for (var i = 0; i < effects.Count; i++)
            {
                var entry = $"{assigned.Assignments[i].Name} ({EffectLabel(effects[i])})";
                await TrySafe(runId, () => eventLog.AppendAsync(runId, EventType.VariableSet, entry, nodeId, runNodeId: runNodeId));
            }
        return null;
    }

    private static string EffectLabel(VariableWriteEffect effect) => effect switch
    {
        VariableWriteEffect.Created => "new",
        VariableWriteEffect.Changed => "changed",
        VariableWriteEffect.Appended => "added",
        _ => "unchanged",
    };

    /// <summary>Human-readable name for a node's live-output transition marker,
    /// falling back to the node type when the template left the label blank.</summary>
    private static string NodeDisplayName(LoopNode node)
        => string.IsNullOrWhiteSpace(node.Label) ? node.NodeType.ToString() : node.Label;

    /// <summary>Human-readable label for a traversed edge: custom edges surface by
    /// their name (e.g. "Respond", "true"/"false"); default and fallback edges
    /// surface by their role. Mirrors how Human-node actions are labelled.</summary>
    private static string EdgeDisplayName(LoopNodeEdge edge)
        => edge.EdgeType == EdgeType.Custom && !string.IsNullOrEmpty(edge.Name)
            ? edge.Name!
            : edge.EdgeType.ToString();

    private static async Task<Guid?> FindPreviousRunNodeIdAsync(ILoopRunStore store, Guid runId)
    {
        var nodes = await store.GetRunNodesAsync(runId);
        return nodes
            .Where(n => n.CompletedAt.HasValue)
            .OrderByDescending(n => n.CompletedAt)
            .FirstOrDefault()?.Id;
    }

    private static async Task CompleteRunNodeAsync(ILoopRunStore store, Guid? runNodeId, LoopRunNodeStatus status, string? output, string? error, ILD.Data.DTOs.TokenUsage? usage = null)
    {
        if (runNodeId is null) return;
        var rn = await store.GetRunNodeByIdAsync(runNodeId.Value);
        if (rn is null) return;
        rn.Status = status;
        rn.Output = output;
        rn.Error = error;
        rn.CompletedAt = DateTime.UtcNow;
        if (usage is not null)
        {
            // Stamp the provider even when no tokens were reported so the run
            // can still be attributed to a provider on the dashboard.
            rn.AiProvider = usage.AiProvider;
            // The turn count and model are facts of the visit even when it reported no tokens or cost.
            rn.Model = usage.Model;
            rn.Turns = usage.Turns;
            rn.CheckShimBypasses = usage.CheckShimBypasses;
            rn.CacheReadTokens = usage.CacheReadTokens;
            rn.CacheWriteTokens = usage.CacheWriteTokens;
            if (usage.HasData)
            {
                rn.InputTokens = usage.InputTokens;
                rn.OutputTokens = usage.OutputTokens;
                rn.CostUsd = usage.CostUsd;
            }
        }
        await store.UpdateRunNodeAsync(rn);
    }

    private static async Task<LoopNodeEdge?> ResolveNextEdgeAsync(ILoopRunStore runStore, Guid fromNodeId, EdgeType edge, string? name = null)
    {
        var edges = await runStore.GetEdgesForNodeIdsAsync(new[] { fromNodeId });
        return edges.FirstOrDefault(e => e.SourceNodeId == fromNodeId && e.EdgeType == edge && e.Name == name);
    }

    /// <summary>
    /// The runaway-graph safety net (ADR-0018), consulted once per node before it
    /// executes: a run may execute at most <c>ai.maxTraversals</c>
    /// <see cref="NodeType.AI"/> nodes between human interactions. Only AI nodes
    /// are counted, because an AI node is the only step that spends a person's
    /// money and can loop without a person noticing, and the count is refilled by
    /// human interaction — an answer a person gives, and a resume or retry a person
    /// triggers (a park at a Human or PR node refills nothing) — so a conversational graph never approaches the cap however long
    /// the conversation runs. The spend itself happens at
    /// <see cref="NodeOutcome.NodeStarting"/>, so a node the provider capacity gate
    /// defers is not charged for work it never did.
    ///
    /// At the cap the run parks for a human and this returns Stop.
    /// </summary>
    private async Task<ParkResult> ParkIfAiBudgetSpentAsync(
        LoopRun run, LoopNode node, ILoopRunStore store, IServiceProvider sp)
    {
        if (node.NodeType != NodeType.AI) return ParkResult.Continue;
        var limit = await sp.GetRequiredService<ISchedulerSettingsService>().GetMaxAiTraversalsAsync();
        if (run.AiTraversalCount < limit) return ParkResult.Continue;

        _logger.LogInformation(
            "Run {RunId}: {Count} AI nodes ran without human input (limit {Limit}); parked at {NodeLabel} for a human",
            run.Id, run.AiTraversalCount, limit, node.Label);

        // Unlike every other halt, this park happens BEFORE the node starts, so
        // there is no live session for Resume to continue — the id on the row
        // belongs to a node that already finished. Clearing it is what makes the
        // resumed node cold-start on its own rendered prompt (with the human's
        // note appended) instead of dropping "Continue where you left off." into
        // an earlier node's conversation. See AINodeExecutor's steering path.
        run.CurrentAiSessionId = null;
        await ParkForHumanAsync(run, node.Id, node.Label, HaltReason.MaxAiTraversals,
            HumanFeedbackReasons.MaxAiTraversalsReached,
            $"The AI ran {run.AiTraversalCount} steps without human input (limit {limit}). "
                + "Continue, continue with guidance, or abandon the run.",
            store, sp.GetRequiredService<IWorkItemManager>(), sp.GetService<IEventLogService>(), runNodeId: null);
        return ParkResult.Stop;
    }

    /// <summary>
    /// A node whose templates use a global variable that does not exist, or is
    /// empty, parks the run for a human before it starts, rather than handing
    /// the agent a prompt with a hole in it or failing the node. Like the AI
    /// traversal cap it parks before the node starts, so Resume re-drives this
    /// check against the values as they are then.
    /// </summary>
    private async Task<ParkResult> ParkIfGlobalVariablesMissingAsync(
        LoopRun run, LoopNode node, ILoopRunStore store, IServiceProvider sp)
    {
        var names = NodePromptTemplates.GlobalVariableNames(node, run);
        if (names.Count == 0) return ParkResult.Continue;
        var missing = NodePromptTemplates.Missing(names, await sp.GetRequiredService<IGlobalVariableStore>().GetAllAsync());
        if (missing.Count == 0) return ParkResult.Continue;

        _logger.LogInformation(
            "Run {RunId}: global variables {Names} used by {NodeLabel} are missing or empty; parked for a human",
            run.Id, string.Join(", ", missing), node.Label);

        // Parked before the node starts, as for the AI traversal cap: the session
        // on the row belongs to a node that already finished.
        run.CurrentAiSessionId = null;
        await ParkForHumanAsync(run, node.Id, node.Label, HaltReason.GlobalVariableMissing,
            HumanFeedbackReasons.GlobalVariableMissing,
            $"Global variable(s) {string.Join(", ", missing)} used by \"{node.Label}\" are missing or empty. "
                + "Set them under Settings → Global variables (/settings/global-variables), then resume.",
            store, sp.GetRequiredService<IWorkItemManager>(), sp.GetService<IEventLogService>(), runNodeId: null);
        return ParkResult.Stop;
    }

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

    /// <summary>
    /// Park a run at a person's feet: <see cref="LoopRunStatus.WaitingHuman"/>
    /// and the work item moved to HumanFeedback, with <paramref name="reason"/>
    /// recorded on the run — or <paramref name="recordedReason"/>, when the full
    /// text is longer than the work item should carry. With a
    /// <paramref name="haltReason"/> it parks exactly as the Halt button does,
    /// <c>IsHalted</c> stamped with it, so <see cref="ResumeFromHaltAsync"/> is the
    /// way out. Without one it is no halt — a node failed with nowhere to go, or
    /// the run loop crashed — and <see cref="RetryFromNodeAsync"/> is the way
    /// out. Startup leaves either alone. The whole park is one write plus its
    /// notifications, which is why it lives here rather than at each caller: a
    /// park missing a notification or the transition is a run nobody is told
    /// about.
    ///
    /// Deliberately does NOT cancel the run's cancellation token — that is
    /// <see cref="HaltRunAsync"/>'s job and exists to kill a live agent process.
    /// Every caller here parks a run with no node in flight.
    /// </summary>
    private async Task ParkForHumanAsync(
        LoopRun run, Guid? nodeId, string? nodeLabel, HaltReason? haltReason, string feedbackReason,
        string reason, ILoopRunStore store, IWorkItemManager workItems, IEventLogService? eventLog, Guid? runNodeId,
        string? recordedReason = null)
    {
        var old = run.Status;
        run.Status = LoopRunStatus.WaitingHuman;
        run.IsHalted = haltReason is not null;
        run.HaltReason = haltReason;
        run.HumanFeedbackReason = feedbackReason;
        await store.UpdateRunAsync(run);
        if (eventLog is not null)
            await TrySafe(run.Id, () => eventLog.AppendAsync(run.Id, EventType.RunParked, recordedReason ?? reason, nodeId, runNodeId));
        await _notifier.RunStateChangedAsync(run.Id, old, LoopRunStatus.WaitingHuman);
        if (haltReason is not null)
            await _notifier.HaltedAsync(run.Id);
        await workItems.TransitionAsync(RunActor(run.Id, run.WorkItemId, nodeLabel), run.WorkItemId, RemoteWorkItemStatus.HumanFeedback,
            reason: reason, humanFeedbackReason: feedbackReason, currentLoopRunId: run.Id);
        var node = nodeId is { } id ? (await store.GetNodesForVersionAsync(run.LoopTemplateVersionId)).FirstOrDefault(n => n.Id == id) : null;
        QueueChange(new WorkItemChange(run.WorkItemId, run.Id,
            haltReason is null ? WorkItemChangeKind.Failed : WorkItemChangeKind.Parked, reason,
            nodeLabel, node?.NodeType.ToString(), HaltReason: haltReason?.ToString()));
    }

    private async Task<ParkResult> CompleteRunAsync(
        LoopRun run, ILoopRunStore store, IWorkItemManager workItems, IEventLogService? eventLog)
    {
        var old = run.Status;
        run.Status = LoopRunStatus.Completed;
        run.CompletedAt = DateTime.UtcNow;
        await store.UpdateRunAsync(run);
        _progressBuffer.Clear(run.Id);
        // CleanupRunAsync drives a run that has already ended through here too;
        // only the run's own end is its completion.
        if (IsAlive(old) && eventLog is not null)
            await TrySafe(run.Id, () => eventLog.AppendAsync(run.Id, EventType.LoopRunCompleted, "Run completed"));
        // Before the move to Done, and delivered before it: that move ends every follow of the item, and the chats following it are told the run completed first.
        if (IsAlive(old))
        {
            QueueChange(new WorkItemChange(run.WorkItemId, run.Id, WorkItemChangeKind.Completed, "Run completed"));
            await FlushPublishedChangesAsync();
        }
        await workItems.TransitionAsync(RunActor(run.Id, run.WorkItemId), run.WorkItemId, RemoteWorkItemStatus.Done,
            reason: "Run completed", currentLoopRunId: run.Id);
        return ParkResult.Stop;
    }

    private async Task ClearBackgroundTasksAsync(Guid runId, Guid nodeId)
    {
        if (_progressBuffer.Snapshot(runId).BackgroundTasks is null) return;
        _progressBuffer.SetBackgroundTasks(runId, []);
        await TrySafe(runId, () => _notifier.BackgroundTasksChangedAsync(runId, nodeId, []));
    }

    /// <summary>
    /// Park a run on a node that failed with nowhere to go, as "Node Failed",
    /// with <paramref name="reason"/> recorded in full. Not a halt: the way on is
    /// <see cref="RetryFromNodeAsync"/> on the failed execution. A run that had already ended before the node ran
    /// (<see cref="CleanupRunAsync"/>) stays ended; parking it would bring it back
    /// to life past the checks a reopen makes.
    /// </summary>
    private async Task ParkOnFailedNodeAsync(
        LoopRun run, string reason, ILoopRunStore store, IServiceProvider sp, LoopNode node, Guid? runNodeId, string humanFeedbackReason = HumanFeedbackReasons.NodeFailed)
    {
        if (!IsAlive(run.Status)) return;
        await ParkForHumanAsync(run, node.Id, node.Label, haltReason: null, humanFeedbackReason,
            reason, store, sp.GetRequiredService<IWorkItemManager>(), sp.GetService<IEventLogService>(), runNodeId);
    }

    /// <summary>
    /// Park a run whose node finished with a result no edge leads on from, as "Dead End".
    /// Only a Cleanup node completes a run, so this is a template wiring error: the run
    /// waits (not halted) with its worktree intact for a person to push the branch and
    /// clean up, and the work item is not moved to Done. There is no retry: the node
    /// itself succeeded.
    /// </summary>
    private async Task ParkOnDeadEndAsync(
        LoopRun run, ILoopRunStore store, IServiceProvider sp, LoopNode node, string outcome, Guid? runNodeId)
    {
        if (!IsAlive(run.Status)) return;
        await ParkForHumanAsync(run, node.Id, node.Label, haltReason: null, HumanFeedbackReasons.DeadEnd,
            $"Dead end: \"{node.Label}\" finished with {outcome}, which has no outgoing edge",
            store, sp.GetRequiredService<IWorkItemManager>(), sp.GetService<IEventLogService>(), runNodeId);
    }

    private static readonly TimeSpan CheckpointTimeout = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Keeps the run's worktree outside its pod (ADR-0040) after a node ends and before the run waits for a person, so a pod that is lost while
    /// the run is parked does not take the only copy of the work. Best effort: a run never stops for it. A run that has ended is not
    /// checkpointed: its environment is being removed, and its checkpoint with it.
    /// </summary>
    private async Task CheckpointRunAsync(IServiceProvider sp, Guid runId, Guid? nodeId, Guid? runNodeId)
    {
        if (sp.GetService<IRunLifecycle>() is not { } host) return;
        using (var scope = _sp.CreateScope())
        {
            var status = (await scope.ServiceProvider.GetRequiredService<ILoopRunStore>().GetByIdAsync(runId))?.Status;
            if (status is not { } current || !IsAlive(current)) return;
        }
        using var limit = new CancellationTokenSource(CheckpointTimeout);
        bool? kept = null;
        await TrySafe(runId, async () => kept = await host.CheckpointAsync(runId, limit.Token));
        if (kept == false && sp.GetService<IEventLogService>() is { } eventLog)
            await TrySafe(runId, () => eventLog.AppendAsync(runId, EventType.CheckpointFailed,
                "The run's worktree could not be checkpointed outside its pod; until the next checkpoint a lost pod takes what the run did since the last one.", nodeId, runNodeId));
    }

    private static bool IsAlive(LoopRunStatus status)
        => status is LoopRunStatus.Running or LoopRunStatus.WaitingHuman;

    public async Task ParkRunOnLostPodAsync(Guid runId, RunTermination ended)
    {
        var reason = ended.Describe() + " " + RunTermination.LostText("pod");
        Guid? nodeId;
        using (var scope = _sp.CreateScope())
            nodeId = (await scope.ServiceProvider.GetRequiredService<ILoopRunStore>().GetByIdAsync(runId))?.CurrentNodeId;
        await MarkRunCrashedAsync(runId, reason, ended);
        // The driving loop may be waiting on an exec that will never answer: it ends here, and finds the run parked.
        if (_runCts.TryGetValue(runId, out var cts))
        {
            try { cts.Cancel(); } catch { }
        }
        if (_runTasks.TryGetValue(runId, out var task))
            await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(30)));
        // Cutting the loop off marks its node Interrupted; the node failed because the pod was lost, which is what a retry should be told.
        if (nodeId is not { } node) return;
        using var after = _sp.CreateScope();
        var store = after.ServiceProvider.GetRequiredService<ILoopRunStore>();
        if (await store.GetRunNodeAsync(runId, node) is { Status: LoopRunNodeStatus.Interrupted } interrupted)
            await CompleteRunNodeAsync(store, interrupted.Id, LoopRunNodeStatus.Failed, interrupted.Output, Truncate(reason, MaxHumanFeedbackReasonLength));
    }

    /// <summary>
    /// Handler for an unhandled exception in the run loop. Parks the run for a
    /// person on the execution the crash cut short, which is marked Failed so
    /// it can be retried, and moves the work item to HumanFeedback — but only if
    /// the run is still Running: a crash during a transition that already moved
    /// the run to a terminal/parked state must not clobber that state.
    /// </summary>
    private async Task MarkRunCrashedAsync(Guid runId, string reason, RunTermination? ended = null)
    {
        using var scope = _sp.CreateScope();
        var sp = scope.ServiceProvider;
        var store = sp.GetRequiredService<ILoopRunStore>();
        var run = await store.GetByIdAsync(runId);
        if (run is null || run.Status != LoopRunStatus.Running) return;

        // Only an execution the crash cut short is this turn; one that already
        // finished has had its own.
        var crashed = run.CurrentNodeId is Guid currentNodeId
            ? await store.GetRunNodeAsync(run.Id, currentNodeId)
            : null;
        if (crashed?.Status != LoopRunNodeStatus.Running) crashed = null;

        // A flattened inner-exception chain is unbounded: the execution's error
        // and the work item get it clamped, and the park's event keeps the whole.
        var shortReason = Truncate(reason, MaxHumanFeedbackReasonLength);
        if (crashed is not null)
        {
            await CompleteRunNodeAsync(store, crashed.Id, LoopRunNodeStatus.Failed, crashed.Output, shortReason);
            await _notifier.NodeStateChangedAsync(runId, crashed.LoopNodeId, LoopRunNodeStatus.Running, LoopRunNodeStatus.Failed);
            if (ended is not null && sp.GetService<IEventLogService>() is { } log)
                await TrySafe(runId, () => log.AppendAsync(runId, EventType.RunContainerEnded, ended.Describe(), crashed.LoopNodeId, runNodeId: crashed.Id));
        }

        await ParkForHumanAsync(run, crashed?.LoopNodeId, crashed?.NodeLabel, haltReason: null, ended?.HumanFeedbackReason ?? HumanFeedbackReasons.RunCrashed,
            shortReason, store, sp.GetRequiredService<IWorkItemManager>(), sp.GetService<IEventLogService>(), crashed?.Id,
            recordedReason: reason);
    }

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
