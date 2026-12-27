using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Data.Stores.Interfaces;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Routing;

namespace ILD.Api.Filters;

/// <summary>
/// The WorkItem server is asked first, and only then does an ILD act (ADR-0059): every route that writes on a work item
/// or a run, whoever calls it, runs only while no other ILD holds the item. A route is guarded unless
/// <see cref="NeedsNoClaimAttribute"/> says why it need not be, so a new one cannot be forgotten.
/// </summary>
public sealed class WorkItemClaimFilter(IWorkItemClaims claims, ILoopRunStore runs) : IAsyncActionFilter
{
    private enum Names { Nothing, AWorkItem, ARun }

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        await RequireAsync(context, context.HttpContext.RequestAborted);
        await next();
    }

    private async Task RequireAsync(ActionExecutingContext context, CancellationToken ct)
    {
        var named = NamedBy(context);
        var free = context.ActionDescriptor.EndpointMetadata.OfType<NeedsNoClaimAttribute>().FirstOrDefault();
        if (named == Names.Nothing || free is { OnlyForAnEndedRun: false }) return;

        var id = context.RouteData.Values["id"]?.ToString() ?? string.Empty;
        if (named == Names.AWorkItem)
            await claims.RequireUnlessGoneAsync(id, runId: null, ct);
        else if (Guid.TryParse(id, out var runId) && await runs.GetByIdAsync(runId) is { } run
            && !(free is not null && RunCleanup.IsFinished(run)))
            await claims.RequireUnlessGoneAsync(run.WorkItemId, run.Id, ct);
    }

    private static Names NamedBy(ActionExecutingContext context)
    {
        var action = context.ActionDescriptor;
        if (action.EndpointMetadata.OfType<HttpMethodAttribute>().All(m => m.HttpMethods.All(HttpMethods.IsGet))) return Names.Nothing;
        var route = action.AttributeRouteInfo?.Template ?? string.Empty;
        return route.Contains("/workitems/{id}", StringComparison.OrdinalIgnoreCase) ? Names.AWorkItem
            : route.Contains("/loopruns/{id}", StringComparison.OrdinalIgnoreCase) ? Names.ARun
            : Names.Nothing;
    }
}

/// <summary>A write on a work item or a run that <see cref="WorkItemClaimFilter"/> lets through whichever ILD holds the item.</summary>
/// <param name="because">Why another ILD cannot be disturbed by it.</param>
[AttributeUsage(AttributeTargets.Method)]
public sealed class NeedsNoClaimAttribute(string because) : Attribute
{
    public string Because { get; } = because;

    /// <summary>True when that holds only once the run has ended.</summary>
    public bool OnlyForAnEndedRun { get; init; }
}
