using ILD.Core.Services.Implementations.CliConfigure;
using ILD.Core.Services.Implementations.Files;
using ILD.Core.Services.RunHosts;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ILD.Core.Services.Implementations.ModelGateway;
using ILD.Core.Services.Interfaces;
using ILD.Data;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Stores;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ILD.Core.Services.Implementations.Adapters;

/// <summary>
/// Runs Anthropic's <c>claude</c> CLI in headless mode. Authentication is
/// expected to be set up out-of-band (e.g. <c>claude /login</c> for a Max
/// subscription, which writes credentials to <c>~/.claude</c>). The adapter
/// intentionally ignores <see cref="AiProvider.BaseUrl"/> and
/// <see cref="AiProvider.ApiKey"/> — those fields are not meaningful for
/// subscription-based auth. <see cref="AiProvider.Model"/> is honoured, since
/// choosing Opus over Sonnet is exactly a choice a subscription user makes: it
/// is passed as <c>--model</c> when set, and omitted when blank so the CLI picks
/// its own default.
/// </summary>
public sealed class ClaudeCodeAdapter : CliAgentAdapterBase
{
    private readonly ILogger _logger;

    public ClaudeCodeAdapter(ILogger<ClaudeCodeAdapter>? logger = null, IProcessEnvironment? environment = null)
        : base(environment)
    {
        _logger = logger ?? NullLogger<ClaudeCodeAdapter>.Instance;
    }

    public ClaudeCodeAdapter(
        IServiceScopeFactory scopeFactory, ILogger<ClaudeCodeAdapter>? logger = null, IProcessEnvironment? environment = null)
        : base(scopeFactory, environment)
    {
        _logger = logger ?? NullLogger<ClaudeCodeAdapter>.Instance;
    }

    public override string Name => "ClaudeCode";
    public override string[] SupportedProviderTypes => ["claude-code"];
    public override ConfigFieldDescriptor[] ConfigSchema => [ExtraArgsField];
    public override AdapterModelSupport ModelSupport => AdapterModelSupport.Optional;
    public override AgentAdapterTraits Traits => TypeTraits;

    public override async Task<bool> HasSessionAsync(AiProvider provider, Guid runId, string worktreePath, string sessionId, CancellationToken ct)
        => IsSessionFileName(sessionId)
            && (await base.HasSessionAsync(provider, runId, worktreePath, sessionId, ct)
                || (SessionFilePath(worktreePath, sessionId) is { } path && await RunHost.FileExistsAsync(path, ct)));

    private static bool IsSessionFileName(string sessionId)
        => sessionId.Length > 0 && sessionId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    public override CredentialPath? CredentialPathFor(AiProvider provider) => CredentialPath.Gateway;

    /// <summary>
    /// Points the CLI at the model gateway with the lease's placeholder in the slot its token has:
    /// an API key travels as <c>x-api-key</c>, a subscription token as a bearer token. Nothing the
    /// gateway swaps in is ever in the CLI's environment, arguments or files (ADR-0031).
    /// </summary>
    public static void ApplyGateway(IDictionary<string, string?> environment, ModelGatewayLease gateway, AiProvider provider)
    {
        environment["ANTHROPIC_BASE_URL"] = gateway.UrlFor(GatewayRoutes.Anthropic);
        var key = ModelCredentialSource.ClaudeLongLivedToken(provider);
        if (key is not null && key.StartsWith("sk-ant-api", StringComparison.Ordinal))
        {
            environment["ANTHROPIC_API_KEY"] = gateway.Token;
            environment["CLAUDE_CODE_OAUTH_TOKEN"] = null;
        }
        else
        {
            environment["CLAUDE_CODE_OAUTH_TOKEN"] = gateway.Token;
            environment["ANTHROPIC_API_KEY"] = null;
        }
        environment["CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"] = "1";
    }

    // Claude Code asks before it uses a key from its environment, and remembers an approved one by its last 20 characters.
    private static string? KeyToApprove(IDictionary<string, string?> environment)
        => environment.TryGetValue("ANTHROPIC_API_KEY", out var key) && key is { Length: > 0 } ? key[^Math.Min(20, key.Length)..] : null;

    private static void ApproveKey(JsonObject state, string key)
        => ArrayAt(ObjectAt(state, "customApiKeyResponses"), "approved").Add((JsonNode)key);

    public override void PrepareSettingsTerminal(SettingsTerminal terminal)
    {
        // Each of these moves part of what Claude Code keeps out of the home.
        foreach (var name in new[] { "CLAUDE_CONFIG_DIR", "CLAUDE_CODE_PLUGIN_CACHE_DIR", "CLAUDE_SECURESTORAGE_CONFIG_DIR" })
            terminal.Environment[name] = null;
        if (terminal.Gateway is not { } lease) return;
        ApplyGateway(terminal.Environment, lease, terminal.Provider);
        if (KeyToApprove(terminal.Environment) is not { } key) return;
        var state = JsonNode.Parse(terminal.Files[".claude.json"])!.AsObject();
        ApproveKey(state, key);
        terminal.Files[".claude.json"] = state.ToJsonString();
    }

