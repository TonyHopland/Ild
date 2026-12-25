using System.Net.WebSockets;
using ILD.Core.Services;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Core.Services.Implementations.Executors;
using ILD.Core.Services.Implementations.Network;
using ILD.Core.Services.Implementations.PackageFeeds;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Core.Services.RunHosts;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores;
using ILD.Data.Stores.Interfaces;
using Porta.Pty;

namespace ILD.Api.Services;

/// <summary>What <b>Open agent</b> offers on a run.</summary>
/// <param name="UnavailableReason">Why no terminal opens on the run; null when one does.</param>
public sealed record AgentTerminalOptions(
    IReadOnlyList<AgentTerminalAgent> Agents, Guid? PreselectedAgentId, string? UnavailableReason = null);

/// <param name="UnavailableReason">Why the agent's CLI cannot be opened in a terminal; null when it can.</param>
/// <param name="Sessions">The sessions of the run it can continue; empty when there is none of its CLI.</param>
public sealed record AgentTerminalAgent(
    Guid Id, string Name, string Cli, string? UnavailableReason, IReadOnlyList<AgentTerminalSession> Sessions);

/// <param name="Kind"><see cref="RunSession"/> for a session the loop's steps ran on, <see cref="TerminalSession"/> for one only an agent terminal used.</param>
/// <param name="Name">What <see cref="AiSessionNames"/> calls it.</param>
/// <param name="LastAgent">The name of the agent it ran with last, by a step or in a terminal; null when that is not known.</param>
public sealed record AgentTerminalSession(string Id, string Kind, DateTime? UpdatedAt, string? Name, string? LastAgent)
{
    public const string RunSession = "run";
    public const string TerminalSession = "terminal";
}

