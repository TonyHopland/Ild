using ILD.Core.Services.Implementations.CliConfigure;
using ILD.Core.Services.Implementations.Network;
using ILD.Core.Services.Implementations.Files;
using ILD.Core.Services.RunHosts.Local;
using ILD.Core.Services.RunHosts;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ILD.Core.Services.Implementations.ModelGateway;
using ILD.Core.Services.Interfaces;
using ILD.Data;
using ILD.Data.DTOs;
using ILD.Data.Enums;
using ILD.Data.Entities;
using ILD.Data.Stores;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ILD.Core.Services.Implementations.Adapters;

/// <summary>
/// Runs OpenAI's <c>codex</c> CLI headlessly as <c>codex exec --json</c>.
/// Authentication is handled by the CLI itself: the user signs in once from the
/// provider terminal (ChatGPT, "Sign in with Device Code"), which stores
/// credentials under <c>~/.codex</c>, so <see cref="AiProvider.BaseUrl"/> and
/// <see cref="AiProvider.ApiKey"/> are ignored. <see cref="AiProvider.Model"/> is
/// passed as <c>-m</c> when set; blank leaves the CLI's own default.
///
/// Codex runs with <c>--dangerously-bypass-approvals-and-sandbox</c>: it cannot
/// prompt headlessly, and the run host and the egress proxy (ADR-0019)
/// are the sandbox. Of the per-node tool allowlist only <c>ild</c> applies.
///
/// The provider's settings, its MCP servers among them, are written to the <c>config.toml</c> of a
/// <c>CODEX_HOME</c> of the run's own. The <c>ild</c> server is a <c>-c mcp_servers.ild=…</c> override, which sits in
/// codex's argv, so it reads its URL and token from a file named by <c>ILD_MCP_ENV_FILE</c>.
/// </summary>
public sealed class CodexAdapter : CliAgentAdapterBase
{
    private readonly ILogger _logger;
    private readonly EgressCredentials? _credentials;

    public CodexAdapter(ILogger<CodexAdapter>? logger = null, IProcessEnvironment? environment = null, EgressCredentials? credentials = null)
        : base(environment)
    {
        _credentials = credentials;
        _logger = logger ?? NullLogger<CodexAdapter>.Instance;
    }

    public CodexAdapter(
        IServiceScopeFactory scopeFactory, ILogger<CodexAdapter>? logger = null, IProcessEnvironment? environment = null, EgressCredentials? credentials = null)
        : base(scopeFactory, environment)
    {
        _credentials = credentials;
        _logger = logger ?? NullLogger<CodexAdapter>.Instance;
    }

    /// <summary>How long a terminal's open waits for codex to list its models.</summary>
    internal TimeSpan ModelListTimeout { get; init; } = TimeSpan.FromSeconds(30);

    public override string Name => "Codex";
    public override string[] SupportedProviderTypes => ["codex"];

    public override ConfigFieldDescriptor[] ConfigSchema => [ExtraArgsField];
    public override AdapterModelSupport ModelSupport => AdapterModelSupport.Optional;
    public override AgentAdapterTraits Traits => TypeTraits;

    public override CredentialPath? CredentialPathFor(AiProvider provider) => CredentialPath.Gateway;

    internal const string GatewayProviderId = "ild";

    /// <summary>Where the terminal UI reads the run's placeholder from, in place of a login.</summary>
    internal const string TerminalKeyVariable = "ILD_CODEX_KEY";

