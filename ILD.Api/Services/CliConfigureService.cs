using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text.Json.Nodes;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Core.Services.Implementations.CliConfigure;
using ILD.Core.Services.Implementations.Files;
using ILD.Core.Services.Implementations.ModelGateway;
using ILD.Core.Services.Implementations.Network;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts;
using ILD.Core.Services.RunHosts.Local;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Enums;
using Porta.Pty;

namespace ILD.Api.Services;

/// <summary>
/// Opens a provider's own CLI in a throwaway home with its settings loaded, and holds what the CLI changed for review
/// (ADR-0056). Nothing is saved here.
/// </summary>
public sealed class CliConfigureService(
    ILogger<CliConfigureService> logger,
    IAgentAdapterRegistry registry,
    CliReviewStore reviews,
    IRunShells host,
    RunHostSelection terminals,
    IModelGatewayRegistry gateway,
    IHttpClientFactory http,
    IEgressPolicy? egressPolicy = null,
    IManagedAgentUsage? usage = null,
    GatewayTlsEndpoint? gatewayTls = null)
{
    /// <summary>How often the settings are read while the terminal is open, so they survive losing its container.</summary>
    internal TimeSpan SnapshotInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Where the logins are kept: ILD's own home. Replaced in tests.</summary>
    internal string? StoreHome { get; init; }

    /// <summary>
    /// Runs the CLI of <paramref name="provider"/> in <paramref name="socket"/> and returns once it has closed and the
    /// review of <paramref name="target"/> is held.
    /// </summary>
    /// <param name="target">The provider or agent the settings are saved to.</param>
    /// <param name="provider">The provider, or the agent merged over its provider.</param>
    public async Task RunAsync(WebSocket socket, CliTarget target, AiProvider provider, int cols, int rows, CancellationToken aborted)
    {
        var session = reviews.Begin(target);
        try
        {
            await ConfigureAsync(socket, target, session, provider, Math.Clamp(cols, 20, 500), Math.Clamp(rows, 5, 200), aborted);
        }
        catch (AgentTerminalRefusedException ex)
        {
            await PtyWebSocketBridge.RefuseAsync(socket, ex.Message, aborted);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not open the CLI of AI provider {ProviderName} to configure it", provider.Name);
            await PtyWebSocketBridge.SendErrorAndCloseAsync(socket, $"Could not open the CLI: {ex.Message}", aborted);
        }
        finally
        {
            reviews.Abandon(target, session);
        }
    }

    private async Task ConfigureAsync(
        WebSocket socket, CliTarget target, Guid session, AiProvider provider, int cols, int rows, CancellationToken aborted)
    {
        // Taken before the launch command is resolved, so an update cannot swap the install under it.
        using var lease = usage?.Acquire(provider.Type);
        var config = AiProviderConfig.Parse(provider.Config);
        var binary = InteractiveProviderSessionService.ResolveLaunchCommand(provider, ManagedAgentInstall.ResolveDataRoot());
        var signIn = terminals.SignIn;
        var managed = ManagedAgentCatalog.Find(provider.Type);
        if (signIn is null)
        {
            if (!InteractiveProviderSessionService.CommandResolves(binary))
                throw new AgentTerminalRefusedException(InteractiveProviderSessionService.BuildUnavailableMessage(provider, binary));
        }
        else if (config.BinaryPath is not null)
            throw new AgentTerminalRefusedException($"{provider.Name} has a custom binary path, which does not exist in the CLI's container or pod; clear the binary path to configure it with the managed CLI.");
        else if (managed is not null && ManagedAgentInstall.CurrentVersionId(ManagedAgentInstall.ResolveDataRoot(), managed) is null)
            throw new AgentTerminalRefusedException(InteractiveProviderSessionService.BuildUnavailableMessage(provider, binary));

        var (extraArgs, argsError) = ExtraCliArgs.Tokenize(config.ExtraArgs);
        if (argsError is not null)
            throw new AgentTerminalRefusedException($"Extra CLI arguments: {argsError} Fix them on the AI Providers page.");

        var adapter = registry.ResolveForProvider(provider)() as CliAgentAdapterBase
            ?? throw new AgentTerminalRefusedException("This provider type has no CLI to configure.");
        var path = adapter.CredentialPathFor(provider);
        var logins = await StoredLoginsAsync(provider, path, aborted);
        if (path == CredentialPath.ReadOnlyCopy && logins.Count == 0 && ModelCredentialSource.UpstreamKey(provider) is null)
            throw new AgentTerminalRefusedException(ProviderSignIn.NotSignedInMessage(provider));
        if (await adapter.NotSignedInMessageAsync(provider, aborted) is { } notSignedIn)
            throw new AgentTerminalRefusedException(notSignedIn);

        var mode = await egressPolicy.LaunchModeAsync(aborted);
        var sessionRoot = signIn is null ? AgentIsolation.CreateScratchDirectory("ild-configure", session.ToString("N")) : null;
        var apiUrl = signIn?.SignInIldUrl
            ?? (Environment.GetEnvironmentVariable("ILD_API_URL") is { Length: > 0 } configured ? configured : "http://localhost:5000");
        var ildHost = Uri.TryCreate(apiUrl, UriKind.Absolute, out var ild) ? ild.Host : null;
        using var gatewayLease = path == CredentialPath.Gateway
            ? gateway.Open(provider.Id, session, apiUrl,
                GatewayRoutes.ModelHosts(provider).Where(h => !string.Equals(h, ildHost, StringComparison.OrdinalIgnoreCase)).ToList())
            : null;

        try
        {
            var models = await ModelsOfAsync(socket, provider, aborted);
            var launch = CliConfigureLaunch.Build(new CliLaunchRequest(
                provider, signIn?.SignInHomeDirectory ?? Path.Combine(sessionRoot!, "home"), gatewayLease,
                gatewayTls?.Port, ReadCertificate(), models, logins, extraArgs));

            var watch = new Watch(launch);
            if (signIn is null)
                await RunLocalAsync(socket, provider, binary, launch, mode, watch, cols, rows, aborted);
            else
                await RunInContainerAsync(socket, provider, binary, signIn, managed, launch, mode, watch, cols, rows, aborted);

            if (watch.Result is { } result)
                reviews.Complete(target, session, Review(launch, provider, result, watch.Commands));
        }
        finally
        {
            if (sessionRoot is not null)
                try { await host.DeleteAsync([sessionRoot], CancellationToken.None); } catch { }
        }
    }

    private async Task RunLocalAsync(
        WebSocket socket, AiProvider provider, string binary, CliConfigureLaunch launch, NetworkMode mode, Watch watch,
        int cols, int rows, CancellationToken aborted)
    {
        var home = launch.Context.Home;
        await host.CreateDirectoryAsync(home, aborted);
        foreach (var (name, content) in launch.Files)
        {
            var file = Path.Combine(home, name);
            await host.CreateDirectoryAsync(Path.GetDirectoryName(file)!, aborted);
            await host.WriteFileAsync(file, content, aborted);
        }

        var routed = terminals.LocalTerminalCommands!.RouteTerminalCommand(binary, launch.Arguments, provider.Id, mode);
        var environment = new Dictionary<string, string>(routed.Environment);
        // The PTY takes an empty value as unsetting one.
        foreach (var (name, value) in launch.Environment)
            environment[name] = value ?? "";
        watch.Commands = ExecutablesOnPath();

        var options = new PtyOptions
        {
            Name = $"ild-{provider.Type}",
            Cols = cols,
            Rows = rows,
            Cwd = home,
            App = routed.FileName,
            CommandLine = routed.Arguments.ToArray(),
            Environment = environment,
        };
        await watch.WhileAsync(
            (files, folders, ct) => HomeFiles.SnapshotAsync(home, files, folders, ct),
            () => PtyWebSocketBridge.RunAsync(socket, options, logger, aborted, reportExit: true, host: host),
            SnapshotInterval, logger);
    }

    private async Task RunInContainerAsync(
        WebSocket socket, AiProvider provider, string binary, ISignInTerminalHost signIn, ManagedAgent? managed,
        CliConfigureLaunch launch, NetworkMode mode, Watch watch, int cols, int rows, CancellationToken aborted)
    {
        await PtyWebSocketBridge.SendNoticeAsync(socket, "Starting the CLI's container...", aborted);
        var setup = new SignInSetup(launch.Files, launch.Environment, provider.Id, mode);
        SignInTerminal? terminal = null;
        try
        {
            terminal = await signIn.OpenSignInAsync(managed, binary, launch.Arguments, cols, rows, aborted, setup);
            watch.Commands = terminal.Commands;
            var options = new PtyOptions { Name = $"ild-{provider.Type}", Cols = cols, Rows = rows, App = binary, CommandLine = [.. launch.Arguments] };
            await watch.WhileAsync(
                terminal.SnapshotAsync,
                () => PtyWebSocketBridge.RunAsync(
                    socket, options, logger, aborted, reportExit: true,
                    spawn: (_, _) => Task.FromResult(terminal.Pty), host: host),
                SnapshotInterval, logger);
        }
        finally
        {
            if (terminal is not null)
            {
                try { await terminal.DisposeAsync(); }
                catch (Exception ex) { logger.LogWarning(ex, "Could not remove the CLI container of {ProviderName}: {Reason}", provider.Name, ex.Message); }
            }
        }
    }

    /// <summary>The settings as last read while the terminal was open.</summary>
    private sealed class Watch(CliConfigureLaunch launch)
    {
        public HomeSnapshot? Result { get; private set; }
        public IReadOnlySet<string> Commands { get; set; } = new HashSet<string>();

        public async Task WhileAsync(
            Func<IReadOnlyList<string>, IReadOnlyList<string>, CancellationToken, Task<HomeSnapshot>> read,
            Func<Task> terminal, TimeSpan interval, ILogger logger)
        {
            using var closed = new CancellationTokenSource();
            var reading = Task.Run(async () =>
            {
                using var timer = new PeriodicTimer(interval);
                try
                {
                    while (await timer.WaitForNextTickAsync(closed.Token))
                        await ReadAsync(closed.Token);
                }
                catch (OperationCanceledException) { }
            });
            try
            {
                await terminal();
            }
            // A lost connection still leaves the changes made so far.
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException) { }
            finally
            {
                closed.Cancel();
                await reading;
                using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(1));
                await ReadAsync(limit.Token);
            }

            async Task ReadAsync(CancellationToken ct)
            {
                try { Result = await read(launch.Format.Files, launch.Format.Folders, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning("Could not read the CLI's settings; the last read is kept: {Reason}", ex.Message);
                }
            }
        }
    }

    /// <summary>The review of what the home holds now, against what it was given.</summary>
    internal static CliReview Review(CliConfigureLaunch launch, AiProvider provider, HomeSnapshot snapshot, IReadOnlySet<string> commands)
    {
        var opened = SettingsAtOpen.Of(provider);
        try
        {
            if (snapshot.Unreadable.Count > 0)
                throw new CliFileUnreadableException(snapshot.Unreadable[0], "cannot be read: it is a link, not a file, or too large.");
            var changes = CliChanges.Between(launch.Baseline, launch.Format.Read(snapshot.Files, launch.Context));
            changes = changes with { NotKept = [.. changes.NotKept, .. snapshot.Entries.Order(StringComparer.Ordinal)] };
            return new CliReview(Guid.NewGuid(), changes, opened, CliReview.CommandWarnings(changes, commands).ToList());
        }
        catch (CliFileUnreadableException ex)
        {
            return new CliReview(Guid.NewGuid(), null, opened, [], $"{ex.Message} Nothing can be saved.");
        }
    }

    private async Task<IReadOnlyDictionary<string, string>> StoredLoginsAsync(AiProvider provider, CredentialPath? path, CancellationToken ct)
    {
        var logins = new Dictionary<string, string>(StringComparer.Ordinal);
        if (path != CredentialPath.ReadOnlyCopy) return logins;
        var home = StoreHome ?? Environment.GetEnvironmentVariable("HOME");
        if (string.IsNullOrEmpty(home)) return logins;
        IReadOnlyList<string> files = provider.Type == "agy" ? AgyLogin.Files : [".pi/agent/auth.json"];
        foreach (var file in files)
            if ((await HomeFiles.ReadAsync(home, file, CredentialImport.MaxBytes, ct)).Text is { } text)
                logins[file] = text;
        return logins;
    }

    // OpenCode and Pi offer only the models they are told of.
    private async Task<IReadOnlyList<string>> ModelsOfAsync(WebSocket socket, AiProvider provider, CancellationToken ct)
    {
        if (provider.Type is not ("opencode" or "pi") || !Uri.TryCreate(provider.BaseUrl, UriKind.Absolute, out _)) return [];
        try
        {
            using var client = http.CreateClient(nameof(CliConfigureService));
            client.Timeout = TimeSpan.FromSeconds(20);
            client.MaxResponseContentBufferSize = 4 * 1024 * 1024;
            using var request = new HttpRequestMessage(HttpMethod.Get, provider.BaseUrl.TrimEnd('/') + "/models");
            if (ModelCredentialSource.UpstreamKey(provider) is { } key)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using var response = await client.SendAsync(request, ct);
            response.EnsureSuccessStatusCode();
            var listed = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct))?["data"] as JsonArray;
            return (listed ?? []).Select(m => m?["id"]?.ToString()).OfType<string>().ToList();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or InvalidOperationException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("Could not list the models of AI provider {ProviderName}: {Reason}", provider.Name, ex.Message);
            await PtyWebSocketBridge.SendNoticeAsync(socket, "Could not list the provider's models, so only the one set in ILD is offered.", ct);
            return [];
        }
    }

    private string? ReadCertificate()
    {
        if (gatewayTls is null) return null;
        try { return File.ReadAllText(gatewayTls.CaFile); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Could not read the gateway certificate {Path}: {Reason}", gatewayTls.CaFile, ex.Message);
            return null;
        }
    }

    private static HashSet<string> ExecutablesOnPath()
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try { found.UnionWith(Directory.EnumerateFiles(folder)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return found;
    }
}
