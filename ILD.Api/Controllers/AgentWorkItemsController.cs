using System.Security.Claims;
using System.Text.Json;
using ILD.Api.Authentication;
using ILD.Api.Services;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.EntityFrameworkCore;

namespace ILD.Api.Controllers;

public class AgentWorkItemsController : AgentControllerBase
{
    private readonly AppDbContext _db;

    public AgentWorkItemsController(
        IWorkItemManager workItems,
        ILoopRunStore runs,
        AppDbContext db,
        IAgentSessionResolver sessions,
        IActorPolicy actors)
        : base(workItems, runs, sessions, actors)
    {
        _db = db;
    }

    // Single-line description preview length for the lightweight list (~160
    // chars per the triage design): enough to recognise an item, far short of
    // its full body.
    private const int DescriptionPreviewLength = 160;

    // Upper bound on the number of dependency ids returned per row. blockedByCount
    // stays exact; only the id array is capped so a pathological item with hundreds
    // of dependencies can't bloat the (per-page) list payload.
    private const int MaxBlockedByIds = 50;

    [HttpGet("workitems")]
    public async Task<IActionResult> ListWorkItems(
        [FromQuery] string? status = null,
        [FromQuery] string? repositoryId = null,
        [FromQuery] string? createdByLoopRunId = null,
        [FromQuery] string[]? tags = null,
        [FromQuery] string? orderBy = null,
        [FromQuery] bool actionableOnly = false,
        [FromQuery] bool includeDescription = false,
        [FromQuery] int skip = 0,
        [FromQuery] int take = 100)
    {
        // Refused rather than ignored, so an old caller is not handed every item as if it had filtered them.
        if (Request.Query.ContainsKey("priority"))
            return BadRequest(new { error = "The priority filter is gone: priority is now the item's place in the board order. Use orderBy=priority to list items in board order." });
        if (skip < 0) skip = 0;
        if (take <= 0) take = 100;
        if (take > 500) take = 500;

        RemoteWorkItemStatus[]? statusFilter = null;
        if (!string.IsNullOrEmpty(status) && Enum.TryParse<RemoteWorkItemStatus>(status, true, out var s))
            statusFilter = [s];
        Guid? repoFilter = null;
        if (!string.IsNullOrEmpty(repositoryId) && Guid.TryParse(repositoryId, out var repoGuid))
            repoFilter = repoGuid;
        Guid? runFilter = null;
        if (!string.IsNullOrEmpty(createdByLoopRunId) && Guid.TryParse(createdByLoopRunId, out var runGuid))
            runFilter = runGuid;
        var orderByValue = WorkItemOrderBy.UpdatedAt;
        if (!string.IsNullOrEmpty(orderBy) && Enum.TryParse<WorkItemOrderBy>(orderBy, true, out var ob))
            orderByValue = ob;
        var tagFilter = tags?.Where(t => !string.IsNullOrWhiteSpace(t)).ToList();

        try
        {
            var items = await _workItems.ListSummariesAsync(new WorkItemListQuery
            {
                Statuses = statusFilter,
                Tags = tagFilter is { Count: > 0 } ? tagFilter : null,
                RepositoryId = repoFilter,
                CreatedByLoopRunId = runFilter,
                ActionableOnly = actionableOnly,
                OrderBy = orderByValue,
                Skip = skip,
                Take = take,
            });
            return Ok(items.Select(w => new
            {
                id = w.Id,
                title = w.Title,
                status = w.Status.ToString(),
                priority = w.Priority,
                tags = w.Tags,
                blockedBy = w.BlockedBy.Take(MaxBlockedByIds),
                blockedByCount = w.BlockedBy.Count,
                blocksCount = w.BlocksCount,
                actionable = w.IsActionable,
                repositoryId = w.RepositoryId,
                repositoryAddress = w.RepositoryAddress,
                loopName = w.LoopName,
                agentName = w.AgentName,
                startBlock = w.StartBlock,
                claim = w.Claim is { Holder: null, Lapsed: null } ? null : w.Claim,
                statusReason = w.StatusReason,
                issueUrl = w.IssueUrl,
                createdByLoopRunId = w.CreatedByLoopRunId,
                createdByChatSessionId = w.CreatedByChatSessionId,
                createdByExternalGrantId = w.CreatedByExternalGrantId,
                createdAt = w.CreatedAt,
                updatedAt = w.UpdatedAt,
                descriptionPreview = BuildDescriptionPreview(w.Description),
                // Full body is omitted by default (the point of the lightweight
                // list); opt back in with includeDescription for callers that
                // still want it, preserving backward compatibility.
                description = includeDescription ? w.Description : null,
            }));
        }
        catch (InvalidOperationException ex)
        {
            return StatusCode(503, new { error = ex.Message });
        }
        catch (HttpRequestException ex)
        {
            return WorkItemServerUnreachable(ex);
        }
    }