/// <summary>
/// An agent's own CLI in a terminal of a parked run (ADR-0055): what a run's agent is launched with, held apart from the loop,
/// which may not advance the run until the terminal has closed.
/// </summary>
public sealed class AgentTerminalService(
    IServiceScopeFactory scopes,
    AgentTerminalHolds holds,
    IAiProviderConcurrencyTracker concurrency,
    IAiUsageLeases usageLeases,
    ILoopEngine engine,
    IRunShells host,
    IShutdownState shutdown,
    IMaintenanceState maintenance,
    ILogger<AgentTerminalService> logger,
    IEgressPolicy? egressPolicy = null)
{
    private static readonly TimeSpan SaveLimit = TimeSpan.FromMinutes(1);

    /// <summary>How often the session is saved while the terminal is open, so little is lost with ILD or the run's container.</summary>
    internal TimeSpan SaveInterval { get; init; } = TimeSpan.FromSeconds(30);

    public async Task<AgentTerminalOptions> GetOptionsAsync(LoopRun run, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var providers = sp.GetRequiredService<IProviderStore>();
        var registry = sp.GetRequiredService<IAgentAdapterRegistry>();
        var runs = sp.GetRequiredService<ILoopRunStore>();

        var runNodes = await runs.GetRunNodesWithNodeAsync(run.Id);
        var bindings = await runs.GetSessionBindingsAsync(run.Id);
        // The loop's sessions, the one it resumes first.
        var loopSessions = new[] { run.CurrentAiSessionId }
            .Concat(bindings.OrderByDescending(b => b.UpdatedAt ?? b.CreatedAt).Select(b => b.SessionId))
            .Concat(runNodes.Reverse().Select(n => n.AiSessionId))
            .OfType<string>().Where(id => id.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        var snapshots = await sp.GetRequiredService<IAdapterSessionSnapshotStore>().ListMetadataForRunAsync(run.Id, ct);
        var lastAgents = LastAgents(runNodes, await runs.GetAgentTerminalSessionsAsync(run.Id));

        var all = new List<AiAgent>();
        foreach (var provider in await providers.GetAllAiProvidersAsync())
            all.AddRange(await providers.GetAiAgentsOfProviderAsync(provider.Id));

        var sessionsOfProvider = new Dictionary<Guid, IReadOnlyList<AgentTerminalSession>>();
        var agents = new List<AgentTerminalAgent>();
        foreach (var agent in all.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase))
        {
            var type = agent.AiProvider!.Type;
            var cli = registry.GetTraits(type).DisplayName;
            IAgentAdapter adapter;
            try { adapter = registry.ResolveForProvider(agent.AiProvider)(); }
            catch (InvalidOperationException ex)
            {
                agents.Add(new(agent.Id, agent.Name, cli, ex.Message, []));
                continue;
            }
            var providerId = agent.AiProvider.Id;
            if (!sessionsOfProvider.ContainsKey(providerId))
                sessionsOfProvider[providerId] = await SessionsOfAsync(adapter, agent.AiProvider, run, loopSessions, snapshots,
                    id => AiSessionNames.Of(id, bindings, runNodes), id => lastAgents.GetValueOrDefault(id), ct);
            agents.Add(new(agent.Id, agent.Name, cli, null, sessionsOfProvider[providerId]));
        }

        var lastRan = await LastRanAsync(sp, run, runNodes, all);
        var preselected = new[] { lastRan, all.FirstOrDefault(a => a.IsDefault)?.Id }
            .FirstOrDefault(id => agents.Any(a => a.Id == id && a.UnavailableReason is null));
        return new AgentTerminalOptions(agents, preselected);
    }

    private static async Task<IReadOnlyList<AgentTerminalSession>> SessionsOfAsync(
        IAgentAdapter adapter, AiProvider provider, LoopRun run, IReadOnlyList<string> loopSessions, IReadOnlyList<SessionSnapshotMetadata> snapshots,
        Func<string, string?> nameOf, Func<string, string?> lastAgentOf, CancellationToken ct)
    {
        var saved = snapshots.Where(s => s.AdapterName == adapter.Name).ToList();
        var sessions = new List<AgentTerminalSession>();
        foreach (var id in loopSessions)
        {
            var snapshot = saved.FirstOrDefault(s => s.SessionId == id);
            // Only the CLI knows an unsaved session, and asking may start it: asked only while there is none to offer.
            if (snapshot is null && (sessions.Count > 0 || !await adapter.HasSessionAsync(provider, run.Id, run.WorktreePath!, id, ct)))
                continue;
            sessions.Add(new(id, AgentTerminalSession.RunSession, snapshot?.UpdatedAt ?? snapshot?.CreatedAt, nameOf(id), lastAgentOf(id)));
        }
        sessions.AddRange(saved
            .Where(s => !loopSessions.Contains(s.SessionId, StringComparer.Ordinal))
            .Select(s => new AgentTerminalSession(s.SessionId, AgentTerminalSession.TerminalSession, s.UpdatedAt ?? s.CreatedAt, null, lastAgentOf(s.SessionId))));
        return sessions;
    }

    // The newest run of each session decides, even when it names no agent: an older one would be a guess.
    private static Dictionary<string, string?> LastAgents(IReadOnlyList<LoopRunNode> runNodes, IReadOnlyList<AgentTerminalUsage> terminal)
        => runNodes
            .Where(n => n.AiSessionId is not null)
            .Select(n => (Session: n.AiSessionId!, At: n.CompletedAt ?? n.StartedAt ?? n.CreatedAt, Agent: n.AiProvider))
            .Concat(terminal.Select(u => (
                Session: u.SessionId,
                // A row without a time is from before terminals kept their agent for this: unknown, at the end of its day.
                At: u.RecordedAt ?? u.Day.AddDays(1).AddTicks(-1),
                Agent: u.RecordedAt is null ? null : u.AgentName)))
            .GroupBy(r => r.Session, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.MaxBy(r => r.At).Agent, StringComparer.Ordinal);

    // A step stamps its agent's name only once it succeeds, so one that did not is asked which agent its settings pick.
    private static async Task<Guid?> LastRanAsync(IServiceProvider sp, LoopRun run, IReadOnlyList<LoopRunNode> runNodes, IReadOnlyList<AiAgent> agents)
    {
        var nodes = (await sp.GetRequiredService<ILoopTemplateStore>().GetNodesForVersionAsync(run.LoopTemplateVersionId))
            .ToDictionary(n => n.Id);
        var last = runNodes.LastOrDefault(n => nodes.GetValueOrDefault(n.LoopNodeId)?.NodeType == NodeType.AI);
        if (last is null) return null;
        if (last.AiProvider is { } name) return agents.FirstOrDefault(a => a.Name == name)?.Id;
        if (await sp.GetRequiredService<IWorkItemManager>().GetWorkItemAsync(run.WorkItemId) is not { } workItem) return null;
        var agent = await AiNodeProviderResolver.AgentOfNodeAsync(
            sp.GetRequiredService<IProviderStore>(), nodes[last.LoopNodeId].Config, workItem.AiProviderOverride, workItem.AiProviderOverrideId);
        return agent?.Id;
    }

    /// <summary>
    /// Opens the agent in <paramref name="socket"/> and returns once the terminal has closed and everything it held is given up.
    /// </summary>
    /// <param name="sessionId">The session to continue; null for a new one.</param>
    public async Task RunAsync(
        WebSocket socket, Guid runId, Guid agentId, string? sessionId, int cols, int rows, CancellationToken aborted)
    {
        try
        {
            await OpenAsync(socket, runId, agentId, sessionId, Math.Clamp(cols, 20, 500), Math.Clamp(rows, 5, 200), aborted);
        }
        catch (AgentTerminalRefusedException ex)
        {
            await PtyWebSocketBridge.RefuseAsync(socket, ex.Message, aborted);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not open an agent terminal for run {RunId}", runId);
            await PtyWebSocketBridge.SendErrorAndCloseAsync(socket, $"Could not open the agent: {ex.Message}", aborted);
        }
    }

    private async Task OpenAsync(
        WebSocket socket, Guid runId, Guid agentId, string? sessionId, int cols, int rows, CancellationToken aborted)
    {
        if (shutdown.IsStopping || maintenance.IsActive)
            throw new AgentTerminalRefusedException("ILD is shutting down or under maintenance. Try again later.");

        // Declared first, so it is given up last: the run advances only once everything below has ended.
        using var hold = holds.TryOpen(runId)
            ?? throw new AgentTerminalRefusedException(
                holds.IsBeingRemoved(runId) ? "This run is being removed."
                : holds.IsOpen(runId) ? "An agent terminal is already open for this run."
                : "The run is being advanced right now. Try again in a moment.");
        // Read again now that the hold is taken: a restore raises its flag first and then looks for open terminals.
        if (maintenance.IsActive)
            throw new AgentTerminalRefusedException("ILD is under maintenance. Try again later.");
        using var preparing = CancellationTokenSource.CreateLinkedTokenSource(aborted, hold.Ending);
        var ct = preparing.Token;

        await using var scope = scopes.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var runs = sp.GetRequiredService<ILoopRunStore>();
        // Read again now that the run is held: it may have been resumed since the request was checked.
        var run = await runs.GetByIdAsync(runId) ?? throw new AgentTerminalRefusedException("The run no longer exists.");
        await runs.ReloadAsync(run);
        if (run.Status == LoopRunStatus.Running || (await engine.GetActiveRunIdsAsync()).Contains(runId))
            throw new AgentTerminalRefusedException("The agent opens once the run stops executing: it is parked, done or failed.");
        if (string.IsNullOrWhiteSpace(run.WorktreePath) || !await sp.GetRunFiles().DirectoryExistsAsync(run.WorktreePath, ct))
            throw new AgentTerminalRefusedException("The run has no worktree any more: it was cleaned up.");
        var workItem = await sp.GetRequiredService<IWorkItemManager>().GetWorkItemAsync(run.WorkItemId)
            ?? throw new AgentTerminalRefusedException("The run's work item no longer exists.");

        var providers = sp.GetRequiredService<IProviderStore>();
        var registry = sp.GetRequiredService<IAgentAdapterRegistry>();
        var picked = await providers.GetAiAgentByIdAsync(agentId)
            ?? throw new AgentTerminalRefusedException("That AI agent no longer exists.");
        using var launch = await AiAgentLaunch.BeginAsync(providers, usageLeases, picked, ct)
            ?? throw new AgentTerminalRefusedException($"AI agent '{picked.Name}' was deleted.");
        var agent = launch.Agent;
        var provider = AiAgentSettings.Merge(agent, registry.GetTraits(agent.AiProvider!.Type).ExtraCliArgs);
        var adapter = registry.ResolveForProvider(provider)();
        if (sessionId is not null && !await adapter.HasSessionAsync(provider, runId, run.WorktreePath!, sessionId, ct))
            throw new AgentTerminalRefusedException("The run has no such session of this CLI to continue.");

        var slot = AiSlot.For(agent);
        if (!concurrency.TryEnter(slot))
            throw new AgentTerminalRefusedException(
                $"AI agent '{agent.Name}' or its provider is at its parallel limit. Try again when a run using it has finished.");
        IssuedAgentToken? token = null;
        try
        {
            var packageFeeds = await sp.GetRequiredService<IPackageFeedResolver>().ResolveAsync(RunRepository.IdOf(run, workItem), ct);
            using var feeds = PackageFeedCredentialFiles.Materialize(packageFeeds.Feeds, run.Id.ToString("N"), logger);
            token = await sp.GetRequiredService<IAgentTokenService>().IssueAsync(AgentTokenSource.Run, runId, ct: ct);
            var session = sessionId ?? Guid.NewGuid().ToString();
            var context = new AgentExecutionContext(
                provider, string.Empty,
                new LoopRunContext(
                    run.Id, workItem.Id, workItem.Title, workItem.Description ?? string.Empty,
                    run.WorktreePath!, run.BranchName ?? string.Empty, new List<string>(), run.PreviousNodeOutput),
                0, ct,
                SessionId: session, IncomingSessionId: sessionId, ManageSession: true,
                Environment: feeds.Environment,
                AgentFiles: feeds.FilePath is null ? null : [feeds.FilePath],
                AgentApiToken: token.Token,
                NetworkMode: await egressPolicy.LaunchModeAsync(ct));

            await using var interactive = await adapter.OpenInteractiveAsync(context);
            ct.ThrowIfCancellationRequested();
            await BridgeAsync(socket, new OpenTerminal(runId, agent.Name, session, interactive), hold, cols, rows, aborted);
        }
        finally
        {
            // The slot first: it is only given back here, while a token a failing database keeps is revoked at the next start.
            concurrency.Exit(slot);
            if (token is not null)
                await sp.GetRequiredService<IAgentTokenService>().RevokeAsync(token.TokenId, CancellationToken.None);
        }
    }

    /// <summary>One opening of an agent's CLI: what its usage is recorded for.</summary>
    private sealed record OpenTerminal(Guid RunId, string AgentName, string SessionId, InteractiveAgent Agent)
    {
        public Guid Id { get; } = Guid.NewGuid();
        public DateTime At { get; } = DateTime.UtcNow;
    }

    private async Task BridgeAsync(
        WebSocket socket, OpenTerminal opened, AgentTerminalHolds.Terminal hold, int cols, int rows, CancellationToken aborted)
    {
        var interactive = opened.Agent;
        AgentTerminal? terminal = null;
        CancellationTokenRegistration ending = default;
        using var closed = new CancellationTokenSource();
        var saving = SaveWhileOpenAsync(opened, closed.Token);
        try
        {
            var options = new PtyOptions { Name = "ild-agent", App = interactive.Command.Start.FileName, Cols = cols, Rows = rows };
            await PtyWebSocketBridge.RunAsync(
                socket, options, logger, aborted, reportExit: true,
                // The exit code a shell gives for a command it did not find.
                exitHint: code => code == 127 ? $"The CLI is not installed: {interactive.NotStartedHelp}" : null,
                spawn: async (planned, ct) =>
                {
                    using var spawning = CancellationTokenSource.CreateLinkedTokenSource(ct, hold.Ending);
                    try { terminal = await host.OpenAgentTerminalAsync(interactive.Command, cols, rows, spawning.Token); }
                    catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
                    {
                        throw new InvalidOperationException($"{ex.Message} {interactive.NotStartedHelp}", ex);
                    }
                    ending = hold.Ending.Register(() => _ = terminal.EndAsync());
                    await RecordAsync(opened, (runs, limit, _) => runs.RecordAgentTerminalSessionsAsync(
                        opened.RunId, opened.Id, opened.AgentName, [opened.SessionId], DateTime.UtcNow, limit));
                    return terminal.Pty;
                });
        }
        finally
        {
            ending.Dispose();
            closed.Cancel();
            await saving;
            if (terminal is not null)
            {
                try { await terminal.EndAsync(); }
                catch (Exception ex) { logger.LogWarning(ex, "Could not end an agent terminal: {Reason}", ex.Message); }
                await SaveAsync(opened);
            }
        }
    }

    private async Task SaveWhileOpenAsync(OpenTerminal opened, CancellationToken closed)
    {
        using var timer = new PeriodicTimer(SaveInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(closed))
                await SaveAsync(opened);
        }
        catch (OperationCanceledException) { }
    }

    // Records what was used along with the sessions, so as little of it is lost as of them.
    private async Task SaveAsync(OpenTerminal opened)
    {
        using var limit = new CancellationTokenSource(SaveLimit);
        var used = await opened.Agent.SaveSessionsAsync(limit.Token);
        await RecordAsync(opened, async (runs, recording, sp) =>
        {
            // A CLI may choose its own session id: what it saved since the opening ran with this agent.
            var saved = await sp.GetRequiredService<IAdapterSessionSnapshotStore>().ListMetadataForRunAsync(opened.RunId, recording);
            var sessions = saved.Where(s => (s.UpdatedAt ?? s.CreatedAt) >= opened.At).Select(s => s.SessionId).Distinct(StringComparer.Ordinal).ToList();
            var now = DateTime.UtcNow;
            await runs.RecordAgentTerminalSessionsAsync(opened.RunId, opened.Id, opened.AgentName, sessions, now, recording);
            if (used.Count > 0)
                await runs.RecordAgentTerminalUsageAsync(
                    opened.RunId, opened.Id, opened.AgentName, used.Select(u => (u.SessionId, u.Used)).ToList(), now, recording);
        });
    }

    // A record that cannot be written is logged: it never ends the terminal.
    private async Task RecordAsync(OpenTerminal opened, Func<ILoopRunStore, CancellationToken, IServiceProvider, Task> record)
    {
        try
        {
            // Its own limit, as a save may have used up the other.
            using var recording = new CancellationTokenSource(SaveLimit);
            await using var scope = scopes.CreateAsyncScope();
            await record(scope.ServiceProvider.GetRequiredService<ILoopRunStore>(), recording.Token, scope.ServiceProvider);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not record what run {RunId}'s agent terminal ran: {Reason}", opened.RunId, ex.Message);
        }
    }
}
