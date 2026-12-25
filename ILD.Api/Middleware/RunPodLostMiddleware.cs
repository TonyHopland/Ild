using ILD.Core.Services.RunHosts;

namespace ILD.Api.Middleware;

/// <summary>
/// Answers a request that failed because the run's pod or container no longer exists with 409 and what to do, instead of a 500 or a raw status
/// from the cluster. The preview, the worktree tools and the chat's reads of a run's worktree all reach the pod, so all of them are answered here: a person is pointed at the
/// Restore pod button, an agent is told to retry the node.
/// </summary>
public sealed class RunPodLostMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (Exception ex) when (!context.Response.HasStarted && RunPodLostException.In(ex) is { } lost)
        {
            context.Response.Clear();
            context.Response.StatusCode = StatusCodes.Status409Conflict;
            await context.Response.WriteAsJsonAsync(new RunPodLostResponse(context.Request.Path.StartsWithSegments("/api/v1/agent") ? lost.Message : RunTermination.InTab(lost.Message)));
        }
    }
}