    [HttpGet("workitems/summary")]
    public async Task<IActionResult> GetBacklogSummary([FromQuery] string? repositoryId = null)
    {
        Guid? repoFilter = null;
        if (!string.IsNullOrEmpty(repositoryId) && Guid.TryParse(repositoryId, out var repoGuid))
            repoFilter = repoGuid;

        try
        {
            var summary = await _workItems.GetBacklogSummaryAsync(repoFilter);
            return Ok(new
            {
                total = summary.Total,
                countsByStatus = summary.CountsByStatus,
                blocked = summary.Blocked,
                actionable = summary.Actionable,
            });
        }
        catch (InvalidOperationException ex)
        {
            return StatusCode(503, new { error = ex.Message });
        }
        catch (HttpRequestException ex)
        {
            return WorkItemServerUnreachable(ex);
        }
    }

    /// <summary>
    /// Collapse a work item body to a single-line preview of at most
    /// <see cref="DescriptionPreviewLength"/> characters (whitespace runs
    /// flattened to single spaces, truncated with an ellipsis). Returns null for
    /// an empty body so the list stays bodiless when there is nothing to show.
    /// </summary>
    private static string? BuildDescriptionPreview(string? description)
    {
        if (string.IsNullOrWhiteSpace(description)) return null;
        var singleLine = System.Text.RegularExpressions.Regex.Replace(description, @"\s+", " ").Trim();
        return singleLine.Length <= DescriptionPreviewLength
            ? singleLine
            : singleLine[..DescriptionPreviewLength].TrimEnd() + "…";
    }

