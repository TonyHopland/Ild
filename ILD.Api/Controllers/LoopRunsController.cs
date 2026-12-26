using System.Text.Json;
using ILD.Api.Contracts;
using ILD.Api.Filters;
using ILD.Api.Services;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.Executors;
using ILD.Core.Services.Implementations.PackageFeeds;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts;
using ILD.Core.Services.RunHosts.Container;
using ILD.Core.Services.RunHosts.Isolated;
using ILD.Core.Services.Remote;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores;
using ILD.Data.Stores.Interfaces;
using Microsoft.AspNetCore.Mvc;

namespace ILD.Api.Controllers;

[ApiController]
[Route("api/v1/[controller]")]
public class LoopRunsController : ControllerBase
{
    private readonly ILoopEngine _loopEngine;
    private readonly IEventLogService _eventLogService;
    private readonly ILoopRunStore _loopRunStore;
    private readonly IAdapterSessionSnapshotStore _sessionSnapshotStore;
    private readonly InteractiveShellSessionService _shellSessions;
    private readonly IRunReclaimer _runReclaimer;
    private readonly IWorkItemManager _workItemManager;
    private readonly IPackageFeedResolver _packageFeeds;
    private readonly IRunConversationService _conversation;
    private readonly ILoopTemplateStore _templates;
    private readonly IGlobalVariableStore _globals;
    private readonly ISchedulerSettingsService _settings;
    private readonly ClaudeProjectFolders _claudeProjects;
    private readonly IRequestStore? _requests;

    public LoopRunsController(
        ILoopEngine loopEngine,
        IEventLogService eventLogService,
        ILoopRunStore loopRunStore,
        IAdapterSessionSnapshotStore sessionSnapshotStore,
        InteractiveShellSessionService shellSessions,
        IRunReclaimer runReclaimer,
        IWorkItemManager workItemManager,
        IPackageFeedResolver packageFeeds,
        IRunConversationService conversation,
        ILoopTemplateStore templates,
        IGlobalVariableStore globals,
        ISchedulerSettingsService settings,
        ClaudeProjectFolders claudeProjects,
        IRequestStore? requests = null)
    {
        _requests = requests;
        _loopEngine = loopEngine;
        _eventLogService = eventLogService;
        _loopRunStore = loopRunStore;
        _sessionSnapshotStore = sessionSnapshotStore;
        _shellSessions = shellSessions;
        _runReclaimer = runReclaimer;
        _workItemManager = workItemManager;
        _packageFeeds = packageFeeds;
        _conversation = conversation;
        _templates = templates;
        _globals = globals;
        _settings = settings;
        _claudeProjects = claudeProjects;
    }

    /// <summary>
    /// Whether the run still owns a worktree or local branch to reclaim. The
    /// answer rather than the paths: it is all the cleanup affordance needs,
    /// and a run's worktree path is an absolute server path.
    /// </summary>
    private static bool HasLocalGitState(ILD.Data.Entities.LoopRun run)
        => !string.IsNullOrEmpty(run.WorktreePath) || !string.IsNullOrEmpty(run.BranchName);

    /// <summary>
    /// Until when the run's history is kept: when it ended plus the retention days
    /// in force now. None for a run that has not ended, or is pinned and so kept
    /// until it is unpinned. The retention sweeper also waits for the work item
    /// to be Done, which the run view says alongside.
    /// </summary>
    private async Task<DateTime?> HistoryKeptUntilAsync(ILD.Data.Entities.LoopRun run)
    {
        if (run.Retain || !RunCleanup.HasEnded(run) || run.CompletedAt is not { } endedAt)
            return null;
        return endedAt.AddDays(await _settings.GetRunRetentionDaysAsync());
    }

    /// <summary>
    /// The global variables still missing or empty, as they are now, for a run
    /// parked because its current node uses them; empty for every other run.
    /// </summary>
    private static async Task<IReadOnlyList<string>> MissingGlobalVariablesAsync(ILD.Data.Entities.LoopRun run, ParkReads reads)
    {
        if (run.HaltReason != HaltReason.GlobalVariableMissing || run.CurrentNodeId is not { } nodeId) return [];
        var node = (await reads.NodesAsync(run.LoopTemplateVersionId)).FirstOrDefault(n => n.Id == nodeId);
        if (node is null) return [];
        var names = NodePromptTemplates.GlobalVariableNames(node, run);
        return names.Count == 0 ? [] : NodePromptTemplates.Missing(names, await reads.GlobalsAsync());
    }

    /// <summary>
    /// What one request reads for its parked runs, each at most once: a version's
    /// nodes, shared by every run on that version, and the global variables.
    /// Awaited one run at a time, so the request's context never runs two queries at once.
    /// </summary>
    private sealed class ParkReads(ILoopTemplateStore templates, IGlobalVariableStore globals)
    {
        private readonly Dictionary<Guid, Task<IReadOnlyList<ILD.Data.Entities.LoopNode>>> _nodes = new();
        private Task<IReadOnlyList<ILD.Data.Entities.GlobalVariable>>? _globals;

        public Task<IReadOnlyList<ILD.Data.Entities.LoopNode>> NodesAsync(Guid versionId)
            => _nodes.TryGetValue(versionId, out var read) ? read : _nodes[versionId] = templates.GetNodesForVersionAsync(versionId);

        public Task<IReadOnlyList<ILD.Data.Entities.GlobalVariable>> GlobalsAsync() => _globals ??= globals.GetAllAsync();
    }

