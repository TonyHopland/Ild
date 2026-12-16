using System.Globalization;
using Microsoft.AspNetCore.Http.Features;

namespace ILD.Api.Middleware;

/// <summary>
/// Answers an API request whose body is over the server's own maximum with a JSON <c>error</c> that says what the maximum is,
/// where the server would otherwise send a bare 413 that a tool cannot explain to the agent that made the call.
/// </summary>
public sealed class RequestTooLargeMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge
            && context.Request.Path.StartsWithSegments("/api") && !context.Response.HasStarted)
        {
            var limit = context.Features.Get<IHttpMaxRequestBodySizeFeature>()?.MaxRequestBodySize;
            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            await context.Response.WriteAsJsonAsync(new { error = Describe(limit) });
        }
    }

    internal static string Describe(long? limitBytes)
        => limitBytes is { } bytes
            ? $"The request is larger than the server accepts: at most {bytes.ToString("N0", CultureInfo.InvariantCulture)} bytes. Send less text."
            : "The request is larger than the server accepts. Send less text.";
}
