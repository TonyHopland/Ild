using System.Net.WebSockets;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Core.Services.Implementations.ModelGateway;
using ILD.Core.Services.Implementations.Network;
using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;
using ILD.Core.Services.RunHosts;
using ILD.Core.Services.RunHosts.Tools;
using ILD.Core.Services.RunHosts.Local;
using Porta.Pty;

namespace ILD.Api.Services;

/// <summary>
/// Runs an AI provider's interactive TUI in a PTY rooted at a fresh scratch
/// directory. Hands the WebSocket↔PTY transport off to
/// <see cref="PtyWebSocketBridge"/>; this class just resolves the binary
/// from the provider config and manages the scratch dir lifecycle.
/// </summary>
public sealed class InteractiveProviderSessionService
{
    private readonly ILogger<InteractiveProviderSessionService> _logger;
    private readonly IEgressPolicy? _egressPolicy;
    private readonly IManagedAgentUsage? _usage;
    private readonly IServiceScopeFactory? _scopes;
    private readonly IRunShells _host;
    private readonly ISignInTerminalHost? _signIn;
    private readonly ILocalTerminalCommands _terminalCommands;
    private readonly SignInTerminalHolds _holds;
    private readonly IMaintenanceState _maintenance;

    public InteractiveProviderSessionService(
        ILogger<InteractiveProviderSessionService> logger,
        IEgressPolicy? egressPolicy = null,
        IManagedAgentUsage? usage = null,
        IServiceScopeFactory? scopes = null,
        IRunShells? host = null,
        ISignInTerminalHost? signIn = null,
        ILocalTerminalCommands? terminalCommands = null,
        SignInTerminalHolds? holds = null,
        IMaintenanceState? maintenance = null)
    {
        _holds = holds ?? new SignInTerminalHolds();
        _maintenance = maintenance ?? MaintenanceState.Never;
        _host = host ?? LocalRunHost.Shared;
        _signIn = signIn;
        _terminalCommands = terminalCommands ?? LocalRunHost.Shared;
        _logger = logger;
        _egressPolicy = egressPolicy;
        _usage = usage;
        _scopes = scopes;
    }

    /// <summary>Where ILD's agent installs are. Replaced in tests.</summary>
    internal string DataRoot { get; init; } = ManagedAgentInstall.ResolveDataRoot();

    /// <summary>Where the logins are kept: ILD's own home. Replaced in tests.</summary>
    internal string? StoreHome { get; init; }

    public async Task RunAsync(
        WebSocket socket,
        AiProvider provider,
        int initialCols,
        int initialRows,
        CancellationToken cancellationToken)
    {
        // Held until the logins are kept. A restore raises its flag first and then looks for open terminals.
        using var hold = _holds.Open();
        if (_maintenance.IsActive)
        {
            await PtyWebSocketBridge.RefuseAsync(socket, "ILD is under maintenance. Try again later.", cancellationToken);
            return;
        }

        // Taken before the launch command is resolved, so an update cannot swap the
        // install between resolving the path and starting the process.
        using var lease = _usage?.Acquire(provider.Type);
        var binaryPath = ResolveBinaryPath(provider);
        if (string.IsNullOrWhiteSpace(binaryPath))
        {
            await PtyWebSocketBridge.SendErrorAndCloseAsync(
                socket, LaunchRefusal.CustomCliPath(provider.Name), cancellationToken);
            return;
        }

        // With the container run host the CLI runs in a short-lived container of its own, with the agent from the toolchain store.
        if (_signIn is not null)
        {
            await RunInContainerAsync(socket, provider, binaryPath, _signIn, initialCols, initialRows, cancellationToken);
            return;
        }

        // Coding agents are no longer baked into the image. If the resolved
        // command doesn't exist (no /data install yet, not on PATH), spawning
        // would fail with an opaque error — surface an actionable one instead.
        if (!CommandResolves(binaryPath))
        {
            await PtyWebSocketBridge.SendErrorAndCloseAsync(
                socket, BuildUnavailableMessage(provider, binaryPath), cancellationToken);
            return;
        }

        var sessionId = Guid.NewGuid();
        var sessionRoot = AgentIsolation.CreateScratchDirectory("ild-sessions", sessionId.ToString("N"));

        try
        {
            // The command carries the environment an agent launch gets (the egress proxy);
            // applying it is not optional.
            // Only the user's extra arguments: the terminal is for logging in and for
            // checking that the CLI accepts them, not a run, so none of a run's flags.
            var (extraArgs, notice) = ResolveExtraArgs(provider);
            // The CLI runs in a home of its own, thrown away afterwards: what it writes there is
            // the agent's to write, so the logins it makes are imported into the credential store
            // by ILD when the terminal closes, rather than written into the store by the agent
            // (ADR-0031). A Claude terminal makes the long-lived token that the gateway uses.
            var throwawayHome = Path.Combine(sessionRoot, "home");
            await _host.CreateDirectoryAsync(throwawayHome, cancellationToken);
            var claudeToken = provider.Type == "claude-code" ? new SetupTokenCapture(Math.Clamp(initialCols, 20, 500)) : null;
            if (claudeToken is not null)
                extraArgs = ["setup-token"];
            if (notice is not null)
                await PtyWebSocketBridge.SendNoticeAsync(socket, notice, cancellationToken);
            var routed = _terminalCommands.RouteTerminalCommand(
                binaryPath, extraArgs, provider.Id, await _egressPolicy.LaunchModeAsync(cancellationToken));
            var environment = new Dictionary<string, string>(routed.Environment) { ["HOME"] = throwawayHome };
            if (provider.Type == "agy") environment[AgyAdapter.ForceFileTokenStorage] = "1";

            var options = new PtyOptions
            {
                Name = $"ild-{provider.Type}",
                Cols = Math.Clamp(initialCols, 20, 500),
                Rows = Math.Clamp(initialRows, 5, 200),
                Cwd = sessionRoot,
                App = routed.FileName,
                CommandLine = routed.Arguments.ToArray(),
                Environment = environment,
            };

            await PtyWebSocketBridge.RunAsync(
                socket, options, _logger, cancellationToken, reportExit: true,
                onOutput: claudeToken is null ? null : claudeToken.Feed, host: _host);
            await KeepLoginsAsync(
                provider, (home, ct) => CredentialImport.ImportAsync(throwawayHome, home, _logger, ct), claudeToken?.Token);
        }
        finally
        {
            // The TUI could write anything here: a link it planted is unlinked rather than followed.
            try { await _host.DeleteAsync([sessionRoot], CancellationToken.None); } catch { }
        }
    }

