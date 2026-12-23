using ILD.Core.Services.Implementations.Files;
using ILD.Core.Services.RunHosts;
using ILD.Core.Services.RunHosts.Local;
using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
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
    public override ConfigFieldDescriptor[] ConfigSchema => [CustomMcpServersField, ExtraArgsField];
    public override AdapterModelSupport ModelSupport => AdapterModelSupport.Optional;
    public override AgentAdapterTraits Traits => TypeTraits;
    public override string? InteractiveUnavailableReason => null;

    public override async Task<bool> HasSessionAsync(Guid runId, string worktreePath, string sessionId, CancellationToken ct)
        => IsSessionFileName(sessionId)
            && (await base.HasSessionAsync(runId, worktreePath, sessionId, ct)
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

    protected override string CliName => "claude-code";
    protected override string StartHelp
        => "install or update Claude Code from the AI Provider page (or make sure the claude CLI is on PATH), and make sure the provider has its long-lived token (open the provider terminal).";
    protected override ILogger Logger => _logger;

    protected override CliAgentTurn CreateTurn(AgentExecutionContext ctx, string worktreePath, Lazy<ModelGatewayLease?> gateway)
        => new Turn(this, ctx, worktreePath, gateway);

    private sealed class Turn(ClaudeCodeAdapter adapter, AgentExecutionContext ctx, string worktreePath, Lazy<ModelGatewayLease?> gateway) : CliAgentTurn
    {
        private string? _mcpConfigPath;
        private decimal? _sessionCostBefore = 0m;
        private StreamResult? _stdout;
        private string? _approvedKey;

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
                _sessionCostBefore = await adapter.ReadSessionCostBeforeAsync(sessionId, worktreePath, ctx.Cancel);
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
                ctx.Interactive, newSessionId: ctx.Interactive && ResumeSessionId is null ? ctx.SessionId : null);
            var environment = new Dictionary<string, string?>(StringComparer.Ordinal);
            if (gateway.Value is { } lease) ApplyGateway(environment, lease, ctx.Provider);
            if (ctx.Interactive)
            {
                // Claude Code remembers an approved key by its last 20 characters.
                if (environment.GetValueOrDefault("ANTHROPIC_API_KEY") is { Length: > 0 } key)
                    _approvedKey = key[^Math.Min(20, key.Length)..];
                await adapter.SkipFirstRunPromptsAsync(worktreePath, _approvedKey, ctx.Cancel);
            }
            return new AgentLaunch(psi, environment);
        }

        // What the project's session directory held when the terminal opened, by length: what it gained since is the terminal's.
        private Dictionary<string, long?> _sessionsBefore = new(StringComparer.Ordinal);

        public override async Task PrepareInteractiveAsync()
            => _sessionsBefore = await adapter.SessionFileLengthsAsync(worktreePath, ctx.Cancel);

        // The session the terminal was opened on, and any other the CLI started or continued in it, as /clear and /resume do.
        public override async Task SaveInteractiveSessionsAsync(CancellationToken ct)
        {
            try
            {
                foreach (var (path, length) in await adapter.SessionFileLengthsAsync(worktreePath, ct))
                {
                    var sessionId = Path.GetFileNameWithoutExtension(path);
                    if (sessionId == ctx.SessionId || !_sessionsBefore.TryGetValue(path, out var before) || before != length)
                        await adapter.TryPersistSessionJsonlAsync(ctx with { Cancel = ct }, sessionId, worktreePath);
                }
            }
            catch (Exception ex)
            {
                adapter._logger.LogWarning(ex, "Could not save the sessions of run {RunId}'s agent terminal: {Reason}", ctx.RunContext.LoopRunId, ex.Message);
            }
        }

        // The placeholder is new for every launch, so its approval goes with the terminal rather than piling up.
        public override async ValueTask DisposeAsync()
        {
            if (_approvedKey is { } key)
                await adapter.ForgetApprovedKeyAsync(worktreePath, key);
        }

        public override Task SendInputAsync(IRunProcess process) => WritePromptAsync(process, ctx.Prompt, ctx.Cancel);

        public override async Task ReadStdoutAsync(StreamReader stdout)
            => _stdout = await ReadStreamJsonAsync(stdout, ctx.ProgressCallback, ctx.OnSessionId, ctx.Cancel, ctx.OnBackgroundTasks, ctx.OnProviderRetry);

        public override StreamResult ParseStream() => _stdout!;

        // The earlier total only counts when Claude answered on the session it was asked to resume.
        public override Task<TokenUsage?> UsageAsync()
            => Task.FromResult(AdapterUsageParser.ParseClaude(
                _stdout!.RawStdout, _stdout.SessionId is null || _stdout.SessionId == ResumeSessionId ? _sessionCostBefore : 0m));
    }

    /// <summary>The flags <see cref="BuildRunProcessStartInfo"/> sets, which a provider's extra CLI arguments may not repeat.</summary>
    internal static readonly string[] ReservedCliFlags =
        ["--print", "-p", "--output-format", "--verbose", "--tools", "--strict-mcp-config", "--no-session-persistence",
         "--add-dir", "--permission-mode", "--mcp-config", "--resume", "-r", "--session-id"];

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
        string? newSessionId = null)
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

        foreach (var server in selected.Custom)
            servers[server.Name] = CustomMcpServers.BuildCustomMcpEntry(server);

        return servers.Count == 0
            ? null
            : IldMcpServer.TryWriteConfigFile(
                "ild-claude-mcp", runContext.LoopRunId, new Dictionary<string, object?> { ["mcpServers"] = servers },
                logger ?? NullLogger.Instance, environment);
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

        await MergeJsonFileAsync(home, ".claude.json", own, root =>
        {
            root["hasCompletedOnboarding"] = true;
            ObjectAt(ObjectAt(root, "projects"), worktreePath)["hasTrustDialogAccepted"] = true;
            if (approvedKey is null) return;
            var responses = ObjectAt(root, "customApiKeyResponses");
            if (responses["approved"] is not JsonArray approved)
                responses["approved"] = approved = [];
            approved.Add((JsonNode)approvedKey);
        }, ct);

        await MergeJsonFileAsync(
            home, Path.Combine(".claude", "settings.json"), own, root => root["skipDangerousModePermissionPrompt"] = true, ct);
    }

    /// <summary>Takes back a placeholder's approval from ILD's own home; a run's home goes with its run. Never throws.</summary>
    private async Task ForgetApprovedKeyAsync(string worktreePath, string approvedKey)
    {
        var (home, own) = CliHomeFor(worktreePath);
        if (home is null || !own) return;
        try
        {
            await MergeJsonFileAsync(home, ".claude.json", own, root =>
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

    /// <summary>The <c>HOME</c> the CLI runs with, and whether it is that of the user ILD runs as rather than a run's own.</summary>
    private (string? Home, bool Own) CliHomeFor(string worktreePath)
    {
        if (RunHost.RunHomeFor(worktreePath) is { } runHome) return (runHome, false);
        return (EnvironmentVariables.Get("HOME") is { Length: > 0 } home ? home : null, true);
    }

    // The user's settings stay readable: by default && and é are written as \u escapes.
    private static readonly JsonSerializerOptions ConfigJson = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // One at a time, so two terminals opening or closing do not drop each other's change. Only for ILD's own home, which they share:
    // a run's container that stops answering must not hold up every other run's terminal.
    private static readonly SemaphoreSlim ConfigWrites = new(1, 1);

    /// <summary>
    /// A file of ILD's <paramref name="own"/> home is the user's, so links in it are kept and it is replaced whole
    /// (<see cref="OwnUserFiles"/>). A run's home the agent can write, so there a link at the file or a folder of it is refused.
    /// </summary>
    private async Task MergeJsonFileAsync(string home, string file, bool own, Action<JsonObject> change, CancellationToken ct)
    {
        var path = Path.Combine(home, file);
        if (own) await ConfigWrites.WaitAsync(ct);
        try
        {
            string? text;
            bool unread;
            if (own)
            {
                unread = false;
                try { text = await OwnUserFiles.ReadAsync(path, ct); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(ex, "{Path} cannot be read", path);
                    (text, unread) = (null, true);
                }
            }
            else
            {
                var resolved = await RunHost.ResolveLinksAsync([home, path], ct);
                if (resolved[0] is not { } realHome || resolved[1] is not { } real)
                    throw new AgentTerminalRefusedException($"ILD could not check {path} for links in the run's home. Try again.");
                if (real != Path.Combine(realHome, file))
                    throw new AgentTerminalRefusedException($"{path} is reached through a link, which ILD does not follow in a run's home. Remove the link, then open the agent again.");
                text = await RunHost.ReadTextFileAsync(path, ct);
                unread = text is null && await RunHost.FileExistsAsync(path, ct);
            }

            JsonObject? root = null;
            try { root = JsonNode.Parse(string.IsNullOrWhiteSpace(text) ? "{}" : text) as JsonObject; }
            catch (JsonException ex) { _logger.LogWarning(ex, "{Path} is not JSON", path); }
            // Never written over: it holds the CLI's own state and, on ILD's machine, a person's settings.
            if (unread || root is null)
                throw new AgentTerminalRefusedException($"{path} cannot be read as a JSON object, so ILD leaves it as it is. Repair or remove it, then open the agent again.");
            var before = root.DeepClone();
            change(root);
            if (JsonNode.DeepEquals(before, root)) return;

            if (own)
            {
                await OwnUserFiles.ReplaceAsync(path, root.ToJsonString(ConfigJson), ct);
                return;
            }
            await RunHost.CreateDirectoryAsync(Path.GetDirectoryName(path)!, ct);
            using var content = new MemoryStream(Encoding.UTF8.GetBytes(root.ToJsonString(ConfigJson)));
            await RunHost.ReplaceFileAsync(path, content, ct);
        }
        finally
        {
            if (own) ConfigWrites.Release();
        }
    }

    private static JsonObject ObjectAt(JsonObject parent, string name)
    {
        if (parent[name] is JsonObject child) return child;
        parent[name] = child = [];
        return child;
    }

    /// <summary>The session files of the worktree's project, not those of subagents below them, with their lengths.</summary>
    private async Task<Dictionary<string, long?>> SessionFileLengthsAsync(string worktreePath, CancellationToken ct)
    {
        var lengths = new Dictionary<string, long?>(StringComparer.Ordinal);
        if (SessionFilePath(worktreePath, "any") is not { } sample) return lengths;
        var directory = Path.GetDirectoryName(sample)!;
        foreach (var (path, _) in await RunHost.ListFilesAsync(directory, "*.jsonl", ct))
            if (Path.GetDirectoryName(path) == directory)
                lengths[path] = await RunHost.GetFileLengthAsync(path, ct);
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

    /// <summary>The cost the session's transcript says it reached, zero when it has none; null when it cannot be read (logged).</summary>
    private async Task<decimal?> ReadSessionCostBeforeAsync(string sessionId, string worktreePath, CancellationToken ct)
    {
        var path = SessionFilePath(worktreePath, sessionId);
        if (path is null) return null;

        try
        {
            return await AdapterUsageParser.ParseClaudeSessionCostBeforeAsync(SessionLinesFromEnd(path, ct), sessionId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not read the cost of Claude session {SessionId}, so this turn's cost is recorded as unknown: {Reason}", sessionId, ex.Message);
            return null;
        }
    }

    private async Task TryPersistSessionJsonlAsync(AgentExecutionContext ctx, string sessionId, string worktreePath)
    {
        var path = SessionFilePath(worktreePath, sessionId);
        if (path is null) return;

        await PersistSessionFileAsync(ctx, sessionId, path, SessionSnapshotFormats.ClaudeJsonl, _logger);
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
