using ILD.Core.Services.Implementations.Files;
using ILD.Core.Services.RunHosts.Local;
using ILD.Core.Services.Implementations.CliConfigure;
using ILD.Core.Services.RunHosts;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ILD.Data.Stores;
using ILD.Core.Services.Implementations.ModelGateway;
using ILD.Core.Services.Interfaces;
using ILD.Data;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ILD.Core.Services.Implementations.Adapters;

/// <summary>
/// Runs GitHub's <c>copilot</c> CLI in headless (<c>-p</c>/<c>--prompt</c>) mode.
/// Authentication is handled by the CLI itself: the user signs in once via the
/// interactive <c>/login</c> command (a GitHub Copilot subscription), which
/// stores credentials under <c>~/.copilot</c>. Like <see cref="ClaudeCodeAdapter"/>
/// this adapter intentionally ignores <see cref="AiProvider.BaseUrl"/> and
/// <see cref="AiProvider.ApiKey"/> — those fields are not meaningful for
/// subscription-based CLI auth. <see cref="AiProvider.Model"/> is honoured and
/// passed as <c>--model</c> when set; blank omits the flag so the CLI applies
/// its own routing (its <c>auto</c> default).
///
/// The invocation follows GitHub's documented headless form
/// (<c>copilot --allow-all-tools -p "…"</c>): <c>--allow-all-tools</c> is
/// required for programmatic runs so the CLI never blocks on an interactive
/// approval prompt, and each <c>--add-dir</c> trusts a directory for file access.
/// Default output is plain text on stdout, which becomes the node's output.
/// See https://docs.github.com/en/copilot/reference/copilot-cli-reference/cli-command-reference.
///
/// The provider's settings and MCP servers are written into a <c>COPILOT_HOME</c> of the run's own, and the ILD
/// MCP server is handed to the CLI via <c>--additional-mcp-config @&lt;file&gt;</c>
/// (see <see cref="TryWriteMcpConfig"/>).
///
/// Two deliberate limitations versus <see cref="ClaudeCodeAdapter"/>:
/// <list type="bullet">
///   <item><b>Single-turn.</b> Each run is an independent one-shot; the CLI's
///   <c>-p</c> mode does not surface a resumable session id on stdout, so no AI
///   node saves or resumes one. Multi-turn loops re-send context via the prompt
///   rather than resuming. Only the sessions of an agent terminal (ADR-0055),
///   whose id ILD chooses, are saved and continued.</item>
///   <item><b>Always all-tools.</b> <c>--allow-all-tools</c> is mandatory for
///   headless use, so a Copilot provider runs its built-in tools unrestricted;
///   of the per-node tool allowlist only <c>ild</c> applies, gating the ILD MCP
///   server (see <see cref="ILD.Data.AiToolCatalog"/>).</item>
/// </list>
/// </summary>
public sealed class CopilotAdapter : CliAgentAdapterBase
{
    private readonly ILogger _logger;

    public CopilotAdapter(ILogger<CopilotAdapter>? logger = null, IProcessEnvironment? environment = null)
        : base(environment)
    {
        _logger = logger ?? NullLogger<CopilotAdapter>.Instance;
    }

    public CopilotAdapter(
        IServiceScopeFactory scopeFactory, ILogger<CopilotAdapter>? logger = null, IProcessEnvironment? environment = null)
        : base(scopeFactory, environment)
    {
        _logger = logger ?? NullLogger<CopilotAdapter>.Instance;
    }

    public override string Name => "Copilot";
    public override string[] SupportedProviderTypes => ["copilot"];

    public override ConfigFieldDescriptor[] ConfigSchema => [ExtraArgsField];
    public override AdapterModelSupport ModelSupport => AdapterModelSupport.Optional;
    public override AgentAdapterTraits Traits => TypeTraits;

    public override CredentialPath? CredentialPathFor(AiProvider provider) => CredentialPath.Gateway;

