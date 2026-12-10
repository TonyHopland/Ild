using ILD.Core.Services.Implementations.Network;
using ILD.Core.Services.Implementations.PackageFeeds;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts;
using ILD.Core.Services.RunHosts.Local;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Diagnostics;

namespace ILD.Core.Services.Implementations.Executors;

/// <summary>
/// A command the agent can shape (a Cmd node, a check), ready to start in its run: owned by the run so killing the
/// run's commands ends it, launched in the run's own container, given the egress proxy and the repository's package
/// feed credentials. Dispose it once the command has ended; that removes the credential file.
/// </summary>
internal sealed class PreparedRunCommand : IDisposable
{
    private readonly PackageFeedEnvironment _feeds;

    private PreparedRunCommand(RunCommand command, PackageFeedEnvironment feeds)
    {
        Command = command;
        _feeds = feeds;
    }

    public RunCommand Command { get; }

    public static async Task<PreparedRunCommand> CreateAsync(
        IServiceProvider services, Guid runId, Guid? repositoryId, ProcessStartInfo start, ILogger? logger, CancellationToken ct,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var resolved = await services.GetRequiredService<IPackageFeedResolver>().ResolveAsync(repositoryId, ct);
        var feeds = PackageFeedCredentialFiles.Materialize(resolved.Feeds, runId.ToString("N"), logger);
        try
        {
            var mode = await services.GetService<IEgressPolicy>().LaunchModeAsync(ct);
            var command = RunCommand.Prepared(start, runId, CommandEnvironment.Of((environment ?? new Dictionary<string, string>()).Concat(feeds.Environment)), feeds.FilePath is null ? null : [feeds.FilePath], mode)
                with { RunIn = runId, EgressProxy = services.GetService<EgressCredentials>() is { } credentials ? AgentIsolation.LaunchProxy(credentials, mode, new LaunchScope(LaunchKind.Run, runId)) : null };
            return new PreparedRunCommand(command, feeds);
        }
        catch
        {
            feeds.Dispose();
            throw;
        }
    }

    public void Dispose() => _feeds.Dispose();
}
