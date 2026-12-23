using ILD.Core.Services.Implementations.CliConfigure;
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
/// Runs Google's Antigravity CLI (<c>agy</c>) headless: <c>agy -p &lt;prompt&gt; --output-format stream-json</c>.
/// With a Gemini API key saved on the provider the agent never holds it: the CLI is pointed at the
/// model gateway (<c>AGY_LLM_GATEWAY_URL</c>) with the run's placeholder as its key, and the gateway adds the real
/// one. Without a key it uses the Google sign-in made in the provider terminal, a copy of which the run is given
/// (the sign-in cannot go through the gateway, which speaks the Gemini API only). That copy is plain text in the run's home, so
/// the turn removes it when it ends. <see cref="AiProvider.BaseUrl"/> is ignored. <see cref="AiProvider.Model"/> is passed as
/// <c>--model</c> when set; blank leaves the CLI's own default.
///
/// A conversation is resumed with <c>--conversation &lt;id&gt;</c>. Its id is the <c>conversation_id</c> the stream
/// names, and the conversation is one SQLite file under <c>~/.gemini/antigravity-cli/conversations</c>, which is
/// saved after a turn and written back before a resumed one.
///
/// The ILD MCP server and the provider's custom MCP servers reach the CLI through the user-level
/// <c>~/.gemini/config/mcp_config.json</c> of the home the run's CLIs have, the one place it reads them that is
/// not the repository: the file is written before the launch and put back as it was after. The CLI has no flag for a
/// file of its own. Where that home is shared (ILD running agents on its own machine), turns that write it wait for one another, so
/// the file one puts back is never another's; a run in a home of its own does not wait. An agent terminal is open for long and a
/// person may add servers meanwhile, so it takes out only its own entries, and is refused rather than made to wait.
/// </summary>
public sealed class AgyAdapter : CliAgentAdapterBase
{
    private readonly ILogger _logger;

    public AgyAdapter(ILogger<AgyAdapter>? logger = null, IProcessEnvironment? environment = null)
        : base(environment)
    {
        _logger = logger ?? NullLogger<AgyAdapter>.Instance;
    }

    public AgyAdapter(IServiceScopeFactory scopeFactory, ILogger<AgyAdapter>? logger = null, IProcessEnvironment? environment = null)
        : base(scopeFactory, environment)
    {
        _logger = logger ?? NullLogger<AgyAdapter>.Instance;
    }

    public override string Name => "Agy";
    public override string[] SupportedProviderTypes => ["agy"];

    public override ConfigFieldDescriptor[] ConfigSchema => [CustomMcpServersField, ExtraArgsField];
    public override AdapterModelSupport ModelSupport => AdapterModelSupport.Optional;
    public override AgentAdapterTraits Traits => TypeTraits;

    public override CredentialPath? CredentialPathFor(AiProvider provider)
        => ModelCredentialSource.UpstreamKey(provider) is null ? CredentialPath.ReadOnlyCopy : CredentialPath.Gateway;

    /// <summary>Set, the CLI keeps its sign-in in a file instead of the OS keyring, which a run's home and the terminal's have none of.</summary>
    public const string ForceFileTokenStorage = "AGY_CLI_FORCE_FILE_TOKEN_STORAGE";

    /// <summary>
    /// Points the CLI at the gateway's Gemini route. The lease's token is sent as the bearer key, which the
    /// gateway swaps for the provider's real key; it speaks the Gemini wire protocol the CLI defaults to.
    /// </summary>
    public static void ApplyGateway(IDictionary<string, string?> environment, ModelGatewayLease gateway)
    {
        environment["AGY_LLM_GATEWAY_URL"] = gateway.UrlFor(GatewayRoutes.Google);
        environment["AGY_LLM_GATEWAY_API_KEY"] = gateway.Token;
    }

    // With a key the gateway supplies it; without one the CLI reads the login file it was given.
    private static void ApplyCredential(IDictionary<string, string?> environment, bool hasKey, ModelGatewayLease? gateway)
    {
        if (!hasKey)
            environment[ForceFileTokenStorage] = "1";
        else if (gateway is not null)
            ApplyGateway(environment, gateway);
    }

