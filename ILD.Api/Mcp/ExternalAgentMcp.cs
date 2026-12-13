using System.Net;
using ILD.Api.Authentication;
using ILD.Api.Middleware;
using ILD.Api.Services;
using ILD.Core.Services.Interfaces;
using ILD.Data.Enums;
using ILD.McpServer;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

namespace ILD.Api.Mcp;

/// <summary>
/// The Streamable-HTTP MCP endpoint external agents use (ADR-0037). It serves the same tool classes
/// ILD's own agents get over stdio, minus those that need a run or a chat. A tool call reaches the
/// agent API by looping back to this process with the caller's own bearer token, so every rule the REST
/// surface enforces — ownership, read-only grants, proposals, rate limit, audit — applies unchanged.
/// The transport is stateless: each request authenticates on its own, so a revoked grant stops at once.
/// </summary>
public static class ExternalAgentMcp
{
    public const string Path = "/mcp";
    public const string LoopbackClient = "ild-mcp-loopback";
    public const string LoopbackUrlSetting = "Mcp:LoopbackUrl";

    public static IServiceCollection AddIldMcpEndpoint(this IServiceCollection services)
    {
        services.AddHttpContextAccessor();
        // Longer than the longest workitems/changes wait, so the loopback call never gives up before the API answers.
        services.AddHttpClient(LoopbackClient, client => client.Timeout = TimeSpan.FromSeconds(WorkItemChangeWatcher.MaxWaitSeconds + 60));
        services.AddScoped(sp =>
        {
            var context = sp.GetRequiredService<IHttpContextAccessor>().HttpContext
                ?? throw new InvalidOperationException("The MCP tools run inside an HTTP request.");
            var token = BearerToken(context.Request);
            var apiUrl = LoopbackUrl(sp);
            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(LoopbackClient);
            http.BaseAddress = new Uri(apiUrl.TrimEnd('/') + "/");
            http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            http.DefaultRequestHeaders.Add(ExternalAgentAuditMiddleware.ViaHeader, ExternalAgentAuditMiddleware.ViaMcp);
            return new IldClient(http, new IldClientOptions(apiUrl, token, LoopRunId: null, ConcealApiUrl: true));
        });

        services.AddMcpServer(options =>
            {
                options.ServerInfo = new() { Name = "ild", Version = typeof(ExternalAgentMcp).Assembly.GetName().Version?.ToString() ?? "0" };
            })
            .WithHttpTransport(options => options.Stateless = true)
            .WithRequestFilters(filters => filters.AddListToolsFilter(next => async (context, ct) =>
            {
                var listed = await next(context, ct);
                if (!await GrantMayControlAsync(context))
                    listed.Tools = listed.Tools.Where(t => !ExternalAgentTools.ControlToolNames.Contains(t.Name)).ToList();
                foreach (var tool in listed.Tools)
                {
                    if (ExternalAgentTools.HiddenParameters.TryGetValue(tool.Name, out var hidden))
                        tool.InputSchema = WithoutProperties(tool.InputSchema, hidden);
                }
                return listed;
            }))
            // Named: the unnamed call binds the generic WithTools<T>(target) overload, which registers no tool at all.
            .WithTools(toolTypes: [.. ExternalAgentTools.ToolTypes, .. ExternalAgentTools.ControlToolTypes]);
        return services;
    }

    public static IEndpointConventionBuilder MapIldMcpEndpoint(this IEndpointRouteBuilder endpoints)
    {
        // Stateless: there is no event stream to open and no session to end, so say so rather than let the
        // catch-all fallback answer these with a 403.
        endpoints.MapMethods(Path, ["GET", "DELETE"], (HttpContext context) =>
            {
                context.Response.Headers.Allow = "POST";
                return Results.StatusCode(StatusCodes.Status405MethodNotAllowed);
            })
            .RequireAuthorization(IldAuthentication.AgentSurfacePolicy);
        return endpoints.MapMcp(Path).RequireAuthorization(IldAuthentication.AgentSurfacePolicy);
    }

    /// <summary>Whether the grant holds any permission to control or answer runs, read from its row so a change shows in the next listing.</summary>
    private static async Task<bool> GrantMayControlAsync(ModelContextProtocol.Server.RequestContext<ModelContextProtocol.Protocol.ListToolsRequestParams> context)
    {
        if (!Guid.TryParse(context.User?.FindFirst(IldAuthentication.SessionIdClaim)?.Value, out var grantId)
            || context.Services?.GetService<IActorPolicy>() is not { } policy)
            return false;
        var caller = new AgentCaller(IsAgent: false, IsExternalAgent: true, SessionSource: "grant", SessionId: grantId, UserName: null);
        return await policy.PermissionsOfAsync(caller) is { } permissions
            && (permissions.ControlRuns != ActorPermissionState.Off || permissions.AnswerRuns != ActorPermissionState.Off);
    }

    private static System.Text.Json.JsonElement WithoutProperties(System.Text.Json.JsonElement schema, IReadOnlyList<string> names)
    {
        if (System.Text.Json.Nodes.JsonNode.Parse(schema.GetRawText()) is not System.Text.Json.Nodes.JsonObject root)
            return schema;
        foreach (var name in names)
        {
            (root["properties"] as System.Text.Json.Nodes.JsonObject)?.Remove(name);
            if (root["required"] is System.Text.Json.Nodes.JsonArray required)
            {
                for (var i = required.Count - 1; i >= 0; i--)
                {
                    if (required[i]?.GetValue<string>() == name) required.RemoveAt(i);
                }
            }
        }
        return System.Text.Json.JsonSerializer.SerializeToElement(root);
    }

    private static string BearerToken(HttpRequest request)
    {
        var header = request.Headers.Authorization.ToString();
        return header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header["Bearer ".Length..].Trim() : header.Trim();
    }

    /// <summary>
    /// Where this process answers: the configured <see cref="LoopbackUrlSetting"/>, else the first plain-HTTP
    /// address it listens on, with a wildcard host read as the loopback address.
    /// </summary>
    private static string LoopbackUrl(IServiceProvider services)
    {
        if (services.GetRequiredService<IConfiguration>()[LoopbackUrlSetting] is { Length: > 0 } configured)
            return configured;

        var addresses = services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses ?? [];
        var listening = addresses.FirstOrDefault(a => a.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("The API listens on no plain-HTTP address for the MCP tools to call back; set " + LoopbackUrlSetting + ".");
        var uri = new Uri(listening.Replace("://+", "://0.0.0.0").Replace("://*", "://0.0.0.0"));
        var host = uri.Host is "0.0.0.0" or "[::]" or "::" ? IPAddress.Loopback.ToString() : uri.Host;
        return $"http://{host}:{uri.Port}";
    }
}
