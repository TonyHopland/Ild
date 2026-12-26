using ILD.Core.Services.Remote;

namespace ILD.Api.Middleware;

/// <summary>
/// Answers a request that tried to change a work item another ILD holds with 409 and who holds it. The WorkItem server
/// refuses each such write itself, so nothing was changed there.
/// </summary>
public sealed class WorkItemClaimedMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (WorkItemClaimedException claimed) when (!context.Response.HasStarted)
        {
            context.Response.Clear();
            context.Response.StatusCode = StatusCodes.Status409Conflict;
            await context.Response.WriteAsJsonAsync(new { error = claimed.Message, claimedBy = claimed.ClaimedBy });
        }
    }
}
