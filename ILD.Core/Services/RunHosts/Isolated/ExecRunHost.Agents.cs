using System.Text.Json;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Core.Services.RunHosts.Tools;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.RunHosts.Isolated;

// A run's PATH is fixed when its pod or container is made. An agent it needs that was not installed then is added to the store later,
// and the run's agent launches find it in front of their PATH.
public abstract partial class ExecRunHost
{
    /// <summary>The agent installs ILD has under way, which a step that needs one of them waits for.</summary>
    public AgentInstallsUnderWay Installs { get; init; } = new();

    /// <summary>The longest a step waits for its agent: for ILD's install of it and then for the store's.</summary>
    internal TimeSpan AgentWaitLimit { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>Where the agents added to each run after it was made are kept: on ILD's side, as <see cref="ChatToolsRoot"/> is. Replaced in tests.</summary>
    internal Func<string> RunAgentsRoot { get; init; } = () => Path.Combine(ManagedAgentInstall.ResolveDataRoot(), "run-agents");

    private readonly Lock _runAgentsGate = new();

    /// <inheritdoc cref="IRunCommands.PrepareAgentAsync"/>
    public async Task PrepareAgentAsync(string workingDirectory, ManagedAgent agent, Func<Task>? onWaiting, CancellationToken ct = default)
    {
        if (!ToolchainSettings.Enabled || RunHolders.FromPath(workingDirectory, HostsChats) is not { IsOwnDisk: false } holder) return;
        var owner = holder.ToExecOwner();
        // A run that has its agent keeps that version. A chat's commands each take the agents ILD has then.
        if (!owner.Chat && (AgentsAddedTo(owner.Id).ContainsKey(agent.Key) || await HasOnPathAsync(owner, agent, ct))) return;

        using var limit = new CancellationTokenSource(AgentWaitLimit, Time);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        try
        {
            RunAgent? Installed() => Agents().FirstOrDefault(a => a.Agent.Key == agent.Key);
            var installed = Installed();
            if (installed is null && Installs.Covers(agent.Key))
            {
                if (onWaiting is not null) await onWaiting();
                await Installs.WaitAsync(agent.Key, either.Token);
            }
            installed ??= Installed();
            if (installed is null)
            {
                var notInstalled = $"{agent.DisplayName} is not installed. Install it under Settings → Tools, then retry.";
                throw new AgentUnavailableException(WhyNoAgent(agent, notInstalled) ?? notInstalled);
            }
            if (!owner.Chat) await AddToRunAsync(owner.Id, installed, either.Token);
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new AgentUnavailableException(
                $"{agent.DisplayName} was still not installed after waiting {AgentWaitLimit.TotalMinutes:0} minutes. Check it under Settings → Tools, then retry.");
        }
    }

    private static string AgentFolder(ManagedAgent agent) => $"{RunToolStore.Root}/agents/{agent.Key}/";

    private async Task<bool> HasOnPathAsync(ExecOwner owner, ManagedAgent agent, CancellationToken ct)
    {
        var path = await ExecAsync(owner, ["/bin/sh", "-c", "printf %s \"$PATH\""], null, null, ct);
        if (!path.Success)
            throw new InvalidOperationException($"could not read the PATH of the run's {Noun}: {path.StdErr.Trim()}");
        return path.StdOut.Split(':').Any(entry => entry.StartsWith(AgentFolder(agent), StringComparison.Ordinal));
    }

    private async Task AddToRunAsync(Guid run, RunAgent installed, CancellationToken ct)
    {
        var agent = installed.Agent;
        RunToolEnvironment zone;
        try
        {
            zone = await Toolchains.AddAgentAsync($"Run {run}", installed, ct);
        }
        catch (InvalidOperationException ex)
        {
            throw new AgentUnavailableException($"{agent.DisplayName} could not be installed for this run: {ex.Message}");
        }
        var folder = zone.Path.FirstOrDefault(p => p.StartsWith(AgentFolder(agent), StringComparison.Ordinal))
            ?? throw new AgentUnavailableException($"{agent.DisplayName} could not be installed for this run: the toolchain store gave no path for it.");
        // A run made without the agents' zone mounted cannot be given it.
        if (!(await RunScriptAsync(run, "[ -x \"$1\" ]", [$"{folder}/{agent.BinaryName}"], ct)).Success)
            throw new AgentUnavailableException($"This run cannot reach the store of agents, so {agent.DisplayName} cannot be added to it. Start a new run to use it.");

        lock (_runAgentsGate)
        {
            var added = AgentsAddedTo(run);
            added[agent.Key] = folder;
            Directory.CreateDirectory(RunAgentsRoot());
            var file = RunAgentsFile(run);
            File.WriteAllText(file + ".new", JsonSerializer.Serialize(added));
            File.Move(file + ".new", file, overwrite: true);
        }
    }

    private string RunAgentsFile(Guid run) => Path.Combine(RunAgentsRoot(), $"{run:N}.json");

    // By agent key, the store folder of each agent added to the run.
    private Dictionary<string, string> AgentsAddedTo(Guid run) => ReadAgents(RunAgentsFile(run));

    // Only a file that is not there means none: taken for none, one that cannot be read has its agents pruned or replaced.
    private static Dictionary<string, string> ReadAgents(string file)
    {
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(file)) ?? [];
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new InvalidOperationException($"could not read the agents added to a run from {file}: {ex.Message}", ex);
        }
    }

    private string WithAddedAgents(string pathPrefix, Guid run)
        => string.Join(':', AgentsAddedTo(run).Values.Prepend(pathPrefix).Where(entry => entry.Length > 0));

    private IEnumerable<string> AddedAgentPaths()
        => Directory.Exists(RunAgentsRoot()) ? Directory.EnumerateFiles(RunAgentsRoot(), "*.json").SelectMany(file => ReadAgents(file).Values) : [];

    private void ForgetAddedAgents(Guid run)
    {
        try { File.Delete(RunAgentsFile(run)); }
        catch (DirectoryNotFoundException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Logger?.LogWarning(ex, "Could not forget the agents added to run {Run}", run); }
    }
}