    /// <summary>
    /// Runs the login in a short-lived container that nothing else uses, since it writes the credentials the model gateway
    /// keeps from agents. What it wrote is read out of the container when the CLI exits, and the container is removed.
    /// </summary>
    private async Task RunInContainerAsync(
        WebSocket socket, AiProvider provider, string binaryPath, ISignInTerminalHost signIn, int initialCols, int initialRows, CancellationToken cancellationToken)
    {
        // A path on ILD's machine is not one in the container or pod, which has the managed CLI from the store.
        if (AiProviderConfig.Parse(provider.Config).BinaryPath is not null)
        {
            await PtyWebSocketBridge.SendErrorAndCloseAsync(
                socket, LaunchRefusal.CustomCliPath(provider.Name), cancellationToken);
            return;
        }

        var managed = ManagedAgentCatalog.Find(provider.Type);
        if (managed is not null && signIn.AgentsFromStore
            && RunAgent.Installed(DataRoot).All(a => a.Agent.Key != managed.Key))
        {
            await PtyWebSocketBridge.SendErrorAndCloseAsync(socket, BuildUnavailableMessage(provider, binaryPath), cancellationToken);
            return;
        }

        var (extraArgs, notice) = ResolveExtraArgs(provider);
        var cols = Math.Clamp(initialCols, 20, 500);
        var rows = Math.Clamp(initialRows, 5, 200);
        var claudeToken = provider.Type == "claude-code" ? new SetupTokenCapture(cols) : null;
        if (claudeToken is not null)
            extraArgs = ["setup-token"];
        if (notice is not null)
            await PtyWebSocketBridge.SendNoticeAsync(socket, notice, cancellationToken);
        await PtyWebSocketBridge.SendNoticeAsync(socket, "Starting the sign-in container...", cancellationToken);

        SignInTerminal? terminal = null;
        try
        {
            var options = new PtyOptions { Name = $"ild-{provider.Type}", Cols = cols, Rows = rows, App = binaryPath, CommandLine = extraArgs.ToArray() };
            await PtyWebSocketBridge.RunAsync(
                socket, options, _logger, cancellationToken, reportExit: true,
                spawn: async (_, token) =>
                {
                    terminal = await signIn.OpenSignInAsync(managed, binaryPath, extraArgs, cols, rows, token);
                    return terminal.Pty;
                },
                onOutput: claudeToken is null ? null : claudeToken.Feed, host: _host);
            if (terminal is not null)
                await KeepLoginsAsync(
                    provider, (home, ct) => CredentialImport.ImportAsync(terminal.ReadLoginAsync, home, _logger, ct), claudeToken?.Token);
        }
        finally
        {
            if (terminal is not null)
            {
                try { await terminal.DisposeAsync(); }
                catch (Exception ex) { _logger.LogWarning(ex, "Could not remove the sign-in container of {ProviderName}: {Reason}", provider.Name, ex.Message); }
            }
        }
    }