    protected override string CliName => "claude-code";
    protected override string StartHelp
        => "install or update Claude Code from Settings → AI Providers (or make sure the claude CLI is on PATH), and make sure the provider has its long-lived token (use Sign in under Settings → AI Providers).";
    protected override ILogger Logger => _logger;

    protected override CliAgentTurn CreateTurn(AgentExecutionContext ctx, string worktreePath, Lazy<ModelGatewayLease?> gateway)
        => new Turn(this, ctx, worktreePath, gateway);

    private sealed class Turn(ClaudeCodeAdapter adapter, AgentExecutionContext ctx, string worktreePath, Lazy<ModelGatewayLease?> gateway) : CliAgentTurn
    {
        private string? _mcpConfigPath;
        private string? _settingsPath;
        private ClaudeSessionTotals? _sessionBefore = ClaudeSessionTotals.None;
        private StreamResult? _stdout;
        private string? _approvedKey;
        // Kept apart from _stdout, which a killed CLI leaves unset.
        private string? _streamSessionId;
        // How long the session file was before the launch; null when that could not be read.
        private long? _lengthBefore = 0;

        public override string BinaryPath { get; } = AiProviderConfig.Parse(ctx.Provider.Config)
            .BinaryPathOr(ManagedAgentInstall.ResolveCommand(ManagedAgentCatalog.ClaudeCode, adapter.EnvironmentVariables));

        public override bool RawEventsExplainFailure => true;

        public override Task PrepareAsync()
        {
            // Inject the ILD MCP server entry so the headless `claude` process
            // can call list/create tools through the agent-scoped API. The CLI
            // accepts a JSON config via `--mcp-config <file>`, which we merge
            // with whatever the user has installed in their config — there is
            // no replace-only mode required here.
            _mcpConfigPath = Files.Add(TryWriteIldMcpConfig(ctx.Provider, ctx.RunContext, ctx.ToolAllowlist, ctx.ChatSessionId, adapter._logger, adapter.RunFacingEnvironmentFor(ctx), ctx.NoTools));
            _settingsPath = Files.Add(TryWriteSettings(ctx.Provider, ctx.RunContext, adapter._logger, adapter.RunFacingEnvironmentFor(ctx), ctx.NoTools));
            return Task.CompletedTask;
        }

        // Before invoking claude, if a managed session is in play and the
        // turn JSONL is missing from $HOME/.claude/projects, materialize
        // it from the snapshot store so `--resume` can pick up the
        // history even when the on-disk cache has been wiped.
        public override async Task<bool> RestoreSessionAsync(string sessionId)
        {
            await adapter.TryRestoreSessionJsonlAsync(ctx, sessionId, worktreePath);
            // A step goes on without it: the CLI reports the session as gone and the node starts over.
            return !ctx.Interactive
                || adapter.SessionFilePath(worktreePath, sessionId) is { } path && await adapter.RunHost.FileExistsAsync(path, ctx.Cancel);
        }

        // Read after the fork and restore, as it is what `--resume` restores from.
        public override async Task<string?> ReadSessionAsync(string? sessionId)
        {
            if (!string.IsNullOrWhiteSpace(sessionId))
            {
                _sessionBefore = await adapter.ReadSessionBeforeAsync(sessionId, worktreePath, ctx.Cancel);
                _lengthBefore = await adapter.ReadSessionLengthAsync(sessionId, worktreePath, ctx.Cancel);
            }
            return sessionId;
        }

        // Copy the JSONL claude wrote at $HOME/.claude/projects/<encoded-cwd>/<sid>.jsonl
        // into the snapshot store. This is what surfaces the run's session in
        // the "Available AI Sessions" panel and lets us rehydrate the
        // on-disk file on a later turn (see TryRestoreSessionJsonlAsync).
        public override async Task<string?> SaveSessionAsync(string sessionId)
        {
            await adapter.TryPersistSessionJsonlAsync(ctx, sessionId, worktreePath);
            return null;
        }

        public override async Task<AgentLaunch> LaunchAsync()
        {
            var psi = BuildRunProcessStartInfo(BinaryPath, worktreePath, ResumeSessionId, _mcpConfigPath, ctx.AdditionalAllowedDirectories, ctx.Provider.Model, ctx.NoTools, ExtraCliArgs.ForLaunch(ctx.Provider, adapter._logger),
                ctx.Interactive, newSessionId: ctx.Interactive && ResumeSessionId is null ? ctx.SessionId : null, settingsPath: _settingsPath);
            var environment = new Dictionary<string, string?>(StringComparer.Ordinal);
            if (gateway.Value is { } lease) ApplyGateway(environment, lease, ctx.Provider);
            if (ctx.Interactive)
            {
                _approvedKey = KeyToApprove(environment);
                await adapter.SkipFirstRunPromptsAsync(worktreePath, _approvedKey, ctx.Cancel);
            }
            return new AgentLaunch(psi, environment);
        }