    /// <summary>
    /// Points Copilot at the gateway's HTTPS listener, the only endpoint it accepts for GitHub, and trusts
    /// that listener's certificate. The token has the shape of a GitHub OAuth token, which the CLI checks
    /// before it makes a request; it is the run's placeholder, not a credential. The listener is reached at the
    /// host the gateway lease names, the address the run reaches ILD on, and <paramref name="caCopy"/> is this
    /// launch's own copy of the certificate, which the run host stages into the run. False without a listener.
    /// </summary>
    public static bool TryApplyGateway(ProcessStartInfo psi, IDictionary<string, string?> environment, ModelGatewayLease gateway, int? tlsPort, string caCopy)
    {
        if (tlsPort is not { } port || string.IsNullOrEmpty(caCopy)
            || !Uri.TryCreate(gateway.BaseUrl, UriKind.Absolute, out var ild)) return false;
        environment["GH_HOST"] = $"{ild.Host}:{port}";
        environment["COPILOT_GITHUB_TOKEN"] = gateway.GitHubPlaceholder;
        environment["NODE_EXTRA_CA_CERTS"] = caCopy;
        environment["GH_TOKEN"] = null;
        environment["GITHUB_TOKEN"] = null;
        psi.ArgumentList.Insert(0, "--no-auto-update");
        return true;
    }

    private static readonly string NoGatewayListener =
        $"the model gateway's HTTPS listener, which the Copilot CLI needs, is switched off or its certificate could not be read: set {GatewayTlsEndpoint.PortVariable} to a free port other than 0.";

    public override void PrepareSettingsTerminal(SettingsTerminal terminal)
    {
        terminal.Environment["COPILOT_HOME"] = null;
        if (terminal.Gateway is not { } lease) return;
        const string caFile = ".ild/ca.pem";
        if (terminal.CaPem is null || !TryApplyGateway(terminal.Start, terminal.Environment, lease, terminal.TlsPort, $"{terminal.Home}/{caFile}"))
            throw new InvalidOperationException(NoGatewayListener);
        terminal.Files[caFile] = terminal.CaPem;
    }

    /// <summary>The gateway's HTTPS listener, which ILD registers when it is switched on. Null without DI.</summary>
    private GatewayTlsEndpoint? GatewayTls()
    {
        if (ScopeFactory is null) return null;
        using var scope = ScopeFactory.CreateScope();
        return scope.ServiceProvider.GetService<GatewayTlsEndpoint>();
    }

    /// <summary>
    /// A copy of the listener's certificate for this launch, in the agent read root under a name that carries the
    /// owner, so a run host that cannot share the file stages it into the run. Null without a certificate file.
    /// </summary>
    private string? TryWriteCaCopy(AgentExecutionContext ctx, GatewayTlsEndpoint? tls)
    {
        if (tls is null) return null;
        var source = tls.CaFile;
        try
        {
            return IldMcpServer.TryWriteFile("ild-copilot-ca", OwnerOf(ctx), File.ReadAllBytes(source), ".pem", _logger, EnvironmentVariables);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not read the gateway certificate {Path}", source);
            return null;
        }
    }

    protected override string CliName => "copilot";
    protected override string StartHelp
        => "install or update GitHub Copilot from Settings → AI Providers (or make sure the copilot CLI is on PATH), and make sure you are logged in (use Sign in under Settings → AI Providers and run '/login').";
    protected override ILogger Logger => _logger;

    protected override CliAgentTurn CreateTurn(AgentExecutionContext ctx, string worktreePath, Lazy<ModelGatewayLease?> gateway)
        => new Turn(this, ctx, worktreePath, gateway);

    public override async Task<bool> HasSessionAsync(AiProvider provider, Guid runId, string worktreePath, string sessionId, CancellationToken ct)
        => Guid.TryParse(sessionId, out _)
            && (await base.HasSessionAsync(provider, runId, worktreePath, sessionId, ct)
                || await RunHost.FileExistsAsync(SessionFile(SessionsDirectory(worktreePath, runId), sessionId), ct));

    private const string HomeDirSegment = "ild-copilot-home";