    private static void CompleteOnboarding(JsonNode root)
    {
        root["onboardingComplete"] = true;
        root["consumerOnboardingComplete"] = true;
        root["enterpriseOnboardingComplete"] = true;
    }

    public override void PrepareSettingsTerminal(SettingsTerminal terminal)
    {
        ApplyCredential(terminal.Environment, ModelCredentialSource.UpstreamKey(terminal.Provider) is not null, terminal.Gateway);
        var onboarding = new JsonObject();
        CompleteOnboarding(onboarding);
        terminal.Files[".gemini/antigravity-cli/cache/onboarding.json"] = onboarding.ToJsonString();
    }

    protected override string CliName => "agy";
    protected override string StartHelp
        => "install or update the Antigravity CLI from the AI Provider page, or make sure the agy binary is on PATH.";
    protected override ILogger Logger => _logger;

    protected override CliAgentTurn CreateTurn(AgentExecutionContext ctx, string worktreePath, Lazy<ModelGatewayLease?> gateway)
        => new Turn(this, ctx, worktreePath, gateway);

    public override async Task<bool> HasSessionAsync(AiProvider provider, Guid runId, string worktreePath, string sessionId, CancellationToken ct)
        => Guid.TryParseExact(sessionId, "D", out _)
            && (await base.HasSessionAsync(provider, runId, worktreePath, sessionId, ct)
                || await RunHost.FileExistsAsync(ConversationPath(HomeFor(this, worktreePath), sessionId), ct));

    private sealed class Turn(AgyAdapter adapter, AgentExecutionContext ctx, string worktreePath, Lazy<ModelGatewayLease?> gateway) : CliAgentTurn
    {
        private readonly string _home = HomeFor(adapter, worktreePath);
        private readonly bool _hasKey = ModelCredentialSource.UpstreamKey(ctx.Provider) is not null;
        private bool _hasLogin;
        private readonly List<string> _copiedLogin = [];
        private SemaphoreSlim? _configGate;
        private string? _mcpConfigPath;
        private string? _mcpConfigBefore;
        private StreamResult? _stdout;
        private Dictionary<string, JsonNode?>? _serversReplaced;
        private bool _hadConfig;

        public override string BinaryPath { get; } = AiProviderConfig.Parse(ctx.Provider.Config)
            .BinaryPathOr(ManagedAgentInstall.ResolveCommand(ManagedAgentCatalog.Agy, adapter.EnvironmentVariables));

        public override bool IsSessionId(string sessionId) => Guid.TryParseExact(sessionId, "D", out _);

        public override async Task PrepareAsync()
        {
            if (!_hasKey) _hasLogin = await adapter.CopyStoredLoginAsync(_home, _copiedLogin, ctx.Cancel);

            var servers = BuildMcpServers(ctx.Provider, ctx.RunContext, ctx.ToolAllowlist, ctx.ChatSessionId, adapter.RunFacingEnvironmentFor(ctx), ctx.NoTools);
            if (servers.Count == 0) return;

            var path = McpConfigPath(_home);
            // Held until the turn ends: the file is put back as it was, which two turns in one shared home would do over each other.
            // Kept only once it is held: a turn cancelled while it waits must not release what another turn holds.
            var gate = ConfigGates.GetOrAdd(path, _ => new SemaphoreSlim(1, 1));
            // A terminal holds it for as long as it is open, so opening one does not wait its turn unseen.
            if (!ctx.Interactive)
                await gate.WaitAsync(ctx.Cancel);
            else if (!await gate.WaitAsync(TimeSpan.Zero, ctx.Cancel))
                throw new AgentTerminalRefusedException("Another Antigravity step or terminal is using the CLI's MCP settings. Try again when it has ended.");
            _configGate = gate;
            if (ctx.Interactive)
            {
                await AddTerminalServersAsync(path, servers);
                return;
            }
            var existing = await adapter.ReadConfigAsync(path, ctx.Cancel);
            var merged = MergeMcpConfig(existing, servers);
            await adapter.RunHost.CreateDirectoryAsync(Path.GetDirectoryName(path)!, ctx.Cancel);
            await adapter.RunHost.WriteFileAsync(path, merged, ctx.Cancel);
            _mcpConfigPath = path;
            _mcpConfigBefore = existing;
        }

