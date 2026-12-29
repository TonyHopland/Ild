using ILD.Api.Contracts;
using ILD.Api.Filters;
using ILD.Core.Services;
using ILD.Core.Services.Attachments;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.PackageFeeds;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.DTOs;
using ILD.Data.Enums;
using ILD.Data.Entities;
using ILD.Data.Stores;
using ILD.Data.Stores.Interfaces;
using Microsoft.AspNetCore.Mvc;

namespace ILD.Api.Controllers;

[ApiController]
[Route("api/v1/[controller]")]
public class WorkItemsController : ControllerBase
{
    private const string FileUnreadableMessage = "File can't be read: permission denied.";

    private readonly IWorkItemManager _workItemManager;
    private readonly ILoopEngine _engine;
    private readonly IWorkItemPreview _preview;
    private readonly IRepositoryManager _repositoryManager;
    private readonly ILoopRunStore _loopRunStore;
    private readonly ILogger<WorkItemsController> _logger;
    private readonly IProviderStore _providerStore;
    private readonly IBranchNameOverrideService _branchNames;
    private readonly AttachmentLimits _attachmentLimits;
    private readonly IRequestService? _requests;

    public WorkItemsController(IWorkItemManager workItemManager, ILoopEngine engine, IWorkItemPreview preview, IRepositoryManager repositoryManager, ILoopRunStore loopRunStore, IProviderStore providerStore, IBranchNameOverrideService branchNames, AttachmentLimits attachmentLimits, ILogger<WorkItemsController> logger, IRequestService? requests = null)
    {
        _workItemManager = workItemManager;
        _engine = engine;
        _preview = preview;
        _repositoryManager = repositoryManager;
        _loopRunStore = loopRunStore;
        _providerStore = providerStore;
        _logger = logger;
        _branchNames = branchNames;
        _attachmentLimits = attachmentLimits;
        _requests = requests;
    }

    // The branch the worktree diff forks from — resolved here rather than left
    // to the worktree's own origin/HEAD, which isn't always set and would
    // collapse the diff.
    //
    // It has to be the base that worktree was actually built on, or the Files
    // tab reports every commit the base has diverged by as this item's work.
    // The run pinned that base at creation, so read it from the run holding
    // this worktree rather than from the work item, whose override may have
    // been edited since (that edit only reaches the item's next run) — see
    // ADR-0008.
    private async Task<string?> ResolveDiffBaseBranchAsync(WorkItemView workItem)
    {
        if (!string.IsNullOrWhiteSpace(workItem.WorktreePath))
        {
            var run = await _loopRunStore.GetByWorktreePathAsync(workItem.WorktreePath);
            if (!string.IsNullOrWhiteSpace(run?.BaseBranchOverride))
                return run!.BaseBranchOverride;
        }
        if (workItem.RunRepositoryId is null) return null;
        var repo = await _providerStore.GetRepositoryByIdAsync(workItem.RunRepositoryId.Value);
        return repo?.DefaultBranch;
    }

    private async Task<(WorkItemView? WorkItem, IActionResult? Error)> GetPreviewableWorkItemAsync(string id)
    {
        var workItem = await _workItemManager.GetWorkItemAsync(id);
        if (workItem == null)
            return (null, NotFound());
        if (string.IsNullOrWhiteSpace(workItem.WorktreePath))
            return (null, BadRequest(new { error = "Work item does not currently have an active worktree." }));

        return (workItem, null);
    }