    /// <summary>
    /// Long poll for an outside session: answers as soon as one of the named work items differs from the cursor
    /// (status, current run, run status, pause, or the node a run is parked at), or empty after the wait. Grants only.
    /// The wait costs one request against the grant's budget and is audited as one.
    /// </summary>
    [HttpGet("workitems/changes")]
    public async Task<IActionResult> WaitForWorkItemChanges(
        [FromQuery] string? ids,
        [FromQuery] string? since,
        [FromServices] WorkItemChangeWatcher watcher,
        [FromServices] IWorkItemChangeFeed changeSignal,
        [FromQuery] int waitSeconds = WorkItemChangeWatcher.DefaultWaitSeconds)
    {
        if (!User.IsInRole(IldAuthentication.ExternalAgentRole))
            return StatusCode(403, new { error = "Only an external-agent grant can wait for work item changes." });

        var watched = (ids ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal).ToList();
        if (watched.Count is 0 or > WorkItemChangeWatcher.MaxIds)
            return BadRequest(new { error = $"ids must name 1 to {WorkItemChangeWatcher.MaxIds} work items, comma separated." });
        if (waitSeconds is < 0 or > WorkItemChangeWatcher.MaxWaitSeconds)
            return BadRequest(new { error = $"waitSeconds must be between 0 and {WorkItemChangeWatcher.MaxWaitSeconds}." });

        // Each open wait re-reads its items every few seconds, so a grant may hold only a few.
        using var openWait = changeSignal.TryOpenWait(User.FindFirstValue(IldAuthentication.SessionIdClaim) ?? string.Empty, WorkItemChangeWatcher.MaxOpenWaitsPerGrant);
        if (openWait is null)
            return StatusCode(429, new { error = $"This grant already has {WorkItemChangeWatcher.MaxOpenWaitsPerGrant} waits open; wait for one to answer, or put all the ids in one call." });

        try
        {
            var grantId = Guid.TryParse(User.FindFirstValue(IldAuthentication.SessionIdClaim), out var grant) ? grant : Guid.Empty;
            var result = await watcher.WaitAsync(watched, grantId, since, TimeSpan.FromSeconds(waitSeconds), HttpContext.RequestAborted);
            return Ok(new { cursor = result.Cursor, changed = result.Changed });
        }
        catch (InvalidWatchCursorException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (HttpRequestException ex)
        {
            return WorkItemServerUnreachable(ex);
        }
    }

    [HttpGet("workitems/{id}")]
    public async Task<IActionResult> GetWorkItem(
        string id,
        [FromServices] IRunConversationService conversations,
        [FromQuery] bool includeConversation = false,
        [FromQuery] bool includeHistory = false)
    {
        if (includeConversation && await CallerMayReadAsync(id) is { } forbidden)
            return forbidden;

        var wi = await _workItems.GetWorkItemAsync(id);
        if (wi == null)
        {
            // A deleted item's history outlives it, and says who deleted it.
            if (includeHistory && await _workItems.GetHistoryAsync(id) is { } deletedHistory)
                return NotFound(new { error = $"Work item {id} has been deleted.", history = deletedHistory });
            return NotFound();
        }
        var deps = await _workItems.GetDependenciesAsync(id);
        // Reverse edges: the items that depend on this one ("blocks"). Resolved
        // here, one item at a time, so the lightweight list never pays for it.
        var blocks = await _workItems.GetDependentsAsync(id);
        var item = new
        {
            id = wi.Id,
            title = wi.Title,
            description = wi.Description,
            status = wi.Status.ToString(),
            priority = wi.Priority,
            tags = wi.Tags,
            repositoryId = wi.RepositoryId,
            repositoryAddress = wi.RepositoryAddress,
            // The loop and the AI agent the item is to run on, by name: a run starts only the loop with that name.
            loopName = wi.LoopName,
            agentName = wi.AgentName,
            // Why this ILD cannot start the item, or null: it cannot tell the item's repository, or lacks its loop or AI agent.
            startBlock = wi.StartBlock,
            // Which ILD works on the item: one that another ILD holds cannot be changed from here.
            claim = wi.Claim is { Holder: null, Lapsed: null } ? null : wi.Claim,
            statusReason = wi.StatusReason,
            // The repository the current run's worktree and branch belong to,
            // which re-pointing the item for its next run does not move.
            runRepositoryId = wi.RunRepositoryId == Guid.Empty ? null : wi.RunRepositoryId,
            issueUrl = wi.IssueUrl,
            permissions = wi.Permissions,
            createdByLoopRunId = wi.CreatedByLoopRunId,
            createdByChatSessionId = wi.CreatedByChatSessionId,
            createdByExternalGrantId = wi.CreatedByExternalGrantId,
            // An agent that may set the custom branch name has to be able to
            // read back what stuck — the API normalises it and the value it
            // holds is what the item's next run will check out.
            branchNameOverride = wi.BranchNameOverride,
            baseBranchOverride = wi.BaseBranchOverride,
            createdAt = wi.CreatedAt,
            updatedAt = wi.UpdatedAt,
            // Where a run parked on a person can be answered: only the outputs that lead somewhere, and where each leads.
            awaitingAnswer = await AwaitingAnswerAsync(wi),
            dependencies = deps.Select(d => new { id = d.Id, title = d.Title, status = d.Status.ToString() }),
            blocks = blocks.Select(b => new { id = b.Id, title = b.Title, status = b.Status.ToString() }),
            // Metadata only. The bytes come from get_workitem_attachment, one
            // file at a time, so an item with a screenshot on it stays readable.
            // uploadedByAgent says whether delete_workitem_attachment may remove it.
            attachments = wi.Attachments.Select(a => new
            {
                id = a.Id,
                fileName = a.FileName,
                contentType = a.ContentType,
                sizeBytes = a.SizeBytes,
                uploadedByAgent = wi.AgentUploadedAttachmentIds.Contains(a.Id),
            }),
        };
        if (!includeConversation && !includeHistory) return Ok(item);

        var body = JsonSerializer.SerializeToNode(item, JsonSerializerOptions.Web)!.AsObject();
        if (includeConversation)
        {
            // The latest run's conversation, the largest field and rarely needed for
            // planning, so it is only there when asked for.
            var page = wi.LatestLoopRunId is { } runId ? await conversations.GetPageAsync(runId) : null;
            body["conversation"] = page is null
                ? null
                : JsonSerializer.SerializeToNode(new { runId = wi.LatestLoopRunId, messages = page.Messages }, JsonSerializerOptions.Web);
        }
        // How the item got to where it is, for an agent picking up or proposing an
        // edit to an item it did not create. Asked for, like the conversation.
        if (includeHistory)
            body["history"] = JsonSerializer.SerializeToNode(await _workItems.GetHistoryAsync(id), JsonSerializerOptions.Web);
        return Ok(body);
    }

    /// <summary>The waiting run's node and the connected outputs an answer can take there, or null when the item is not parked on a person.</summary>
    private async Task<object?> AwaitingAnswerAsync(WorkItemView wi)
    {
        if (wi.Status != RemoteWorkItemStatus.HumanFeedback || wi.CurrentLoopRunId is not { } runId
            || await _runs.GetByIdAsync(runId) is not { Status: LoopRunStatus.WaitingHuman, CurrentNodeId: { } nodeId } run)
            return null;
        var nodes = await _runs.GetNodesForVersionAsync(run.LoopTemplateVersionId);
        if (nodes.FirstOrDefault(n => n.Id == nodeId) is not { } node || node.NodeType is not (NodeType.Human or NodeType.PR))
            return null;
        var outputs = ParkedNode.AnswersFor(run.HumanFeedbackReason, nodeId, await _runs.GetEdgesForNodeIdsAsync([nodeId]), nodes)
            .Select(a => new { name = a.Output, leadsTo = a.LeadsTo });
        return new { runId, nodeLabel = node.Label, outputs };
    }

    [HttpPost("workitems")]
    public async Task<IActionResult> CreateWorkItem(
        [FromBody] AgentWorkItemCreateRequest request, [FromServices] IRequestAsker requests, [FromServices] IIssueLinkService issueLinks)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        // Read from the actor's row on every call, so a change holds at once, also for a turn already running.
        var decision = await _actors.DecideAsync(Caller, ActorAction.CreateWorkItem);
        if (decision.Kind == ActorDecisionKind.Refuse)
            return StatusCode(decision.StatusCode, new { error = decision.Error });

        // We require a real repository here. The WorkItem entity has a
        // [Required] FK to Repository, so passing null/empty would surface
        // as a "FOREIGN KEY constraint failed" database error to the agent.
        // Convert that into a clean 400 instead.
        if (!Guid.TryParse(request.RepositoryId, out var repositoryId))
            return BadRequest(new { error = "repositoryId is required. Call list_repositories first to obtain a valid id." });
        var repository = await _db.Repositories.AsNoTracking().FirstOrDefaultAsync(r => r.Id == repositoryId);
        if (repository is null)
            return BadRequest(new { error = $"Repository not found: {repositoryId}" });

        // A custom branch name is used verbatim as a branch and a worktree
        // directory, so an illegal one is refused rather than mangled. The base
        // branch is a ref too; whether it exists on origin is settled at run start.
        if ((BranchNameRules.ValidateOverrides(request.BranchNameOverride, request.BaseBranchOverride)
             ?? BranchNameRules.RefuseReservedBranch(
                 request.BranchNameOverride, request.BaseBranchOverride, repository.DefaultBranch)) is { } branchError)
            return BadRequest(new { error = branchError });
        var branchNameOverride = BranchNameRules.Normalize(request.BranchNameOverride);
        var baseBranchOverride = BranchNameRules.Normalize(request.BaseBranchOverride);

        // Legacy `loopTemplateId` (if any) is ignored — template is now
        // chosen by the tags (ADR-0058).

        // The originating run or chat is the caller's own, from its token. A body that names another run is refused.
        var createdByLoopRunId = Caller.RunId;
        if (Guid.TryParse(request.CreatedByLoopRunId, out var bodyRun) && bodyRun != createdByLoopRunId)
            return StatusCode(403, new { error = "createdByLoopRunId is not the calling run." });

        // A standalone Chat Session (ADR-0010) stamps through its own token.
        // It is never both: a token is for a run or a chat.
        var createdByChatSessionId = Caller.ChatSessionId;
        var createdByExternalGrantId = Caller.GrantId;

        // Validate dependencies up-front so we don't half-create.
        var dependencyIds = new List<string>();
        if (request.Dependencies is { Count: > 0 })
        {
            foreach (var raw in request.Dependencies)
            {
                var dep = raw.Trim();
                if (dep.Length == 0)
                    return BadRequest(new { error = "Dependency id cannot be empty" });
                var exists = await _workItems.GetWorkItemAsync(dep) != null;
                if (!exists)
                    return BadRequest(new { error = $"Dependency not found: {dep}" });
                dependencyIds.Add(dep);
            }
        }

        if (decision.Kind == ActorDecisionKind.Request || (decision.Kind == ActorDecisionKind.NotAnActor && await RunAsksBeforeCreatingAsync()))
        {
            var (proposer, sessionError) = await ResolveRequestingSessionAsync();
            if (sessionError is not null)
                return sessionError;
            try
            {
                await issueLinks.ValidateNewAsync(repositoryId, request.IssueUrl, ct: HttpContext.RequestAborted);
            }
            catch (IssueLinkRefusedException ex)
            {
                return BadRequest(new { error = ex.Message });
            }
            var asked = await requests.AskAsync(
                RequestKinds.CreateWorkItem, null, RequestTargets.CreateWorkItem(Guid.NewGuid()),
                new RequestPayloads.CreateWorkItem(
                    request.Title, request.Description ?? string.Empty, repositoryId, request.Tags, dependencyIds,
                    branchNameOverride, baseBranchOverride, request.IssueUrl).ToJson(), snapshot: null,
                proposer!, HttpContext.RequestAborted);
            return asked.Request is { } stored
                ? StatusCode(StatusCodes.Status202Accepted, new
                {
                    requestId = stored.Id,
                    state = stored.State,
                    note = "request created: no work item was created, a person approves or rejects it.",
                })
                : StatusCode(StatusCodes.Status429TooManyRequests, new { error = $"{Data.Entities.Request.MaxWorkItemRequests} requests are already waiting for a person; wait for them to be decided." });
        }

        if (await _sessions.ActorAsync(Caller) is not { } actor)
            return Unauthorized();

        string id;
        try
        {
            id = await _workItems.CreateWorkItemAsync(
                actor,
                request.Title,
                request.Description ?? string.Empty,
                repositoryId,
                createdByLoopRunId,
                tags: request.Tags,
                createdByChatSessionId: createdByChatSessionId,
                createdByExternalGrantId: createdByExternalGrantId,
                branchNameOverride: branchNameOverride,
                baseBranchOverride: baseBranchOverride,
                issueUrl: request.IssueUrl);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }

        foreach (var dep in dependencyIds)
        {
            try { await _workItems.AddDependencyAsync(actor, id, dep); }
            catch (InvalidOperationException ex) { return BadRequest(new { error = ex.Message }); }
        }

        var created = await _workItems.GetWorkItemAsync(id);
        return CreatedAtAction(nameof(GetWorkItem), new { id }, new
        {
            id,
            status = created?.Status.ToString(),
            createdByLoopRunId = created?.CreatedByLoopRunId,
            createdByChatSessionId = created?.CreatedByChatSessionId,
            createdByExternalGrantId = created?.CreatedByExternalGrantId,
            issueUrl = created?.IssueUrl,
        });
    }

