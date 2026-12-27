using ILD.Core.Services.Remote;

namespace ILD.Api.Middleware;

/// <summary>
/// Answers a request that tried to change a work item another ILD holds with 409 and who holds it, one that named a branch
/// another claimed item works on with 409, and one the WorkItem server could not be asked about with 503. Nothing was changed in either case.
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
            await AnswerAsync(context, StatusCodes.Status409Conflict, new { error = claimed.Message, claimedBy = claimed.ClaimedBy });
        }
        catch (WorkItemBranchInUseException inUse) when (!context.Response.HasStarted)
        {
            await AnswerAsync(context, StatusCodes.Status409Conflict, new { error = inUse.Message, refusal = RemoteTransitionResponse.BranchInUse });
        }
        catch (WorkItemServerNoAnswerException noAnswer) when (!context.Response.HasStarted)
        {
            await AnswerAsync(context, StatusCodes.Status503ServiceUnavailable, new { error = noAnswer.Message });
        }
    }

    private static Task AnswerAsync<T>(HttpContext context, int status, T body)
    {
        context.Response.Clear();
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(body);
    }
}