    private void RunInBackground(Guid runId)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await _engine.ResumeRecoveredRunAsync(runId);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Background LoopRun {RunId} failed", runId);
            }
        });
    }

    [HttpGet]
    public Task<IActionResult> GetAll([FromQuery] string? status = null, [FromQuery] string? createdByLoopRunId = null, [FromQuery] string? repositoryId = null, [FromQuery] int skip = 0, [FromQuery] int take = 100)
    {
        if (skip < 0) skip = 0;
        if (take <= 0) take = 100;
        if (take > 500) take = 500;

        Guid? runFilter = null;
        if (!string.IsNullOrEmpty(createdByLoopRunId) && Guid.TryParse(createdByLoopRunId, out var runGuid))
            runFilter = runGuid;

        return ListFromServerAsync(nameof(IWorkItemManager.ListAsync), async () =>
            await _workItemManager.ListAsync(ParseStatus(status), runFilter, ParseGuid(repositoryId), skip, take));
    }

    /// <summary>
    /// One taskboard column: a page of the items in any of the given
    /// <paramref name="status"/> values (every status when none is given) in
    /// board order, carrying every requested tag, with the total across pages.
    /// With <paramref name="brief"/> an item is only what the Needs you count reads of it: no description, runs or permissions.
    /// A status or repository that does not parse is refused rather than
    /// widened to every item.
    /// </summary>
    [HttpGet("page")]
    public async Task<IActionResult> GetPage([FromQuery] string[]? status = null, [FromQuery] string? repositoryId = null, [FromQuery] string? search = null, [FromQuery] string[]? tags = null, [FromQuery] int skip = 0, [FromQuery] int take = 100, [FromQuery] bool brief = false)
    {
        if (skip < 0) skip = 0;
        if (take <= 0) take = 100;
        if (take > 500) take = 500;

        if (!TryParseBoardStatuses(status, out var statusFilter))
            return BadRequest(new { error = $"status must be one of {string.Join(", ", Enum.GetNames<RemoteWorkItemStatus>())}." });
        if (!TryBoardQuery(repositoryId, search, tags, out var filter))
            return BadRequest(new { error = "repositoryId must be a GUID." });

        var query = filter with
        {
            Statuses = statusFilter,
            OrderBy = WorkItemOrderBy.Priority,
            Skip = skip,
            Take = take,
        };
        return await ListFromServerAsync(nameof(IWorkItemManager.ListPageAsync), async () =>
        {
            var page = await _workItemManager.ListPageAsync(query);
            if (brief)
                return new { items = page.Items.Select(i => new { i.Id, i.HumanFeedbackReason, i.StatusReasonAt, i.UpdatedAt, i.CreatedAt, i.RepositoryId, i.Claim }).ToList(), total = page.Total };
            return new { items = page.Items, total = page.Total };
        });
    }

    /// <summary>The taskboard's totals under the same filter as <see cref="GetPage"/>: one per status, and <c>cannotStart</c> and <c>waitingElsewhere</c>, which are part of them.</summary>
    [HttpGet("counts")]
    public async Task<IActionResult> GetCounts([FromQuery] string? repositoryId = null, [FromQuery] string? search = null, [FromQuery] string[]? tags = null)
    {
        if (!TryBoardQuery(repositoryId, search, tags, out var filter))
            return BadRequest(new { error = "repositoryId must be a GUID." });

        return await ListFromServerAsync(nameof(IWorkItemManager.CountAsync), async () =>
        {
            var counts = await _workItemManager.CountAsync(filter);
            return new Dictionary<string, int>(counts.ByStatus.Select(c => KeyValuePair.Create(c.Key.ToString(), c.Value)))
            {
                ["cannotStart"] = counts.CannotStart,
                ["waitingElsewhere"] = counts.WaitingElsewhere,
            };
        });
    }

    [HttpGet("tags")]
    public Task<IActionResult> GetTags([FromQuery] bool suggest = false)
        => suggest
            ? ListFromServerAsync(nameof(IWorkItemManager.SuggestTagsAsync), async () => await _workItemManager.SuggestTagsAsync())
            : ListFromServerAsync(nameof(IWorkItemManager.ListTagsAsync), async () => await _workItemManager.ListTagsAsync());

    private static bool TryBoardQuery(string? repositoryId, string? search, string[]? tags, out WorkItemListQuery query)
    {
        Guid? repository = null;
        if (!string.IsNullOrEmpty(repositoryId))
        {
            if (!Guid.TryParse(repositoryId, out var parsed))
            {
                query = new WorkItemListQuery();
                return false;
            }
            repository = parsed;
        }
        query = new WorkItemListQuery
        {
            RepositoryId = repository,
            Search = search,
            Tags = tags,
            TagMatch = WorkItemTagMatch.All,
        };
        return true;
    }

    private static bool TryParseBoardStatuses(string[]? values, out IReadOnlyCollection<RemoteWorkItemStatus> statuses)
    {
        var parsed = new HashSet<RemoteWorkItemStatus>();
        statuses = parsed;
        foreach (var value in values ?? [])
        {
            if (string.IsNullOrEmpty(value)) continue;
            var name = Enum.GetNames<RemoteWorkItemStatus>()
                .FirstOrDefault(n => string.Equals(n, value, StringComparison.OrdinalIgnoreCase));
            if (name is null) return false;
            parsed.Add(Enum.Parse<RemoteWorkItemStatus>(name));
        }
        return true;
    }

    private static RemoteWorkItemStatus? ParseStatus(string? status)
        => !string.IsNullOrEmpty(status) && Enum.TryParse<RemoteWorkItemStatus>(status, true, out var s) ? s : null;

    private static Guid? ParseGuid(string? value)
        => !string.IsNullOrEmpty(value) && Guid.TryParse(value, out var g) ? g : null;

    private async Task<IActionResult> ListFromServerAsync(string operation, Func<Task<object>> list)
    {
        var (value, outage) = await WorkItemServerOutage.TryAsync(_logger, operation, list);
        return outage ?? Ok(value);
    }

    [HttpGet("{id}")]
    public async Task<IActionResult> GetById(string id)
    {
        var workItem = await _workItemManager.GetWorkItemAsync(id);
        if (workItem == null)
            return NotFound();

        workItem.BranchUrl = await _workItemManager.GetBranchUrlAsync(workItem);
        return Ok(workItem);
    }

    private async Task<string?> DefaultBranchOfAsync(Guid repositoryId)
        => (await _providerStore.GetRepositoryByIdAsync(repositoryId))?.DefaultBranch;

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] WorkItemCreateBody request)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);
        if (SignedInUser is not { } user)
            return Unauthorized();

        if (!Guid.TryParse(request.RepositoryId, out var rGuid))
            return BadRequest(new { error = "repositoryId is required." });
        if (await _providerStore.GetRepositoryByIdAsync(rGuid) is null)
            return BadRequest(new { error = "repositoryId does not name a known repository." });
        var repositoryId = (Guid?)rGuid;

        // A custom branch name is used verbatim as a branch and a worktree
        // directory, so an illegal one is refused rather than mangled. The base
        // branch reaches git as a ref too, so the same rules apply; whether it
        // actually exists is not settled here — it is checked against origin when
        // the run starts, which is the only moment that binds.
        if ((BranchNameRules.ValidateOverrides(request.BranchNameOverride, request.BaseBranchOverride)
             ?? BranchNameRules.RefuseReservedBranch(
                 request.BranchNameOverride, request.BaseBranchOverride, await DefaultBranchOfAsync(rGuid))) is { } branchError)
            return BadRequest(new { error = branchError });
        var branchNameOverride = BranchNameRules.Normalize(request.BranchNameOverride);
        var baseBranchOverride = BranchNameRules.Normalize(request.BaseBranchOverride);

        RemoteWorkItemPermissions? permissions = null;
        if (request.Permissions is not null)
        {
            permissions = request.Permissions.ToPermissions();
            if (permissions is null)
                return BadRequest(new { error = WorkItemPermissionsRequest.Incomplete });
        }

        RemoteAiProviderOverrideMode? overrideMode =
            Enum.TryParse<RemoteAiProviderOverrideMode>(request.AiProviderOverride, ignoreCase: true, out var parsedMode) ? parsedMode : null;

        string id;
        try
        {
            id = await _workItemManager.CreateWorkItemAsync(
                user, request.Title, request.Description,
                repositoryId,
                createdByLoopRunId: null,
                forceBacklog: request.StartInBacklog == true,
                tags: request.Tags,
                branchNameOverride: branchNameOverride,
                baseBranchOverride: baseBranchOverride,
                issueUrl: request.IssueUrl,
                issueUrlByPerson: true,
                permissions: permissions,
                aiProviderOverride: overrideMode,
                aiProviderOverrideId: ParseGuid(request.AiProviderOverrideId));
        }
        catch (Exception ex) when (ex is IssueLinkRefusedException or RepositoryAddressException or AiAgentNameException)
        {
            return BadRequest(new { error = ex.Message });
        }

        // Creation broadcasts over SignalR from WorkItemManager.CreateWorkItemAsync,
        // so connected clients pick up the new item live without a duplicate here.
        var wi = await _workItemManager.GetWorkItemAsync(id);
        return CreatedAtAction(nameof(GetById), new { id }, wi);
    }

    [HttpPut("{id}")]
    public async Task<IActionResult> Update(string id, [FromBody] WorkItemUpdateRequest request)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);
        if (SignedInUser is not { } user)
            return Unauthorized();

        RemoteAiProviderOverrideMode? overrideMode =
            Enum.TryParse<RemoteAiProviderOverrideMode>(request.AiProviderOverride, ignoreCase: true, out var parsedMode) ? parsedMode : null;
        Guid? overrideAgentId = null;
        if (request.AiProviderOverrideId is { } sentAgentId)
        {
            if (string.IsNullOrWhiteSpace(sentAgentId))
                overrideAgentId = Guid.Empty;
            else if (Guid.TryParse(sentAgentId, out var parsedAgentId))
                overrideAgentId = parsedAgentId;
            else
                return BadRequest(new { error = "aiProviderOverrideId does not name an AI agent." });
        }

        // Same rules as create, and the same reason they must be enforced here:
        // editing the branch name is how a human clears a conflict, so the edit
        // path is a first-class way to introduce an illegal one. A blank name or
        // base is a deliberate "go back to the default" and passes through.
        if (await BranchNameRules.ValidateEditAsync(
                _workItemManager, DefaultBranchOfAsync, id, request.BranchNameOverride, request.BaseBranchOverride,
                Guid.TryParse(request.RepositoryId, out var sentRepositoryId) ? sentRepositoryId : null) is { } branchError)
            return BadRequest(new { error = branchError });

        // A blank repository leaves the stored one alone, so agent edits and
        // older clients that never send it keep working. The WorkItemServer has
        // no repository table to check against, so an unknown id is refused here.
        Guid? repositoryId = null;
        if (!string.IsNullOrWhiteSpace(request.RepositoryId))
        {
            if (!Guid.TryParse(request.RepositoryId, out var parsedRepositoryId)
                || await _providerStore.GetRepositoryByIdAsync(parsedRepositoryId) is null)
                return BadRequest(new { error = "repositoryId does not name a known repository." });
            repositoryId = parsedRepositoryId;
        }

        bool ok;
        try
        {
            ok = await _workItemManager.UpdateAsync(
                user, id, request.Title, request.Description, request.Tags, overrideMode, overrideAgentId,
                request.BranchNameOverride, request.BaseBranchOverride, repositoryId, request.IssueUrl, issueUrlByPerson: true);
        }
        catch (Exception ex) when (ex is IssueLinkRefusedException or RepositoryAddressException or AiAgentNameException)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (WorkItemIldConflictException)
        {
            return Conflict(new { error = "The work item changed meanwhile. Try again." });
        }
        if (!ok) return NotFound();
        var wi = await _workItemManager.GetWorkItemAsync(id);
        return Ok(wi);
    }

    /// <summary>
    /// Move a card to where it was dropped on the board, between the cards
    /// directly above and below the drop spot in its column, and into that
    /// column when it came from another: one request, as <see cref="IBoardMoves"/> allows.
    /// </summary>
    [HttpPost("{id}/reorder")]
    public async Task<IActionResult> Reorder(
        string id, [FromBody] WorkItemReorderRequest request, [FromServices] IBoardMoves boardMoves, CancellationToken cancellationToken = default)
    {
        if (SignedInUser is not { } user)
            return Unauthorized();
        RemoteWorkItemStatus? target = null;
        if (request.TargetStatus is not null)
        {
            if (ParseStatus(request.TargetStatus) is not { } parsed)
                return BadRequest(new { error = "Invalid target status" });
            target = parsed;
        }

        var confirmed = new BoardConfirmation(request.ConfirmRunId, request.ConfirmRepositoryLimit);
        return await MoveOnBoardAsync(
            () => boardMoves.ReorderAsync(user, id, request.AboveId, request.BelowId, target, confirmed, cancellationToken),
            async () => await _workItemManager.GetWorkItemAsync(id) is { } moved ? Ok(moved) : NotFound());
    }

    private async Task<IActionResult> MoveOnBoardAsync(Func<Task<BoardMoveOutcome>> move, Func<Task<IActionResult>> moved)
    {
        try
        {
            var outcome = await move();
            return outcome.Result switch
            {
                BoardMoveResult.Moved => await moved(),
                BoardMoveResult.NotFound => NotFound(),
                BoardMoveResult.NeedsConfirmation => Conflict(new { error = outcome.Error, confirm = outcome.Needed!.Confirm, runId = outcome.Needed.RunId }),
                _ => BadRequest(new { error = outcome.Error }),
            };
        }
        catch (LoopRequiredException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    /// <summary>
    /// Advice on a custom branch name while it is being typed: whether it is
    /// legal, and whether anything already holds it. Deliberately advisory —
    /// the world moves between here and the run, so the binding conflict check
    /// is the one the engine takes at run start (ADR-0008). A caller that gets
    /// a warning here is still free to save.
    /// </summary>
    [HttpGet("branch-name-check")]
    public async Task<IActionResult> CheckBranchName(
        [FromQuery] string? name,
        [FromQuery] string? repositoryId,
        [FromQuery] string? workItemId,
        [FromQuery] string? baseBranchOverride,
        CancellationToken cancellationToken)
    {
        if (BranchNameRules.Normalize(name) is null)
            return Ok(new { error = (string?)null, warning = (string?)null, state = (string?)null, baseBranch = (string?)null });

        Guid? repoId = Guid.TryParse(repositoryId, out var parsed) ? parsed : null;
        var verdict = await _branchNames.InspectAsync(name, repoId, workItemId, baseBranchOverride, cancellationToken);
        var repo = repoId is { } id ? await _providerStore.GetRepositoryByIdAsync(id) : null;
        var baseBranch = BranchNameRules.Normalize(baseBranchOverride)
            ?? (repo is null ? null : BranchNameRules.EffectiveDefaultBranch(repo.DefaultBranch));
        return Ok(new
        {
            error = verdict.ValidationError,
            warning = verdict.Conflict,
            state = verdict.State.ToString().ToLowerInvariant(),
            baseBranch,
        });
    }

    /// <summary>
    /// Advice on a pasted issue URL while it is being typed: why saving it would be refused, and whether a provider covers it.
    /// For the address an item is already linked to (<c>linked</c>) only the coverage is answered, without calling the provider.
    /// </summary>
    [HttpGet("issue-url-check")]
    public async Task<IActionResult> CheckIssueUrl(
        [FromQuery] string? url, [FromQuery] string? repositoryId, [FromServices] IIssueTracker tracker, CancellationToken cancellationToken,
        [FromQuery] bool linked = false)
    {
        if (string.IsNullOrWhiteSpace(url))
            return BadRequest(new { error = "url is required." });
        Guid? repository = Guid.TryParse(repositoryId, out var parsed) ? parsed : null;
        if (linked)
            return Ok(new { error = (string?)null, covered = await tracker.UnreachableReasonAsync(repository, url) is null });
        var check = await tracker.CheckUrlAsync(repository, url, IssueReach.Any, cancellationToken);
        return Ok(new { error = check.Error, covered = check.Covered });
    }

    /// <summary>
    /// Makes the run's lost pod again for a person, without running a node or sending the AI anything, and without moving the run out
    /// of the state it is parked in (ADR-0040).
    /// </summary>
    [HttpPost("{id}/restore-pod")]
    [NeedsNoClaim("the pod of a run on this ILD is made again and nothing runs in it")]
    public async Task<IActionResult> RestorePod(string id, [FromServices] IRunPodRestorer pods, CancellationToken ct)
    {
        var (workItem, error) = await GetPreviewableWorkItemAsync(id);
        if (error != null) return error;

        var result = await pods.RestoreAsync(workItem!.WorktreePath!, ct);
        return result.Outcome switch
        {
            RunPodRestoreOutcome.NoRun => NotFound(new { error = result.Message }),
            RunPodRestoreOutcome.CannotRestore => Conflict(new { error = result.Message }),
            _ => Ok(new { restored = result.Outcome == RunPodRestoreOutcome.Restored, message = result.Message }),
        };
    }

    [HttpGet("{id}/preview")]
    public async Task<IActionResult> GetPreview(string id)
        => (await _preview.GetStatusAsync(id)).ToActionResult(forPerson: true);

    [HttpPost("{id}/preview/start")]
    [NeedsNoClaim("a preview runs from the worktree on this ILD and leaves the item as it is")]
    public async Task<IActionResult> StartPreview(string id, [FromBody] WorktreePreviewStartRequest? request, CancellationToken ct)
        => (await _preview.StartAsync(id, request, ct)).ToActionResult(forPerson: true);

    [HttpPost("{id}/preview/stop")]
    [NeedsNoClaim("a preview runs from the worktree on this ILD and leaves the item as it is")]
    public async Task<IActionResult> StopPreview(string id)
        => (await _preview.StopAsync(id)).ToActionResult(forPerson: true);

    [HttpPost("{id}/preview/services/{service}/start")]
    [NeedsNoClaim("a preview runs from the worktree on this ILD and leaves the item as it is")]
    public async Task<IActionResult> StartPreviewService(string id, string service, [FromBody] WorktreePreviewStartRequest? request, CancellationToken ct)
        => (await _preview.StartServiceAsync(id, service, request, startDependencies: request?.StartDependencies == true, ct)).ToActionResult(forPerson: true);

    [HttpPost("{id}/preview/services/{service}/stop")]
    [NeedsNoClaim("a preview runs from the worktree on this ILD and leaves the item as it is")]
    public async Task<IActionResult> StopPreviewService(string id, string service)
        => (await _preview.StopServiceAsync(id, service)).ToActionResult(forPerson: true);

    [HttpGet("{id}/preview/services/{service}/config")]
    public async Task<IActionResult> GetPreviewServiceConfig(string id, string service)
        => (await _preview.GetServiceConfigAsync(id, service)).ToActionResult(forPerson: true);

    [HttpPut("{id}/preview/services/{service}/config")]
    [NeedsNoClaim("a preview runs from the worktree on this ILD and leaves the item as it is")]
    public async Task<IActionResult> UpdatePreviewServiceConfig(string id, string service, [FromBody] WorktreePreviewServiceConfigUpdateRequest? request)
        => (await _preview.UpdateServiceConfigAsync(id, service, request)).ToActionResult(forPerson: true);

    [HttpGet("{id}/preview/logs")]
    public async Task<IActionResult> GetPreviewLog(string id, [FromQuery] string service)
        => (await _preview.GetLogAsync(id, service)).ToActionResult(forPerson: true);

    [HttpGet("{id}/files/commits")]
    public async Task<IActionResult> GetFileCommits(string id)
    {
        var (workItem, error) = await GetPreviewableWorkItemAsync(id);
        if (error != null) return error;

        var diffBase = await ResolveDiffBaseBranchAsync(workItem!);
        return Ok(await _repositoryManager.ListWorktreeCommitsAsync(workItem!.WorktreePath!, diffBase));
    }

    // A diff range only ever names SHAs the commit list itself handed out, on a
    // base that resolved, so nothing a caller typed — a ref name, an
    // abbreviation, an option — reaches git.
    private async Task<(WorktreeDiffRange? Range, IActionResult? Error)> ResolveDiffRangeAsync(
        string worktreePath, string? diffBase, string? from, string? to)
    {
        if (from == null && to == null)
            return (null, null);

        var listed = await _repositoryManager.ListWorktreeCommitsAsync(worktreePath, diffBase);
        if (listed.BaseSha == null)
            return (null, BadRequest(new { error = "The worktree's base could not be resolved, so no diff range can be taken." }));

        // Distance back from the newest commit: a range must start strictly
        // behind where it ends, or git reports the change reversed.
        var depth = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < listed.Commits.Count; i++)
        {
            depth.TryAdd(listed.Commits[i].Sha, i);
            depth.TryAdd(listed.Commits[i].ParentSha, i + 1);
        }
        depth.TryAdd(listed.BaseSha, listed.Commits.Count);

        var start = from ?? listed.BaseSha;
        var toIndex = to == null ? -1 : listed.Commits.FindIndex(c => c.Sha == to);
        if (!depth.TryGetValue(start, out var startDepth) || (to != null && toIndex < 0))
            return (null, BadRequest(new { error = "Unknown commit." }));
        if (to != null && startDepth <= toIndex)
            return (null, BadRequest(new { error = "A diff range has to start before it ends." }));

        return (new WorktreeDiffRange { From = start, To = to }, null);
    }

    [HttpGet("{id}/files")]
    public async Task<IActionResult> GetFiles(string id, [FromQuery] string? from = null, [FromQuery] string? to = null)
    {
        var (workItem, error) = await GetPreviewableWorkItemAsync(id);
        if (error != null) return error;

        var diffBase = await ResolveDiffBaseBranchAsync(workItem!);
        var (range, rangeError) = await ResolveDiffRangeAsync(workItem!.WorktreePath!, diffBase, from, to);
        if (rangeError != null) return rangeError;

        var files = await _repositoryManager.ListWorktreeFilesAsync(workItem.WorktreePath!, diffBase, range);
        return Ok(new WorktreeFilesResponse
        {
            WorktreePath = workItem.WorktreePath!,
            Files = files.ToList(),
        });
    }

    private ObjectResult FileUnreadable(WorktreeFileUnreadableException ex)
    {
        _logger.LogWarning(ex, "A worktree file could not be read after repairing its group access");
        return StatusCode(StatusCodes.Status403Forbidden, new { error = FileUnreadableMessage });
    }

    [HttpGet("{id}/files/content")]
    public async Task<IActionResult> GetFileContent(
        string id, [FromQuery] string path, [FromQuery] string? from = null, [FromQuery] string? to = null)
    {
        if (string.IsNullOrWhiteSpace(path))
            return BadRequest(new { error = "path is required." });

        var (workItem, error) = await GetPreviewableWorkItemAsync(id);
        if (error != null) return error;

        var diffBase = await ResolveDiffBaseBranchAsync(workItem!);
        var (range, rangeError) = await ResolveDiffRangeAsync(workItem!.WorktreePath!, diffBase, from, to);
        if (rangeError != null) return rangeError;

        try
        {
            var content = await _repositoryManager.ReadWorktreeFileAsync(workItem.WorktreePath!, path, diffBase, range);
            if (content == null)
                return NotFound(new { error = "File not found in worktree." });
            return Ok(content);
        }
        catch (WorktreeFileUnreadableException ex)
        {
            return FileUnreadable(ex);
        }
    }

    // The file exactly as it is on disk, for the Files tab's Download. Served as
    // an attachment so a page in the worktree cannot run on ILD's origin;
    // nosniff comes from the security-headers middleware. The name is the opened
    // file's: "a.html/" reaches it too, and an empty name drops the attachment.
    [HttpGet("{id}/files/raw")]
    public async Task<IActionResult> GetFileRaw(string id, [FromQuery] string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return BadRequest(new { error = "path is required." });

        var (workItem, error) = await GetPreviewableWorkItemAsync(id);
        if (error != null) return error;

        Stream? stream;
        try
        {
            stream = await _repositoryManager.OpenWorktreeFileAsync(workItem!.WorktreePath!, path);
        }
        catch (WorktreeFileUnreadableException ex)
        {
            return FileUnreadable(ex);
        }
        if (stream == null)
            return NotFound(new { error = "File not found in worktree." });
        return File(stream, "application/octet-stream", Path.GetFileName(Path.GetFullPath(Path.Combine(workItem.WorktreePath!, path)).TrimEnd(Path.DirectorySeparatorChar)));
    }

    // Writes land in the worktree and stop there — git is left alone, so an edit
    // saved here reaches a branch the same way the run's own edits do.
    [HttpPut("{id}/files/content")]
    public async Task<IActionResult> SaveFileContent(
        string id, [FromBody] WorktreeFileSaveRequest? request, [FromQuery] string? from = null, [FromQuery] string? to = null)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.Path))
            return BadRequest(new { error = "path is required." });
        if (request.Content == null)
            return BadRequest(new { error = "content is required." });

        var (workItem, error) = await GetPreviewableWorkItemAsync(id);
        if (error != null) return error;

        // Only while the run is parked waiting on a human does the worktree
        // have one writer. At any other time the agent owns it, and an edit
        // saved into a file it is working on is a conflict neither side can
        // see — so the answer is to not have two writers rather than to
        // reconcile them.
        if (workItem!.Status != RemoteWorkItemStatus.HumanFeedback)
            return Conflict(new { error = "Files can only be edited while the work item is waiting for human feedback." });

        var diffBase = await ResolveDiffBaseBranchAsync(workItem);
        var (range, rangeError) = await ResolveDiffRangeAsync(workItem.WorktreePath!, diffBase, from, to);
        if (rangeError != null) return rangeError;

        WorktreeFileWriteResult result;
        try
        {
            result = await _repositoryManager.WriteWorktreeFileAsync(workItem.WorktreePath!, request.Path, request.Content, diffBase, range);
        }
        catch (WorktreeFileUnreadableException ex)
        {
            return FileUnreadable(ex);
        }
        // A save that produced a file answers with it — asking for the file is
        // the same question as asking whether it saved, so there is no arm here
        // that could answer 200 with nothing in it. A file that is not there
        // answers as it does when read, so the two endpoints do not disagree
        // about the same path.
        if (result.File is { } saved)
            return Ok(saved);
        return result.Outcome switch
        {
            WorktreeFileWriteOutcome.NotFound => NotFound(new { error = "File not found in worktree." }),
            WorktreeFileWriteOutcome.NotText => BadRequest(new { error = "File is not a text file." }),
            WorktreeFileWriteOutcome.WorktreeUnavailable => BadRequest(new { error = "Work item does not currently have an active worktree." }),
            _ => BadRequest(new { error = "File could not be saved." }),
        };
    }

    [HttpPost("{id}/push-branch")]
    public async Task<IActionResult> PushBranch(string id)
    {
        var (_, error) = await GetPreviewableWorkItemAsync(id);
        if (error != null) return error;

        var result = await _workItemManager.CommitAndPushBranchAsync(id);
        if (!result.Success)
            return BadRequest(new { error = result.Error });
        return Ok(new { branch = result.Branch });
    }

    [HttpPost("{id}/pull-branch")]
    public async Task<IActionResult> PullBranch(string id, CancellationToken cancellationToken)
    {
        var (_, error) = await GetPreviewableWorkItemAsync(id);
        if (error != null) return error;

        return PullBranchHttpResult.ToActionResult(
            await _workItemManager.PullBranchAsync(id, cancellationToken));
    }

    // -- Attachments -----------------------------------------------------------
    //
    // The bytes live only in the WorkItem server's database; these routes proxy
    // to it. The per-file and per-request limits are re-checked here so an
    // oversized upload is refused before it is forwarded, and the per-item total
    // — which only the server can know — comes back as its own 400.

    /// <summary>
    /// The outage shape every WorkItem-server-backed route in this controller
    /// answers with (see <see cref="GetAll"/>). It is what keeps "the server
    /// holding your files is unreachable" apart from "there is no such
    /// attachment" — a 404 would send someone looking for a file that is sitting
    /// safely in a database nobody can currently reach.
    /// </summary>
    private async Task<IActionResult> ForwardToWorkItemServerAsync(Func<Task<IActionResult>> forward)
    {
        try
        {
            return await forward();
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "WorkItem Server unreachable for {Method} {Path}", Request.Method, Request.Path);
            return StatusCode(503, new { error = "WorkItem Server unreachable", detail = ex.Message });
        }
    }

    /// <summary>
    /// A run parked on the ask to open its pull request has a request, which the Approve and Reject of the Action tab decide. Null when
    /// the run has none, so any other answer goes to the run as before.
    /// </summary>
    private async Task<IActionResult?> DecideOpenPrRequestAsync(string id, Guid? runId, Guid? runNodeId, bool approve, string? input)
    {
        if (_requests is null || runId is not { } run || SignedInUser is not { } user) return null;
        var ct = HttpContext?.RequestAborted ?? CancellationToken.None;
        if (await _requests.PendingOpenPrAsync(id, run, runNodeId, ct) is not { } pending) return null;

        var decision = approve
            ? await _requests.ApproveAsync(pending.Id, user, input, ct)
            : await _requests.RejectAsync(pending.Id, input, user, ct);
        return decision.Outcome is RequestDecisionOutcome.Approved or RequestDecisionOutcome.Rejected
            ? Ok()
            : Conflict(new { error = decision.Error ?? "The request is no longer waiting for an answer.", code = decision.Code });
    }

    /// <summary>
    /// The person signed in to the UI, as the actor of the changes they make. Null
    /// for a session whose user can no longer be resolved, which is refused as
    /// unauthorized: a change nobody can be named for is not made.
    /// </summary>
    private WorkItemActor? SignedInUser => User?.Identity?.Name is { Length: > 0 } name ? WorkItemActor.Human(name) : null;

    /// <summary>What the item may do without asking (ADR-0047). Only a person reads or sets it here; no agent route does.</summary>
    [HttpGet("{id}/permissions")]
    public async Task<IActionResult> GetPermissions(string id)
        => await _workItemManager.GetWorkItemAsync(id) is { } workItem && workItem.Permissions is { } permissions
            ? Ok(permissions)
            : NotFound();

    [HttpPut("{id}/permissions")]
    public Task<IActionResult> SetPermissions(string id, [FromBody] WorkItemPermissionsRequest request)
        => ForwardToWorkItemServerAsync(async () =>
        {
            if (SignedInUser is not { } user)
                return Unauthorized();
            if (request.ToPermissions() is not { } requested)
                return BadRequest(new { error = WorkItemPermissionsRequest.Incomplete });
            try
            {
                var before = (await _workItemManager.GetWorkItemAsync(id))?.Permissions?.PrComments;
                if (await _workItemManager.SetPermissionsAsync(user, id, requested) is not { } set)
                    return NotFound();
                await ApplyPrCommentsChangeAsync(id, before, set.PrComments, user);
                return Ok(set);
            }
            catch (WorkItemIldConflictException)
            {
                return Conflict(new { error = "The work item's permissions changed meanwhile. Read them again." });
            }
        });

    /// <summary>
    /// A change of the PR comments permission applies to the writes already queued as they stand: to Ask they become requests,
    /// to Allow the pending requests are released. Done here and not in the manager, which the request service depends on.
    /// </summary>
    private async Task ApplyPrCommentsChangeAsync(string id, RemoteWorkItemPermissionState? before, RemoteWorkItemPermissionState now, WorkItemActor user)
    {
        if (_requests is null || before == now)
            return;
        if (now == RemoteWorkItemPermissionState.Ask)
            await _requests.HoldQueuedPrWritesAsync(id, CancellationToken.None);
        else
            await _requests.ReleasePendingPrWritesAsync(id, user, CancellationToken.None);
    }

    [HttpGet("{id}/history")]
    public Task<IActionResult> GetHistory(string id, CancellationToken cancellationToken)
        => ForwardToWorkItemServerAsync(async () =>
        {
            var history = await _workItemManager.GetHistoryAsync(id, cancellationToken);
            return history == null ? NotFound() : Ok(history);
        });

    [HttpGet("{id}/attachments")]
    public Task<IActionResult> ListAttachments(string id, CancellationToken cancellationToken)
        => ForwardToWorkItemServerAsync(async () =>
        {
            var attachments = await _workItemManager.ListAttachmentsAsync(id, cancellationToken);
            return attachments == null ? NotFound() : (IActionResult)Ok(attachments);
        });

    /// <summary>
    /// The files arrive as a form this action reads itself, and the cap on how
    /// much body it may read is raised by the filter, which runs before anything
    /// touches the body.
    /// </summary>
    [HttpPost("{id}/attachments")]
    [RaiseAttachmentBodyLimit]
    public async Task<IActionResult> UploadAttachments(string id, CancellationToken cancellationToken)
    {
        var (uploads, refusal) = await AttachmentUploadForm.ReadAsync(Request, _attachmentLimits, cancellationToken);
        if (refusal is not null)
            return refusal;

        if (SignedInUser is not { } user)
            return Unauthorized();

        return await ForwardToWorkItemServerAsync(async () => AttachmentHttpResult.ToActionResult(
            await _workItemManager.AddAttachmentsAsync(user, id, uploads!, cancellationToken)));
    }

    [HttpGet("{id}/attachments/{attachmentId:guid}")]
    public Task<IActionResult> DownloadAttachment(string id, Guid attachmentId, CancellationToken cancellationToken)
        => ForwardToWorkItemServerAsync(async () =>
        {
            var attachment = await _workItemManager.GetAttachmentAsync(id, attachmentId, cancellationToken);
            // Served as an attachment so an uploaded page cannot run on ILD's
            // origin; nosniff comes from the security-headers middleware.
            return attachment == null
                ? NotFound()
                : (IActionResult)File(attachment.Value.Content, attachment.Value.ContentType, attachment.Value.FileName);
        });

    [HttpDelete("{id}/attachments/{attachmentId:guid}")]
    public Task<IActionResult> DeleteAttachment(string id, Guid attachmentId, CancellationToken cancellationToken)
        => ForwardToWorkItemServerAsync(async () =>
        {
            if (SignedInUser is not { } user)
                return Unauthorized();
            return await _workItemManager.DeleteAttachmentAsync(user, id, attachmentId, cancellationToken)
                ? NoContent()
                : NotFound();
        });


    /// <summary>Move a card to another column without placing it, as <see cref="IBoardMoves"/> allows.</summary>
    [HttpPost("{id}/transition")]
    public async Task<IActionResult> Transition(
        string id, [FromBody] WorkItemTransitionRequest request, [FromServices] IBoardMoves boardMoves, CancellationToken cancellationToken = default)
    {
        if (ParseStatus(request.TargetStatus) is not { } target)
            return BadRequest(new { error = "Invalid target status" });
        if (SignedInUser is not { } actor)
            return Unauthorized();
        var confirmed = new BoardConfirmation(request.ConfirmRunId, request.ConfirmRepositoryLimit);
        return await MoveOnBoardAsync(
            () => boardMoves.MoveAsync(actor, id, target, confirmed, cancellationToken),
            () => Task.FromResult<IActionResult>(Ok()));
    }

    /// <summary>
    /// Start a Ready item now, the way the scheduler would, past its
    /// repository's parallelism limit but not past this instance's concurrency
    /// cap. The limit itself is left as it is.
    /// </summary>
    [HttpPost("{id}/start")]
    public async Task<IActionResult> StartAnyway(
        string id, [FromServices] IRunControl runControl, CancellationToken cancellationToken)
    {
        if (SignedInUser is not { } user)
            return Unauthorized();

        return await ForwardToWorkItemServerAsync(async () =>
        {
            if ((await runControl.StartAsync(user, id, cancellationToken)).ToRefusal() is { } refusal)
                return refusal;
            return await _workItemManager.GetWorkItemAsync(id) is { } started ? Ok(started) : NotFound();
        });
    }

    [HttpGet("{id}/dependents")]
    public async Task<IActionResult> GetDependents(string id)
        => Ok(await _workItemManager.GetDependentBriefsAsync(id));

    [HttpGet("{id}/dependencies")]
    public async Task<IActionResult> GetDependencies(string id, [FromQuery] int skip = 0, [FromQuery] int take = 100)
    {
        if (skip < 0) skip = 0;
        if (take <= 0) take = 100;
        if (take > 500) take = 500;

        var dependencies = await _workItemManager.GetDependenciesAsync(id);
        return Ok(dependencies.Skip(skip).Take(take));
    }

    [HttpPost("{id}/dependencies")]
    public async Task<IActionResult> AddDependency(string id, [FromBody] AddDependencyRequest request)
    {
        if (SignedInUser is not { } user)
            return Unauthorized();
        try
        {
            var success = await _workItemManager.AddDependencyAsync(user, id, request.DependencyId);
            return success ? Ok() : BadRequest();
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpDelete("{id}/dependencies/{depId}")]
    public async Task<IActionResult> RemoveDependency(string id, string depId)
    {
        if (SignedInUser is not { } user)
            return Unauthorized();
        var ok = await _workItemManager.RemoveDependencyAsync(user, id, depId);
        return ok ? Ok() : NotFound();
    }

    [HttpGet("{id}/runs")]
    public async Task<IActionResult> GetRuns(string id, [FromQuery] int skip = 0, [FromQuery] int take = 100)
    {
        if (skip < 0) skip = 0;
        if (take <= 0) take = 100;
        if (take > 500) take = 500;
        var runs = await _loopRunStore.GetByWorkItemPagedAsync(id, skip, take);
        return Ok(runs);
    }

    /// <summary>
    /// What each turn of the item's runs did to the variables it wrote, in one
    /// response: an entry per execution and variable rather than every raw
    /// write, so its size follows the conversation instead of the write count.
    /// </summary>
    [HttpGet("{id}/turn-variables")]
    public async Task<IActionResult> GetTurnVariables(string id)
    {
        var changes = await _loopRunStore.GetTurnVariableChangesForWorkItemAsync(id);
        return Ok(changes.Select(c => new
        {
            runId = c.RunId,
            runNodeId = c.RunNodeId,
            name = c.Name,
            value = c.Value,
            change = c.Created ? "created" : "changed",
            changedLater = c.ChangedLater,
            appended = c.Appended,
        }));
    }

    [HttpPost("{id}/link-pr")]
    public async Task<IActionResult> LinkPr(string id, [FromBody] LinkPrRequest request)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        if (SignedInUser is not { } user)
            return Unauthorized();
        var ok = await _workItemManager.LinkPullRequestAsync(user, id, request.PrUrl);
        return ok ? Ok() : NotFound();
    }

    [HttpPost("{id}/link-issue")]
    public async Task<IActionResult> LinkIssue(string id, [FromBody] LinkIssueRequest request)
    {
        if (SignedInUser is not { } user)
            return Unauthorized();
        try
        {
            var issueUrl = request.IssueUrl?.Trim() ?? string.Empty;
            return await _workItemManager.UpdateAsync(user, id, issueUrl: issueUrl, issueUrlByPerson: true) ? Ok() : NotFound();
        }
        catch (IssueLinkRefusedException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpPost("{id}/human-feedback/input")]
    public async Task<IActionResult> HumanFeedbackInput(string id, [FromBody] HumanFeedbackInputRequest request)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        if (await DecideOpenPrRequestAsync(id, request.RunId, request.RunNodeId, approve: true, request.Input) is { } decided)
            return decided;

        return await RunControlHttpResult.AnswerAsync(request.RunId,
            runId => _workItemManager.SubmitHumanFeedbackInputAsync(id, runId, request.Input ?? string.Empty, expectedRunNodeId: request.RunNodeId));
    }

    [HttpPost("{id}/human-feedback/reject")]
    public async Task<IActionResult> HumanFeedbackReject(string id, [FromBody] HumanFeedbackRejectRequest request)
    {
        if (await DecideOpenPrRequestAsync(id, request.RunId, request.RunNodeId, approve: false, request.Input) is { } decided)
            return decided;

        return await RunControlHttpResult.AnswerAsync(request.RunId,
            runId => _workItemManager.RejectHumanFeedbackAsync(id, runId, request.Input, expectedRunNodeId: request.RunNodeId));
    }

    [HttpPost("{id}/human-feedback/respond")]
    public async Task<IActionResult> HumanFeedbackRespond(string id, [FromBody] HumanFeedbackInputRequest request)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        return await RunControlHttpResult.AnswerAsync(request.RunId,
            runId => _workItemManager.SubmitHumanFeedbackRespondAsync(id, runId, request.Input ?? string.Empty, expectedRunNodeId: request.RunNodeId));
    }

    [HttpPost("{id}/human-feedback/edge")]
    public async Task<IActionResult> HumanFeedbackEdge(string id, [FromBody] HumanFeedbackEdgeRequest request)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);
        if (string.IsNullOrWhiteSpace(request.Name))
            return BadRequest(new { error = "Edge name is required" });

        return await RunControlHttpResult.AnswerAsync(request.RunId,
            runId => _workItemManager.SubmitHumanFeedbackEdgeAsync(id, runId, request.Name, request.Input ?? string.Empty, expectedRunNodeId: request.RunNodeId));
    }

    [HttpPost("{id}/pr/merge")]
    public async Task<IActionResult> MergePr(string id, [FromBody] MergePrRequest? request = null)
    {
        if (SignedInUser is not { } user)
            return Unauthorized();
        var result = await _workItemManager.MergePullRequestAsync(user, id, request?.DeleteBranch ?? true);
        if (result == null) return NotFound();
        // Refused, but the pull request's state still decided the run's next step.
        if (!result.Merged && result.FiredEdge is { } edge)
            return Ok(new { merged = false, edge, output = result.FiredOutput });
        if (!result.Merged)
            return BadRequest(new { error = result.Error, suggestedEdge = result.SuggestedEdge });

        // Branch deletion is best effort: surface a warning but report success;
        // the run has already continued along on_merged.
        return Ok(new { branchDeleted = result.BranchDeleted, warning = result.BranchWarning });
    }

    [HttpPost("{id}/cleanup-to-done")]
    public async Task<IActionResult> CleanupToDone(string id)
    {
        if (SignedInUser is not { } user)
            return Unauthorized();
        var ok = await _workItemManager.CleanupToDoneAsync(user, id);
        return ok ? Ok() : NotFound();
    }

    [HttpPost("{id}/cleanup-to-backlog")]
    public async Task<IActionResult> CleanupToBacklog(string id)
    {
        if (SignedInUser is not { } user)
            return Unauthorized();
        var ok = await _workItemManager.CleanupToBacklogAsync(user, id);
        return ok ? Ok() : NotFound();
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(string id)
    {
        if (SignedInUser is not { } user)
            return Unauthorized();
        var dependents = await _workItemManager.GetDependentsAsync(id);
        var dependentList = dependents.ToList();
        if (dependentList.Count > 0)
        {
            var titles = dependentList.Select(d => d.Title).ToList();
            return Conflict(new
            {
                error = "Cannot delete work item that has dependents",
                dependents = titles,
            });
        }

        var ok = await _workItemManager.DeleteAsync(user, id);
        return ok ? Ok() : NotFound();
    }
}

