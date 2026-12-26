using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations;

/// <summary>
/// Backstop for runs that are <see cref="LoopRunStatus.Running"/> in the
/// database but have no live driving task in this process — "orphaned" runs.
///
/// A run can become orphaned without ever passing through the engine's
/// crash handler (<c>MarkRunCrashedAsync</c>, which fires only when the
/// background loop throws a catchable exception): a launch/relaunch race that
/// leaves no owner, a crash-handler write that itself failed (it runs under a
/// swallow-all <c>TrySafe</c>), a process-level abort that never reaches the
/// catch, or any exit path that returns without a terminal transition. Once
/// orphaned, nothing recovers the run until the process restarts — the work
/// item hangs in the Running column forever. This watchdog detects and recovers
/// such runs at runtime.
///
/// <para><b>Safety.</b> The trigger is <i>absence of a live driver</i>, never
/// elapsed wall-clock time. A legitimately long-running AI node — which can run
/// for hours — always has a live task in
/// <see cref="ILoopEngine.GetActiveRunIdsAsync"/> and is therefore never
/// touched, no matter how long it has been executing. The grace window below
/// only filters the sub-second launch/relaunch transition windows where a run
/// is briefly Running in the DB before its driving task registers; it is not a
/// duration cap on the run. Recovery itself is gentle and policy-aware — it
/// re-drives, parks for review, or cancels per the run's
/// <see cref="ILD.Data.Enums.RecoveryPolicy"/> — see <see cref="IRecoveryManager"/>.</para>
///
/// <para><b>Out of scope by design.</b> A run whose driving task is <i>alive but
/// wedged</i> — e.g. an AI node blocked on I/O that never returns — stays in the
/// active set and is deliberately never touched here. Detecting that needs a
/// per-node liveness timeout, which ADR-0007 (AI execution is a single bounded
/// step, cancelled only at run scope) explicitly rules out. This watchdog
/// targets only the "no driver at all" failure, not a hung-but-present one.</para>
/// </summary>
public sealed class StuckRunWatchdog : BackgroundService
{
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);
    // Wait out boot-time recovery/reconciliation before the first sweep so the
    // watchdog doesn't race the startup resume of runs that were Running when
    // the process last stopped.
    private static readonly TimeSpan InitialDelay = TimeSpan.FromMinutes(2);
    // A run must be observably orphaned (Running, no driver) and untouched for
    // at least this long before we act, so we never catch a run in the brief
    // gap between a status write and its driving task registering. Far longer
    // than any real launch transition (sub-second); not a bound on run length.
    private static readonly TimeSpan OrphanGrace = TimeSpan.FromMinutes(2);

    private readonly IServiceScopeFactory _scopes;
    private readonly ILoopEngine _engine;
    private readonly ILogger<StuckRunWatchdog> _log;
    private readonly WorkItemActor _actor;
    private readonly IMaintenanceState _maintenance;

    public StuckRunWatchdog(
        IServiceScopeFactory scopes, ILoopEngine engine, BootstrapCredentials instance, ILogger<StuckRunWatchdog> log,
        IMaintenanceState? maintenance = null)
    {
        _scopes = scopes;
        _engine = engine;
        _maintenance = maintenance ?? MaintenanceState.Never;
        _actor = WorkItemActor.System(instance.Username, "stuck run watchdog");
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var delay = InitialDelay;
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await Task.Delay(delay, stoppingToken); }
            catch (OperationCanceledException) { return; }
            delay = SweepInterval;

            try
            {
                await SweepOnceAsync(stoppingToken);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Stuck-run watchdog sweep failed");
            }
        }
    }

    internal async Task SweepOnceAsync(CancellationToken ct)
    {
        // Mid-restore every run row is about to be replaced, and recovering one now would write to
        // the data being restored and call a work item server whose rows are being swapped.
        using var work = _maintenance.TryBeginWork();
        if (work is null) return;

        using var scope = _scopes.CreateScope();
        var sp = scope.ServiceProvider;
        var runStore = sp.GetRequiredService<ILoopRunStore>();
        var recovery = sp.GetRequiredService<IRecoveryManager>();
        var workItems = sp.GetRequiredService<IWorkItemManager>();
        var eventLog = sp.GetRequiredService<IEventLogService>();
        var checks = sp.GetService<IRunChecks>();

        // Superset of the orphaned-Running sweep by one shape — the shutdown park
        // startup never came back for — which is exactly what makes it the same
        // question recovery asks, so LoopRun.Recoverable answers both. Startup
        // reconciliation is skipped wholesale when the
        // work-item server is unreachable — exactly what happens when one deploy
        // rolls both containers — and swallows its own failures, so without this
        // backstop the tidiest possible shutdown could park a run forever, which
        // is worse than the hard kill it replaces. Every per-run guard below then
        // applies unchanged.
        var running = await runStore.GetRecoverableRunsAsync();
        if (running.Count == 0) return;

        // In-process liveness: any run with a driving task is healthy and is
        // never touched, however long it has been executing.
        var active = (await _engine.GetActiveRunIdsAsync()).ToHashSet();
        var cutoff = DateTime.UtcNow - OrphanGrace;

        var recovered = 0;
        foreach (var run in running)
        {
            if (ct.IsCancellationRequested) return;
            if (run.IsPaused) continue;             // intentionally not driven
            if (active.Contains(run.Id)) continue;  // live driver — healthy

            // Skip the launch/relaunch transition window: a freshly (re)launched
            // run has a recent row write. A live long-running node also has a
            // stale UpdatedAt, but it was already excluded by the active check.
            var lastTouched = run.UpdatedAt ?? run.StartedAt ?? run.CreatedAt;
            if (lastTouched > cutoff) continue;

            // Self-heal the invalid "completed yet Running" state (issue #39): a
            // run whose CompletedAt is set was already finalized at a terminal
            // transition, but was left — or flipped back — to Running with no live
            // driver (e.g. two AI nodes stuck Running). Re-driving would redo
            // finished work; instead restore a terminal state, clear the orphaned
            // Running nodes, and park the work item for review so it stops hanging
            // in the Running column. The save-boundary guard prevents new runs from
            // reaching this state; this recovers ones already stuck in it.
            // The status half of the condition is what keeps a shutdown-halted
            // run out of here: it is WaitingHuman, so it is not in the invalid
            // "completed yet Running" state at all, and healing it would fail the
            // very run the drain parked to keep.
            if (run.Status == LoopRunStatus.Running && run.CompletedAt is not null)
            {
                // Guard per run, like the RecoverRunAsync path below: a throw from
                // the interrupt/update/transition here must not abort the sweep and
                // strand the other orphaned runs until the next interval.
                try
                {
                    await HealCompletedButRunningAsync(runStore, workItems, eventLog, checks, run);
                    recovered++;
                }
                catch (Exception ex)
                {
                    _log.LogError(ex, "Failed to reconcile completed-yet-Running run {RunId}", run.Id);
                }
                continue;
            }

            // Only recover a run whose work item the server still considers
            // Running. A run parked by the capacity gate (WaitingIld) leaves
            // the run row Running with no driver on purpose — its work item is
            // WaitingForIld and the scheduler resumes it when capacity frees —
            // so resuming it here would bypass throttling and bounce the item.
            // Likewise a human-/done-parked item is intentionally undriven.
            // (When that gate's transition itself failed, the work item is
            // still Running, so this correctly recovers the "stays parked until
            // restart" case that path warns about.)
            var wi = await workItems.GetWorkItemAsync(run.WorkItemId);
            if (wi is null)
            {
                _log.LogDebug("Skipping orphaned run {RunId}: work item {WorkItemId} not found", run.Id, run.WorkItemId);
                continue;
            }
            // The one exception to the above: a run that stopped half way into or out
            // of a wait for a person, which nobody can answer until it is recovered.
            if (wi.Status != RemoteWorkItemStatus.Running
                && !(wi.Status == RemoteWorkItemStatus.HumanFeedback
                    && await ParkedNode.UnfinishedWaitAsync(runStore, run) is not null))
                continue;
            // Running says that some ILD works on the item, not that it is this one.
            if (sp.GetService<IWorkItemClaims>() is { } claims
                && await claims.ConfirmAsync(run.WorkItemId, run.Id, ct) is not ClaimCheck.Held)
                continue;

            _log.LogWarning(
                "Recovering orphaned run {RunId} (work item {WorkItemId}): {Status} with no driving task since {LastTouched:o}",
                run.Id, run.WorkItemId, run.Status, lastTouched);
            try
            {
                if (await recovery.RecoverRunAsync(run.Id)) recovered++;
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Failed to recover orphaned run {RunId}", run.Id);
            }
        }

        if (recovered > 0)
            _log.LogInformation("Stuck-run watchdog recovered {Count} orphaned run(s)", recovered);
    }

    /// <summary>
    /// Restore a run stuck in the impossible "completed yet Running" state to a
    /// terminal state: interrupt any orphaned Running nodes (collapsing the
    /// invalid concurrent-running set to none), mark the run Failed while keeping
    /// the completion timestamp it was finalized with, and park the work item for
    /// human review so it leaves the Running column. See issue #39.
    /// </summary>
    private async Task HealCompletedButRunningAsync(
        ILoopRunStore runStore, IWorkItemManager workItems, IEventLogService eventLog, IRunChecks? checks, LoopRun run)
    {
        _log.LogWarning(
            "Reconciling run {RunId} (work item {WorkItemId}): Running with CompletedAt {CompletedAt:o} and no driver",
            run.Id, run.WorkItemId, run.CompletedAt);

        if (!await runStore.TryChangeRunAsync(run, r => r.Status == LoopRunStatus.Running && r.CompletedAt is not null, r =>
            {
                r.Status = LoopRunStatus.Failed;
                r.HumanFeedbackReason = HumanFeedbackReasons.RunCrashed;
            }))
            return;
        await runStore.InterruptRunningNodesAsync(run.Id);
        // Best-effort, and refused outright when the run already recorded its
        // end before it was left Running: the work item must leave the Running
        // column either way, and this sweep never sees the run again.
        try
        {
            await eventLog.AppendAsync(run.Id, EventType.LoopRunFailed,
                $"{HumanFeedbackReasons.RunCrashed}: the run had finished at {run.CompletedAt:o} "
                    + "but still showed as Running");
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not record the failure of healed run {RunId}", run.Id);
        }
        // The run has ended, so a check it started ends with it.
        if (checks is not null)
        {
            try { await checks.CancelRunAsync(run.Id); }
            catch (Exception ex) { _log.LogWarning(ex, "Could not stop the checks of healed run {RunId}", run.Id); }
        }
        await workItems.TransitionAsync(_actor, run.WorkItemId, RemoteWorkItemStatus.HumanFeedback,
            reason: HumanFeedbackReasons.RunCrashed, humanFeedbackReason: HumanFeedbackReasons.RunCrashed,
            currentLoopRunId: run.Id);
    }
}
