using System.Globalization;
using ILD.Api.Mcp;
using Microsoft.AspNetCore.Http.Features;

namespace ILD.Api.Middleware;

/// <summary>
/// Answers an API or MCP request whose body is over the server's own maximum with an error that says what the maximum is, where
/// the server would otherwise send a bare 413 that a tool cannot explain to the agent that made the call. The API's answer is
/// <c>{ error }</c>; the MCP endpoint's is a JSON-RPC error, which an MCP client raises with its message.
/// </summary>
public sealed class RequestTooLargeMiddleware(RequestDelegate next)
{
    private const int InvalidRequest = -32600;

    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge && !context.Response.HasStarted)
        {
            var isApi = context.Request.Path.StartsWithSegments("/api");
            var isMcp = context.Request.Path.StartsWithSegments(ExternalAgentMcp.Path);
            if (!isApi && !isMcp) throw;

            var message = Describe(context.Features.Get<IHttpMaxRequestBodySizeFeature>()?.MaxRequestBodySize);
            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            if (isMcp)
                await context.Response.WriteAsJsonAsync(new { jsonrpc = "2.0", id = (object?)null, error = new { code = InvalidRequest, message } });
            else
                await context.Response.WriteAsJsonAsync(new { error = message });
        }
    }

    internal static string Describe(long? limitBytes)
        => limitBytes is { } bytes
            ? $"The request is larger than the server accepts: at most {bytes.ToString("N0", CultureInfo.InvariantCulture)} bytes. Send less text."
            : "The request is larger than the server accepts. Send less text.";
}
