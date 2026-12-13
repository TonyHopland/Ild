using ILD.McpServer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

if (args.Length > 0 && args[0] == McpServerLauncher.Flag)
    return McpServerLauncher.Run(args);

if (args.Length > 0 && args[0] == CheckShim.Flag)
{
    using var interrupted = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; interrupted.Cancel(); };
    return await new CheckShim().RunAsync(args, interrupted.Token);
}

await RunServerAsync(args);
return 0;

// Kept out of the top-level statements so that launcher and shim mode never load the host.
static async Task RunServerAsync(string[] args)
{
    // MCP servers communicate over stdio. All informational logging MUST go to
    // stderr or it will corrupt the JSON-RPC framing on stdout.
    var builder = Host.CreateApplicationBuilder(args);

    builder.Logging.ClearProviders();
    builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);

    var options = IldClientOptions.Resolve(Environment.GetEnvironmentVariable, Console.Error);
    builder.Services.AddSingleton(options);
    builder.Services.AddHttpClient<IldClient>((sp, c) =>
    {
        var opts = sp.GetRequiredService<IldClientOptions>();
        c.BaseAddress = new Uri(opts.ApiUrl.TrimEnd('/') + "/");
        if (!string.IsNullOrEmpty(opts.ApiToken))
            c.DefaultRequestHeaders.Add("Authorization", "Bearer " + opts.ApiToken);
    });

    builder.Services
        .AddMcpServer()
        .WithStdioServerTransport()
        .WithRequestFilters(filters => filters.AddListToolsFilter(next => async (context, ct) =>
        {
            var listed = await next(context, ct);
            listed.Tools = listed.Tools.Where(t => !ILD.McpServer.ExternalAgentTools.ChatControlOnlyToolNames.Contains(t.Name) && !ILD.McpServer.ExternalAgentTools.ControlToolNames.Contains(t.Name)
                || options.ChatControlGroups.Split(',').Contains(ILD.McpServer.ExternalAgentTools.GroupOf(t.Name))).ToList();
            return listed;
        }))
        // Not WithToolsFromAssembly: the run-only tools (they read the agent's disk) go to a run alone, and the control and follow tools are left out
        // unless this is a chat turn started with them (ADR-0039, ADR-0050). The filter above narrows them to the groups the turn lists. The listing
        // only; every call is checked against the chat's permissions when it is made.
        .WithTools(toolTypes: options.LoopRunId is { Length: > 0 } && string.IsNullOrEmpty(options.ChatSessionId)
            ? ILD.McpServer.ExternalAgentTools.RunToolTypes
            : ILD.McpServer.ExternalAgentTools.ChatToolTypes(options.ChatControlTools));

    await builder.Build().RunAsync();
}