    /// <summary>
    /// What the terminal made, kept where only ILD can read it: the logins it wrote go into the credential
    /// store, and a long-lived Claude token it printed is saved, encrypted, on the provider.
    /// </summary>
    private async Task KeepLoginsAsync(
        AiProvider provider, Func<string, CancellationToken, Task<IReadOnlyList<string>>> importLogins, string? claudeToken)
    {
        try
        {
            var home = StoreHome ?? Environment.GetEnvironmentVariable("HOME");
            if (!string.IsNullOrEmpty(home))
                await importLogins(home, CancellationToken.None);

            if (claudeToken is not null && _scopes is not null)
            {
                await using var scope = _scopes.CreateAsyncScope();
                var store = scope.ServiceProvider.GetRequiredService<IProviderStore>();
                if (await store.GetAiProviderByIdAsync(provider.Id) is { } current)
                {
                    current.ApiKey = claudeToken;
                    await store.UpdateAiProviderAsync(current);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not keep what the {ProviderName} terminal produced: {Reason}", provider.Name, ex.Message);
        }
    }

    /// <summary>
    /// The extra CLI arguments saved on <paramref name="provider"/>, and the line to
    /// show above the terminal about them: what it was launched with, or that a
    /// value which does not split was ignored. No arguments, no line.
    /// </summary>
    private (IReadOnlyList<string> Tokens, string? Notice) ResolveExtraArgs(AiProvider provider)
    {
        var (tokens, error) = ExtraCliArgs.Tokenize(AiProviderConfig.Parse(provider.Config).ExtraArgs);
        if (error is not null)
        {
            _logger.LogWarning(
                "Opening the terminal of AI provider {ProviderName} ({ProviderId}) without its extra CLI arguments: {Error}",
                provider.Name, provider.Id, error);
            return (tokens, $"Extra CLI arguments ignored: {error} Fix them under Settings → AI Providers.");
        }
        return (tokens, tokens.Count == 0 ? null : "Launched with: " + ExtraCliArgs.Format(tokens));
    }

    /// <summary>
    /// Maps an AiProvider <c>Type</c> to the binary name shipped by its
    /// vendor's CLI. For most adapters the type matches the binary name
    /// (<c>opencode</c>, <c>pi</c>), but <c>claude-code</c> ships as
    /// <c>claude</c>.
    /// </summary>
    private static string DefaultBinaryForType(string? providerType)
    {
        if (string.IsNullOrWhiteSpace(providerType))
            return string.Empty;

        return providerType.ToLowerInvariant() switch
        {
            "claude-code" => "claude",
            var other => other,
        };
    }

    /// <summary>
    /// Resolve the CLI to launch for the interactive terminal. An explicit
    /// <c>binaryPath</c> in the provider config wins; otherwise a managed agent
    /// (pi, opencode, claude-code) prefers its <c>/data</c> install — falling
    /// back to the bare command on PATH — exactly as the loop adapters resolve
    /// it via <see cref="ManagedAgentInstall.ResolveCommand(ManagedAgent, string)"/>.
    /// Without this the terminal would ignore the install the user just made on
    /// Settings → Tools and try a binary that is no longer baked into the image.
    /// </summary>
    public static string ResolveLaunchCommand(AiProvider provider, string dataRoot)
    {
        var config = AiProviderConfig.Parse(provider.Config);
        var fallback = ManagedAgentCatalog.Find(provider.Type) is { } agent
            ? ManagedAgentInstall.ResolveCommand(agent, dataRoot)
            : DefaultBinaryForType(provider.Type);
        return config.BinaryPathOr(fallback);
    }

    private static string ResolveBinaryPath(AiProvider provider)
        => ResolveLaunchCommand(provider, ManagedAgentInstall.ResolveDataRoot());

    /// <summary>
    /// Actionable message shown in the terminal when the resolved CLI can't be
    /// launched: for a managed agent without a custom CLI path point the user at
    /// Settings → Tools; otherwise flag the path.
    /// </summary>
    public static string BuildUnavailableMessage(AiProvider provider, string binaryPath)
        => ManagedAgentCatalog.Find(provider.Type) is { } managed && AiProviderConfig.Parse(provider.Config).BinaryPath is null
            ? $"{managed.DisplayName} isn't installed. Install it under Settings → Tools, then try again."
            : $"'{binaryPath}' was not found. {LaunchRefusal.CustomCliPath(provider.Name)}";

    /// <summary>
    /// True when <paramref name="command"/> can actually be launched: an explicit
    /// path must exist, a bare command must be found on <c>PATH</c>.
    /// </summary>
    internal static bool CommandResolves(string command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return false;

        if (command.Contains(Path.DirectorySeparatorChar) || command.Contains(Path.AltDirectorySeparatorChar))
            return File.Exists(command);

        var pathVar = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathVar))
            return false;

        foreach (var dir in pathVar.Split(Path.PathSeparator))
        {
            if (!string.IsNullOrWhiteSpace(dir) && File.Exists(Path.Combine(dir, command)))
                return true;
        }
        return false;
    }
}
