using ILD.Core.Services.Implementations.Adapters;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts;
using ILD.Data.DTOs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations.Checks;

/// <summary>
/// What a run's agent launches are given so that the test commands the agent types out of habit go through the check cache
/// (ADR-0045): the shim in front of the toolchains on its <c>PATH</c>, and a count of the commands that got past it.
/// </summary>
internal sealed class AgentCheckShim
{
    private readonly CheckShimFiles.Written? _files;

    private AgentCheckShim(CheckShimBypasses bypasses, CheckShimFiles.Written? files)
    {
        Bypasses = bypasses;
        _files = files;
    }

    /// <summary>Counts the check commands the agent ran past the shim.</summary>
    public CheckShimBypasses Bypasses { get; }

    /// <summary>
    /// The shim for a run's execution, or null for a chat or a repository that defines no checks. Without an alias, or a native
    /// MCP server to start the wrappers with, or an agent API token, there are no wrappers; the bypasses are still counted.
    /// </summary>
    public static async Task<AgentCheckShim?> PrepareAsync(
        IServiceScopeFactory? scopes, AgentExecutionContext ctx, IProcessEnvironment environment, ILogger logger)
    {
        if (scopes is null || ctx.ChatSessionId is not null || string.IsNullOrWhiteSpace(ctx.RunContext.WorktreePath))
            return null;

        IReadOnlyDictionary<string, CheckConfig> checks;
        try
        {
            using var scope = scopes.CreateScope();
            checks = await new PreviewConfigLoader(scope.ServiceProvider.GetRunFiles()).LoadChecksAsync(ctx.RunContext.WorktreePath, ctx.Cancel);
        }
        catch (Exception ex) when (ex is CheckUnavailableException or IOException or UnauthorizedAccessException || RunChecks.IsRunUnreachable(ex))
        {
            logger.LogWarning(ex, "Could not read the checks of run {RunId}, so its commands are not routed through the check cache: {Reason}", ctx.RunContext.LoopRunId, ex.Message);
            return null;
        }
        if (checks.Count == 0)
            return null;

        var variables = IldMcpServer.BuildEnvironment(ctx.RunContext, environment: environment);
        var launcher = IldMcpServer.ResolveServerDll(environment) is { } dll ? IldMcpServer.LaunchFor(dll).Command : null;
        // A launcher found through PATH would find the wrappers there, and start itself.
        if (launcher is null || !Path.IsPathRooted(launcher) || OperatingSystem.IsWindows()
            || variables.GetValueOrDefault("ILD_API_TOKEN") is not string { Length: > 0 } token)
            return new AgentCheckShim(new CheckShimBypasses(checks.Values, []), null);

        var files = CheckShimFiles.TryWrite(
            ctx.RunContext.LoopRunId, ctx.RunContext.WorktreePath, checks, (string)variables["ILD_API_URL"]!, token, launcher, logger, environment);
        return new AgentCheckShim(new CheckShimBypasses(checks.Values, files?.Programs ?? []), files);
    }

    /// <summary><paramref name="ctx"/> with the wrappers' directory first on the <c>PATH</c> of every launch, the files declared, and the shell commands counted.</summary>
    public AgentExecutionContext Apply(AgentExecutionContext ctx)
    {
        ctx = ctx with { ProgressCallback = Bypasses.Observe(ctx.ProgressCallback) };
        if (_files is null)
            return ctx;

        var environment = new Dictionary<string, string>(ctx.Environment ?? new Dictionary<string, string>(), StringComparer.Ordinal);
        environment["PATH"] = environment.TryGetValue("PATH", out var path) && path.Length > 0
            ? $"{_files.Directory}{Path.PathSeparator}{path}"
            : _files.Directory;
        return ctx with
        {
            Environment = environment,
            AgentFiles = [.. ctx.AgentFiles ?? [], .. _files.Files],
            AgentExecutables = [.. ctx.AgentExecutables ?? [], .. _files.Executables],
        };
    }

    /// <summary><paramref name="result"/> with the commands counted since the start in its usage.</summary>
    public NodeExecutionResult Count(NodeExecutionResult result)
        => result.Success
            ? result with { Usage = (result.Usage ?? new TokenUsage(0, 0, null)) with { CheckShimBypasses = Bypasses.Count } }
            : result;
}
