using ILD.Api.Filters;
using ILD.Core.Services.Implementations.Network;
using ILD.Core.Services.Interfaces;
using ILD.Data.DTOs;
using ILD.Data.Stores.Interfaces;
using Microsoft.AspNetCore.Mvc;

namespace ILD.Api.Controllers;

public class AgentPreviewController : AgentControllerBase
{
    private readonly IWorkItemPreview _preview;

    public AgentPreviewController(
        IWorkItemManager workItems,
        ILoopRunStore runs,
        IWorkItemPreview preview,
        IAgentSessionResolver sessions,
        IActorPolicy actors)
        : base(workItems, runs, sessions, actors)
    {
        _preview = preview;
    }

    /// <summary>
    /// Fills <see cref="WorktreePreviewServiceResponse.AgentUrl"/> with the address
    /// that works where the caller runs. A run on this work item shares the preview's
    /// network namespace, so it gets the loopback address (a browser there resolves
    /// <c>*.localhost</c> to itself, not to ILD); a chat, or a run on another work item, gets the
    /// agents' hostname (<see cref="AgentPreviewUrl"/>). Works on a copy: the service hands out a shared snapshot.
    /// </summary>
    private async Task<WorktreePreviewResponse> ForCallerAsync(string workItemId, WorktreePreviewResponse response)
    {
        var runId = Caller.RunId;
        var ownRun = runId is Guid id && await _sessions.RunWorksOnAsync(id, workItemId);

        var proxyBase = HttpContext?.RequestServices?.GetService<PreviewProxyBase>() ?? PreviewProxyBase.Disabled;
        var egress = HttpContext?.RequestServices?.GetService<EgressProxyOptions>() ?? EgressProxyOptions.Disabled;
        var copy = response.Clone();
        foreach (var service in copy.Services)
        {
            service.AgentUrl = ownRun ? service.LocalUrl ?? service.PublicUrl : AgentPreviewUrl(service.PublicUrl, proxyBase, egress);
            // Also in the preview's own run: it is the address to hand to whatever uses the fixed one.
            service.HostnameUrl = AgentPreviewUrl(service.HostnameUrl, proxyBase, egress);
        }
        return copy;
    }

    private async Task<IActionResult> ForCallerAsync(string workItemId, Task<PreviewResult<WorktreePreviewResponse>> preview)
        => (await (await preview).MapAsync(response => ForCallerAsync(workItemId, response))).ToActionResult();

    /// <summary>
    /// The address an agent outside the work item's run opens <paramref name="publicUrl"/> at. A preview the proxy
    /// serves is given by its agents' hostname (<c>http://wi-12.preview.ild/</c>), which the agent's egress proxy hands
    /// to ILD: the public one is often <c>*.localhost</c>, which in a chat's or run's container is that container. Any
    /// other public URL, and any when there is no egress proxy to carry the agents' hostname, is given as it is.
    /// </summary>
    internal static string? AgentPreviewUrl(string? publicUrl, PreviewProxyBase proxyBase, EgressProxyOptions egress)
        => egress.Enabled && Uri.TryCreate(publicUrl, UriKind.Absolute, out var uri) && proxyBase.TryGetHostLabel(uri.Host, out var label)
            ? PreviewProxyBase.BuildAgentUrl(label)
            : publicUrl;

    // -- Worktree preview controls (ADR-0011) ----------------------------------
    //
    // These mirror the human WorkItemsController preview surface so the chat agent
    // can drive a work item's preview. Each takes an explicit work item id (read
    // from the Chat Context). They fold under the `ild` grant. Like the human
    // controller, every mutating endpoint broadcasts PreviewStateChanged so an open
    // Preview tab live-updates when an agent starts or stops the preview.

    [HttpGet("workitems/{id}/preview")]
    public async Task<IActionResult> GetPreview(string id)
    {
        if (await CallerMayReadAsync(id) is { } forbidden)
            return forbidden;

        return await ForCallerAsync(id, _preview.GetStatusAsync(id));
    }

    [HttpPost("workitems/{id}/preview/start")]
    [NeedsNoClaim("a preview runs from the worktree on this ILD and leaves the item as it is")]
    public async Task<IActionResult> StartPreview(string id, [FromBody] WorktreePreviewStartRequest? request)
    {
        if (await CallerMayActAsync(id) is { } forbidden)
            return forbidden;

        return await ForCallerAsync(id, _preview.StartAsync(id, request, HttpContext.RequestAborted));
    }

    [HttpPost("workitems/{id}/preview/stop")]
    [NeedsNoClaim("a preview runs from the worktree on this ILD and leaves the item as it is")]
    public async Task<IActionResult> StopPreview(string id)
    {
        if (await CallerMayActAsync(id) is { } forbidden)
            return forbidden;

        return await ForCallerAsync(id, _preview.StopAsync(id));
    }

    [HttpPost("workitems/{id}/preview/services/{service}/start")]
    [NeedsNoClaim("a preview runs from the worktree on this ILD and leaves the item as it is")]
    public async Task<IActionResult> StartPreviewService(string id, string service, [FromBody] WorktreePreviewStartRequest? request)
    {
        if (await CallerMayActAsync(id) is { } forbidden)
            return forbidden;

        return await ForCallerAsync(id, _preview.StartServiceAsync(id, service, request, startDependencies: false, HttpContext.RequestAborted));
    }

    [HttpPost("workitems/{id}/preview/services/{service}/stop")]
    [NeedsNoClaim("a preview runs from the worktree on this ILD and leaves the item as it is")]
    public async Task<IActionResult> StopPreviewService(string id, string service)
    {
        if (await CallerMayActAsync(id) is { } forbidden)
            return forbidden;

        return await ForCallerAsync(id, _preview.StopServiceAsync(id, service));
    }

    [HttpGet("workitems/{id}/preview/services/{service}/config")]
    public async Task<IActionResult> GetPreviewServiceConfig(string id, string service)
    {
        if (await CallerMayReadAsync(id) is { } forbidden)
            return forbidden;

        return (await _preview.GetServiceConfigAsync(id, service)).ToActionResult();
    }

    [HttpPut("workitems/{id}/preview/services/{service}/config")]
    [NeedsNoClaim("a preview runs from the worktree on this ILD and leaves the item as it is")]
    public async Task<IActionResult> UpdatePreviewServiceConfig(string id, string service, [FromBody] WorktreePreviewServiceConfigUpdateRequest? request)
    {
        if (await CallerMayActAsync(id) is { } forbidden)
            return forbidden;

        return (await _preview.UpdateServiceConfigAsync(id, service, request)).ToActionResult();
    }

    [HttpGet("workitems/{id}/preview/logs")]
    public async Task<IActionResult> GetPreviewLog(string id, [FromQuery] string service)
    {
        if (await CallerMayReadAsync(id) is { } forbidden)
            return forbidden;

        return (await _preview.GetLogAsync(id, service)).ToActionResult();
    }
}