        // A person may add servers while a terminal is open, so only ILD's entries are taken out again (see RemoveTerminalServersAsync).
        private async Task AddTerminalServersAsync(string path, IReadOnlyDictionary<string, object?> servers)
        {
            var (_, own) = adapter.CliHomeFor(worktreePath);
            _hadConfig = await adapter.RunHost.FileExistsAsync(path, ctx.Cancel) || own && File.Exists(path);
            var replaced = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
            await adapter.MergeCliSettingsAsync(_home, McpConfigFile, own, root =>
            {
                var named = ObjectAt(root, "mcpServers");
                foreach (var (name, entry) in servers)
                {
                    // An `ild` already there was left by a launch that never ended.
                    replaced[name] = name == "ild" ? null : named[name]?.DeepClone();
                    named[name] = JsonSerializer.SerializeToNode(entry);
                }
            }, ctx.Cancel);
            _serversReplaced = replaced;
        }

        private async Task RemoveTerminalServersAsync()
        {
            var (_, own) = adapter.CliHomeFor(worktreePath);
            var empty = false;
            await adapter.MergeCliSettingsAsync(_home, McpConfigFile, own, root =>
            {
                var named = ObjectAt(root, "mcpServers");
                foreach (var (name, before) in _serversReplaced!)
                {
                    if (before is not null) named[name] = before.DeepClone();
                    else named.Remove(name);
                }
                empty = named.Count == 0 && root.Count == 1;
            }, CancellationToken.None);
            // A link that pointed nowhere is the user's to keep.
            if (empty && !_hadConfig && !(own && new FileInfo(McpConfigPath(_home)).LinkTarget is not null))
                await adapter.RunHost.DeleteAsync([McpConfigPath(_home)]);
        }

        // Reuses the conversation file agy already has, else writes the stored one back; false when there is neither.
        public override async Task<bool> RestoreSessionAsync(string sessionId)
        {
            var path = ConversationPath(_home, sessionId);
            return await adapter.RunHost.FileExistsAsync(path, ctx.Cancel)
                || await adapter.RestoreSessionFileAsync(ctx, sessionId, path, SessionSnapshotFormats.AgyDb);
        }

        public override async Task<string?> SaveSessionAsync(string sessionId)
        {
            await adapter.PersistSessionFileAsync(ctx, sessionId, ConversationPath(_home, sessionId), SessionSnapshotFormats.AgyDb, adapter._logger);
            return null;
        }

        // Every conversation of the home: which are this worktree's is only read for one that is to be saved.
        protected override async Task<IReadOnlyDictionary<string, long?>> SessionStampsAsync(CancellationToken ct)
        {
            var stamps = new Dictionary<string, long?>(StringComparer.Ordinal);
            foreach (var id in await adapter.RunHost.ListDirectoriesAsync(Path.Combine(_home, ".gemini", "antigravity-cli", "brain"), ct))
                // A database can gain a turn without growing, so it is told by when it was written.
                if (IsSessionId(id) && await adapter.RunHost.GetFileModifiedAsync(ConversationPath(_home, id), ct) is { } modified)
                    stamps[id] = modified;
            return stamps;
        }

        protected override async Task<bool> SaveInteractiveSessionAsync(string sessionId, CancellationToken ct)
        {
            var path = ConversationPath(_home, sessionId);
            // Turns still in the write-ahead log are not in the file yet; the CLI folds them in as it closes.
            if (await adapter.RunHost.GetFileLengthAsync(path + "-wal", ct) is > 0) return false;
            // Another worktree's is left alone until it is written again.
            if (!await adapter.IsOfWorktreeAsync(path, await adapter.WorktreeNamesAsync(worktreePath, ct), ct)) return true;
            return await adapter.PersistSessionFileAsync(ctx with { Cancel = ct }, sessionId, path, SessionSnapshotFormats.AgyDb, adapter._logger);
        }