    /// <summary>
    /// Points codex at the model gateway through a provider of its own that keeps the ChatGPT login but
    /// talks HTTP (the built-in one upgrades to a WebSocket the gateway does not relay). The run gets a
    /// <c>CODEX_HOME</c> of its own whose login holds the run's token as the access token, so every
    /// request codex makes carries it; the real login stays in the credential store (ADR-0031). The terminal UI takes the
    /// token from <see cref="TerminalKeyVariable"/> instead: with a ChatGPT login it asks for account details the gateway
    /// does not serve.
    /// </summary>
    public static void ApplyGateway(ProcessStartInfo psi, IDictionary<string, string?> environment, ModelGatewayLease gateway, string codexHome, bool interactive = false)
    {
        var chatGpt = gateway.UrlFor(GatewayRoutes.ChatGpt);
        string[] settings =
        [
            $"chatgpt_base_url=\"{chatGpt}\"",
            $"model_providers.{GatewayProviderId}={{name=\"ild\",base_url=\"{chatGpt}/codex\",wire_api=\"responses\",{(interactive ? $"requires_openai_auth=false,env_key=\"{TerminalKeyVariable}\"" : "requires_openai_auth=true")},supports_websockets=false}}",
            $"model_provider=\"{GatewayProviderId}\"",
        ];
        // Before the extra arguments and `resume`; headless, after `exec`.
        var at = interactive ? 0 : 1;
        for (var i = 0; i < settings.Length; i++)
        {
            psi.ArgumentList.Insert(at + 2 * i, "-c");
            psi.ArgumentList.Insert(at + 1 + 2 * i, settings[i]);
        }
        if (interactive) environment[TerminalKeyVariable] = gateway.Token;
        environment["CODEX_HOME"] = codexHome;
        environment["OPENAI_API_KEY"] = null;
    }

    /// <summary>The directory removed with the run: codex's home for a gateway run.</summary>
    public static Task<bool> DeleteRunFilesAsync(Guid runOrChatId, CancellationToken ct = default)
        => AgentWritableFiles.DeleteAsync([RunCodexHome(runOrChatId)], ct);

    private const string HomeDirSegment = "ild-codex-home";

    /// <summary>Where the homes are under the scratch root, and the files in one that hold a launch's settings.</summary>
    internal static (string Segment, string[] Files) SettingsFilesInHome => (HomeDirSegment, ["config.toml"]);

    private static string RunCodexHome(Guid runOrChatId)
        => Path.Combine(AgentIsolation.ScratchRoot, HomeDirSegment, runOrChatId.ToString("N"));

    /// <summary>The <c>auth.json</c> codex reads in the agent's home: a ChatGPT login with nothing in it that works anywhere.</summary>
    internal static string BuildPlaceholderLogin(DateTimeOffset now, string runToken)
    {
        static string Segment(object value)
            => Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(value)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var idToken = string.Join('.',
            Segment(new { alg = "none", typ = "JWT" }),
            Segment(new Dictionary<string, object>
            {
                ["email"] = "agent@ild.invalid",
                ["exp"] = now.AddYears(1).ToUnixTimeSeconds(),
                ["https://api.openai.com/auth"] = new Dictionary<string, object>
                {
                    ["chatgpt_account_id"] = "ild-placeholder",
                    ["chatgpt_plan_type"] = "plus",
                },
            }),
            "ild");
        return JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["auth_mode"] = "chatgpt",
            ["OPENAI_API_KEY"] = null,
            ["tokens"] = new Dictionary<string, object>
            {
                ["id_token"] = idToken,
                ["access_token"] = runToken,
                ["refresh_token"] = "ild-placeholder-refresh",
                ["account_id"] = "ild-placeholder",
            },
            ["last_refresh"] = now.UtcDateTime.ToString("O"),
        });
    }


    protected override string CliName => "codex";
    protected override string StartHelp
        => "install or update Codex from Settings → AI Providers (or make sure the codex CLI is on PATH), and make sure you are signed in (use Sign in under Settings → AI Providers and sign in with ChatGPT).";
    protected override ILogger Logger => _logger;

    protected override CliAgentTurn CreateTurn(AgentExecutionContext ctx, string worktreePath, Lazy<ModelGatewayLease?> gateway)
        => new Turn(this, ctx, worktreePath, gateway);

    public override async Task<bool> HasSessionAsync(AiProvider provider, Guid runId, string worktreePath, string sessionId, CancellationToken ct)
    {
        if (!IsSessionId(sessionId)) return false;
        if (await base.HasSessionAsync(provider, runId, worktreePath, sessionId, ct)) return true;
        var home = RunHost.RunHomeFor(worktreePath) is { } runHome ? Path.Combine(runHome, ".codex") : RunCodexHome(runId);
        return await TryFindRolloutAsync(Path.Combine(home, "sessions"), sessionId, ct) is not null;
    }

    private sealed class Turn(CodexAdapter adapter, AgentExecutionContext ctx, string worktreePath, Lazy<ModelGatewayLease?> gateway) : CliAgentTurn
    {
        private IReadOnlyList<CodexMcpServer> _mcpServers = [];
        private string? _configFile;
        private string? _codexHome;
        private string? _sessionsDirectory;
        private (string SessionId, string? Path)? _rollout;
        private StreamResult? _stdout;
        // Kept apart from _stdout, which a killed CLI leaves unset.
        private string? _streamSessionId;
        // The resumed rollout and how long it was before the launch; null when that could not be read.
        private (string Path, long Length)? _rolloutBefore;

        public override string BinaryPath { get; } = AiProviderConfig.Parse(ctx.Provider.Config)
            .BinaryPathOr(ManagedAgentInstall.ResolveCommand(ManagedAgentCatalog.Codex, adapter.EnvironmentVariables));

        public override Task PrepareAsync()
        {
            _mcpServers = WriteMcpServers(ctx.Provider, ctx.RunContext, ctx.ToolAllowlist, ctx.ChatSessionId, adapter._logger, adapter.RunFacingEnvironmentFor(ctx), ctx.NoTools);
            foreach (var server in _mcpServers)
                Files.Add(server.ConfigFile);

            _codexHome = adapter.RunHost.RunHomeFor(worktreePath) is { } runHome
                ? Path.Combine(runHome, ".codex")
                : gateway.Value is null ? adapter.UserCodexHome() : RunCodexHome(OwnerOf(ctx));
            _sessionsDirectory = _codexHome is null ? null : Path.Combine(_codexHome, "sessions");
            return Task.CompletedTask;
        }

        public override BlankOutput BlankOutput => BlankOutput.Failure;

        // codex reports a failed turn as an event; the exit code does not say which failure it was.
        public override bool ProviderErrorIsTheFailure => true;

        public override bool IsSessionId(string sessionId) => CodexAdapter.IsSessionId(sessionId);

        // A source with no snapshot leaves nothing to restore, so a new thread starts.
        public override async Task<bool> RestoreSessionAsync(string sessionId)
        {
            if (_sessionsDirectory is not null)
                await adapter.TryRestoreRolloutAsync(ctx, _sessionsDirectory, sessionId);
            // A step goes on without it, on a new thread; a terminal asked for this one.
            return !ctx.Interactive
                || _sessionsDirectory is not null && await adapter.TryFindRolloutAsync(_sessionsDirectory, sessionId, ctx.Cancel) is not null;
        }

        public override async Task<string?> ReadSessionAsync(string? sessionId)
        {
            var resumable = await adapter.ResumableSessionAsync(sessionId, _sessionsDirectory, ctx.Cancel);
            // Not through RolloutAsync, whose answer is kept: the turn's rollout is looked for after the turn.
            if (resumable is not null && await adapter.TryFindRolloutAsync(_sessionsDirectory!, resumable, ctx.Cancel) is { } rollout
                && await adapter.TryReadRolloutLengthAsync(rollout, resumable, ctx.Cancel) is { } length)
                _rolloutBefore = (rollout, length);
            return resumable;
        }

        // codex names its rollout files after the thread and writes them under its own home, so the file is looked for after the turn.
        public override async Task<string?> SaveSessionAsync(string sessionId)
        {
            if (await RolloutAsync(sessionId) is { } rollout)
                await adapter.PersistSessionFileAsync(ctx, sessionId, rollout, SessionSnapshotFormats.CodexJsonl, adapter._logger);
            return null;
        }

        private async Task<string?> RolloutAsync(string sessionId, CancellationToken? limit = null)
        {
            if (_rollout is { } known && known.SessionId == sessionId) return known.Path;
            var path = IsSessionId(sessionId) && _sessionsDirectory is not null
                ? await adapter.TryFindRolloutAsync(_sessionsDirectory, sessionId, limit ?? ctx.Cancel)
                : null;
            _rollout = (sessionId, path);
            return path;
        }

        protected override async Task<IReadOnlyDictionary<string, long?>> SessionStampsAsync(CancellationToken ct)
        {
            var stamps = new Dictionary<string, long?>(StringComparer.Ordinal);
            if (_sessionsDirectory is null) return stamps;
            var worktree = await adapter.WorktreeNamesAsync(worktreePath, ct);
            foreach (var (path, firstLine) in await adapter.RunHost.ListFilesAsync(_sessionsDirectory, "rollout-*.jsonl", ct))
                if (ReadSessionMeta(firstLine) is { } meta && worktree.Contains(meta.Cwd, StringComparer.Ordinal))
                    stamps[meta.Id] = await adapter.RunHost.GetFileLengthAsync(path, ct);
            return stamps;
        }

        protected override async Task<bool> SaveInteractiveSessionAsync(string sessionId, CancellationToken ct)
            => await adapter.TryFindRolloutAsync(_sessionsDirectory!, sessionId, ct) is { } rollout
                && await adapter.PersistSessionFileAsync(ctx with { Cancel = ct }, sessionId, rollout, SessionSnapshotFormats.CodexJsonl, adapter._logger);

        private readonly TerminalSessionReader _usage = new();

        protected override async Task<Func<TokenUsage?>?> InteractiveUsageAsync(string sessionId, long? opened, CancellationToken ct)
        {
            if (await adapter.TryFindRolloutAsync(_sessionsDirectory!, sessionId, ct) is not { } rollout) return null;
            return await adapter.ReadTerminalUsageAsync(
                _usage, sessionId, rollout, opened ?? 0, () => adapter.OpenCodexTallyAsync(Terminal, _sessionsDirectory!, rollout, opened, ct), ct);
        }

        public override async Task<AgentLaunch> LaunchAsync()
        {
            var environment = new Dictionary<string, string?>(StringComparer.Ordinal);
            await WriteConfigAsync();
            var extraArgs = ExtraCliArgs.ForLaunch(ctx.Provider, adapter._logger);
            var psi = ctx.Interactive
                ? BuildInteractiveStartInfo(BinaryPath, await adapter.WorktreeNamesAsync(worktreePath, ctx.Cancel), ResumeSessionId, ctx.Provider.Model, _mcpServers, await ModelMigrationsAsync(), extraArgs)
                : BuildRunProcessStartInfo(BinaryPath, worktreePath, ResumeSessionId, ctx.AdditionalAllowedDirectories, ctx.Provider.Model, _mcpServers, extraArgs);
            if (gateway.Value is { } lease && _codexHome is not null)
            {
                await adapter.RunHost.CreateDirectoryAsync(_codexHome, ctx.Cancel);
                var login = Path.Combine(_codexHome, "auth.json");
                // The terminal UI would use a login an earlier step left, so it goes; every step writes its own.
                if (ctx.Interactive)
                    await adapter.RunHost.DeleteAsync([login], ctx.Cancel);
                else
                    await adapter.RunHost.WritePrivateFileAsync(login, BuildPlaceholderLogin(DateTimeOffset.UtcNow, lease.Token), ctx.Cancel);
                ApplyGateway(psi, environment, lease, _codexHome, ctx.Interactive);
            }
            return new AgentLaunch(psi, environment);
        }

        // In a home of this run's own, never in the one ILD shares with every agent of its machine.
        private async Task WriteConfigAsync()
        {
            if (_codexHome is null || adapter.RunHost.RunHomeFor(worktreePath) is null && gateway.Value is null)
            {
                adapter._logger.LogWarning("Codex runs without the settings of AI provider {ProviderName}: it has no home of its own for them", ctx.Provider.Name);
                return;
            }
            var config = BuildConfig(
                ctx.Provider, ctx.RunContext, ctx.NetworkMode, ctx.ChatSessionId, adapter.RunFacingEnvironmentFor(ctx), adapter._credentials, adapter._logger, ctx.NoTools);
            await adapter.RunHost.CreateDirectoryAsync(_codexHome, ctx.Cancel);
            _configFile = Path.Combine(_codexHome, "config.toml");
            await adapter.RunHost.WritePrivateFileAsync(_configFile, CodexToml.FromJson(config), ctx.Cancel);
        }

        public override async ValueTask DisposeAsync()
        {
            if (_configFile is null) return;
            try { await adapter.RunHost.DeleteAsync([_configFile]); }
            catch (Exception ex) { adapter._logger.LogWarning(ex, "Could not remove {Path}: {Reason}", _configFile, ex.Message); }
        }

        // The terminal UI asks on a start whether to move to a newer model; each move codex knows of is answered before it asks.
        private async Task<IReadOnlyList<(string From, string To)>> ModelMigrationsAsync()
        {
            try
            {
                var psi = new ProcessStartInfo(BinaryPath)
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = worktreePath,
                };
                foreach (var argument in (string[])["debug", "models", "--bundled"])
                    psi.ArgumentList.Add(argument);
                // The open holds the run meanwhile, so a codex that hangs is not waited for long.
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ctx.Cancel);
                limit.CancelAfter(adapter.ModelListTimeout);
                var (exitCode, stdout, stderr) = await adapter.RunCliCommandAsync(psi, ctx with { Cancel = limit.Token });
                if (exitCode != 0)
                    throw new InvalidOperationException($"codex debug models ended with exit code {exitCode}: {stderr.Trim()}");
                return ParseModelMigrations(stdout);
            }
            catch (Exception ex) when (!ctx.Cancel.IsCancellationRequested)
            {
                adapter._logger.LogWarning(ex, "Could not list codex's models, so it may ask to move to a newer one: {Reason}", ex.Message);
                return [];
            }
        }

        // `-` as the prompt makes codex exec read it from stdin, to the end.
        public override Task SendInputAsync(IRunProcess process) => WritePromptAsync(process, ctx.Prompt, ctx.Cancel);

        public override async Task ReadStdoutAsync(StreamReader stdout)
            => _stdout = await ReadEventsAsync(stdout, ctx.ProgressCallback, sid =>
            {
                _streamSessionId = sid;
                ctx.OnSessionId?.Invoke(sid);
            }, ctx.Cancel);

        public override StreamResult ParseStream() => _stdout!;

        public override async Task<TokenUsage?> UsageAsync()
        {
            var stdout = _stdout!;
            var sessionId = stdout.SessionId ?? ResumeSessionId;
            var resumed = ResumeSessionId is not null && (stdout.SessionId is null || stdout.SessionId == ResumeSessionId);

            // A new thread counts from zero; a resumed one counts on from its earlier total.
            if (!resumed) return AdapterUsageParser.ParseCodex(stdout.RawStdout, NoUsage);
            return await adapter.TryReadTotalBeforeLastTurnAsync(await RolloutAsync(sessionId!), sessionId!, ctx.Cancel) is { } totalBefore
                ? AdapterUsageParser.ParseCodex(stdout.RawStdout, totalBefore)
                : null;
        }

        public override async Task<TokenUsage?> StoppedUsageAsync(CancellationToken ct)
        {
            var sessionId = _streamSessionId ?? ResumeSessionId;
            if (sessionId is null || await RolloutAsync(sessionId, ct) is not { } rollout)
                return null;
            // A new thread's rollout is all this turn's; a resumed one only counts if it is the file that was measured.
            if ((sessionId != ResumeSessionId ? 0 : _rolloutBefore is { } before && before.Path == rollout ? before.Length : (long?)null) is not { } from
                || await adapter.RunHost.GetFileLengthAsync(rollout, ct) is not { } length || length < from)
                return null;
            return await AdapterUsageParser.ParseCodexStoppedAsync(
                adapter.SessionLinesFromEnd(rollout, ct, from, length), adapter.SessionLinesFromEnd(rollout, ct, 0, from));
        }
    }

    /// <summary>
    /// The tally of a rollout an agent terminal writes: it counts on from the total the session had when the terminal
    /// opened, or, for a session forked in it, from the total inherited. Throws when the rollout's first line or the
    /// session it was forked from cannot be found, as what was inherited then cannot be told.
    /// </summary>
    private async Task<AdapterUsageParser.SessionTally> OpenCodexTallyAsync(
        AdapterUsageParser.TerminalEntries terminal, string sessionsDirectory, string rollout, long? opened, CancellationToken ct)
    {
        if (opened is { } from)
            return new AdapterUsageParser.CodexTally(
                terminal, await AdapterUsageParser.LastCodexTotalAsync(SessionLinesFromEnd(rollout, ct, 0, from)), null);

        var firstLine = (await RunHost.ListFilesAsync(sessionsDirectory, Path.GetFileName(rollout), ct))
            .FirstOrDefault(file => file.Path == rollout).FirstLine;
        if (firstLine is null)
            throw new InvalidOperationException($"The codex rollout {rollout} cannot be listed, so what it used is not counted.");
        if (AdapterUsageParser.CodexForkedFrom(firstLine) is not { } parent)
            return new AdapterUsageParser.CodexTally(terminal, new TokenUsage(0, 0, null), null);
        if (!IsSessionId(parent) || await FindRolloutAsync(sessionsDirectory, parent, ct) is not { } parentRollout)
            throw new InvalidOperationException($"The codex session {parent} that {rollout} was forked from is not there, so what the fork used is not counted.");
        return new AdapterUsageParser.CodexTally(
            terminal, null, await AdapterUsageParser.CodexTotalsAsync(SessionLinesFromEnd(parentRollout, ct)));
    }

    /// <summary>The moves to a newer model that codex's catalog names. Throws for output that is no catalog.</summary>
    internal static IReadOnlyList<(string From, string To)> ParseModelMigrations(string catalog)
    {
        var migrations = new List<(string, string)>();
        using var doc = JsonDocument.Parse(catalog);
        foreach (var model in doc.RootElement.GetProperty("models").EnumerateArray())
            if (model.ValueKind == JsonValueKind.Object && GetString(model, "slug") is { } from
                && model.TryGetProperty("upgrade", out var upgrade) && GetString(upgrade, "model") is { } to)
                migrations.Add((from, to));
        return migrations;
    }

    /// <summary>The thread and folder a rollout's first line names; null for one that names none.</summary>
    private static (string Id, string Cwd)? ReadSessionMeta(string firstLine)
    {
        try
        {
            using var doc = JsonDocument.Parse(firstLine);
            return doc.RootElement.ValueKind == JsonValueKind.Object && GetString(doc.RootElement, "type") == "session_meta"
                && doc.RootElement.TryGetProperty("payload", out var payload)
                && GetString(payload, "id") is { } id && IsSessionId(id) && GetString(payload, "cwd") is { } cwd
                    ? (id, cwd)
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The flags a launch sets, headless or in a terminal, and those that would
    /// undo what it sets, which a provider's extra CLI arguments may not carry:
    /// <c>--cd</c> moves codex out of the worktree, and <c>--sandbox</c> contradicts
    /// the sandbox bypass. <c>-c</c>/<c>--config</c> is allowed, e.g.
    /// <c>-c model_reasoning_effort=high</c>, except for the config keys ILD sets
    /// itself (see <see cref="TypeTraits"/>).
    /// </summary>
    internal static readonly string[] ReservedCliFlags =
        ["--json", "--skip-git-repo-check", "--dangerously-bypass-approvals-and-sandbox", "--add-dir", "--no-daemon",
         "-C", "--cd", "-s", "--sandbox"];

    /// <summary>Why each <see cref="ReservedCliFlags"/> entry that ILD does not set itself is refused.</summary>
    internal static readonly Dictionary<string, string> ReservedCliFlagReasons = new(StringComparer.Ordinal)
    {
        ["-C"] = "it would move Codex out of the worktree",
        ["--cd"] = "it would move Codex out of the worktree",
        ["-s"] = "it contradicts how ILD runs Codex (sandbox bypassed; the agent user is the sandbox)",
        ["--sandbox"] = "it contradicts how ILD runs Codex (sandbox bypassed; the agent user is the sandbox)",
    };

    private static readonly Dictionary<string, string> LongFlagForms = new()
    {
        ["-h"] = "--help",
        ["-i"] = "--image",
        ["-o"] = "--output-last-message",
        ["-p"] = "--profile",
        ["-V"] = "--version",
    };

    /// <summary>
    /// Codex signs in through its own ChatGPT sign-in and its only tool is <c>ild</c>:
    /// it has no way to turn its own tools off, so it takes no tool-less call, and an
    /// explicit selection without <c>ild</c> is how ILD is turned off. Its
    /// <c>-c</c>/<c>--config key=value</c> overrides any config key; the refused
    /// first dotted segments are what ILD sets itself (a profile could set any of
    /// them), with what they set. Declared after <see cref="ReservedCliFlags"/>,
    /// which it reads.
    /// </summary>
    internal static readonly AgentAdapterTraits TypeTraits = new()
    {
        DisplayName = "Codex",
        CliAuth = new("Codex", "choose **Sign in with Device Code** and sign in with your ChatGPT account"),
        SupportedTools = AiToolCatalog.IldOnlyTools,
        EmptyToolSelectionMeansNone = true,
        SupportsNoTools = false,
        SupportsSessionResume = true,
        ExtraCliArgs = new()
        {
            ReservedFlags = ReservedCliFlags,
            ReservedFlagReasons = ReservedCliFlagReasons,
            RefusedConfigKeys = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["mcp_servers"] = "Codex's MCP servers",
                ["sandbox_mode"] = "Codex's sandbox",
                ["sandbox_workspace_write"] = "Codex's sandbox",
                ["approval_policy"] = "Codex's approvals",
                ["profiles"] = "Codex's profiles",
            },
            ModelHasShortFlag = true,
            AttachedShortValues = true,
            LongForms = LongFlagForms,
        },
    };

    /// <summary>
    /// <c>codex exec</c> with ILD's options, then the provider's extra arguments,
    /// then <c>resume &lt;id&gt;</c> when a session continues (the options before
    /// the subcommand apply to it), and <c>-</c> as the prompt, which makes codex read it from stdin. The caller writes it; stdin is
    /// redirected for that.
    /// </summary>
    public static ProcessStartInfo BuildRunProcessStartInfo(
        string binaryPath,
        string worktreePath,
        string? sessionId = null,
        IReadOnlyList<string>? additionalAllowedDirectories = null,
        string? model = null,
        IReadOnlyList<CodexMcpServer>? mcpServers = null,
        IReadOnlyList<string>? extraArgs = null)
    {
        var psi = new ProcessStartInfo(binaryPath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardInputEncoding = new UTF8Encoding(false),
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = worktreePath,
        };

        psi.ArgumentList.Add("exec");
        psi.ArgumentList.Add("--json");
        psi.ArgumentList.Add("--skip-git-repo-check");
        psi.ArgumentList.Add("--dangerously-bypass-approvals-and-sandbox");
        psi.ArgumentList.Add("--add-dir");
        psi.ArgumentList.Add(worktreePath);

        // Per-turn extra grants (ADR-0011), each its own --add-dir; the worktree
        // itself is already added.
        foreach (var dir in additionalAllowedDirectories ?? [])
        {
            if (string.IsNullOrWhiteSpace(dir) || string.Equals(dir, worktreePath, StringComparison.Ordinal))
                continue;
            psi.ArgumentList.Add("--add-dir");
            psi.ArgumentList.Add(dir);
        }

        AddModelServersAndSession(psi, model, mcpServers, extraArgs, sessionId);
        psi.ArgumentList.Add("-");
        return psi;
    }

    /// <summary>
    /// codex's terminal UI with ILD's options, the folder trusted and nothing left to ask, then the same model, servers,
    /// extra arguments and session as <see cref="BuildRunProcessStartInfo"/>. It takes no <c>--add-dir</c>, which would
    /// stop a resume; with the sandbox bypassed it needs none.
    /// </summary>
    internal static ProcessStartInfo BuildInteractiveStartInfo(
        string binaryPath,
        IReadOnlyList<string> worktreeNames,
        string? sessionId,
        string? model,
        IReadOnlyList<CodexMcpServer> mcpServers,
        IReadOnlyList<(string From, string To)> modelMigrations,
        IReadOnlyList<string>? extraArgs = null)
    {
        var psi = new ProcessStartInfo(binaryPath)
        {
            UseShellExecute = false,
            WorkingDirectory = worktreeNames[0],
        };

        psi.ArgumentList.Add("--dangerously-bypass-approvals-and-sandbox");
        AddTerminalFlags(psi);
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add($"projects={{{string.Join(",", worktreeNames.Select(name => $"{TomlString(name)}={{trust_level=\"trusted\"}}"))}}}");
        if (modelMigrations.Count > 0)
        {
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add($"notice.model_migrations={{{string.Join(",", modelMigrations.Select(m => $"{TomlString(m.From)}={TomlString(m.To)}"))}}}");
        }

        AddModelServersAndSession(psi, model, mcpServers, extraArgs, sessionId);
        return psi;
    }

    private static void AddTerminalFlags(ProcessStartInfo psi, int at = -1)
    {
        // Its own server, not a shared one that would not have this launch's config and environment.
        string[] flags = ["--no-daemon", "-c", "check_for_update_on_startup=false"];
        foreach (var (flag, i) in flags.Select((flag, i) => (flag, i)))
            psi.ArgumentList.Insert(at < 0 ? psi.ArgumentList.Count : at + i, flag);
    }

    public override void PrepareSettingsTerminal(SettingsTerminal terminal)
    {
        var codexHome = $"{terminal.Home}/.codex";
        AddTerminalFlags(terminal.Start, at: 0);
        if (terminal.Gateway is { } lease)
            ApplyGateway(terminal.Start, terminal.Environment, lease, codexHome, interactive: true);
        terminal.Environment["CODEX_HOME"] = codexHome;
    }

    private static void AddModelServersAndSession(
        ProcessStartInfo psi, string? model, IReadOnlyList<CodexMcpServer>? mcpServers, IReadOnlyList<string>? extraArgs, string? sessionId)
    {
        if (!string.IsNullOrWhiteSpace(model))
        {
            psi.ArgumentList.Add("-m");
            psi.ArgumentList.Add(model);
        }

        foreach (var server in mcpServers ?? [])
        {
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add($"mcp_servers.{server.Name}={server.Table}");
        }

        foreach (var arg in extraArgs ?? [])
            psi.ArgumentList.Add(arg);

        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            psi.ArgumentList.Add("resume");
            psi.ArgumentList.Add(sessionId);
        }
    }

    /// <summary>
    /// The <c>config.toml</c> of one launch: the provider's settings, without what ILD sets itself. A server codex
    /// starts is given the egress proxy beside its own variables, as codex hands it only a few of codex's own.
    /// </summary>
    /// <param name="mode">The execution's network mode; servers are given the proxy only when it is proxied.</param>
    /// <param name="credentials">What signs the proxy credential of the servers; without it they are given no proxy.</param>
    internal static JsonObject BuildConfig(
        AiProvider provider, LoopRunContext runContext, NetworkMode mode, Guid? chatSessionId = null,
        IProcessEnvironment? environment = null, EgressCredentials? credentials = null, ILogger? logger = null, bool noTools = false)
    {
        environment ??= ProcessEnvironment.Current;
        var config = LaunchSettings(provider);
        var servers = noTools ? [] : CliSettingsJson.LaunchServers(provider.Type, config);
        var proxyUrl = credentials is null || servers.Count == 0 ? null : AgentIsolation.ResolveLaunchProxy(
            credentials, mode, environment.Get(AgentIsolation.EgressProxyPortEnvVar),
            new LaunchScope(chatSessionId is null ? LaunchKind.Run : LaunchKind.Chat, chatSessionId ?? runContext.LoopRunId, provider.Id));
        foreach (var (name, entry) in servers.ToList())
        {
            if (!ConfigKeyName.IsMatch(name))
            {
                logger?.LogWarning(
                    "Codex runs without the custom MCP server {ServerName} of AI provider {ProviderName}: codex only takes a server name made of letters, digits, '-' and '_'.",
                    name, provider.Name);
                servers.Remove(name);
            }
            else if (proxyUrl is not null && entry is JsonObject server && server.ContainsKey("command"))
            {
                // Over the server's own, as the way out to the network is ILD's to set; only its own exceptions stay.
                var env = server["env"]?.DeepClone() as JsonObject ?? [];
                foreach (var (variable, value) in AgentIsolation.EgressProxyEnvironment(proxyUrl))
                    if (!variable.Equals("NO_PROXY", StringComparison.OrdinalIgnoreCase) || !env.ContainsKey(variable))
                        env[variable] = value;
                server["env"] = env;
            }
        }
        CliSettingsJson.SetServers(provider.Type, config, servers);
        return config;
    }

    /// <summary>
    /// The override that gives codex the <c>ild</c> server when that tool is selected; every other server is in
    /// <see cref="BuildConfig"/>'s file. Its secrets go into a file written by
    /// <see cref="IldMcpServer.TryWriteConfigFile"/>, which the caller deletes once codex exits; the override names only
    /// the ILD MCP server DLL and that file.
    /// </summary>
    /// <param name="environment">Where the ILD MCP server and the agent read root are configured; the process environment by default.</param>
    public static IReadOnlyList<CodexMcpServer> WriteMcpServers(
        AiProvider provider, LoopRunContext runContext, IReadOnlyList<string>? allowlist,
        Guid? chatSessionId = null, ILogger? logger = null, IProcessEnvironment? environment = null, bool noTools = false)
    {
        logger ??= NullLogger.Instance;
        environment ??= ProcessEnvironment.Current;
        var dll = IldMcpServer.ResolveServerDll(environment);

        // codex waits for a server before the first model request only when it is
        // required, so without that a slow start leaves the turn without ILD's
        // tools; a required server that cannot start fails the run, saying why.
        // The call timeout sits above the server's own 330 s HTTP timeout (a check wait is up to 300 s), since
        // codex's 60 s default would cut a long call, like a clone, short.
        var selected = SelectMcpServers(TypeTraits, provider, allowlist, noTools, environment);
        if (dll is null
            || !selected.Ild
            || IldMcpServer.TryWriteConfigFile(
                "ild-codex-mcp", runContext.LoopRunId, IldMcpServer.BuildEnvironment(runContext, chatSessionId, environment),
                logger, environment) is not { } settingsFile)
            return [];

        return [new("ild", settingsFile,
            $"{{{TomlLaunch(dll, [])},env={{ILD_MCP_ENV_FILE={TomlString(settingsFile)}}},"
            + "required=true,startup_timeout_sec=30,tool_timeout_sec=330}")];
    }

    /// <summary>A name codex accepts for a server.</summary>
    private static readonly Regex ConfigKeyName = new("^[A-Za-z0-9_-]+$", RegexOptions.CultureInvariant);

    /// <summary>The <c>command=…,args=[…]</c> pair that starts the ILD MCP server at <paramref name="dll"/>, then <paramref name="extra"/>.</summary>
    private static string TomlLaunch(string dll, IReadOnlyList<string> extra)
    {
        var (command, arguments) = IldMcpServer.LaunchFor(dll);
        return $"command={TomlString(command)},args=[{string.Join(",", arguments.Concat(extra).Select(TomlString))}]";
    }

    /// <summary><paramref name="value"/> as a TOML basic string.</summary>
    private static string TomlString(string value)
    {
        var sb = new StringBuilder("\"");
        foreach (var c in value)
        {
            if (c is '"' or '\\')
                sb.Append('\\').Append(c);
            else if (c < ' ' || c == '\u007f')
                sb.Append("\\u").Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
            else
                sb.Append(c);
        }
        return sb.Append('"').ToString();
    }

    private static async Task<StreamResult> ReadEventsAsync(
        StreamReader reader,
        Func<string, Task>? progressCallback,
        Action<string>? onSessionId,
        CancellationToken ct)
    {
        var raw = new StringBuilder();
        var messages = new List<string>();
        string? threadId = null;
        string? turnFailure = null;
        string? lastError = null;
        var turnCompleted = false;
        var sawJsonEvents = false;

        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            raw.AppendLine(line);

            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(line);
            }
            catch (JsonException)
            {
                continue;
            }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    continue;
                sawJsonEvents = true;

                // The `codex exec --json` events (codex-rs/exec/src/exec_events.rs):
                //   { "type": "thread.started", "thread_id": … }
                //   { "type": "item.started" | "item.completed", "item": { "id", "type", … } }
                //   { "type": "turn.completed", "usage": … } | { "type": "turn.failed", "error": { "message" } }
                //   { "type": "error", "message": … }   (also "Reconnecting…" notices mid-turn)
                // An item of type "error" is a warning, not a failure.
                var item = root.TryGetProperty("item", out var i) && i.ValueKind == JsonValueKind.Object ? i : default;
                switch (GetString(root, "type"))
                {
                    case "thread.started" when threadId is null && GetString(root, "thread_id") is { Length: > 0 } id:
                        threadId = id;
                        FireSessionId(onSessionId, id);
                        break;
                    case "item.completed" when GetString(item, "type") == "agent_message"
                                               && GetString(item, "text") is { Length: > 0 } text:
                        messages.Add(text);
                        if (progressCallback is not null)
                            await progressCallback(text).ConfigureAwait(false);
                        break;
                    case "item.started" when progressCallback is not null
                                             && GetString(item, "type") is { } itemType && itemType != "agent_message":
                        await progressCallback(ToolMarker(itemType, item)).ConfigureAwait(false);
                        break;
                    case "turn.completed":
                        turnCompleted = true;
                        break;
                    case "turn.failed":
                        turnFailure = root.TryGetProperty("error", out var error) ? GetString(error, "message") : null;
                        turnFailure ??= "the turn failed";
                        break;
                    case "error":
                        lastError = GetString(root, "message") ?? "codex reported an error";
                        break;
                }
            }
        }

        return new StreamResult(
            string.Join("\n", messages), threadId, turnFailure ?? (turnCompleted ? null : lastError), sawJsonEvents, raw.ToString());
    }

    private static string ToolMarker(string itemType, JsonElement item)
        => itemType == "mcp_tool_call"
            ? ToolMarkerFormatter.Format(GetString(item, "tool"), item.TryGetProperty("arguments", out var arguments) ? arguments : default)
            : ToolMarkerFormatter.Format(itemType, item);

    // ---- sessions ----

    // Thread ids are UUIDs. Anything else is not looked up, since it becomes part
    // of a file name and a find pattern.
    private static readonly Regex SessionIdPattern = new("^[A-Za-z0-9-]+$", RegexOptions.CultureInvariant);

    private static bool IsSessionId(string? sessionId) => sessionId is not null && SessionIdPattern.IsMatch(sessionId);

    // codex keeps its sessions under the HOME it runs with, which on this machine is ours.
    private string? UserCodexHome()
    {
        var home = EnvironmentVariables.Get("HOME");
        return string.IsNullOrEmpty(home) ? null : Path.Combine(home, ".codex");
    }

    // The rollouts live in the shared credential store, which the agent can write,
    // so they are only listed, read and written through the run host (see AgentWritableFiles).
    private async Task<string?> FindRolloutAsync(string sessionsDirectory, string sessionId, CancellationToken ct)
        => (await RunHost.ListFilesAsync(sessionsDirectory, $"rollout-*-{sessionId}.jsonl", ct))
            .Select(file => file.Path)
            .Order(StringComparer.Ordinal)
            .LastOrDefault();

    private static readonly TokenUsage NoUsage = new(0, 0, null);

    /// <summary>
    /// <paramref name="sessionId"/> when codex has a rollout to resume it from;
    /// otherwise null, with a warning, so the run starts a new thread rather than
    /// handing codex an id it does not know.
    /// </summary>
    private async Task<string?> ResumableSessionAsync(string? sessionId, string? sessionsDirectory, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return null;
        if (sessionsDirectory is null)
        {
            _logger.LogWarning("Codex cannot look for the session {SessionId} without a HOME, so it starts a new one.", sessionId);
            return null;
        }
        try
        {
            if (IsSessionId(sessionId) && await FindRolloutAsync(sessionsDirectory, sessionId, ct) is not null)
                return sessionId;
            _logger.LogWarning("Codex has no session {SessionId} to resume, so it starts a new one.", sessionId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not look for the codex session {SessionId}, so it starts a new one: {Reason}", sessionId, ex.Message);
        }
        return null;
    }

    /// <summary>The rollout file of <paramref name="sessionId"/>, or null when there is none or it cannot be looked for (logged).</summary>
    private async Task<string?> TryFindRolloutAsync(string sessionsDirectory, string sessionId, CancellationToken ct)
    {
        try
        {
            return await FindRolloutAsync(sessionsDirectory, sessionId, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the codex session {SessionId}: {Reason}", sessionId, ex.Message);
            return null;
        }
    }

    /// <summary>The length of the rollout; null when there is none or it cannot be read (logged).</summary>
    private async Task<long?> TryReadRolloutLengthAsync(string rollout, string sessionId, CancellationToken ct)
    {
        try
        {
            return await RunHost.GetFileLengthAsync(rollout, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not measure the codex session {SessionId}, so this turn's usage is not recorded if it does not finish: {Reason}", sessionId, ex.Message);
            return null;
        }
    }

    /// <summary>The total the thread had before this turn, read from its rollout; null when there is none or it cannot be read (logged).</summary>
    private async Task<TokenUsage?> TryReadTotalBeforeLastTurnAsync(string? rollout, string sessionId, CancellationToken ct)
    {
        if (rollout is null) return null;
        try
        {
            return await AdapterUsageParser.ParseCodexTotalBeforeLastTurnAsync(SessionLinesFromEnd(rollout, ct));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the codex session {SessionId}, so this turn's usage is not recorded: {Reason}", sessionId, ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Write the stored rollout back when codex has none, so `resume` finds it. This must
    /// not decide the turn: a restore that fails, or is cancelled, is logged and a new
    /// thread starts; a cancelled turn still stops at codex's own wait, which kills it.
    /// </summary>
    private async Task TryRestoreRolloutAsync(AgentExecutionContext ctx, string sessionsDirectory, string sessionId)
    {
        try
        {
            if (await FindRolloutAsync(sessionsDirectory, sessionId, ctx.Cancel) is not null) return;

            // codex resumes only a rollout named the way it names them.
            var now = DateTime.UtcNow;
            var rollout = Path.Combine(
                sessionsDirectory,
                now.ToString("yyyy/MM/dd", CultureInfo.InvariantCulture),
                $"rollout-{now.ToString("yyyy-MM-dd'T'HH-mm-ss", CultureInfo.InvariantCulture)}-{sessionId}.jsonl");
            await RestoreSessionFileAsync(ctx, sessionId, rollout, SessionSnapshotFormats.CodexJsonl);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not restore the codex session {SessionId}: {Reason}", sessionId, ex.Message);
        }
    }
}

/// <summary>
/// The <c>ild</c> server of a codex launch: its name, the file holding its secrets
/// (deleted when the launch ends) and the TOML inline table codex is given.
/// </summary>
public sealed record CodexMcpServer(string Name, string? ConfigFile, string Table);
