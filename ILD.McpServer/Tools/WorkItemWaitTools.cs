using System.ComponentModel;
using ModelContextProtocol.Server;

namespace ILD.McpServer.Tools;

/// <summary>The tool an external-agent grant uses to wait for work items to change instead of polling them (ADR-0037).</summary>
[McpServerToolType]
[GrantOnly]
public sealed class WorkItemWaitTools
{
    private readonly IldClient _ild;

    public WorkItemWaitTools(IldClient ild) { _ild = ild; }

    [McpServerTool(Name = "wait_for_workitem_changes", ReadOnly = true)]
    [Description("Wait until one of the given work items changes, instead of polling get_workitem. Returns as soon as an item's status, current run, run status, pause or parked node (a run waiting at a Human or PR node) differs from the cursor, or with an empty 'changed' list when waitSeconds pass. Answers {cursor, changed: [{id, status, currentRunId, runStatus, isPaused, parkedNode, deleted}]}. Call it without a cursor first: every item is then reported with the cursor to pass next. Always pass the cursor of the last answer, so a change made between two calls is reported at once. Lower waitSeconds if your client or a proxy cuts a long call off; the cursor is unaffected. A wait counts as two requests against your budget when made through this tool. At most 5 waits may be open per grant (429 beyond that), so watch all your items in one call.")]
    public Task<string> WaitForWorkItemChanges(
        [Description("The work items to watch, 1 to 50 (their ids, numbers).")] string[] ids,
        [Description("The cursor of the last answer; leave out the first time.")] string? cursor = null,
        [Description("How long to wait for a change, 0 to 300. Default 50.")] int? waitSeconds = null,
        CancellationToken ct = default)
    {
        var query = $"ids={Uri.EscapeDataString(string.Join(',', ids))}";
        if (!string.IsNullOrEmpty(cursor))
            query += $"&since={Uri.EscapeDataString(cursor)}";
        if (waitSeconds is { } wait)
            query += $"&waitSeconds={wait}";
        return _ild.GetRawAsync($"api/v1/agent/workitems/changes?{query}", ct);
    }
}