        protected override async Task<IReadOnlyDictionary<string, long?>> SessionStampsAsync(CancellationToken ct)
            => await adapter.SessionFileLengthsAsync(worktreePath, ct);

        protected override Task<bool> SaveInteractiveSessionAsync(string sessionId, CancellationToken ct)
            => adapter.TryPersistSessionJsonlAsync(ctx with { Cancel = ct }, sessionId, worktreePath);

        private readonly TerminalSessionReader _usage = new();

        protected override Task<Func<TokenUsage?>?> InteractiveUsageAsync(string sessionId, long? opened, CancellationToken ct)
        {
            if (adapter.SessionFilePath(worktreePath, sessionId) is not { } path) return Task.FromResult<Func<TokenUsage?>?>(null);
            var from = opened ?? 0;
            return adapter.ReadTerminalUsageAsync(_usage, sessionId, path, from, async () =>
                new AdapterUsageParser.ClaudeTally(Terminal, sessionId, await AdapterUsageParser.ParseClaudeSessionTotalsBeforeAsync(
                    adapter.SessionLinesFromEnd(path, ct, 0, from), sessionId)), ct);
        }

        // The placeholder is new for every launch, so its approval goes with the terminal rather than piling up.
        public override async ValueTask DisposeAsync()
        {
            if (_approvedKey is { } key)
                await adapter.ForgetApprovedKeyAsync(worktreePath, key);
        }

        public override Task SendInputAsync(IRunProcess process) => WritePromptAsync(process, ctx.Prompt, ctx.Cancel);

        public override async Task ReadStdoutAsync(StreamReader stdout)
            => _stdout = await ReadStreamJsonAsync(stdout, ctx.ProgressCallback, sid =>
            {
                _streamSessionId = sid;
                ctx.OnSessionId?.Invoke(sid);
            }, ctx.Cancel, ctx.OnBackgroundTasks, ctx.OnProviderRetry);

        public override StreamResult ParseStream() => _stdout!;

        // The earlier totals only count when Claude answered on the session it was asked to resume.
        public override Task<TokenUsage?> UsageAsync()
            => Task.FromResult(AdapterUsageParser.ParseClaude(
                _stdout!.RawStdout, _stdout.SessionId is null || _stdout.SessionId == ResumeSessionId ? _sessionBefore : ClaudeSessionTotals.None));

        // Only what the session file gained is read, so it must be the file that was measured before the launch.
        public override async Task<TokenUsage?> StoppedUsageAsync(CancellationToken ct)
        {
            var sessionId = _streamSessionId ?? ResumeSessionId;
            if (sessionId is null || (ResumeSessionId is not null && sessionId != ResumeSessionId)
                || _sessionBefore is null || _lengthBefore is not { } from
                || adapter.SessionFilePath(worktreePath, sessionId) is not { } path
                || await adapter.RunHost.GetFileLengthAsync(path, ct) is not { } length || length < from)
                return null;
            return await AdapterUsageParser.ParseClaudeStoppedAsync(adapter.SessionLinesFromEnd(path, ct, from, length), sessionId, _sessionBefore);
        }
    }

    /// <summary>The flags <see cref="BuildRunProcessStartInfo"/> sets, which a provider's extra CLI arguments may not repeat.</summary>
    internal static readonly string[] ReservedCliFlags =
        ["--print", "-p", "--output-format", "--verbose", "--tools", "--strict-mcp-config", "--no-session-persistence",
         "--add-dir", "--permission-mode", "--mcp-config", "--resume", "-r", "--session-id", "--settings"];

    private static readonly Dictionary<string, string> LongFlagForms = new()
    {
        ["--allowedTools"] = "--allowed-tools",
        ["--bg"] = "--background",
        ["--disallowedTools"] = "--disallowed-tools",
        ["-c"] = "--continue",
        ["-d"] = "--debug",
        ["-h"] = "--help",
        ["-n"] = "--name",
        ["-v"] = "--version",
        ["-w"] = "--worktree",
    };

    /// <summary>
    /// Claude Code signs in through its own <c>/login</c> and offers every workspace
    /// tool. Declared after <see cref="ReservedCliFlags"/>, which it reads.
    /// </summary>
    internal static readonly AgentAdapterTraits TypeTraits = new()
    {
        DisplayName = "Claude Code",
        CliAuth = new("Claude Code", "let it run `claude setup-token` and sign in (with an active Claude Code subscription): ILD keeps the long-lived token it prints"),
        SupportedTools = AiToolCatalog.DefaultTools,
        EmptyToolSelectionMeansNone = false,
        SupportsNoTools = true,
        SupportsSessionResume = true,
        ExtraCliArgs = ExtraCliArgsRules.None with { ReservedFlags = ReservedCliFlags, LongForms = LongFlagForms },
    };