    [HttpPut("workitems/{id}")]
    public async Task<IActionResult> UpdateWorkItem(
        string id, [FromBody] AgentWorkItemUpdateRequest request, [FromServices] IWorkItemEditRequestService requests,
        CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        var wi = await _workItems.GetWorkItemAsync(id);
        if (wi == null) return NotFound();

        if (await BranchNameRules.ValidateEditAsync(
                _workItems,
                repositoryId => _db.Repositories.AsNoTracking().Where(r => r.Id == repositoryId).Select(r => r.DefaultBranch).FirstOrDefaultAsync(),
                id, request.BranchNameOverride, request.BaseBranchOverride) is { } branchError)
            return BadRequest(new { error = branchError });

        // A chat or a grant follows its actor permissions and scope (ADR-0051); a run edits what it created unless its own item asks
        // first (createWorkItems), and asks for anything else.
        var decision = await _actors.DecideAsync(Caller, ActorAction.Edit, wi);
        if (decision.Kind == ActorDecisionKind.Refuse)
            return StatusCode(decision.StatusCode, new { error = decision.Error });
        if (await EditAsksAsync(decision, wi))
            return await AskForEditAsync(wi, request, requests, cancellationToken);

        if (await _sessions.ActorAsync(Caller) is not { } actor)
            return Unauthorized();
        bool ok;
        try
        {
            ok = await _workItems.UpdateAsync(
                actor, id, request.Title, request.Description, request.Tags,
                branchNameOverride: request.BranchNameOverride,
                baseBranchOverride: request.BaseBranchOverride,
                issueUrl: request.IssueUrl);
        }
        catch (IssueLinkRefusedException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (WorkItemIldConflictException)
        {
            return Conflict(new { error = "The work item changed meanwhile. Try again." });
        }
        if (!ok)
            return StatusCode(503, new { error = "Work item update failed." });

        var updated = await _workItems.GetWorkItemAsync(id);
        return Ok(new
        {
            id,
            title = updated?.Title,
            description = updated?.Description,
            status = updated?.Status.ToString(),
            branchNameOverride = updated?.BranchNameOverride,
            baseBranchOverride = updated?.BaseBranchOverride,
            issueUrl = updated?.IssueUrl,
        });
    }

    /// <summary>A chat or a grant asks when its decision says so; a run changes at once only an item it created, and asks first when its own item says so.</summary>
    private async Task<bool> EditAsksAsync(ActorDecision decision, WorkItemView workItem)
        => decision.Kind == ActorDecisionKind.NotAnActor
            ? !_sessions.Owns(Caller, workItem) || await RunAsksBeforeCreatingAsync()
            : decision.Kind == ActorDecisionKind.Request;

    /// <summary>Turns a full update into a request for just what it would change.</summary>
    private async Task<IActionResult> AskForEditAsync(
        WorkItemView workItem, AgentWorkItemUpdateRequest update, IWorkItemEditRequestService requests, CancellationToken cancellationToken)
    {
        static string? Changed(string? now, string? wanted) => wanted is null || (now ?? string.Empty) == wanted ? null : wanted;

        var edit = new AgentWorkItemEditRequest
        {
            Title = Changed(workItem.Title, update.Title),
            Description = Changed(workItem.Description, update.Description),
            Tags = update.Tags is { } tags && !tags.SequenceEqual(workItem.Tags) ? tags : null,
            BranchNameOverride = update.BranchNameOverride is null ? null : Changed(workItem.BranchNameOverride, update.BranchNameOverride),
            BaseBranchOverride = update.BaseBranchOverride is null ? null : Changed(workItem.BaseBranchOverride, update.BaseBranchOverride),
            IssueUrl = update.IssueUrl is null ? null : Changed(workItem.IssueUrl, update.IssueUrl),
            Rationale = update.Rationale,
        };
        if (edit is { Title: null, Description: null, Tags: null, BranchNameOverride: null, BaseBranchOverride: null, IssueUrl: null })
            return Ok(new { id = workItem.Id, note = "nothing to change: the work item already has these values." });
        return await AskForEditAsync(workItem.Id, edit, requests, cancellationToken);
    }

    /// <summary>Stores the edit as a request a person decides, and answers that it is waiting.</summary>
    private async Task<IActionResult> AskForEditAsync(
        string workItemId, AgentWorkItemEditRequest edit, IWorkItemEditRequestService requests, CancellationToken cancellationToken)
    {
        var (proposer, sessionError) = await ResolveRequestingSessionAsync();
        if (sessionError is not null)
            return sessionError;

        WorkItemEditRequestResult result;
        try
        {
            result = await requests.AskAsync(workItemId, edit, proposer!, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            return WorkItemServerUnreachable(ex);
        }

        return result.Outcome switch
        {
            WorkItemEditRequestOutcome.Created => StatusCode(StatusCodes.Status202Accepted, CreatedRequest(result.Request!)),
            WorkItemEditRequestOutcome.NotFound => NotFound(),
            WorkItemEditRequestOutcome.TooManyPending => Conflict(new { error = result.Error }),
            _ => BadRequest(new { error = result.Error }),
        };
    }

    /// <summary>
    /// A session deletes what it created, as it edits it. Anything else it may edit it can only ask to have deleted, whatever its
    /// switches and scope say, as a deletion cannot be undone.
    /// </summary>
    [HttpDelete("workitems/{id}")]
    public async Task<IActionResult> DeleteWorkItem(
        string id,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] AgentWorkItemDeleteRequest? request,
        [FromServices] IRequestAsker requests,
        CancellationToken cancellationToken)
    {
        var wi = await _workItems.GetWorkItemAsync(id);
        if (wi == null) return NotFound();

        var decision = await _actors.DecideAsync(Caller, ActorAction.Edit, wi);
        if (decision.Kind == ActorDecisionKind.Refuse)
            return StatusCode(decision.StatusCode, new { error = decision.Error });

        if (!_sessions.Owns(Caller, wi) || await EditAsksAsync(decision, wi))
        {
            var (proposer, sessionError) = await ResolveRequestingSessionAsync();
            if (sessionError is not null)
                return sessionError;
            var asked = await requests.AskAsync(
                RequestKinds.WorkItemDelete, id, RequestTargets.WorkItemDelete(id),
                new RequestPayloads.WorkItemDelete(request?.Rationale?.Trim()).ToJson(),
                new RequestPayloads.WorkItemDeleteSnapshot(wi.Title, wi.Status.ToString()).ToJson(),
                proposer!, cancellationToken);
            return asked.Request is { } stored
                ? StatusCode(StatusCodes.Status202Accepted, CreatedRequest(stored))
                : TooManyRequests(id);
        }

        if (await _sessions.ActorAsync(Caller) is not { } actor)
            return Unauthorized();
        var ok = await _workItems.DeleteAsync(actor, id);
        if (!ok) return NotFound();
        return NoContent();
    }

    // -- Dependencies -------------------------------------------------------------
    //
    // The edge belongs to the dependent item (the one in the route), so that is the item the change is decided for. The other item is only
    // pointed at. Like an edit, the change is made at once or becomes an edit request, as the caller's permissions say.

    [HttpPost("workitems/{id}/dependencies")]
    public Task<IActionResult> AddWorkItemDependency(
        string id, [FromBody] AgentWorkItemDependencyRequest request, [FromServices] IWorkItemEditRequestService requests, CancellationToken cancellationToken)
        => ChangeWorkItemDependencyAsync(id, request.DependsOnWorkItemId, adding: true, requests, cancellationToken);

    [HttpDelete("workitems/{id}/dependencies/{dependsOnId}")]
    public Task<IActionResult> RemoveWorkItemDependency(
        string id, string dependsOnId, [FromServices] IWorkItemEditRequestService requests, CancellationToken cancellationToken)
        => ChangeWorkItemDependencyAsync(id, dependsOnId, adding: false, requests, cancellationToken);

    private async Task<IActionResult> ChangeWorkItemDependencyAsync(
        string id, string? rawDependsOn, bool adding, IWorkItemEditRequestService requests, CancellationToken cancellationToken)
    {
        try
        {
            var wi = await _workItems.GetWorkItemAsync(id);
            if (wi == null) return NotFound();

            var decision = await _actors.DecideAsync(Caller, ActorAction.Edit, wi);
            if (decision.Kind == ActorDecisionKind.Refuse)
                return StatusCode(decision.StatusCode, new { error = decision.Error });
            var asks = await EditAsksAsync(decision, wi);

            var dependsOn = rawDependsOn?.Trim() ?? string.Empty;
            if (dependsOn.Length == 0)
                return BadRequest(new { error = "dependsOnWorkItemId is required." });
            if (dependsOn == id)
                return BadRequest(new { error = "A work item cannot depend on itself." });
            if (await _workItems.GetWorkItemAsync(dependsOn) == null)
                return BadRequest(new { error = $"Dependency not found: {dependsOn}" });

            var before = await _workItems.GetDependenciesAsync(id);
            if (before.Any(d => d.Id == dependsOn) == adding)
            {
                var unchanged = adding
                    ? $"Nothing changed: work item {id} already depends on {dependsOn}."
                    : $"Nothing changed: work item {id} does not depend on {dependsOn}.";
                return Ok(DependencyChange(id, dependsOn, changed: false, unchanged, before));
            }

            if (asks)
                return await AskForEditAsync(id, new AgentWorkItemEditRequest
                {
                    AddDependencies = adding ? [dependsOn] : null,
                    RemoveDependencies = adding ? null : [dependsOn],
                }, requests, cancellationToken);

            if (await _sessions.ActorAsync(Caller) is not { } actor)
                return Unauthorized();
            bool ok;
            try
            {
                ok = adding
                    ? await _workItems.AddDependencyAsync(actor, id, dependsOn)
                    : await _workItems.RemoveDependencyAsync(actor, id, dependsOn);
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(new { error = ex.Message });
            }
            if (!ok)
                return StatusCode(503, new { error = "Work item dependency change failed." });

            var message = adding
                ? $"Work item {id} now depends on {dependsOn}."
                : $"Work item {id} no longer depends on {dependsOn}.";
            return Ok(DependencyChange(id, dependsOn, changed: true, message, await _workItems.GetDependenciesAsync(id)));
        }
        catch (HttpRequestException ex)
        {
            return WorkItemServerUnreachable(ex);
        }
    }

    private static object DependencyChange(
        string id, string dependsOn, bool changed, string message, IReadOnlyList<WorkItemView> dependencies) => new
    {
        workItemId = id,
        dependsOnWorkItemId = dependsOn,
        changed,
        message,
        dependencies = dependencies.Select(d => new { id = d.Id, title = d.Title, status = d.Status.ToString() }),
    };
}