        public override async Task<AgentLaunch> LaunchAsync()
        {
            var environment = new Dictionary<string, string?>(StringComparer.Ordinal);
            if (_hasKey || _hasLogin)
                ApplyCredential(environment, _hasKey, gateway.Value);
            else if (gateway.Value is not null)
                throw Failed("[agy-error] this provider has no Gemini API key and no Google sign-in: save a key on the AI Provider page, or use Open terminal to sign in.");

            var psi = BuildRunProcessStartInfo(
                BinaryPath, worktreePath, ctx.Prompt, ResumeSessionId, ctx.AdditionalAllowedDirectories, ctx.Provider.Model,
                ExtraCliArgs.ForLaunch(ctx.Provider, adapter._logger),
                ctx.Interactive ? await adapter.WorktreeNamesAsync(worktreePath, ctx.Cancel) : null);
            if (ctx.Interactive)
                await adapter.SkipOnboardingAsync(worktreePath, ctx.Cancel);
            return new AgentLaunch(psi, environment);
        }

        public override async Task ReadStdoutAsync(StreamReader stdout)
            => _stdout = await ReadStreamJsonAsync(stdout, ctx.ProgressCallback, ctx.OnSessionId, ctx.Cancel);

        public override StreamResult ParseStream() => _stdout!;

        public override BlankOutput BlankOutput => BlankOutput.Failure;

        // The CLI retries a failed call for minutes and logs each attempt to stderr; the error its result names is the one that matters.
        public override bool ProviderErrorIsTheFailure => true;

        public override Task<TokenUsage?> UsageAsync() => Task.FromResult(AdapterUsageParser.ParseAgy(_stdout!.RawStdout));

        // What the turn put in the home is taken out again, each step on its own so that one failing leaves the others done, and
        // none can fail the turn that has ended.
        public override async ValueTask DisposeAsync()
        {
            try
            {
                if (_copiedLogin.Count > 0)
                    await TryAsync("remove the copy of the Antigravity sign-in from the run's home", () => adapter.RunHost.DeleteAsync(_copiedLogin));
                if (_serversReplaced is not null)
                    await TryAsync($"take ILD's servers out of the Antigravity MCP config {McpConfigPath(_home)}", RemoveTerminalServersAsync);
                if (_mcpConfigPath is not null)
                    await TryAsync($"put back the Antigravity MCP config {_mcpConfigPath}", () => _mcpConfigBefore is null
                        ? adapter.RunHost.DeleteAsync([_mcpConfigPath])
                        : adapter.RunHost.WriteFileAsync(_mcpConfigPath, _mcpConfigBefore));
            }
            finally
            {
                _configGate?.Release();
            }
        }

        private async Task TryAsync(string what, Func<Task> step)
        {
            try { await step(); }
            catch (Exception ex) { adapter._logger.LogWarning(ex, "Could not {Step}: {Reason}", what, ex.Message); }
        }
    }

    /// <summary>Records, in the run's home or on ILD's own machine in ILD's, that the first-run questions were answered.</summary>
    private async Task SkipOnboardingAsync(string worktreePath, CancellationToken ct)
    {
        var (home, own) = CliHomeFor(worktreePath);
        if (home is null) return;
        await MergeCliSettingsAsync(home, Path.Combine(".gemini", "antigravity-cli", "cache", "onboarding.json"), own, CompleteOnboarding, ct);
    }

    /// <summary>
    /// Whether the conversation at <paramref name="path"/> names one of <paramref name="worktree"/> as its workspace: its file holds
    /// that as a <c>file://</c> URI led by its length, so a folder whose name only starts the same does not count.
    /// </summary>
    private Task<bool> IsOfWorktreeAsync(string path, IReadOnlyList<string> worktree, CancellationToken ct)
        => SessionFileReader.ContainsAsync(RunHost, path, worktree.Select(name => LengthPrefixed("file://" + name)).ToList(), SessionPieceBytes, ct);