    /// <summary>Where the homes are under the scratch root, and the files in one that hold a launch's settings.</summary>
    internal static (string Segment, string[] Files) SettingsFilesInHome => (HomeDirSegment, ["settings.json", "mcp-config.json"]);

    private static string RunCopilotHome(Guid runOrChatId)
        => Path.Combine(AgentIsolation.ScratchRoot, HomeDirSegment, runOrChatId.ToString("N"));

    // COPILOT_HOME of one run or chat: the settings written there reach no other agent.
    private string CopilotHome(string worktreePath, Guid runOrChatId)
        => RunHost.RunHomeFor(worktreePath) is { } runHome ? Path.Combine(runHome, ".copilot") : RunCopilotHome(runOrChatId);

    private string SessionsDirectory(string worktreePath, Guid runOrChatId)
        => Path.Combine(CopilotHome(worktreePath, runOrChatId), "session-state");

    /// <summary>The directory removed with the run.</summary>
    public static Task<bool> DeleteRunFilesAsync(Guid runOrChatId, CancellationToken ct = default)
        => AgentWritableFiles.DeleteAsync([RunCopilotHome(runOrChatId)], ct);

    private const string SessionFileName = "events.jsonl";

    private static string SessionFile(string sessionsDirectory, string sessionId)
        => Path.Combine(sessionsDirectory, sessionId, SessionFileName);

    private sealed class Turn(CopilotAdapter adapter, AgentExecutionContext ctx, string worktreePath, Lazy<ModelGatewayLease?> gateway) : CliAgentTurn
    {
        private string? _mcpConfigPath;
        private string _stdout = string.Empty;
        private readonly string _home = adapter.CopilotHome(worktreePath, OwnerOf(ctx));
        private readonly List<string> _settingsFiles = [];

        public override string BinaryPath { get; } = AiProviderConfig.Parse(ctx.Provider.Config)
            .BinaryPathOr(ManagedAgentInstall.ResolveCommand(ManagedAgentCatalog.Copilot, adapter.EnvironmentVariables));

        public override Task PrepareAsync()
        {
            _mcpConfigPath = Files.Add(TryWriteMcpConfig(ctx.Provider, ctx.RunContext, ctx.ToolAllowlist, ctx.ChatSessionId, adapter._logger, adapter.RunFacingEnvironmentFor(ctx), ctx.NoTools));
            return Task.CompletedTask;
        }

        private readonly string _sessions = adapter.SessionsDirectory(worktreePath, OwnerOf(ctx));

        // The conversation is its events file: copilot resumes from that alone.
        public override async Task<bool> RestoreSessionAsync(string sessionId)
        {
            if (!Guid.TryParse(sessionId, out _)) return false;
            var path = SessionFile(_sessions, sessionId);
            return await adapter.RunHost.FileExistsAsync(path, ctx.Cancel)
                || await adapter.RestoreSessionFileAsync(ctx, sessionId, path, SessionSnapshotFormats.CopilotJsonl);
        }

        protected override async Task<IReadOnlyDictionary<string, long?>> SessionStampsAsync(CancellationToken ct)
        {
            var stamps = new Dictionary<string, long?>(StringComparer.Ordinal);
            var worktree = await adapter.WorktreeNamesAsync(worktreePath, ct);
            foreach (var (path, firstLine) in await adapter.RunHost.ListFilesAsync(_sessions, SessionFileName, ct))
                if (Path.GetFileName(Path.GetDirectoryName(path)) is { } id && Guid.TryParse(id, out _)
                    && path == SessionFile(_sessions, id) && SessionCwd(firstLine) is { } cwd && worktree.Contains(cwd, StringComparer.Ordinal))
                    stamps[id] = await adapter.RunHost.GetFileLengthAsync(path, ct);
            return stamps;
        }

        protected override Task<bool> SaveInteractiveSessionAsync(string sessionId, CancellationToken ct)
            => adapter.PersistSessionFileAsync(ctx with { Cancel = ct }, sessionId, SessionFile(_sessions, sessionId), SessionSnapshotFormats.CopilotJsonl, adapter._logger);