    [HttpGet]
    public async Task<IActionResult> GetAll([FromQuery] int skip = 0, [FromQuery] int take = 100)
    {
        if (skip < 0) skip = 0;
        if (take <= 0) take = 100;
        if (take > 500) take = 500;
        var runs = await _loopRunStore.GetAllAsync(skip, take);
        var reads = new ParkReads(_templates, _globals);
        var missingGlobals = new Dictionary<Guid, IReadOnlyList<string>>();
        foreach (var r in runs)
            missingGlobals[r.Id] = await MissingGlobalVariablesAsync(r, reads);
        var result = runs.Select(r =>
        {
            var totals = RunCostTotals.From(r.RunNodes, r.TerminalUsage);
            return new
            {
                id = r.Id,
                workItemId = r.WorkItemId,
                loopTemplateId = r.LoopTemplateVersion?.LoopTemplateId,
                templateVersion = r.LoopTemplateVersion?.VersionNumber ?? 0,
                status = r.Status.ToString(),
                currentNodeId = r.CurrentNodeId,
                isPaused = r.IsPaused,
                isHalted = r.IsHalted,
                // Who parked it, so the UI can say so instead of inferring it
                // from a node's prose. Null means a human pressed Halt.
                haltReason = r.HaltReason?.ToString(),
                missingGlobalVariables = missingGlobals[r.Id],
                retain = r.Retain,
                hasLocalGitState = HasLocalGitState(r),
                nodeExecutionCount = r.NodeExecutionCount,
                aiTraversalCount = r.AiTraversalCount,
                startedAt = r.StartedAt,
                completedAt = r.CompletedAt,
                totalInputTokens = totals.TotalInputTokens,
                totalOutputTokens = totals.TotalOutputTokens,
                totalCostUsd = totals.TotalCostUsd,
                nodes = r.RunNodes.OrderBy(rn => rn.CreatedAt).Select(LoopRunNodeResponse.From).ToList(),
            };
        }).ToList();

        return Ok(result);
    }

    [HttpGet("{id}")]
    public async Task<IActionResult> GetById(string id)
    {
        if (!Guid.TryParse(id, out var guid))
            return BadRequest(new { error = "Invalid GUID" });

        var run = await _loopRunStore.GetByIdAsync(guid);
        if (run == null)
            return NotFound(new { error = "Run not found" });

        // Eager-load the template node so the projection can surface each run
        // node's NodeType — the live-view Halt affordance is AI-node only.
        var runNodes = await _loopRunStore.GetRunNodesWithNodeAsync(guid);
        var sessionSnapshots = await _sessionSnapshotStore.ListMetadataForRunAsync(guid);
        var sessionBindings = await _loopRunStore.GetSessionBindingsAsync(guid);
        var variables = await _loopRunStore.GetVariablesAsync(guid);
        var missingGlobals = await MissingGlobalVariablesAsync(run, new ParkReads(_templates, _globals));
        var historyKeptUntil = await HistoryKeptUntilAsync(run);
        var currentSessionIds = sessionBindings.Select(b => b.SessionId).ToHashSet(StringComparer.Ordinal);
        var queuedWrites = PrCommentQueueJson.TryParse(run.PrCommentQueue);
        var requestStates = await RequestStatesAsync(queuedWrites);

        var terminalUsage = await _loopRunStore.GetAgentTerminalUsageAsync(guid);
        var totals = RunCostTotals.From(runNodes, terminalUsage);

        var polledSnapshot = PrSnapshotJson.TryParse(run.PrSnapshot);
        return Ok(new
        {
            id = run.Id,
            workItemId = run.WorkItemId,
            loopTemplateId = run.LoopTemplateVersion?.LoopTemplateId,
            templateVersion = run.LoopTemplateVersion?.VersionNumber ?? 0,
            status = run.Status.ToString(),
            currentNodeId = run.CurrentNodeId,
            isPaused = run.IsPaused,
            isHalted = run.IsHalted,
            waitingRunNodeId = ParkedNode.WaitingVisitOf(run, runNodes)?.Id,
            haltReason = run.HaltReason?.ToString(),
            humanFeedbackReason = run.HumanFeedbackReason,
            // Read now, not at the park, so it drops each one a person has set since.
            missingGlobalVariables = missingGlobals,
            retain = run.Retain,
            worktreePath = run.WorktreePath,
            branchName = run.BranchName,
            // The rename of the branch waiting for the next node boundary, and how the last request ended (applied, or dropped and why).
            pendingBranchName = run.PendingBranchName,
            branchRenameNote = run.BranchRenameNote,
            branchRenameDropped = BranchRenameNotes.IsDropped(run.BranchRenameNote),
            hasLocalGitState = HasLocalGitState(run),
            nodeExecutionCount = run.NodeExecutionCount,
            // AI nodes run since the last human touch. The steer window shows it
            // on a MaxAiTraversals park so the person is told how far it got.
            aiTraversalCount = run.AiTraversalCount,
            startedAt = run.StartedAt,
            completedAt = run.CompletedAt,
            historyKeptUntil,
            prUrl = run.PrUrl,
            // Embedded as JSON (camelCase from the poller) so the feedback UI can
            // render the full PR view; null until the heartbeat poller's first pass.
            prSnapshot = ParsePrSnapshot(run.PrSnapshot),
            // What this round intends to write on the pull request but has not
            // written yet. Visible from the moment an agent queues it until the
            // PR node drains it, which is the window a person has to drop any of
            // it — so it is sent whatever the run's status.
            prQueuedWrites = queuedWrites.Select(q => new
            {
                // Set when the work item asks before this goes out (prComments = ask): the request a person decides, and where it stands.
                // True while the write is held for a request, also before the request exists (the PR node makes it when it next runs).
                held = q.RequestId is not null,
                requestId = q.RequestId == PrQueuedWrite.RequestPending ? null : q.RequestId,
                requestState = q.RequestId is { } held && requestStates.TryGetValue(held, out var heldState) ? heldState : null,
                id = q.Id,
                kind = q.Kind,
                targetId = q.TargetId,
                body = q.Body,
                path = q.Path,
                line = q.Line,
                queuedAt = q.QueuedAt,
            }),
            prAutoMerge = run.PrAutoMerge?.ToString(),
            prAutoMergeError = run.PrAutoMergeError,
            // Why the last read of the pull request may not be merged, which is why ILD has not merged it on Merge = Allow.
            prMergeRefusal = polledSnapshot is null ? null : PrMergeGate.Refusal(polledSnapshot),
            prMergeOnNewHead = run.PrAutoMerge == PrAutoMerge.IldFailed
                && run.PrMergeAttemptHead is { } attempted
                && polledSnapshot?.HeadSha is { Length: > 0 } head
                && !string.Equals(attempted, head, StringComparison.OrdinalIgnoreCase),
            totalInputTokens = totals.TotalInputTokens,
            totalOutputTokens = totals.TotalOutputTokens,
            totalCostUsd = totals.TotalCostUsd,
            // The part of the totals above that Open agent spent, per agent.
            agentTerminalUsage = AgentTerminalUsageTotals.PerAgent(terminalUsage),
            availableSessions = sessionSnapshots.Select(s => new
            {
                adapterName = s.AdapterName,
                sessionId = s.SessionId,
                createdAt = s.CreatedAt,
                updatedAt = s.UpdatedAt,
                // Legacy (remove with migration B): unknown until the row's content is converted, so
                // shown as nothing rather than guessed.
                format = s.Unconverted ? null : s.Format,
                byteLength = s.Unconverted ? (long?)null : s.ByteLength,
                eventCount = s.Unconverted ? (int?)null : s.EventCount,
                isCurrent = currentSessionIds.Contains(s.SessionId),
                name = AiSessionNames.Of(s.SessionId, sessionBindings, runNodes),
            }).ToList(),
            availableVariables = variables.Select(v => new
            {
                name = v.Name,
                value = v.Value,
                createdAt = v.CreatedAt,
                updatedAt = v.UpdatedAt,
            }).ToList(),
            nodes = await ResumeAwareNodesAsync(guid, runNodes),
        });
    }