    public static ProcessStartInfo BuildRunProcessStartInfo(
        string binaryPath,
        string worktreePath,
        string? sessionId,
        string? mcpConfigPath = null,
        IReadOnlyList<string>? additionalAllowedDirectories = null,
        string? model = null,
        bool noTools = false,
        IReadOnlyList<string>? extraArgs = null,
        bool interactive = false,
        string? newSessionId = null,
        string? settingsPath = null)
    {
        var psi = new ProcessStartInfo(binaryPath)
        {
            RedirectStandardOutput = !interactive,
            RedirectStandardError = !interactive,
            RedirectStandardInput = !interactive,
            StandardInputEncoding = interactive ? null : new UTF8Encoding(false),
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = worktreePath,
        };

        if (!interactive)
        {
            psi.ArgumentList.Add("--print");
            psi.ArgumentList.Add("--output-format");
            psi.ArgumentList.Add("stream-json");
            psi.ArgumentList.Add("--verbose");
        }

        if (noTools)
        {
            // With no tools there is nothing to grant: no --add-dir, no permission bypass.
            psi.ArgumentList.Add("--tools");
            psi.ArgumentList.Add("");
            psi.ArgumentList.Add("--strict-mcp-config");
            psi.ArgumentList.Add("--no-session-persistence");
        }
        else
        {
            psi.ArgumentList.Add("--add-dir");
            psi.ArgumentList.Add(worktreePath);

            // Per-turn extra grants (ADR-0011): e.g. the Chat Context's open work
            // item active-run worktree. Each becomes its own `--add-dir` so the
            // agent can reach the absolute path without changing its cwd. Skip the
            // worktree itself (already added) and any non-existent path.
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

            psi.ArgumentList.Add("--permission-mode");
            psi.ArgumentList.Add("bypassPermissions");
        }

        if (!string.IsNullOrWhiteSpace(model))
        {
            psi.ArgumentList.Add("--model");
            psi.ArgumentList.Add(model);
        }

        if (!string.IsNullOrWhiteSpace(settingsPath))
        {
            psi.ArgumentList.Add("--settings");
            psi.ArgumentList.Add(settingsPath);
        }

        if (!string.IsNullOrWhiteSpace(mcpConfigPath))
        {
            psi.ArgumentList.Add("--mcp-config");
            psi.ArgumentList.Add(mcpConfigPath);
        }

        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            psi.ArgumentList.Add("--resume");
            psi.ArgumentList.Add(sessionId);
        }
        else if (!string.IsNullOrWhiteSpace(newSessionId))
        {
            psi.ArgumentList.Add("--session-id");
            psi.ArgumentList.Add(newSessionId);
        }

        foreach (var arg in extraArgs ?? [])
            psi.ArgumentList.Add(arg);