public class AddDependencyRequest
{
    [System.ComponentModel.DataAnnotations.Required]
    public string DependencyId { get; set; } = string.Empty;
}

public class HumanFeedbackInputRequest
{
    /// <summary>Why an agent answers this way (up to 2000 chars), shown to the person deciding when the answer becomes a request. Agents only.</summary>
    [System.ComponentModel.DataAnnotations.StringLength(ILD.Data.Entities.Request.MaxRationaleLength)]
    public string? Rationale { get; set; }

    /// <summary>The run the person is answering: the run the UI shows.</summary>
    public Guid? RunId { get; set; }

    /// <summary>The run node the person is answering; the answer is refused once another one waits. Operator routes only.</summary>
    public Guid? RunNodeId { get; set; }

    /// <summary>
    /// Optional human acknowledgement / additional context. Empty input is
    /// allowed: the human may simply approve the suspended node. When supplied
    /// the text becomes <c>{{Node.Input}}</c> for the OnSuccess
    /// successor.
    /// </summary>
    public string? Input { get; set; }
}

public class HumanFeedbackEdgeRequest
{
    /// <summary>Why an agent answers this way (up to 2000 chars), shown to the person deciding when the answer becomes a request. Agents only.</summary>
    [System.ComponentModel.DataAnnotations.StringLength(ILD.Data.Entities.Request.MaxRationaleLength)]
    public string? Rationale { get; set; }