    private async Task<List<LoopRunNodeResponse>> ResumeAwareNodesAsync(Guid runId, IReadOnlyList<ILD.Data.Entities.LoopRunNode> runNodes)
    {
        var lastId = runNodes.OrderBy(rn => rn.CreatedAt).LastOrDefault()?.Id;
        var result = new List<LoopRunNodeResponse>(runNodes.Count);
        foreach (var rn in runNodes)
        {
            var response = LoopRunNodeResponse.From(rn);
            if (rn.LoopNode?.NodeType == NodeType.AI && rn.Status is LoopRunNodeStatus.Failed or LoopRunNodeStatus.Interrupted)
            {
                var reason = rn.Id == lastId
                    ? await _loopEngine.GetResumeUnavailableReasonAsync(runId, rn.Id)
                    : "not the attempt the run is parked on";
                response = response with { CanResume = reason is null, ResumeUnavailableReason = reason };
            }
            result.Add(response);
        }
        return result;
    }

    // The PR snapshot is stored as a JSON string; surface it as a JSON value so
    // it embeds in the response object rather than as an escaped string. A
    // corrupt blob degrades to null rather than failing the whole response.
    private static JsonElement? ParsePrSnapshot(string? json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try { return JsonSerializer.Deserialize<JsonElement>(json); }
        catch (JsonException) { return null; }
    }

    /// <summary>The state of the request each held write waits on. A write with no request yet, or whose request cannot be read, has none; it is reported held and can only be dropped, not decided.</summary>
    private async Task<Dictionary<Guid, string>> RequestStatesAsync(IReadOnlyList<PrQueuedWrite> writes)
    {
        var states = new Dictionary<Guid, string>();
        if (_requests is null)
            return states;
        foreach (var id in writes.Select(w => w.RequestId).OfType<Guid>().Where(id => id != PrQueuedWrite.RequestPending))
            if (await _requests.GetAsync(id, HttpContext.RequestAborted) is { } request)
                states[id] = request.State;
        return states;
    }

    /// <summary>
    /// Drop one of the pull-request writes this round intends to make, before
    /// the PR node makes it. Nothing is lost by dropping: the thread stays open
    /// and the finding stays undelivered, so a later review raises it again.
    /// </summary>
    [HttpDelete("{id}/pr-queue/{writeId}")]
    public async Task<IActionResult> DropQueuedPrWrite(
        string id, string writeId, [FromServices] IPrWriteQueue queue)
    {
        if (!Guid.TryParse(id, out var guid))
            return BadRequest(new { error = "Invalid GUID" });

        if (User.Identity?.Name is not { Length: > 0 } name)
            return Unauthorized();

        return await queue.DropQueuedAsync(guid, writeId, WorkItemActor.Human(name))
            ? Ok(new { dropped = writeId })
            : NotFound(new { error = $"No queued pull-request write '{writeId}' on this run." });
    }