        // The prompt is not an argument: claude --print reads it from stdin, which has no size limit.
        return psi;
    }

    /// <summary>
    /// Build the <c>mcpServers.ild</c> entry pointing at the ILD MCP server,
    /// in the shape Claude Code's <c>--mcp-config</c> file expects:
    /// <c>{ "command": "dotnet", "args": ["…/ild-mcp-server.dll"], "env": {…} }</c>.
    /// Returns <c>null</c> when no server DLL can be located, in which case
    /// the entry is omitted (failing open rather than poisoning the config).
    /// </summary>
    /// <param name="environment">Where the server's DLL, URL and token are configured; the process environment by default.</param>
    public static Dictionary<string, object?>? BuildIldMcpEntry(
        LoopRunContext? runContext, Guid? chatSessionId = null, IProcessEnvironment? environment = null)
    {
        var dllPath = IldMcpServer.ResolveServerDll(environment);
        if (dllPath == null) return null;
        var (command, arguments) = IldMcpServer.LaunchFor(dllPath);

        return new Dictionary<string, object?>
        {
            ["command"] = command,
            ["args"] = arguments.ToArray(),
            ["env"] = IldMcpServer.BuildEnvironment(runContext, chatSessionId, environment),
        };
    }

    /// <summary>
    /// Write the MCP config, which carries the ILD API token, to a JSON file (see
    /// <see cref="IldMcpServer.TryWriteConfigFile"/>) the caller can pass to
    /// <c>claude --mcp-config</c>. Merges the built-in <c>ild</c> server (only
    /// when that tool is in the allowlist) with any provider-scoped custom MCP
    /// servers, which apply for every repo this provider runs in and are written
    /// even when <c>ild</c> is disabled. Returns <c>null</c> when there is nothing
    /// to write (no ild entry and no custom servers), which is not logged, or the
    /// temp file can't be written, which is logged to <paramref name="logger"/>.
    /// </summary>
    /// <param name="environment">
    /// Where the <c>ild</c> server and the agent read root are configured; the
    /// process environment by default.
    /// </param>
    public static string? TryWriteIldMcpConfig(
        AiProvider provider, LoopRunContext runContext, IReadOnlyList<string>? toolAllowlist, Guid? chatSessionId = null,
        ILogger? logger = null, IProcessEnvironment? environment = null, bool noTools = false)
    {
        var selected = SelectMcpServers(TypeTraits, provider, toolAllowlist, noTools, environment);
        var servers = new Dictionary<string, object?>();

        if (selected.Ild && BuildIldMcpEntry(runContext, chatSessionId, environment) is { } ild)
            servers["ild"] = ild;

        foreach (var (name, entry) in selected.Custom)
            servers[name] = entry?.DeepClone();

        return servers.Count == 0
            ? null
            : IldMcpServer.TryWriteConfigFile(
                "ild-claude-mcp", runContext.LoopRunId, new Dictionary<string, object?> { ["mcpServers"] = servers },
                logger ?? NullLogger.Instance, environment);
    }

    /// <summary>
    /// Write the settings file <c>claude --settings</c> reads, the MCP servers aside, which travel as
    /// <see cref="TryWriteIldMcpConfig"/> does. Null when there is nothing to set.
    /// </summary>
    public static string? TryWriteSettings(
        AiProvider provider, LoopRunContext runContext, ILogger? logger = null, IProcessEnvironment? environment = null, bool noTools = false)
    {
        var settings = CliSettingsJson.WithoutServers(provider.Type, LaunchSettings(provider));
        settings.Remove("disabledMcpServers");
        // A call without tools must not run a command either.
        if (noTools) settings["disableAllHooks"] = true;
        if (settings.Count == 0) return null;
        // Without the file claude would run without the user's deny rules and hooks, so the launch fails instead.
        return IldMcpServer.TryWriteConfigFile("ild-claude-settings", runContext.LoopRunId, settings, logger ?? NullLogger.Instance, environment)
            ?? throw new AgentTurnFailedException(NodeExecutionResult.Fail(
                $"Could not write the settings of {provider.Name} for Claude Code, so it was not started. The ILD log says why."));
    }

    internal static async Task<StreamResult> ReadStreamJsonAsync(
        StreamReader reader,
        Func<string, Task>? progressCallback,
        Action<string>? onSessionId,
        CancellationToken ct,
        Func<IReadOnlyList<RunBackgroundTask>, Task>? onBackgroundTasks = null,
        Func<int, int, Task>? onProviderRetry = null)
    {
        var raw = new StringBuilder();
        var content = new StringBuilder();
        string? sessionId = null;
        string? errorMessage = null;
        var sawJsonEvents = false;
        // A launch is one turn, or more when the CLI waits for background work and then gives the agent another turn (one `result`
        // each). The launch's text is every turn's text in order (minus a failed turn's text once a later turn follows); it failed when its last turn failed, unless an
        // earlier turn already answered: a later wake-up turn that fails then keeps the success. A turn ends at its `result`, but a launch that waited for a background subagent holds that `result` back until the
        // follow-up turn has run, so the follow-up turn is also told by the `init` that opens it: text that arrives after either starts the next
        // turn's answer.
        var turnEnded = false;
        // Where the current turn's text starts in `content`, and where a turn that failed started (cut when a later turn follows).
        int? turnStart = null;
        int? failedTurnStart = null;
        var turnBoundaries = new List<int>();
        var resultCount = 0;
        var answered = false;
        var sawInit = false;

        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            raw.AppendLine(line);

            var trimmed = line.Trim();
            if (string.IsNullOrEmpty(trimmed))
                continue;

            JsonDocument? doc;
            try
            {
                doc = JsonDocument.Parse(trimmed);
            }
            catch (JsonException)
            {
                continue;
            }

            sawJsonEvents = true;
            using var jsonDoc = doc;
            var root = jsonDoc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                continue;

            // `claude --output-format stream-json` emits these top-level event
            // shapes (see https://docs.anthropic.com/.../claude-code/sdk):
            //   { "type": "system", "subtype": "init", "session_id": ... }
            //   { "type": "assistant", "message": { "content": [...] } }
            //   { "type": "user",      "message": { "content": [...] } }   (tool results)
            //   { "type": "result",    "subtype": "...", "result": ..., "session_id": ..., "is_error": bool }
            if (TryGetString(root, "session_id", out var sid) && !string.IsNullOrWhiteSpace(sid))
            {
                var isFirst = sessionId is null;
                sessionId = sid;
                if (isFirst) FireSessionId(onSessionId, sid);
            }

            if (!TryGetString(root, "type", out var eventType))
                continue;

            if (string.Equals(eventType, "system", StringComparison.OrdinalIgnoreCase))
            {
                TryGetString(root, "subtype", out var systemSubtype);
                if (systemSubtype == "init")
                {
                    if (sawInit) turnEnded = true;
                    sawInit = true;
                }
                else if (systemSubtype == "background_tasks_changed" && onBackgroundTasks is not null
                    && root.TryGetProperty("tasks", out var tasks) && tasks.ValueKind == JsonValueKind.Array)
                {
                    await onBackgroundTasks(ReadBackgroundTasks(tasks)).ConfigureAwait(false);
                }
                else if (systemSubtype == "api_retry" && onProviderRetry is not null
                    && root.TryGetProperty("attempt", out var attempt) && attempt.TryGetInt32(out var attemptNumber)
                    && root.TryGetProperty("max_retries", out var maxRetries) && maxRetries.TryGetInt32(out var maxAttempts))
                {
                    // { "type": "system", "subtype": "api_retry", "attempt": 3, "max_retries": 10, "retry_delay_ms": 2276, "error_status": 502, "error": "..." }
                    await onProviderRetry(attemptNumber, maxAttempts).ConfigureAwait(false);
                }
            }
            else if (string.Equals(eventType, "assistant", StringComparison.OrdinalIgnoreCase)
                && root.TryGetProperty("message", out var message)
                && message.ValueKind == JsonValueKind.Object)
            {
                // A subagent's own messages carry the id of the tool call that started it; they are not the agent's reply.
                var fromSubagent = root.TryGetProperty("parent_tool_use_id", out var parent) && parent.ValueKind == JsonValueKind.String;
                var text = ExtractAssistantText(message);
                if (!string.IsNullOrEmpty(text))
                {
                    if (!fromSubagent)
                    {
                        if (turnEnded)
                        {
                            // A failed turn's text is a failure note, not a reply: a later turn replaces it.
                            if (failedTurnStart is { } failedStart)
                                content.Length = failedStart;
                            failedTurnStart = null;
                            turnStart = null;
                            turnEnded = false;
                        }
                        if (turnStart is null)
                        {
                            turnBoundaries.Add(content.Length);
                            if (content.Length > 0)
                            {
                                var trailing = 0;
                                while (trailing < 2 && trailing < content.Length && content[content.Length - 1 - trailing] == '\n')
                                    trailing++;
                                content.Append('\n', 2 - trailing);
                            }
                            turnStart = content.Length;
                        }
                        content.Append(text);
                    }
                    if (progressCallback is not null)
                        await progressCallback(text).ConfigureAwait(false);
                }

                // Tool calls are part of the run's complete picture but not of
                // the node's text output: surface them on the live stream only.
                if (progressCallback is not null)
                {
                    foreach (var marker in ExtractToolMarkers(message))
                        await progressCallback(marker).ConfigureAwait(false);
                }
            }
            else if (string.Equals(eventType, "result", StringComparison.OrdinalIgnoreCase))
            {
                turnEnded = true;
                var isError = root.TryGetProperty("is_error", out var errFlag)
                    && errFlag.ValueKind == JsonValueKind.True;
                // A follow-up turn that went well answers for an earlier one that did not, and one that fails after a turn answered does not undo it.
                resultCount++;
                errorMessage = null;
                var ranTurnStart = turnStart;
                turnStart = null;
                string? turnFailure = null;
                if (isError && TryGetString(root, "result", out var errResult) && !string.IsNullOrWhiteSpace(errResult))
                    turnFailure = errResult;
                else if (TryGetString(root, "subtype", out var subtype)
                    && subtype is "error_max_turns" or "error_during_execution")
                    turnFailure = subtype;

                if ((isError || turnFailure is not null) && answered)
                {
                    // The agent already gave its answer; a later wake-up turn that fails does not take it back.
                    // The nth result is the nth turn's, also when the first result was held back until the follow-up turn had run.
                    if (resultCount <= turnBoundaries.Count)
                        content.Length = Math.Min(content.Length, turnBoundaries[resultCount - 1]);
                    if (progressCallback is not null)
                        await progressCallback($"\n[claude-warning] A follow-up turn failed after the reply was complete: {turnFailure ?? "error"}\n").ConfigureAwait(false);
                    continue;
                }

                if (isError && ranTurnStart is { } erroredStart)
                    failedTurnStart = erroredStart;
                errorMessage = turnFailure;
                if (!isError && turnFailure is null && ranTurnStart is not null)
                    answered = true;
            }
        }

        return new StreamResult(content.ToString(), sessionId, errorMessage, sawJsonEvents, raw.ToString());
    }

    /// <summary>The live set of a <c>background_tasks_changed</c> event, which always carries all of it.</summary>
    private static List<RunBackgroundTask> ReadBackgroundTasks(JsonElement tasks)
    {
        var live = new List<RunBackgroundTask>();
        foreach (var task in tasks.EnumerateArray())
        {
            if (task.ValueKind != JsonValueKind.Object) continue;
            TryGetString(task, "task_type", out var kind);
            TryGetString(task, "description", out var description);
            TryGetString(task, "subagent_type", out var subagentType);
            live.Add(new RunBackgroundTask(kind ?? "task", description ?? string.Empty, string.IsNullOrEmpty(subagentType) ? null : subagentType));
        }
        return live;
    }

    private static string? ExtractAssistantText(JsonElement message)
    {
        if (!message.TryGetProperty("content", out var content))
            return null;

        if (content.ValueKind == JsonValueKind.String)
            return content.GetString();

        if (content.ValueKind != JsonValueKind.Array)
            return null;

        var sb = new StringBuilder();
        foreach (var item in content.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;

            // assistant content parts: { "type": "text", "text": "..." } and
            // tool_use parts which we ignore for display.
            if (TryGetString(item, "type", out var partType)
                && !string.Equals(partType, "text", StringComparison.OrdinalIgnoreCase))
                continue;

            if (TryGetString(item, "text", out var text) && !string.IsNullOrEmpty(text))
                sb.Append(text);
        }

        return sb.Length > 0 ? sb.ToString() : null;
    }

    /// <summary>
    /// Build readable markers for any <c>tool_use</c> parts in an assistant
    /// message (e.g. <c>\n[tool: Bash] npm test\n</c>). These feed the live view so
    /// the run's tool activity is visible, without polluting the node's text output.
    /// </summary>
    private static IEnumerable<string> ExtractToolMarkers(JsonElement message)
    {
        if (!message.TryGetProperty("content", out var content)
            || content.ValueKind != JsonValueKind.Array)
            yield break;

        foreach (var item in content.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;
            if (!TryGetString(item, "type", out var partType)
                || !string.Equals(partType, "tool_use", StringComparison.OrdinalIgnoreCase))
                continue;

            var arguments = item.TryGetProperty("input", out var input) ? input : default;
            yield return $"\n{ToolMarkerFormatter.Format(GetString(item, "name"), arguments)}\n";
        }
    }

    /// <summary>
    /// Records, in the run's home or on ILD's own machine in ILD's (ADR-0055), what Claude Code's interactive UI would otherwise ask on a first start: onboarding, trust of the
    /// folder, the permission bypass and, for an API key (here the gateway's placeholder), whether to use it. Other keys are kept.
    /// </summary>
    private async Task SkipFirstRunPromptsAsync(string worktreePath, string? approvedKey, CancellationToken ct)
    {
        var (home, own) = CliHomeFor(worktreePath);
        if (home is null) return;

        await MergeCliSettingsAsync(home, ".claude.json", own, root =>
        {
            root["hasCompletedOnboarding"] = true;
            ObjectAt(ObjectAt(root, "projects"), worktreePath)["hasTrustDialogAccepted"] = true;
            if (approvedKey is null) return;
            ApproveKey(root, approvedKey);
        }, ct);

        await MergeCliSettingsAsync(
            home, Path.Combine(".claude", "settings.json"), own, root => root["skipDangerousModePermissionPrompt"] = true, ct);
    }

    /// <summary>Takes back a placeholder's approval from ILD's own home; a run's home goes with its run. Never throws.</summary>
    private async Task ForgetApprovedKeyAsync(string worktreePath, string approvedKey)
    {
        var (home, own) = CliHomeFor(worktreePath);
        if (home is null || !own) return;
        try
        {
            await MergeCliSettingsAsync(home, ".claude.json", own, root =>
            {
                if (root["customApiKeyResponses"]?["approved"] is not JsonArray approved) return;
                foreach (var entry in approved.Where(e => e?.ToString() == approvedKey).ToList())
                    approved.Remove(entry);
            }, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not remove a placeholder's approval from the Claude Code settings: {Reason}", ex.Message);
        }
    }

    /// <summary>The session files of the worktree's project, not those of subagents below them, with their lengths.</summary>
    private async Task<Dictionary<string, long?>> SessionFileLengthsAsync(string worktreePath, CancellationToken ct)
    {
        var lengths = new Dictionary<string, long?>(StringComparer.Ordinal);
        if (SessionFilePath(worktreePath, "any") is not { } sample) return lengths;
        var directory = Path.GetDirectoryName(sample)!;
        foreach (var (path, _) in await RunHost.ListFilesAsync(directory, "*.jsonl", ct))
            if (Path.GetDirectoryName(path) == directory)
                lengths[Path.GetFileNameWithoutExtension(path)] = await RunHost.GetFileLengthAsync(path, ct);
        return lengths;
    }

    private async Task TryRestoreSessionJsonlAsync(AgentExecutionContext ctx, string sessionId, string worktreePath)
    {
        if (ScopeFactory is null) return;

        // Claude keeps its session files in the shared credential store, which the
        // agent can write, so they are only checked, written and read through the run host
        // (see AgentWritableFiles), never through a link.
        var path = SessionFilePath(worktreePath, sessionId);
        if (path is null || await RunHost.FileExistsAsync(path, ctx.Cancel)) return;

        try
        {
            await RestoreSessionFileAsync(ctx, sessionId, path, SessionSnapshotFormats.ClaudeJsonl);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or AgentTerminalRefusedException))
        {
            _logger.LogWarning(ex, "Could not restore Claude session {SessionId}, so it resumes without its saved history: {Reason}", sessionId, ex.Message);
        }
    }

    /// <summary>The totals the session's transcript says it reached, none when it has none; null when they cannot be read (logged).</summary>
    private async Task<ClaudeSessionTotals?> ReadSessionBeforeAsync(string sessionId, string worktreePath, CancellationToken ct)
    {
        var path = SessionFilePath(worktreePath, sessionId);
        if (path is null) return null;

        try
        {
            return await AdapterUsageParser.ParseClaudeSessionTotalsBeforeAsync(SessionLinesFromEnd(path, ct), sessionId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not read the cost of Claude session {SessionId}, so this turn's cost is recorded as unknown: {Reason}", sessionId, ex.Message);
            return null;
        }
    }

    /// <summary>The length of the session's transcript, zero when it has none; null when it cannot be read (logged).</summary>
    private async Task<long?> ReadSessionLengthAsync(string sessionId, string worktreePath, CancellationToken ct)
    {
        var path = SessionFilePath(worktreePath, sessionId);
        if (path is null) return null;

        try
        {
            return await RunHost.GetFileLengthAsync(path, ct) ?? 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not measure Claude session {SessionId}, so this turn's usage is not recorded if it does not finish: {Reason}", sessionId, ex.Message);
            return null;
        }
    }

    private async Task<bool> TryPersistSessionJsonlAsync(AgentExecutionContext ctx, string sessionId, string worktreePath)
    {
        var path = SessionFilePath(worktreePath, sessionId);
        if (path is null) return true;

        return await PersistSessionFileAsync(ctx, sessionId, path, SessionSnapshotFormats.ClaudeJsonl, _logger);
    }

    private string? SessionFilePath(string worktreePath, string sessionId)
        => SessionFilePath(RunHost, worktreePath, sessionId, EnvironmentVariables);

    /// <summary>Where Claude keeps the session: under the home the run's host says its CLIs run with, otherwise under ours.</summary>
    internal static string? SessionFilePath(IRunWorkspace host, string worktreePath, string sessionId, IProcessEnvironment environment)
        => host.RunHomeFor(worktreePath) is { } home && !string.IsNullOrEmpty(sessionId)
            ? Path.Combine(home, ".claude", "projects", EncodeWorktreePath(worktreePath), $"{sessionId}.jsonl")
            : GetSessionFilePath(worktreePath, sessionId, environment);

    // Claude keeps its sessions under the HOME it runs with, which on this machine is ours.
    public static string? GetSessionFilePath(string worktreePath, string sessionId)
        => GetSessionFilePath(worktreePath, sessionId, ProcessEnvironment.Current);

    /// <inheritdoc cref="GetSessionFilePath(string, string)"/>
    /// <param name="environment">Where our own <c>HOME</c> is read.</param>
    internal static string? GetSessionFilePath(string worktreePath, string sessionId, IProcessEnvironment environment)
    {
        if (string.IsNullOrEmpty(worktreePath) || string.IsNullOrEmpty(sessionId)) return null;
        return GetProjectsRoot(environment) is { } projects
            ? Path.Combine(projects, EncodeWorktreePath(worktreePath), $"{sessionId}.jsonl")
            : null;
    }

    /// <summary>The <c>.claude/projects</c> directory under the <c>HOME</c> Claude runs with.</summary>
    internal static string? GetProjectsRoot(IProcessEnvironment environment)
    {
        var home = environment.Get("HOME");
        if (string.IsNullOrEmpty(home))
            home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrEmpty(home) ? null : Path.Combine(home, ".claude", "projects");
    }

    // Claude Code stores per-cwd session JSONL files under
    // ~/.claude/projects/<encoded-cwd>/. The encoding maps both path separators
    // and dots to dashes (e.g. /home/ild/wi-1.2 -> -home-ild-wi-1-2). Mapping
    // only '/' left dotted worktree paths pointing at the wrong directory, so
    // snapshot persist/restore silently no-op'd. If Anthropic ever changes the
    // rule, restore/persist still no-op (path miss) rather than misbehave.
    public static string EncodeWorktreePath(string path) => path.Replace('/', '-').Replace('.', '-');
}