    /// <summary>The run the person is answering: the run the UI shows.</summary>
    public Guid? RunId { get; set; }

    /// <summary>The run node the person is answering; the answer is refused once another one waits. Operator routes only.</summary>
    public Guid? RunNodeId { get; set; }

    /// <summary>
    /// Name of the output the human selected (one of the parked node's
    /// named buttons). Routes the node to the matching <c>Custom</c> edge.
    /// </summary>
    [System.ComponentModel.DataAnnotations.Required]
    [System.ComponentModel.DataAnnotations.StringLength(256)]
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Optional input that becomes <c>{{Node.Input}}</c> for the
    /// output's successor.
    /// </summary>
    public string? Input { get; set; }
}

public class MergePrRequest
{
    /// <summary>
    /// When true (the default), the source branch is deleted after a
    /// successful merge. Branch deletion is best effort and never blocks the
    /// loop from continuing.
    /// </summary>
    public bool DeleteBranch { get; set; } = true;
}

public class HumanFeedbackRejectRequest
{
    /// <summary>Why an agent answers this way (up to 2000 chars), shown to the person deciding when the answer becomes a request. Agents only.</summary>
    [System.ComponentModel.DataAnnotations.StringLength(ILD.Data.Entities.Request.MaxRationaleLength)]
    public string? Rationale { get; set; }

    /// <summary>The run the person is answering: the run the UI shows.</summary>
    public Guid? RunId { get; set; }

    /// <summary>The run node the person is answering; the answer is refused once another one waits. Operator routes only.</summary>
    public Guid? RunNodeId { get; set; }

    /// <summary>
    /// Optional rejection rationale. When supplied it is stored on the
    /// suspended run node's <c>Output</c> so the OnFailure successor can
    /// read it via <c>{{Node.Input}}</c>.
    /// </summary>
    public string? Input { get; set; }
}
