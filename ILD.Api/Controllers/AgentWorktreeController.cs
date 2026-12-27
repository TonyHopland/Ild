using ILD.Api.Contracts;
using ILD.Core.Services.Interfaces;
using ILD.Data.Stores.Interfaces;
using Microsoft.AspNetCore.Mvc;

namespace ILD.Api.Controllers;

public class AgentWorktreeController : AgentControllerBase
{
    public AgentWorktreeController(
        IWorkItemManager workItems,
        ILoopRunStore runs,
        IAgentSessionResolver sessions,
        IActorPolicy actors)
        : base(workItems, runs, sessions, actors)
    {
    }

    /// <summary>
    /// Resolve a work item and its current worktree path for the preview surface,
    /// mirroring the human <c>WorkItemsController</c> gate: 404 when the item is
    /// unknown, 400 when it has no active worktree. The agent reads the open work
    /// item id from its Chat Context and passes it explicitly (consistent with
    /// <c>get_workitem</c>).
    /// </summary>
    private async Task<(WorkItemView? WorkItem, IActionResult? Error)> GetPreviewableWorkItemAsync(string id)
    {
        var workItem = await _workItems.GetWorkItemAsync(id);
        if (workItem == null)
            return (null, NotFound());
        if (string.IsNullOrWhiteSpace(workItem.WorktreePath))
            return (null, BadRequest(new { error = "Work item does not currently have an active worktree." }));
        return (workItem, null);
    }

    // -- Branch sync (ADR-0014) ------------------------------------------------
    //
    // The orchestrator holds the repository token and the agent can reach
    // neither it nor the askpass helper, so an agent that needs commits pushed to
    // its run branch after the run started cannot `git pull` them itself. It asks
    // here instead: the orchestrator does the authenticated fetch and the local
    // rebase, and nothing about the credential crosses the uid boundary. This is
    // not a status transition — the work item stays exactly where it is — so it
    // does not breach the human-only gate the AgentControllerBase summary describes.

    [HttpPost("workitems/{id}/pull-branch")]
    public async Task<IActionResult> PullBranch(string id, CancellationToken cancellationToken)
    {
        if (await CallerMayActAsync(id) is { } forbidden)
            return forbidden;

        var (_, error) = await GetPreviewableWorkItemAsync(id);
        if (error != null) return error;

        return PullBranchHttpResult.ToActionResult(
            await _workItems.PullBranchAsync(id, cancellationToken));
    }

    // Read-only views of a work item's worktree, uncommitted changes included. A fixed set of git commands and one
    // bounded file read, run through IWorktreeInspector (ADR-0038). A grant reads one only inside scope selected or all (ADR-0050),
    // and a chat or the operator reads any item's.

    [HttpGet("workitems/{id}/worktree/status")]
    public Task<IActionResult> GetWorktreeStatus(string id, [FromServices] IWorktreeInspector inspector, CancellationToken ct)
        => ReadWorktreeAsync(id, () => inspector.GetStatusAsync(id, ct));

    [HttpGet("workitems/{id}/worktree/diff")]
    public Task<IActionResult> GetWorktreeDiff(
        string id, [FromServices] IWorktreeInspector inspector, CancellationToken ct,
        [FromQuery] string? path = null, [FromQuery] bool statOnly = false)
        => ReadWorktreeAsync(id, () => inspector.GetDiffAsync(id, path, statOnly, ct));

    [HttpGet("workitems/{id}/worktree/file")]
    public Task<IActionResult> GetWorktreeFile(
        string id, [FromQuery] string path, [FromServices] IWorktreeInspector inspector, CancellationToken ct)
        => ReadWorktreeAsync(id, () => inspector.ReadFileAsync(id, path, ct));

    [HttpGet("workitems/{id}/worktree/search")]
    public Task<IActionResult> SearchWorktree(
        string id, [FromQuery] string pattern, [FromServices] IWorktreeInspector inspector, CancellationToken ct,
        [FromQuery] bool regex = false, [FromQuery] string? path = null)
        => ReadWorktreeAsync(id, () => inspector.SearchAsync(id, pattern, regex, path, ct));

    [HttpGet("workitems/{id}/worktree/log")]
    public Task<IActionResult> GetWorktreeLog(
        string id, [FromServices] IWorktreeInspector inspector, CancellationToken ct, [FromQuery] int limit = 20)
        => ReadWorktreeAsync(id, () => inspector.GetLogAsync(id, limit, ct));

    [HttpGet("workitems/{id}/worktree/commits/{sha}")]
    public Task<IActionResult> GetWorktreeCommit(string id, string sha, [FromServices] IWorktreeInspector inspector, CancellationToken ct)
        => ReadWorktreeAsync(id, () => inspector.GetCommitAsync(id, sha, ct));

    private async Task<IActionResult> ReadWorktreeAsync(string id, Func<Task<WorktreeReadResult>> read)
    {
        if (await CallerMayReadAsync(id, ActorRead.Worktree) is { } forbidden)
            return forbidden;

        var result = await read();
        return result.Outcome switch
        {
            WorktreeReadOutcome.Ok => Ok(new { text = result.Text, truncated = result.Truncated, omittedBytes = result.OmittedBytes }),
            WorktreeReadOutcome.WorkItemNotFound or WorktreeReadOutcome.NotFound => NotFound(new { error = result.Message }),
            WorktreeReadOutcome.NoWorktree => Conflict(new { error = result.Message }),
            WorktreeReadOutcome.Invalid => BadRequest(new { error = result.Message }),
            _ => StatusCode(500, new { error = result.Message }),
        };
    }
}