    private static object BranchRenameView(BranchRenameState state) => new
    {
        eligible = state.Eligible,
        lockedReason = state.Lock?.Code,
        lockedMessage = state.Lock?.Message,
        pendingBranchName = state.PendingBranchName,
        lastRenameNote = state.LastRenameNote,
        lastRenameDropped = state.LastRenameDropped,
    };

    /// <summary>
    /// Whether the run's branch can be renamed now (it is live, has a worktree, has no pull request, does not continue an existing
    /// branch and is not pushed to origin), why not if it cannot, and the rename waiting to be applied or last settled.
    /// </summary>
    [HttpGet("{id}/branch")]
    public async Task<IActionResult> GetBranchRename(string id, [FromServices] IRunBranchRenameService rename)
    {
        if (!Guid.TryParse(id, out var guid))
            return BadRequest(new { error = "Invalid GUID" });
        return await rename.StateAsync(guid, HttpContext.RequestAborted) is { } state
            ? Ok(BranchRenameView(state))
            : NotFound(new { error = "Run not found" });
    }

    /// <summary>
    /// Rename the branch of a live run until it is pushed; a blank name goes back to the generated one. The name is saved on the run
    /// and applied before its next node runs, or at once when the run is parked: 202 when it is waiting, 200 when it was applied
    /// (or is already the run's name), 400 for a name that is not a legal branch name, 409 with the reason when the run's branch
    /// cannot be renamed or the name is taken. An accepted rename also sets the work item's branch name, so later runs use it.
    /// </summary>
    [HttpPost("{id}/branch")]
    public async Task<IActionResult> RenameBranch(
        string id, [FromBody] RunBranchRenameRequest request, [FromServices] IRunBranchRenameService rename)
    {
        if (!Guid.TryParse(id, out var guid))
            return BadRequest(new { error = "Invalid GUID" });
        if (User.Identity?.Name is not { Length: > 0 } name)
            return Unauthorized();

        var result = await rename.RequestAsync(guid, request.BranchName, HttpContext.RequestAborted);
        switch (result.Outcome)
        {
            case BranchRenameOutcome.NotFound:
                return NotFound(new { error = result.Message });
            case BranchRenameOutcome.Invalid:
                return BadRequest(new { error = result.Message });
            case BranchRenameOutcome.NotEligible or BranchRenameOutcome.Taken or BranchRenameOutcome.Dropped:
                return Conflict(new { error = result.Message });
        }

        var run = await _loopRunStore.GetByIdAsync(guid);
        if (run is not null)
            await SetWorkItemBranchAsync(run.WorkItemId, string.IsNullOrWhiteSpace(request.BranchName) ? string.Empty : result.BranchName, WorkItemActor.Human(name));
        var view = new { branchName = result.BranchName, pending = result.Outcome == BranchRenameOutcome.Pending, note = result.Message };
        return result.Outcome == BranchRenameOutcome.Pending ? Accepted(view) : Ok(view);
    }

    /// <summary>Keeps the work item in step with the run, so the next run uses the same name. Blank clears it back to the generated one.</summary>
    private async Task SetWorkItemBranchAsync(string workItemId, string? branchName, WorkItemActor actor)
    {
        if (await _workItemManager.GetWorkItemAsync(workItemId) is not { } item
            || string.Equals(item.BranchNameOverride ?? string.Empty, branchName ?? string.Empty, StringComparison.Ordinal))
            return;
        // Only the branch name is written, so an edit to another field made meanwhile is not overwritten with what was read here.
        await _workItemManager.SetBranchNameOverrideAsync(actor, workItemId, branchName ?? string.Empty);
    }

    [HttpPost("{id}/pause")]
    public async Task<IActionResult> Pause(string id)
    {
        if (!Guid.TryParse(id, out var guid))
            return BadRequest(new { error = "Invalid GUID" });

        await _loopEngine.PauseRunAsync(guid);
        return Ok();
    }

    private async Task<IActionResult?> PredatesContainersAsync(Guid runId)
    {
        var run = await _loopRunStore.GetByIdAsync(runId);
        return run is not null && PredatesContainersException.Applies(HttpContext.RequestServices.GetRunHolders(), run.WorktreePath)
            ? BadRequest(new { error = PredatesContainersException.Text })
            : null;
    }

    [HttpPost("{id}/resume")]
    public async Task<IActionResult> Resume(string id)
    {
        if (!Guid.TryParse(id, out var guid))
            return BadRequest(new { error = "Invalid GUID" });

        if (await PredatesContainersAsync(guid) is { } refusal) return refusal;
        await _loopEngine.ResumeRunAsync(guid);
        return Ok();
    }

    [HttpPost("{id}/cancel")]
    public async Task<IActionResult> Cancel(string id)
    {
        if (!Guid.TryParse(id, out var guid))
            return BadRequest(new { error = "Invalid GUID" });

        await _loopEngine.CancelRunAsync(guid);
        return Ok();
    }

    [HttpPost("{id}/halt")]
    public async Task<IActionResult> Halt(string id)
    {
        if (!Guid.TryParse(id, out var guid))
            return BadRequest(new { error = "Invalid GUID" });

        await _loopEngine.HaltRunAsync(guid);
        return Ok();
    }

    public sealed class ResumeSteerRequest
    {
        public string? Note { get; set; }
    }