    /// <summary><paramref name="value"/> as protocol buffers hold a string: its length as a varint, then its bytes.</summary>
    internal static byte[] LengthPrefixed(string value)
    {
        var text = Encoding.UTF8.GetBytes(value);
        var prefixed = new List<byte>();
        var rest = (uint)text.Length;
        for (; rest >= 0x80; rest >>= 7)
            prefixed.Add((byte)(rest | 0x80));
        prefixed.Add((byte)rest);
        prefixed.AddRange(text);
        return [.. prefixed];
    }

    /// <summary>The flags a launch sets, headless or in a terminal, which a provider's extra CLI arguments may not repeat.</summary>
    internal static readonly string[] ReservedCliFlags =
        ["-p", "--print", "--prompt", "--dangerously-skip-permissions", "--output-format", "--input-format", "--conversation", "--resume", "-r",
         "--continue", "-c", "--add-dir", "--disable-slash-commands", "--settings", "--sandbox", "--mode", "--remote-agent", "--remote-control", "--no-server"];

    private static readonly Dictionary<string, string> LongFlagForms = new()
    {
        ["-i"] = "--prompt-interactive",
    };

    /// <summary>
    /// Antigravity runs on a Gemini API key kept on the provider or on the Google sign-in of its terminal, and its only tool is <c>ild</c>: its own
    /// tools cannot be turned off, so it takes no tool-less call, and an explicit selection without <c>ild</c> is
    /// how ILD is turned off. Declared after <see cref="ReservedCliFlags"/>, which it reads.
    /// </summary>
    internal static readonly AgentAdapterTraits TypeTraits = new()
    {
        DisplayName = "Antigravity",
        CliAuth = new("Antigravity", "sign in with your Google account (or leave it and save a Gemini API key on the provider)"),
        SupportedTools = AiToolCatalog.IldOnlyTools,
        EmptyToolSelectionMeansNone = true,
        SupportsNoTools = false,
        SupportsSessionResume = true,
        // Stays an argument: whether the CLI reads its prompt from stdin could not be checked (it was not available),
        // so AgentPromptLimit caps the prompt.
        PromptAsArgument = true,
        ExtraCliArgs = ExtraCliArgsRules.None with { ReservedFlags = ReservedCliFlags, LongForms = LongFlagForms },
    };

    public static ProcessStartInfo BuildRunProcessStartInfo(
        string binaryPath,
        string worktreePath,
        string prompt,
        string? sessionId,
        IReadOnlyList<string>? additionalAllowedDirectories = null,
        string? model = null,
        IReadOnlyList<string>? extraArgs = null,
        IReadOnlyList<string>? trustedWorkspaces = null)
    {
        var interactive = trustedWorkspaces is not null;
        var psi = new ProcessStartInfo(binaryPath)
        {
            RedirectStandardOutput = !interactive,
            RedirectStandardError = !interactive,
            RedirectStandardInput = false,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = worktreePath,
        };

        psi.ArgumentList.Add("--dangerously-skip-permissions");
        if (interactive)
        {
            // Its own server, not a shared one that would not have this launch's environment.
            psi.ArgumentList.Add("--no-server");
            psi.ArgumentList.Add("--settings");
            psi.ArgumentList.Add(JsonSerializer.Serialize(new Dictionary<string, object?> { ["trustedWorkspaces"] = trustedWorkspaces }));
        }
        else
        {
            psi.ArgumentList.Add("--disable-slash-commands");
            psi.ArgumentList.Add("--output-format");
            psi.ArgumentList.Add("stream-json");
        }

        foreach (var dir in additionalAllowedDirectories ?? [])
        {
            if (string.IsNullOrWhiteSpace(dir) || string.Equals(dir, worktreePath, StringComparison.Ordinal)) continue;
            psi.ArgumentList.Add("--add-dir");
            psi.ArgumentList.Add(dir);
        }

        if (!string.IsNullOrWhiteSpace(model))
        {
            psi.ArgumentList.Add("--model");
            psi.ArgumentList.Add(model);
        }

        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            psi.ArgumentList.Add("--conversation");
            psi.ArgumentList.Add(sessionId);
        }