        private readonly TerminalSessionReader _usage = new();

        // Copilot records what a session used only in total, as it closes it, so only a session the terminal started is counted.
        protected override Task<Func<TokenUsage?>?> InteractiveUsageAsync(string sessionId, long? opened, CancellationToken ct)
            => opened is not null
                ? Task.FromResult<Func<TokenUsage?>?>(null)
                : adapter.ReadTerminalUsageAsync(_usage, sessionId, SessionFile(_sessions, sessionId), 0,
                    () => Task.FromResult<AdapterUsageParser.SessionTally>(new AdapterUsageParser.CopilotTally(Terminal)), ct);

        public override async Task<AgentLaunch> LaunchAsync()
        {
            var environment = new Dictionary<string, string?>(StringComparer.Ordinal) { ["COPILOT_HOME"] = _home };
            await WriteSettingsAsync();
            var extraArgs = ExtraCliArgs.ForLaunch(ctx.Provider, adapter._logger);
            var psi = BuildRunProcessStartInfo(
                BinaryPath, worktreePath, ctx.Prompt, ctx.AdditionalAllowedDirectories, _mcpConfigPath, ctx.Provider.Model, extraArgs,
                ctx.Interactive, ResumeSessionId, newSessionId: ctx.Interactive && ResumeSessionId is null ? ctx.SessionId : null);
            if (ctx.Interactive)
                await adapter.TrustFolderAsync(_home, worktreePath, ctx.Cancel);
            if (gateway.Value is { } lease)
            {
                var tls = adapter.GatewayTls();
                var caCopy = Files.Add(adapter.TryWriteCaCopy(ctx, tls));
                if (caCopy is null || !TryApplyGateway(psi, environment, lease, tls?.Port, caCopy))
                    throw Failed($"[copilot-error] {NoGatewayListener}");
            }
            return new AgentLaunch(psi, environment);
        }

        public override async Task ReadStdoutAsync(StreamReader stdout)
            => _stdout = await ReadStreamAsync(stdout, ctx.ProgressCallback, ctx.Cancel);

        // Copilot's stdout is plain text: all of it is the answer. Single-turn: no session id is bound (see class remarks).
        public override StreamResult ParseStream() => new(_stdout.Trim(), null, null, SawJsonEvents: false, RawStdout: _stdout);

        public override BlankOutput BlankOutput => BlankOutput.Diagnostic;

        // Written again for every launch, also when empty, and removed with it.
        private async Task WriteSettingsAsync()
        {
            var settings = LaunchSettings(ctx.Provider);
            var servers = SelectMcpServers(TypeTraits, ctx.Provider, ctx.ToolAllowlist, ctx.NoTools, adapter.RunFacingEnvironmentFor(ctx)).Custom;
            foreach (var (_, entry) in servers)
                if (entry is JsonObject server)
                    AddCopilotKeys(server);
            await adapter.RunHost.CreateDirectoryAsync(_home, ctx.Cancel);
            foreach (var (name, content) in new[]
            {
                ("settings.json", CliSettingsJson.WithoutServers(ctx.Provider.Type, settings)),
                ("mcp-config.json", new JsonObject { ["mcpServers"] = servers.DeepClone() }),
            })
            {
                var file = Path.Combine(_home, name);
                _settingsFiles.Add(file);
                await adapter.RunHost.WritePrivateFileAsync(file, content.ToJsonString(), ctx.Cancel);
            }
        }

        public override async ValueTask DisposeAsync()
        {
            if (_settingsFiles.Count == 0) return;
            try { await adapter.RunHost.DeleteAsync(_settingsFiles); }
            catch (Exception ex) { adapter._logger.LogWarning(ex, "Could not remove the Copilot settings in {Path}: {Reason}", _home, ex.Message); }
        }
    }

