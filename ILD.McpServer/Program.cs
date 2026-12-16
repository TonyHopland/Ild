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

    var inRun = options.LoopRunId is { Length: > 0 } && string.IsNullOrEmpty(options.ChatSessionId);
    var groups = options.ToolGroups.Split(',', StringSplitOptions.RemoveEmptyEntries);
    builder.Services
        .AddMcpServer()
        .WithStdioServerTransport()
        // A run is listed its tools whatever the operator set. A chat is listed a tool only while the permission that decides it is not off,
        // since every call would be refused; the list only, every call is checked against the chat's permissions when it is made (ADR-0050).
        .WithRequestFilters(filters => filters.AddListToolsFilter(next => async (context, ct) =>
        {
            var listed = await next(context, ct);
            if (!inRun)
                listed.Tools = listed.Tools.Where(t => ILD.McpServer.ExternalAgentTools.IsListed(t.Name, groups)).ToList();
            return listed;
        }))
        // Not WithToolsFromAssembly: the run-only tools (they read the agent's disk) go to a run alone, and the actor's tools to a chat alone.
        .WithTools(toolTypes: inRun ? ILD.McpServer.ExternalAgentTools.RunToolTypes : ILD.McpServer.ExternalAgentTools.ChatToolTypes);

    await builder.Build().RunAsync();
}
