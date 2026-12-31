using ILD.Api.Authentication;
using ILD.Core.Services.Implementations;

namespace ILD.Api.Middleware;

/// <summary>
/// A session is checked when a request arrives, so what stays open afterwards, a socket or a hub connection,
/// is aborted when its session is signed out.
/// </summary>
public sealed class SessionConnectionMiddleware(RequestDelegate next, SessionConnections connections)
{
    public async Task InvokeAsync(HttpContext context)
    {
        if ((!context.WebSockets.IsWebSocketRequest && !context.Request.Path.StartsWithSegments("/hubs"))
            || !Guid.TryParse(context.User.FindFirst(IldAuthentication.UserSessionIdClaim)?.Value, out var sessionId))
        {
            await next(context);
            return;
        }

        await using var registration = connections.Register(sessionId, context.Abort);
        await next(context);
    }
}