        foreach (var arg in extraArgs ?? [])
            psi.ArgumentList.Add(arg);

        if (interactive) return psi;

        // Keep the prompt last so its text is unambiguously the option's value.
        psi.ArgumentList.Add("-p");
        psi.ArgumentList.Add(prompt);
        return psi;
    }

    /// <summary>The text of a small config file, read through the run host so never through a link; null when there is no regular file.</summary>
    private async Task<string?> ReadConfigAsync(string path, CancellationToken ct)
    {
        if (await RunHost.GetFileLengthAsync(path, ct) is not { } length) return null;
        string? text = null;
        await RunHost.ReadFileRangeAsync(path, 0, length, async content =>
        {
            using var reader = new StreamReader(content, Encoding.UTF8);
            text = await reader.ReadToEndAsync(ct);
        }, ct);
        return text;
    }

    /// <summary>
    /// Gives a run in a home of its own a copy of the Google sign-in the provider terminal stored, which only ILD can read.
    /// A run on this machine's own home already has it. What is copied is added to <paramref name="copied"/>, for the turn to remove when it
    /// ends: the token sits there in plain text. False when there is no stored token, whatever else is stored.
    /// </summary>
    private async Task<bool> CopyStoredLoginAsync(string runHome, List<string> copied, CancellationToken ct)
    {
        var storeHome = EnvironmentVariables.Get("HOME") is { Length: > 0 } home ? home : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var found = false;
        foreach (var relative in AgyLogin.Files)
        {
            string text;
            try
            {
                var path = Path.Combine(storeHome, relative);
                var info = new FileInfo(path);
                if (!info.Exists || info.LinkTarget is not null || info.Length is 0 or > CredentialImport.MaxBytes) continue;
                text = await File.ReadAllTextAsync(path, ct);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Could not read the stored Antigravity sign-in {File}", relative);
                continue;
            }

            found |= relative == AgyLogin.TokenFile;
            if (!string.Equals(runHome, storeHome, StringComparison.Ordinal))
            {
                var target = Path.Combine(runHome, relative);
                await RunHost.CreateDirectoryAsync(Path.GetDirectoryName(target)!, ct);
                await RunHost.WriteFileAsync(target, text, ct);
                copied.Add(target);
            }
        }
        return found;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> ConfigGates = new();

    private static string HomeFor(AgyAdapter adapter, string worktreePath)
        => adapter.RunHost.RunHomeFor(worktreePath)
            ?? (adapter.EnvironmentVariables.Get("HOME") is { Length: > 0 } home ? home : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    internal static string ConversationPath(string home, string conversationId)
        => Path.Combine(home, ".gemini", "antigravity-cli", "conversations", $"{conversationId}.db");

    private static readonly string McpConfigFile = Path.Combine(".gemini", "config", "mcp_config.json");

    internal static string McpConfigPath(string home) => Path.Combine(home, McpConfigFile);

    /// <summary>
    /// The MCP servers a launch is given, by name, in the shape the CLI's <c>mcp_config.json</c> reads: the built-in
    /// <c>ild</c> server (only when that tool is selected) and the provider's custom servers, which are given even
    /// when <c>ild</c> is off. Empty when there is nothing to write.
    /// </summary>
    internal static Dictionary<string, object?> BuildMcpServers(
        AiProvider provider, LoopRunContext runContext, IReadOnlyList<string>? allowlist, Guid? chatSessionId, IProcessEnvironment? environment, bool noTools)
    {
        var selected = SelectMcpServers(TypeTraits, provider, allowlist, noTools, environment);
        var servers = new Dictionary<string, object?>();
        if (selected.Ild && ClaudeCodeAdapter.BuildIldMcpEntry(runContext, chatSessionId, environment) is { } ild)
            servers["ild"] = ild;
        foreach (var server in selected.Custom)
            servers[server.Name] = server.Url is null
                ? CustomMcpServers.BuildCustomMcpEntry(server)
                : BuildHttpMcpEntry(server);
        return servers;
    }

    // agy names a server's address serverUrl, and takes no type.
    internal static Dictionary<string, object?> BuildHttpMcpEntry(CustomMcpServer server)
    {
        var entry = new Dictionary<string, object?> { ["serverUrl"] = server.Url };
        if (server.Headers.Count > 0)
            entry["headers"] = server.Headers;
        return entry;
    }

    /// <summary>
    /// <paramref name="existing"/> (the file as it is, null when there is none) with <paramref name="servers"/> set over
    /// what it names, so a server the user keeps there stays. A file that is not a JSON object is replaced.
    /// </summary>
    internal static string MergeMcpConfig(string? existing, IReadOnlyDictionary<string, object?> servers)
    {
        JsonObject root;
        try { root = JsonNode.Parse(existing ?? "{}") as JsonObject ?? new JsonObject(); }
        catch (JsonException) { root = new JsonObject(); }

        var named = root["mcpServers"] as JsonObject ?? new JsonObject();
        foreach (var (name, entry) in servers)
            named[name] = JsonSerializer.SerializeToNode(entry);
        root["mcpServers"] = named;
        return root.ToJsonString();
    }

    /// <summary>
    /// Reads the <c>stream-json</c> events. The <c>result</c> event holds the answer, the conversation id and, on a
    /// failed turn, the provider's error; a stream that ends without one ended before its turn did.
    /// </summary>
    internal static async Task<StreamResult> ReadStreamJsonAsync(
        StreamReader reader, Func<string, Task>? progressCallback, Action<string>? onSessionId, CancellationToken ct)
    {
        var raw = new StringBuilder();
        var deltas = new StringBuilder();
        string? sessionId = null;
        string? response = null;
        string? error = null;
        var sawEvents = false;
        var sawResult = false;

        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            raw.AppendLine(line);
            if (!TryParseObject(line, out var doc)) continue;

            using (doc)
            {
                sawEvents = true;
                var root = doc!.RootElement;
                switch (GetString(root, "event"))
                {
                    case "init":
                        if (GetString(root, "conversation_id") is { Length: > 0 } initial && sessionId is null)
                        {
                            sessionId = initial;
                            FireSessionId(onSessionId, initial);
                        }
                        break;

                    case "step_update" when root.TryGetProperty("step_update", out var step)
                        && GetString(step, "step_type") == "agent_response" && GetString(step, "text_delta") is { Length: > 0 } text:
                        deltas.Append(text);
                        if (progressCallback is not null) await progressCallback(text.TrimEnd()).ConfigureAwait(false);
                        break;

                    case "result" when root.TryGetProperty("result", out var result):
                        sawResult = true;
                        sessionId = GetString(result, "conversation_id") is { Length: > 0 } finalId ? finalId : sessionId;
                        response = GetString(result, "response");
                        var status = GetString(result, "status");
                        if (!string.Equals(status, "SUCCESS", StringComparison.OrdinalIgnoreCase))
                            error = GetString(result, "error") is { Length: > 0 } message ? message : $"the turn ended with status {status ?? "unknown"}";
                        break;
                }
            }
        }

        var answer = (string.IsNullOrWhiteSpace(response) ? deltas.ToString() : response).Trim();
        return new StreamResult(
            answer, sessionId, error, sawEvents, raw.ToString(),
            sawEvents && !sawResult ? "[agy-error] the stream ended before the turn did" : null);
    }

    private static bool TryParseObject(string line, out JsonDocument? doc)
    {
        doc = null;
        if (string.IsNullOrWhiteSpace(line)) return false;
        try
        {
            var parsed = JsonDocument.Parse(line);
            if (parsed.RootElement.ValueKind == JsonValueKind.Object)
            {
                doc = parsed;
                return true;
            }
            parsed.Dispose();
        }
        catch (JsonException) { }
        return false;
    }
}