    private static void AddCopilotKeys(JsonObject server)
    {
        if (!server.ContainsKey("type"))
            server["type"] = server.ContainsKey("url") ? "http" : "local";
        if (!server.ContainsKey("tools"))
            server["tools"] = new JsonArray("*");
    }

    /// <summary>Records in the launch's home the trust the terminal UI would otherwise ask for.</summary>
    private async Task TrustFolderAsync(string home, string worktreePath, CancellationToken ct)
    {
        var names = await WorktreeNamesAsync(worktreePath, ct);
        await MergeCliSettingsAsync(home, "config.json", own: false, root =>
        {
            var trusted = ArrayAt(root, "trustedFolders");
            foreach (var name in names)
                if (!trusted.Any(entry => entry?.ToString() == name))
                    trusted.Add((JsonNode)name);
        }, ct, commented: true);
    }

    private static string? SessionCwd(string firstLine)
    {
        try
        {
            using var doc = JsonDocument.Parse(firstLine);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
                && data.TryGetProperty("context", out var context)
                    ? GetString(context, "cwd")
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The flags a launch sets, headless or in a terminal, which a provider's extra CLI arguments may not repeat.</summary>
    internal static readonly string[] ReservedCliFlags =
        ["--allow-all-tools", "--allow-all", "--no-color", "--no-auto-update", "--add-dir", "--additional-mcp-config", "--prompt", "-p",
         "--resume", "-r", "--session-id"];

    private static readonly Dictionary<string, string> LongFlagForms = new()
    {
        ["-h"] = "--help",
        ["-i"] = "--interactive",
        ["-n"] = "--name",
        ["-r"] = "--resume",
        ["-s"] = "--silent",
        ["-v"] = "--version",
    };

    /// <summary>
    /// Copilot signs in through its own <c>/login</c> and its only tool is <c>ild</c>:
    /// an empty <c>--available-tools</c> leaves all of its tools on, so it takes no
    /// tool-less call, and an explicit selection without <c>ild</c> is how ILD is
    /// turned off. Declared after <see cref="ReservedCliFlags"/>, which it reads.
    /// </summary>
    internal static readonly AgentAdapterTraits TypeTraits = new()
    {
        DisplayName = "Copilot",
        CliAuth = new("GitHub Copilot", "run the `/login` slash command to sign in (with an active GitHub Copilot subscription)"),
        SupportedTools = AiToolCatalog.IldOnlyTools,
        EmptyToolSelectionMeansNone = true,
        SupportsNoTools = false,
        SupportsSessionResume = false,
        // Stays an argument: no stdin prompt delivery is documented for this CLI (piped stdin is only extra context
        // next to the prompt option), so AgentPromptLimit caps the prompt.
        PromptAsArgument = true,
        ExtraCliArgs = ExtraCliArgsRules.None with { ReservedFlags = ReservedCliFlags, LongForms = LongFlagForms },
    };

    public static ProcessStartInfo BuildRunProcessStartInfo(
        string binaryPath,
        string worktreePath,
        string prompt,
        IReadOnlyList<string>? additionalAllowedDirectories = null,
        string? mcpConfigPath = null,
        string? model = null,
        IReadOnlyList<string>? extraArgs = null,
        bool interactive = false,
        string? sessionId = null,
        string? newSessionId = null)
    {
        var psi = new ProcessStartInfo(binaryPath)
        {
            RedirectStandardOutput = !interactive,
            RedirectStandardError = !interactive,
            RedirectStandardInput = false,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = worktreePath,
        };

        if (interactive)
        {
            psi.ArgumentList.Add("--allow-all");
        }
        else
        {
            // Auto-approve tool use (mandatory for headless `-p` runs so the CLI
            // never blocks on an interactive confirmation prompt) and drop ANSI
            // colour so the captured stdout is the model's plain text.
            psi.ArgumentList.Add("--allow-all-tools");
            psi.ArgumentList.Add("--no-color");
        }
        psi.ArgumentList.Add("--add-dir");
        psi.ArgumentList.Add(worktreePath);

        // Per-turn extra grants (ADR-0011): e.g. the Chat Context's open work
        // item active-run worktree. Each becomes its own `--add-dir` so the agent
        // can reach the absolute path without changing its cwd. Skip the worktree
        // itself (already added) and any duplicate.
        if (additionalAllowedDirectories is not null)
        {
            foreach (var dir in additionalAllowedDirectories)
            {
                if (string.IsNullOrWhiteSpace(dir)
                    || string.Equals(dir, worktreePath, StringComparison.Ordinal))
                    continue;
                psi.ArgumentList.Add("--add-dir");
                psi.ArgumentList.Add(dir);
            }
        }

        if (!string.IsNullOrWhiteSpace(model))
        {
            psi.ArgumentList.Add("--model");
            psi.ArgumentList.Add(model);
        }

        // Passed as `@file`, never inline JSON, so the server's API token stays
        // out of argv.
        if (!string.IsNullOrWhiteSpace(mcpConfigPath))
        {
            psi.ArgumentList.Add("--additional-mcp-config");
            psi.ArgumentList.Add("@" + mcpConfigPath);
        }

        foreach (var arg in extraArgs ?? [])
            psi.ArgumentList.Add(arg);

        if (!string.IsNullOrWhiteSpace(sessionId))
            psi.ArgumentList.Add($"--resume={sessionId}");
        else if (!string.IsNullOrWhiteSpace(newSessionId))
            psi.ArgumentList.Add($"--session-id={newSessionId}");

        if (interactive) return psi;

        // `-p` runs a single turn non-interactively and exits. Keep it last so
        // the prompt text is unambiguously the option's value.
        psi.ArgumentList.Add("-p");
        psi.ArgumentList.Add(prompt);
        return psi;
    }

    /// <summary>
    /// Write the <c>ild</c> server to a JSON file the caller can pass to
    /// <c>copilot --additional-mcp-config @&lt;file&gt;</c>; the servers of the settings are in the run's
    /// <c>mcp-config.json</c>. It carries the ILD API token, so it is written by
    /// <see cref="IldMcpServer.TryWriteConfigFile"/>. Returns <c>null</c> when
    /// there is nothing to write, which is not logged, or the temp file can't be
    /// written, which is logged to <paramref name="logger"/>.
    /// </summary>
    /// <param name="environment">
    /// Where the <c>ild</c> server and the agent read root are configured; the
    /// process environment by default.
    /// </param>
    public static string? TryWriteMcpConfig(
        AiProvider provider, LoopRunContext runContext, IReadOnlyList<string>? allowlist, Guid? chatSessionId = null,
        ILogger? logger = null, IProcessEnvironment? environment = null, bool noTools = false)
    {
        var selected = SelectMcpServers(TypeTraits, provider, allowlist, noTools, environment);
        var servers = new Dictionary<string, object?>();

        if (selected.Ild && ClaudeCodeAdapter.BuildIldMcpEntry(runContext, chatSessionId, environment) is { } ild)
            servers["ild"] = WithCopilotKeys(ild);

        return servers.Count == 0
            ? null
            : IldMcpServer.TryWriteConfigFile(
                "ild-copilot-mcp", runContext.LoopRunId, new Dictionary<string, object?> { ["mcpServers"] = servers },
                logger ?? NullLogger.Instance, environment);
    }

    private static Dictionary<string, object?> WithCopilotKeys(Dictionary<string, object?> entry)
    {
        entry.TryAdd("type", "local");
        entry["tools"] = new[] { "*" };
        // Milliseconds; matches the server's own HTTP timeout (IldClient.RequestTimeoutSeconds), above the longest check wait of 300 s.
        entry["timeout"] = 330_000;
        return entry;
    }

    private static async Task<string> ReadStreamAsync(
        StreamReader reader,
        Func<string, Task>? progressCallback,
        CancellationToken ct)
    {
        var sb = new StringBuilder();
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            sb.AppendLine(line);
            if (progressCallback is not null && line.Length > 0)
                await progressCallback(line).ConfigureAwait(false);
        }
        return sb.ToString();
    }
}