    [HttpPost("{id}/resume-steer")]
    public async Task<IActionResult> ResumeSteer(string id, [FromBody] ResumeSteerRequest? request)
    {
        if (!Guid.TryParse(id, out var guid))
            return BadRequest(new { error = "Invalid GUID" });

        if (await PredatesContainersAsync(guid) is { } refusal) return refusal;
        await _loopEngine.ResumeFromHaltAsync(guid, request?.Note);
        return Ok();
    }

    private async Task<IActionResult> ActOnParkedRunAsync(string id, Func<Guid, string, Task> act)
    {
        if (!Guid.TryParse(id, out var guid))
            return BadRequest(new { error = "Invalid GUID" });
        if (User.Identity?.Name is not { Length: > 0 } user)
            return Unauthorized();
        if (await PredatesContainersAsync(guid) is { } refusal) return refusal;
        try
        {
            await act(guid, user);
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new { error = ex.Message });
        }
        return Ok();
    }

    /// <summary>
    /// <b>Retry</b> the node a run is parked on after it failed, such as an out-of-memory kill: it starts over from scratch, with the optional <c>note</c>
    /// after its prompt.
    /// </summary>
    [HttpPost("{id}/failed-node/retry")]
    public Task<IActionResult> RetryAfterFailure(string id, [FromBody] ResumeSteerRequest? request)
        => ActOnParkedRunAsync(id, (guid, user) => _loopEngine.RetryAfterFailureAsync(guid, request?.Note, user));

    /// <summary>
    /// <b>Resume</b> the node a run is parked on after it failed, in the same agent session and the run's files as they were left, with the optional
    /// <c>note</c>. Refused (409) with the reason when the session cannot be restored; retry is then the way on.
    /// </summary>
    [HttpPost("{id}/failed-node/resume")]
    public Task<IActionResult> ResumeAfterFailure(string id, [FromBody] ResumeSteerRequest? request)
        => ActOnParkedRunAsync(id, (guid, user) => _loopEngine.ResumeAfterFailureAsync(guid, request?.Note, user));

    [HttpDelete("{id}")]
    [NeedsNoClaim("an ended run is only a record on this ILD", OnlyForAnEndedRun = true)]
    public async Task<IActionResult> Delete(string id, [FromServices] AgentTerminalHolds terminals, CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(id, out var guid))
            return BadRequest(new { error = "Invalid GUID" });

        var run = await _loopRunStore.GetByIdAsync(guid);
        if (run == null) return NotFound();
        if (run.Status == ILD.Data.Enums.LoopRunStatus.Running)
            return BadRequest(new { error = "This run is still running. Cancel it before deleting it." });
        if (User.Identity?.Name is not { Length: > 0 } user)
            return Unauthorized();

        // Held until the row is gone: nothing may advance a parked run whose files are being removed.
        using var removing = await terminals.EndAndClaimAsync(run.Id, AgentTerminalHolds.EndLimit);

        // The row may only go once the git state it names is verifiably gone —
        // a deleted row would leave the leftovers orphaned with nothing
        // pointing at them.
        if (!await _runReclaimer.ReclaimLocalStateAsync(run))
            return Conflict(new { error = "Could not reclaim the run's worktree/branch; the run was not deleted. Retry, or check server logs." });

        // Its pending edit requests go with it, or nothing would ever decide them.
        await _workItemManager.WithdrawPendingRequestsOfRunAsync(guid, cancellationToken);

        var waited = run.Status == LoopRunStatus.WaitingHuman;
        if (!await _workItemManager.DeleteRunAsync(guid)) return NotFound();
        if (waited) await GiveUpItemAsync(run.WorkItemId, WorkItemActor.Human(user));
        return NoContent();
    }

    /// <summary>The item of a deleted parked run still waits for a person, but no longer on this ILD.</summary>
    private async Task GiveUpItemAsync(string workItemId, WorkItemActor actor)
    {
        try
        {
            if (await _workItemManager.GetWorkItemAsync(workItemId) is { Status: RemoteWorkItemStatus.HumanFeedback })
                await _workItemManager.TransitionAsync(actor, workItemId, RemoteWorkItemStatus.HumanFeedback);
        }
        catch (HttpRequestException)
        {
            // Without a heartbeat the claim ends by itself.
        }
    }

    /// <summary>
    /// Reclaim a finished run's worktree, local branch and AI session snapshots
    /// while keeping the run row and its history — the non-destructive
    /// counterpart of <c>Delete</c>. An ended run loses these on its own unless
    /// it is pinned; this frees them now, pinned or not, and for a Failed run.
    /// Unrelated to the Cleanup <em>node</em>, which ends a run rather than
    /// reclaiming one.
    /// </summary>
    [HttpPost("{id}/cleanup")]
    [NeedsNoClaim("only the leftovers of an ended run on this ILD are removed")]
    public async Task<IActionResult> Cleanup(string id, [FromServices] AgentTerminalHolds terminals)
    {
        if (!Guid.TryParse(id, out var guid))
            return BadRequest(new { error = "Invalid GUID" });

        var run = await _loopRunStore.GetByIdAsync(guid);
        if (run == null) return NotFound();

        // Stricter than Delete, which only refuses a Running run (see RunCleanup).
        return await RunCleanup.CleanUpAsync(run, _runReclaimer, _loopRunStore, _sessionSnapshotStore, _claudeProjects, terminals) switch
        {
            RunCleanupOutcome.NotFinished => BadRequest(new { error = "Cannot clean up a run that has not finished. Let it finish, or cancel it first." }),
            RunCleanupOutcome.ReclaimFailed => Conflict(new { error = "Could not remove the run's worktree/branch. Retry, or check server logs." }),
            RunCleanupOutcome.RunGone => NotFound(),
            _ => NoContent(),
        };
    }

    [HttpPost("{id}/nodes/{runNodeId}/retry")]
    public async Task<IActionResult> RetryFromNode(string id, string runNodeId)
    {
        if (!Guid.TryParse(id, out var runGuid))
            return BadRequest(new { error = "Invalid run GUID" });
        if (!Guid.TryParse(runNodeId, out var nodeGuid))
            return BadRequest(new { error = "Invalid run node GUID" });

        if (await PredatesContainersAsync(runGuid) is { } refusal) return refusal;

        try
        {
            await _loopEngine.RetryFromNodeAsync(runGuid, nodeGuid);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        return Ok();
    }

    /// <summary>Like retry, but continues the failed AI attempt's agent session instead of starting a fresh one.</summary>
    [HttpPost("{id}/nodes/{runNodeId}/resume")]
    public async Task<IActionResult> ResumeFromNode(string id, string runNodeId)
    {
        if (!Guid.TryParse(id, out var runGuid))
            return BadRequest(new { error = "Invalid run GUID" });
        if (!Guid.TryParse(runNodeId, out var nodeGuid))
            return BadRequest(new { error = "Invalid run node GUID" });

        if (await PredatesContainersAsync(runGuid) is { } refusal) return refusal;

        try
        {
            await _loopEngine.ResumeFromNodeAsync(runGuid, nodeGuid);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        return Ok();
    }

    public sealed class RetainRequest
    {
        public bool Retain { get; set; }
    }

    /// <summary>
    /// Pin or unpin a run. A pinned run (<c>retain = true</c>) keeps everything:
    /// its worktree, branch and session snapshots are not removed when it ends,
    /// and neither they nor its history are touched by the retention sweeper,
    /// until the mark is cleared. The next sweep after that removes its leftovers.
    /// </summary>
    [HttpPut("{id}/retain")]
    [NeedsNoClaim("how long this ILD keeps a run is its own business")]
    public async Task<IActionResult> SetRetain(string id, [FromBody] RetainRequest request)
    {
        if (!Guid.TryParse(id, out var guid))
            return BadRequest(new { error = "Invalid GUID" });
        if (!await _loopRunStore.SetRetainAsync(guid, request.Retain)) return NotFound();
        return Ok(new { id = guid, retain = request.Retain });
    }

    [HttpGet("{id}/events")]
    public async Task<IActionResult> GetEvents(string id, [FromQuery] long cursor = 0, [FromQuery] int limit = 100)
    {
        if (!Guid.TryParse(id, out var guid))
            return BadRequest(new { error = "Invalid GUID" });

        if (limit <= 0) limit = 100;
        if (limit > 500) limit = 500;
        if (cursor < 0) cursor = 0;

        var page = await _eventLogService.GetByRunIdAfterCursorAsync(guid, cursor, limit);
        return Ok(new
        {
            entries = page.Entries.Select(e => new
            {
                id = e.Id,
                runId = e.LoopRunId,
                eventType = e.EventType.ToString(),
                nodeId = e.NodeId,
                runNodeId = e.RunNodeId,
                edgeName = e.EdgeName,
                timestamp = e.Timestamp,
                payload = e.Data ?? string.Empty
            }),
            nextCursor = page.NextCursor,
            hasMore = page.HasMore
        });
    }

    /// <summary>
    /// The run's conversation, projected from its event log in the order it was
    /// written: all of it, or what follows event <paramref name="after"/>.
    /// <c>lastEventId</c> is where the next read goes on from.
    /// </summary>
    [HttpGet("{id}/conversation")]
    public async Task<IActionResult> GetConversation(string id, [FromQuery] long after = 0)
    {
        if (!Guid.TryParse(id, out var guid))
            return BadRequest(new { error = "Invalid GUID" });
        if (after < 0)
            return BadRequest(new { error = "after must not be negative" });

        var page = await _conversation.GetPageAsync(guid, after);
        if (page is null) return NotFound();
        return Ok(new { runId = guid, messages = page.Messages, lastEventId = page.LastEventId });
    }

    private const int DefaultPreviewEvents = 200;
    private const int MaxPreviewEvents = 500;

    /// <summary>
    /// A page of a saved session: of a JSONL session, the last <paramref name="tail"/> lines before
    /// <paramref name="beforeOffset"/> (the end by default), which is how a reader pages back from
    /// the latest events, reading only the chunks that hold them; of a session that is one
    /// document, its start as a single event. A session still in the legacy column is not
    /// converted here: the page is empty and says it is converting.
    /// </summary>
    [HttpGet("{id}/sessions/preview")]
    public async Task<IActionResult> GetSessionPreview(
        string id,
        [FromQuery] string adapterName,
        [FromQuery] string sessionId,
        [FromQuery] int tail = DefaultPreviewEvents,
        [FromQuery] long? beforeOffset = null)
    {
        if (!Guid.TryParse(id, out var guid))
            return BadRequest(new { error = "Invalid GUID" });

        if (string.IsNullOrWhiteSpace(adapterName) || string.IsNullOrWhiteSpace(sessionId))
            return BadRequest(new { error = "adapterName and sessionId are required" });

        if (tail is < 1 or > MaxPreviewEvents)
            return BadRequest(new { error = $"tail must be between 1 and {MaxPreviewEvents}" });
        if (beforeOffset < 0)
            return BadRequest(new { error = "beforeOffset must not be negative" });

        // Legacy (remove with migration B): found in the listing, which never converts, rather
        // than through GetMetadataAsync, which would.
        var snapshot = (await _sessionSnapshotStore.ListMetadataForRunAsync(guid))
            .FirstOrDefault(s => s.AdapterName == adapterName && s.SessionId == sessionId);
        if (snapshot == null)
            return NotFound(new { error = "Session snapshot not found" });

        // Legacy (remove with migration B): converting a long session takes seconds, so a preview
        // leaves it to the background migration and says so; a converted row never goes back.
        // The page carries the metadata it was read with, so a turn saved meanwhile cannot
        // describe one version and show another.
        SessionSnapshotPage? page = null;
        if (!snapshot.Unconverted)
        {
            var lines = SessionSnapshotFormats.IsLines(snapshot.Format);
            if (beforeOffset is not null && !lines)
                return BadRequest(new { error = "beforeOffset only applies to a session of lines" });
            if (beforeOffset > snapshot.ByteLength)
                return BadRequest(new { error = "beforeOffset must not be past the end of the session" });

            var key = SessionSnapshotKey.ForRun(guid, adapterName, sessionId);
            page = lines
                ? await _sessionSnapshotStore.ReadTailAsync(key, tail, beforeOffset)
                : await _sessionSnapshotStore.ReadHeadAsync(key);
            if (page == null)
                return NotFound(new { error = "Session snapshot not found" });
        }

        return Ok(new
        {
            adapterName = snapshot.AdapterName,
            sessionId = snapshot.SessionId,
            createdAt = snapshot.CreatedAt,
            updatedAt = page?.Snapshot.UpdatedAt ?? snapshot.UpdatedAt,
            // Legacy (remove with migration B): null while converting, as in the sessions list.
            format = page?.Snapshot.Format,
            byteLength = page?.Snapshot.ByteLength,
            eventCount = page?.Snapshot.EventCount,
            events = page?.Events ?? [],
            fromOffset = page?.FromOffset ?? 0,
            previousOffset = page?.PreviousOffset,
            truncated = page?.Truncated ?? false,
            converting = page is null,
        });
    }

    /// <summary>
    /// Why no terminal opens on the run's worktree, or null when one does. A live worktree is open to any run that has stopped
    /// executing — parked for review (WaitingHuman), failed (e.g. a node hitting a session/usage limit), or cancelled — so a
    /// human can read the diff or recover work. Only a still-Running run is off-limits: its executor is actively writing the
    /// worktree, so a concurrent terminal would race it.
    /// </summary>
    private async Task<string?> TerminalRefusalAsync(LoopRun run)
    {
        if (run.Status == LoopRunStatus.Running)
            return "The terminal opens once the run is waiting for you or has failed.";
        if (PredatesContainersException.Applies(HttpContext.RequestServices.GetRunHolders(), run.WorktreePath))
            return PredatesContainersException.Text;
        if (string.IsNullOrWhiteSpace(run.WorktreePath) || !await HttpContext.RequestServices.GetRunFiles().DirectoryExistsAsync(run.WorktreePath, HttpContext.RequestAborted))
            return "The run has no worktree any more: it was cleaned up.";
        return null;
    }

    // A refusal is said over an accepted socket: refused before the upgrade, it reaches the browser as a failed connection with no reason at all.
    private async Task<IActionResult> RefuseTerminalAsync(string refusal)
    {
        using var refused = await HttpContext.WebSockets.AcceptWebSocketAsync();
        await PtyWebSocketBridge.RefuseAsync(refused, refusal, HttpContext.RequestAborted);
        return new EmptyResult();
    }

    /// <summary>The agents <b>Open agent</b> offers on the run, the sessions of the run each can continue, and which to preselect.</summary>
    [HttpGet("{id}/agent-terminal/options")]
    public async Task<IActionResult> AgentTerminalOptions(string id, [FromServices] AgentTerminalService agentTerminals)
    {
        if (!Guid.TryParse(id, out var guid))
            return BadRequest(new { error = "Invalid GUID" });
        var run = await _loopRunStore.GetByIdAsync(guid);
        if (run is null) return NotFound();
        if (await TerminalRefusalAsync(run) is { } refusal)
            return Ok(new AgentTerminalOptions([], null, refusal));
        return Ok(await agentTerminals.GetOptionsAsync(run, HttpContext.RequestAborted));
    }

    /// <summary>An agent's own CLI in a terminal of the run (ADR-0055): a new session, or <paramref name="sessionId"/> continued.</summary>
    [HttpGet("{id}/agent-terminal")]
    public async Task<IActionResult> OpenAgentTerminal(
        string id, [FromServices] AgentTerminalService agentTerminals, [FromQuery] Guid agentId,
        [FromQuery] string? sessionId = null, [FromQuery] int cols = 120, [FromQuery] int rows = 30)
    {
        if (!HttpContext.WebSockets.IsWebSocketRequest)
            return BadRequest(new { error = "Expected WebSocket upgrade request." });
        if (!Guid.TryParse(id, out var guid))
            return BadRequest(new { error = "Invalid GUID" });
        var run = await _loopRunStore.GetByIdAsync(guid);
        if (run is null) return NotFound();
        if (await TerminalRefusalAsync(run) is { } refusal)
            return await RefuseTerminalAsync(refusal);

        // A lost connection that no close frame announces must still end the terminal, which holds the run.
        using var socket = await HttpContext.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext
        {
            KeepAliveInterval = TimeSpan.FromSeconds(30),
            KeepAliveTimeout = TimeSpan.FromSeconds(30),
        });
        await agentTerminals.RunAsync(socket, run.Id, agentId, string.IsNullOrEmpty(sessionId) ? null : sessionId, cols, rows, HttpContext.RequestAborted);
        return new EmptyResult();
    }

    [HttpGet("{id}/terminal")]
    public async Task<IActionResult> OpenWorktreeTerminal(string id, [FromQuery] int cols = 120, [FromQuery] int rows = 30)
    {
        if (!HttpContext.WebSockets.IsWebSocketRequest)
            return BadRequest(new { error = "Expected WebSocket upgrade request." });
        if (!Guid.TryParse(id, out var guid))
            return BadRequest(new { error = "Invalid GUID" });

        var run = await _loopRunStore.GetByIdAsync(guid);
        if (run is null) return NotFound();
        if (await TerminalRefusalAsync(run) is { } refusal)
            return await RefuseTerminalAsync(refusal);

        // The worktree is the run's, so its shell gets the feeds the run's processes get.
        var feeds = await _packageFeeds.ResolveAsync(
            await RunRepository.IdOfAsync(run, _workItemManager), HttpContext.RequestAborted);
        using var socket = await HttpContext.WebSockets.AcceptWebSocketAsync();
        await _shellSessions.RunAsync(
            socket, run.WorktreePath!, run.Id.ToString("N"), cols, rows, feeds.Feeds, HttpContext.RequestAborted);
        return new EmptyResult();
    }

    /// <summary>
    /// The container and folder an editor on the engine's machine attaches to for the run's worktree. Only a run in a
    /// Docker or Podman container has one; checking the worktree starts a stopped container again, which an editor
    /// needs to attach.
    /// </summary>
    [HttpPost("{id}/editor")]
    [NeedsNoClaim("it only finds the container on this ILD that an editor attaches to")]
    public async Task<IActionResult> OpenInEditor(string id)
    {
        if (!Guid.TryParse(id, out var guid))
            return BadRequest(new { error = "Invalid GUID" });

        var run = await _loopRunStore.GetByIdAsync(guid);
        if (run is null) return NotFound();
        if (run.Status == ILD.Data.Enums.LoopRunStatus.Running)
            return BadRequest(new { error = "The editor is not available while the run is still executing." });
        var op = HttpContext.RequestServices.GetRunHostOperator();
        var host = HttpContext.RequestServices.GetRunFiles();
        if (op.AttachTargetFor(run.WorktreePath) is not { } containerName)
            return Conflict(new { error = "Only a run in a Docker or Podman container can be opened in an editor." });
        if (!await host.DirectoryExistsAsync(run.WorktreePath!, HttpContext.RequestAborted))
            return BadRequest(new { error = "Run has no live worktree." });

        return Ok(new { containerName, folder = run.WorktreePath });
    }

    /// <summary>
    /// What the run's container uses of its CPU, memory, network and disk, for the work item's Container tab. <c>state</c> is
    /// <c>running</c> with the figures the engine exposes, <c>stopped</c> when the container is not running, <c>unsupported</c> on a host that gives no stats, and <c>unavailable</c>
    /// when the read failed.
    /// </summary>
    /// <remarks>409 (<see cref="RunPodLostResponse"/>) when the run's pod no longer exists.</remarks>
    [HttpGet("{id}/container-stats")]
    public async Task<IActionResult> GetContainerStats(string id, [FromServices] IRunPodRestorer pods, [FromServices] ILogger<LoopRunsController> logger)
    {
        if (!Guid.TryParse(id, out var guid))
            return BadRequest(new { error = "Invalid GUID" });

        var run = await _loopRunStore.GetByIdAsync(guid);
        if (run is null) return NotFound();
        var op = HttpContext.RequestServices.GetRunHostOperator();
        var owner = op.Kind != RunHostKind.Local ? HttpContext.RequestServices.GetRunHolders().RunOf(run.WorktreePath) : null;

        ContainerStats? stats = null;
        var failed = false;
        if (owner is { } askable)
        {
            try { stats = await op.GetStatsAsync(askable, HttpContext.RequestAborted); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed = true;
                logger.LogWarning(ex, "Could not read the stats of run {Run}", run.Id);
            }
        }
        // Only when there are no figures is the pod looked for: the tab then offers to restore it rather than read "unavailable" (ADR-0040).
        if (stats is not { Running: true } && !string.IsNullOrEmpty(run.WorktreePath)
            && await pods.LostRunAsync(run.WorktreePath, HttpContext.RequestAborted) is not null)
            return Conflict(new RunPodLostResponse(RunTermination.InTab(RunTermination.LostText("pod"))));
        if (failed) return Ok(new { state = "unavailable" });
        if (owner is null || stats is null)
            return Ok(new { state = "unsupported" });
        if (!stats.Running) return Ok(new { state = "stopped" });
        return Ok(new
        {
            state = "running",
            cpuCores = stats.CpuCores,
            cpuLimitCores = stats.CpuLimitCores,
            memoryBytes = stats.MemoryBytes,
            memoryLimitBytes = stats.MemoryLimitBytes,
            networkRxBytes = stats.NetworkRxBytes,
            networkTxBytes = stats.NetworkTxBytes,
            diskReadBytes = stats.DiskReadBytes,
            diskWriteBytes = stats.DiskWriteBytes,
        });
    }
}
