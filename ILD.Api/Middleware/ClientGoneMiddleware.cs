namespace ILD.Api.Middleware;

/// <summary>
/// Ends a request whose work was cancelled because its client went away with 499, so that it is not logged as a failed one.
/// </summary>
public sealed class ClientGoneMiddleware(RequestDelegate next)
{
    private static readonly object ClientGone = new();

    public static bool Ended(HttpContext context) => context.Items.ContainsKey(ClientGone);

    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
        }
        // Not compared with the exception's token, which is a linked one as often as not. HttpClient puts a TimeoutException inside its own timeouts.
        catch (OperationCanceledException ex) when (context.RequestAborted.IsCancellationRequested && ex.InnerException is not TimeoutException)
        {
            context.Items[ClientGone] = true;
            if (!context.Response.HasStarted)
                context.Response.StatusCode = StatusCodes.Status499ClientClosedRequest;
        }
    }
}
