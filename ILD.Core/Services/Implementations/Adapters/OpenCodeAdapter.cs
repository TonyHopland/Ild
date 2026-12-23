using ILD.Core.Services.Implementations.CliConfigure;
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
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ILD.Core.Services.Implementations.Adapters;

public class OpenCodeAdapter : CliAgentAdapterBase
{
    private readonly ILogger _logger;

    public OpenCodeAdapter(ILogger<OpenCodeAdapter>? logger = null, IProcessEnvironment? environment = null)
        : base(environment)
    {
        _logger = logger ?? NullLogger<OpenCodeAdapter>.Instance;
    }

    public OpenCodeAdapter(
        IServiceScopeFactory scopeFactory, ILogger<OpenCodeAdapter>? logger = null, IProcessEnvironment? environment = null)
        : base(scopeFactory, environment)
    {
        _logger = logger ?? NullLogger<OpenCodeAdapter>.Instance;
    }

    public override string Name => "OpenCode";
    public override string[] SupportedProviderTypes => ["opencode"];
    private static readonly ConfigFieldDescriptor OpencodeConfigJsonField = new(
        Name: "opencodeConfigJson",
        Type: ConfigFieldType.Textarea,
        Label: "Custom OpenCode config (JSON)",
        Required: false,
        DefaultValue: null,
        Description: "Optional. A JSON object in opencode.json format, merged into the config ILD generates for each run, "
            + "e.g. {\"provider\": {\"<id>\": {\"models\": {\"<model>\": {\"options\": {\"reasoningEffort\": \"high\"}}}}}, \"instructions\": [\"AGENTS.md\"]}. "
            + "ILD owns model, small_model, permission (also inside agent.* and mode.*, along with tools there), provider.<id>.npm, provider.<id>.options.baseURL and apiKey, and mcp.ild; your values for these are ignored. "
            + "For MCP servers of the same name, the Custom MCP servers field wins over this one. "
            + "Invalid JSON, or JSON that is not an object, is ignored and never fails a run. "
            + "Don't put secrets here.");

    public override ConfigFieldDescriptor[] ConfigSchema => [CustomMcpServersField, OpencodeConfigJsonField, ExtraArgsField];
    public override AdapterModelSupport ModelSupport => AdapterModelSupport.Required;
    public override AgentAdapterTraits Traits => TypeTraits;

    public override CredentialPath? CredentialPathFor(AiProvider provider)
        => HoldsCredential(provider) ? CredentialPath.Gateway : null;

    /// <summary>A key that reaches the model only through the gateway; a keyless endpoint has nothing to hide.</summary>
    private static bool HoldsCredential(AiProvider provider)
        => ModelCredentialSource.UpstreamKey(provider) is not null && Uri.TryCreate(provider.BaseUrl, UriKind.Absolute, out _);

    protected override string CliName => "opencode";
    protected override string StartHelp => "install or update OpenCode from the AI Provider page, or make sure the opencode binary is on PATH.";
    protected override ILogger Logger => _logger;

    protected override CliAgentTurn CreateTurn(AgentExecutionContext ctx, string worktreePath, Lazy<ModelGatewayLease?> gateway)
        => new Turn(this, ctx, worktreePath, gateway);

    // opencode keeps its sessions itself, so one a halted step did not get to save is asked for.
    public override async Task<bool> HasSessionAsync(AiProvider provider, Guid runId, string worktreePath, string sessionId, CancellationToken ct)
    {
        if (await base.HasSessionAsync(provider, runId, worktreePath, sessionId, ct)) return true;
        if (!sessionId.StartsWith("ses_", StringComparison.Ordinal)) return false;
        var ctx = new AgentExecutionContext(
            provider, string.Empty,
            new LoopRunContext(runId, string.Empty, string.Empty, string.Empty, worktreePath, string.Empty, [], null), 0, ct);
        try
        {
            return (await ListSessionsAsync(ResolveBinaryPath(ctx), ctx)).ContainsKey(sessionId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not look for the opencode session {SessionId}: {Reason}", sessionId, ex.Message);
            return false;
        }
    }

    // opencode lists only the newest 100 unless told otherwise.
    private const string EverySession = "1000000";

    /// <summary>
    /// The sessions opencode has of the worktree, each with when it was last updated. It lists those of the whole repository,
    /// which every run of it shares on ILD's own machine.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, long?>> ListSessionsAsync(string binaryPath, AgentExecutionContext ctx)
    {
        var worktreePath = ctx.RunContext.WorktreePath;
        var result = await RunOpencodeCommandAsync(binaryPath, worktreePath, ctx, ["session", "list", Standalone, "--format", "json", "--max-count", EverySession]);
        var sessions = new Dictionary<string, long?>(StringComparer.Ordinal);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"opencode could not list its sessions: {BuildCommandFailure(result)}");
        if (string.IsNullOrWhiteSpace(result.Stdout)) return sessions;

        var worktree = await WorktreeNamesAsync(worktreePath, ctx.Cancel);
        using var doc = JsonDocument.Parse(result.Stdout);
        foreach (var session in doc.RootElement.EnumerateArray())
            if (GetString(session, "id") is { } id && GetString(session, "directory") is { } directory && worktree.Contains(directory, StringComparer.Ordinal))
                sessions[id] = session.TryGetProperty("updated", out var updated) && updated.TryGetInt64(out var at) ? at : null;
        return sessions;
    }

    private async Task DeleteSessionAsync(AgentExecutionContext ctx, string sessionId)
    {
        try
        {
            // The call's own token may be what ended it, so the delete gets its own.
            using var timeout = new CancellationTokenSource(SessionDeleteTimeout);
            var result = await RunOpencodeCommandAsync(
                ResolveBinaryPath(ctx), ctx.RunContext.WorktreePath, ctx with { Cancel = timeout.Token },
                ["session", "delete", Standalone, sessionId]);
            if (result.ExitCode != 0)
                _logger.LogWarning("Could not delete opencode session {SessionId}: exit {ExitCode} {Stderr}",
                    sessionId, result.ExitCode, result.Stderr.Trim());
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not delete opencode session {SessionId}", sessionId);
        }
    }

    private static readonly TimeSpan SessionDeleteTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StdoutDrainTimeout = TimeSpan.FromSeconds(5);

    private string ResolveBinaryPath(AgentExecutionContext ctx)
        => AiProviderConfig.Parse(ctx.Provider.Config)
            .BinaryPathOr(ManagedAgentInstall.ResolveCommand(ManagedAgentCatalog.OpenCode, EnvironmentVariables));

    private sealed class Turn(OpenCodeAdapter adapter, AgentExecutionContext ctx, string worktreePath, Lazy<ModelGatewayLease?> gateway) : CliAgentTurn
    {
        private (string Model, string ConfigJson)? _config;
        private IReadOnlyList<string> _extraArgs = [];
        private string _stdout = string.Empty;
        private JsonEvents _events = new(string.Empty, null, null, false);

        // A call without tools leaves a session nobody resumes, which is deleted afterwards. Its id
        // comes from the stream, so a call that timed out is cleaned up too.
        private string? _sessionToDelete;

        // That stream outlives the call's token: a session id printed before a timeout is still read.
        private readonly CancellationTokenSource? _drain = ctx.NoTools ? new CancellationTokenSource() : null;

        public override string BinaryPath { get; } = adapter.ResolveBinaryPath(ctx);

        public override Task PrepareAsync()
        {
            _extraArgs = ExtraCliArgs.ForLaunch(ctx.Provider, adapter._logger);
            return Task.CompletedTask;
        }

        // opencode keeps its sessions itself: the stored one is imported when it has none of its own.
        public override async Task<bool> RestoreSessionAsync(string sessionId)
        {
            var restored = await adapter.RestoreManagedSessionAsync(BinaryPath, worktreePath, ctx, sessionId);
            if (restored.SessionIdToUse is null) return false;
            // opencode starts a new session under an id it does not know, so a terminal is only opened on one it can export.
            return !ctx.Interactive
                || (await adapter.RunOpencodeCommandAsync(BinaryPath, worktreePath, ctx, ["session", "export", Standalone, sessionId])).ExitCode == 0;
        }

        // Listing runs opencode, so a failure must not keep the terminal from opening and saying what is wrong itself.
        protected override async Task<IReadOnlyDictionary<string, long?>> SessionStampsAsync(CancellationToken ct)
        {
            try { return await adapter.ListSessionsAsync(BinaryPath, ctx with { Cancel = ct }); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                adapter._logger.LogWarning(ex, "Could not list the opencode sessions: {Reason}", ex.Message);
                return new Dictionary<string, long?>();
            }
        }

        protected override async Task<bool> SaveInteractiveSessionAsync(string sessionId, CancellationToken ct)
        {
            var (error, _) = await adapter.PersistManagedSessionAsync(BinaryPath, worktreePath, ctx with { Cancel = ct }, sessionId);
            if (error is not null)
                adapter._logger.LogWarning("Could not save an agent terminal's session: {Error}", error);
            return error is null;
        }

        // The session is exported, which is also where the answer is read back from when the stream carried none.
        public override async Task<string?> SaveSessionAsync(string sessionId)
        {
            var (exportError, sessionJson) = await adapter.PersistManagedSessionAsync(BinaryPath, worktreePath, ctx, sessionId);
            return string.IsNullOrEmpty(exportError) && string.IsNullOrEmpty(_events.Text) && !string.IsNullOrWhiteSpace(sessionJson)
                ? ExtractLatestAssistantTextFromSessionJson(sessionJson)
                : null;
        }

        public override Task<AgentLaunch> LaunchAsync() => Task.FromResult(Launch());

        // The config carries the gateway lease, which is first read here: the fork and the restore before the launch hold none.
        private AgentLaunch Launch()
        {
            var (model, configJson) = _config ??= BuildOpenCodeConfig(
                ctx.Provider, adapter.RunFacingEnvironmentFor(ctx), ctx.RunContext, ctx.ToolAllowlist, ctx.ChatSessionId,
                ctx.AdditionalAllowedDirectories, ctx.NoTools, gateway.Value, adapter._logger);
            return new(
                BuildRunProcessStartInfo(
                    BinaryPath, worktreePath, model, configJson, ResumeSessionId, extraArgs: _extraArgs, interactive: ctx.Interactive),
                BuildRunEnvironment(configJson));
        }

        public override Task SendInputAsync(IRunProcess process) => WritePromptAsync(process, ctx.Prompt, ctx.Cancel);

        public override async Task ReadStdoutAsync(StreamReader stdout)
        {
            // Fire OnSessionId at most once, the first time the session id
            // surfaces on stdout, so the run can be halted/resumed mid-stream.
            var sessionIdReported = false;
            Action<string>? reportSessionId = ctx.OnSessionId is null && !ctx.NoTools
                ? null
                : sid =>
                {
                    if (ctx.NoTools) _sessionToDelete ??= sid;
                    if (sessionIdReported || ctx.OnSessionId is null) return;
                    sessionIdReported = true;
                    FireSessionId(ctx.OnSessionId, sid);
                };

            _stdout = await ReadAndStreamLinesAsync(stdout, ctx.ProgressCallback, reportSessionId, _drain?.Token ?? ctx.Cancel);
        }

        public override Task<string> ReadStderrAsync(StreamReader stderr, CancellationToken ct)
            => ReadAndStreamLinesAsync(stderr, ctx.ProgressCallback, null, ct);

        public override async Task AfterTimeoutAsync(Task stdout)
        {
            if (_drain is null) return;
            _drain.CancelAfter(StdoutDrainTimeout);
            try { await stdout; }
            catch (OperationCanceledException) { }
        }

        public override StreamResult ParseStream()
        {
            _events = ExtractTextAndSessionIdFromJsonEvents(_stdout);
            if (ctx.NoTools && _events.SessionId is not null) _sessionToDelete ??= _events.SessionId;
            return new StreamResult(_events.Text, _events.SessionId, _events.Error, _events.SawJsonEvents, _stdout);
        }

        public override Task<TokenUsage?> UsageAsync() => Task.FromResult(AdapterUsageParser.ParseOpenCode(_stdout));

        public override async ValueTask DisposeAsync()
        {
            _drain?.Dispose();
            if (_sessionToDelete is not null)
                await adapter.DeleteSessionAsync(ctx, _sessionToDelete);
        }
    }

    private async Task<ManagedSessionRestoreResult> RestoreManagedSessionAsync(
        string binaryPath,
        string worktreePath,
        AgentExecutionContext ctx,
        string sessionId)
    {
        if (ScopeFactory is null || string.IsNullOrEmpty(sessionId))
            return ManagedSessionRestoreResult.Use(sessionId);

        await using var scope = ScopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IAdapterSessionSnapshotStore>();
        var key = SnapshotKey(ctx, sessionId);
        var stored = await store.GetMetadataAsync(key, ctx.Cancel);
        if (stored is null || stored.ByteLength == 0)
            return ManagedSessionRestoreResult.Use(sessionId);

        var localSession = await RunOpencodeCommandAsync(binaryPath, worktreePath, ctx, ["session", "export", Standalone, sessionId]);
        if (localSession.ExitCode == 0 && !string.IsNullOrWhiteSpace(localSession.Stdout))
            return ManagedSessionRestoreResult.Use(sessionId);

        if (stored.Format != SessionSnapshotFormats.OpenCodeJson)
            return ManagedSessionRestoreResult.StartFresh();

        // The store is the session's source of truth: its content is streamed into the
        // file opencode imports, never held whole. A copy that does not import starts afresh.
        // The file is declared with the import, as opencode may run where ILD's disk is not.
        string? importFile;
        await using (var content = await store.OpenReadAsync(key, 0, ctx.Cancel))
        {
            if (content is null)
                return ManagedSessionRestoreResult.StartFresh();
            importFile = await IldMcpServer.TryWriteSessionFileAsync("ild-opencode-session", OwnerOf(ctx), content, _logger, EnvironmentVariables, ctx.Cancel);
        }
        if (importFile is null)
            return ManagedSessionRestoreResult.StartFresh();

        try
        {
            var importResult = await RunOpencodeCommandAsync(binaryPath, worktreePath, ctx, ["session", "import", Standalone, "--directory", worktreePath, importFile], [importFile]);
            if (importResult.ExitCode != 0)
            {
                _logger.LogWarning("Could not import the stored opencode session {SessionId}, so it starts a new one: exit {ExitCode} {Stderr}", sessionId, importResult.ExitCode, importResult.Stderr.Trim());
                return ManagedSessionRestoreResult.StartFresh();
            }
        }
        catch (RunFileDoesNotFitException ex)
        {
            _logger.LogWarning(ex, "Could not give opencode the stored session {SessionId} to import, so it starts a new one: {Reason}", sessionId, ex.Message);
            return ManagedSessionRestoreResult.StartFresh();
        }
        finally
        {
            try { File.Delete(importFile); } catch { }
        }

        return ManagedSessionRestoreResult.Use(sessionId);
    }

    private async Task<(string? Error, string? SessionJson)> PersistManagedSessionAsync(string binaryPath, string worktreePath, AgentExecutionContext ctx, string sessionId)
    {
        if (ScopeFactory is null)
            return (null, null);

        var exportResult = await RunOpencodeCommandAsync(binaryPath, worktreePath, ctx, ["session", "export", Standalone, sessionId]);
        if (exportResult.ExitCode != 0)
            return ($"[opencode-error] failed to export managed session '{sessionId}': {BuildCommandFailure(exportResult)}", null);
        if (string.IsNullOrWhiteSpace(exportResult.Stdout))
            return ($"[opencode-error] failed to export managed session '{sessionId}': no session json returned", null);

        var sessionJson = exportResult.Stdout.Trim();
        if (!IsValidJson(sessionJson))
            return ($"[opencode-error] failed to export managed session '{sessionId}': invalid JSON returned ({sessionJson.Length} chars)", null);

        await using (var scope = ScopeFactory.CreateAsyncScope())
        using (var content = new MemoryStream(Encoding.UTF8.GetBytes(sessionJson)))
        {
            await scope.ServiceProvider.GetRequiredService<IAdapterSessionSnapshotStore>()
                .ReplaceAsync(SnapshotKey(ctx, sessionId), SessionSnapshotFormats.OpenCodeJson, content, ctx.Cancel);
        }
        return (null, sessionJson);
    }

    private async Task<OpencodeCommandResult> RunOpencodeCommandAsync(
        string binaryPath,
        string worktreePath,
        AgentExecutionContext ctx,
        IReadOnlyList<string> arguments,
        IReadOnlyList<string>? agentFiles = null)
    {
        var psi = BuildProcessStartInfo(binaryPath, worktreePath);
        foreach (var argument in arguments)
            psi.ArgumentList.Add(argument);

        // Session export/import must run as the same agent user as the run
        // itself, or it would look for the session under the wrong home.
        // A terminal says why it cannot open, rather than that there is no session.
        var (exitCode, stdout, stderr) = await RunCliCommandAsync(
            psi, ctx, agentFiles, ctx.Interactive ? ex => NotStarted(binaryPath, ex.Message) : null);
        if (ctx.Interactive && exitCode == 127)
            throw NotStarted(binaryPath, stderr.Trim());
        return new OpencodeCommandResult(exitCode, stdout, stderr);
    }

    private AgentTerminalRefusedException NotStarted(string binaryPath, string details)
        => new($"Cannot start '{binaryPath}': {StartHelp} Details: {details}");

    private static string BuildCommandFailure(OpencodeCommandResult result)
    {
        var stderr = result.Stderr.Trim();
        var stdout = result.Stdout.Trim();
        if (!string.IsNullOrEmpty(stderr))
            return $"exit={result.ExitCode} stderr={stderr}";
        if (!string.IsNullOrEmpty(stdout))
            return $"exit={result.ExitCode} stdout={stdout}";
        return $"exit={result.ExitCode}";
    }

    private sealed record OpencodeCommandResult(int ExitCode, string Stdout, string Stderr);

    private sealed record ManagedSessionRestoreResult(string? SessionIdToUse)
    {
        public static ManagedSessionRestoreResult Use(string sessionId) => new(sessionId);

        public static ManagedSessionRestoreResult StartFresh() => new((string?)null);
    }

    private static bool IsValidJson(string value)
    {
        try
        {
            using var _ = JsonDocument.Parse(value);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Keeps opencode off its shared background server, which would ignore the per-run config in <c>OPENCODE_CONFIG_CONTENT</c>; passed to <c>run</c> and every <c>session</c> command.</summary>
    private const string Standalone = "--standalone";

    /// <summary>The flags a launch sets, headless or in a terminal, which a provider's extra CLI arguments may not repeat.</summary>
    internal static readonly string[] ReservedCliFlags = ["--standalone", "--auto", "--format", "--session", "-s"];

    private static readonly Dictionary<string, string> LongFlagForms = new()
    {
        ["-c"] = "--continue",
        ["-f"] = "--file",
        ["-h"] = "--help",
        ["-v"] = "--version",
        ["-w"] = "--worktree",
    };

    /// <summary>
    /// OpenCode connects with a Base URL and API key, offers every workspace tool,
    /// and takes <c>-m</c> as its model flag. Declared after
    /// <see cref="ReservedCliFlags"/>, which it reads.
    /// </summary>
    internal static readonly AgentAdapterTraits TypeTraits = new()
    {
        DisplayName = "OpenCode",
        SupportedTools = AiToolCatalog.DefaultTools,
        EmptyToolSelectionMeansNone = false,
        SupportsNoTools = true,
        SupportsSessionResume = true,
        ExtraCliArgs = ExtraCliArgsRules.None with { ReservedFlags = ReservedCliFlags, LongForms = LongFlagForms, ModelHasShortFlag = true },
    };

    /// <summary>What opencode is launched with: its config, in the variable it reads it from.</summary>
    public static Dictionary<string, string?> BuildRunEnvironment(string opencodeConfigJson)
        => new(StringComparer.Ordinal) { ["OPENCODE_CONFIG_CONTENT"] = opencodeConfigJson };

    public static ProcessStartInfo BuildRunProcessStartInfo(
        string binaryPath,
        string worktreePath,
        string opencodeModel,
        string opencodeConfigJson,
        string? sessionId,
        IReadOnlyList<string>? extraArgs = null,
        bool interactive = false)
    {
        var psi = BuildProcessStartInfo(binaryPath, worktreePath);
        if (interactive)
        {
            // The terminal UI takes its model from the config, and approves what the config does not deny.
            psi.RedirectStandardOutput = false;
            psi.RedirectStandardError = false;
            psi.ArgumentList.Add(Standalone);
            psi.ArgumentList.Add("--auto");
        }
        else
        {
            psi.RedirectStandardInput = true;
            psi.StandardInputEncoding = new UTF8Encoding(false);
            psi.ArgumentList.Add("run");
            psi.ArgumentList.Add(Standalone);
            psi.ArgumentList.Add("--model");
            psi.ArgumentList.Add(opencodeModel);
            psi.ArgumentList.Add("--format");
            psi.ArgumentList.Add("json");
        }
        if (!string.IsNullOrEmpty(sessionId))
        {
            psi.ArgumentList.Add("--session");
            psi.ArgumentList.Add(sessionId);
        }
        foreach (var arg in extraArgs ?? [])
            psi.ArgumentList.Add(arg);
        return psi;
    }

    private static ProcessStartInfo BuildProcessStartInfo(string binaryPath, string worktreePath)
    {
        var psi = new ProcessStartInfo(binaryPath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = worktreePath,
        };

        return psi;
    }

    static string ExtractTextFromJsonEvents(string raw)
    {
        var sb = new StringBuilder();
        foreach (var line in raw.Split('\n'))
        {
            var trimmed = line.Trim();
            if (string.IsNullOrEmpty(trimmed))
                continue;

            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                ExtractTextFromElement(doc.RootElement, sb);
            }
            catch { }
        }
        return sb.ToString();
    }

    /// <summary>What a run's <c>--format json</c> stdout says: its text, the last session id named, the last session error, and whether it was an event stream at all.</summary>
    internal sealed record JsonEvents(string Text, string? SessionId, string? Error, bool SawJsonEvents);

    internal static JsonEvents ExtractTextAndSessionIdFromJsonEvents(string raw)
    {
        var sb = new StringBuilder();
        string? lastSessionId = null;
        string? lastError = null;
        var sawJsonEvents = false;
        foreach (var line in raw.Split('\n'))
        {
            var trimmed = line.Trim();
            if (string.IsNullOrEmpty(trimmed))
                continue;

            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                // Recognise opencode `--format json` events by their `type`
                // discriminator. Plain JSON output (e.g. dumped env vars in
                // tests) doesn't have one and should fall through to the
                // raw-stdout fallback below.
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("type", out var typeProbe)
                    && typeProbe.ValueKind == JsonValueKind.String)
                {
                    sawJsonEvents = true;
                    // A tool call carries the tool's own input and output under the same
                    // property names (a written file's `content`), which is not the reply.
                    if (string.Equals(typeProbe.GetString(), "text", StringComparison.OrdinalIgnoreCase))
                        ExtractTextFromElement(doc.RootElement, sb);
                }
                else
                {
                    ExtractTextFromElement(doc.RootElement, sb);
                }
                var found = ExtractSessionIdFromElement(doc.RootElement);
                if (!string.IsNullOrEmpty(found)) lastSessionId = found;

                // `--format json` emits typed events; capture session errors
                // so the caller can surface them instead of silently producing
                // an empty response.
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("type", out var typeProp)
                    && typeProp.ValueKind == JsonValueKind.String
                    && typeProp.GetString() == "error"
                    && doc.RootElement.TryGetProperty("error", out var errProp))
                {
                    var msg = ExtractErrorMessage(errProp);
                    if (!string.IsNullOrEmpty(msg)) lastError = msg;
                }
            }
            catch { }
        }
        return new JsonEvents(sb.ToString(), lastSessionId, lastError, sawJsonEvents);
    }

    static string? ExtractErrorMessage(JsonElement error)
    {
        if (error.ValueKind == JsonValueKind.String)
            return error.GetString();
        if (error.ValueKind != JsonValueKind.Object)
            return null;
        if (error.TryGetProperty("data", out var data)
            && data.ValueKind == JsonValueKind.Object
            && data.TryGetProperty("message", out var dataMsg)
            && dataMsg.ValueKind == JsonValueKind.String)
            return dataMsg.GetString();
        if (error.TryGetProperty("message", out var msg)
            && msg.ValueKind == JsonValueKind.String)
            return msg.GetString();
        if (error.TryGetProperty("name", out var name)
            && name.ValueKind == JsonValueKind.String)
            return name.GetString();
        return null;
    }

    /// <summary>The session an event names: <c>sessionID</c> at the root of every event opencode emits.</summary>
    static string? ExtractSessionIdFromElement(JsonElement element)
        => element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty("sessionID", out var sid)
            && sid.ValueKind == JsonValueKind.String
            && sid.GetString() is { Length: > 0 } id
            ? id
            : null;

    static void ExtractTextFromElement(JsonElement element, StringBuilder sb)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in element.EnumerateObject())
            {
                var name = prop.Name.ToLowerInvariant();
                if (name is "text" or "content" or "delta" or "message" or "body")
                {
                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        var val = prop.Value.GetString();
                        if (!string.IsNullOrEmpty(val))
                            sb.Append(val);
                    }
                    else
                        ExtractTextFromElement(prop.Value, sb);
                }
                else if (prop.Value.ValueKind == JsonValueKind.Object || prop.Value.ValueKind == JsonValueKind.Array)
                {
                    ExtractTextFromElement(prop.Value, sb);
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
                ExtractTextFromElement(item, sb);
        }
    }

    internal static string? ExtractLatestAssistantTextFromSessionJson(string sessionJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(sessionJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("messages", out var messages)
                || messages.ValueKind != JsonValueKind.Array)
                return null;

            for (var i = messages.GetArrayLength() - 1; i >= 0; i--)
            {
                var message = messages[i];
                if (message.ValueKind != JsonValueKind.Object || GetString(message, "type") != "assistant")
                    continue;

                var text = ExtractAssistantText(message);
                if (!string.IsNullOrWhiteSpace(text))
                    return text;
            }
        }
        catch
        {
        }

        return null;
    }

    /// <summary>The text of an exported assistant message: its <c>text</c> content entries, which leave out tool calls and the rest.</summary>
    private static string? ExtractAssistantText(JsonElement message)
    {
        if (!message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
            return null;

        var sb = new StringBuilder();
        foreach (var entry in content.EnumerateArray())
        {
            if (entry.ValueKind == JsonValueKind.Object && GetString(entry, "type") == "text"
                && GetString(entry, "text") is { Length: > 0 } text)
                sb.Append(text);
        }
        return sb.Length > 0 ? sb.ToString().Trim() : null;
    }

    internal static (string ModelRef, string ConfigJson) BuildOpenCodeConfig(AiProvider provider, IProcessEnvironment environment, LoopRunContext? runContext = null, IReadOnlyList<string>? selectedToolKeys = null, Guid? chatSessionId = null, IReadOnlyList<string>? additionalAllowedDirectories = null, bool noTools = false, ModelGatewayLease? gateway = null, ILogger? logger = null)
    {
        var providerId = SanitizeProviderId(provider.Name);
        var modelId = provider.Model;
        var enabledToolKeys = noTools ? [] : AiToolCatalog.NormalizeSelectedToolKeys(TypeTraits, selectedToolKeys);
        var enabled = new HashSet<string>(enabledToolKeys, StringComparer.OrdinalIgnoreCase);

        var baseUrl = provider.BaseUrl.TrimEnd('/');
        var apiKey = provider.ApiKey ?? string.Empty;
        if (gateway is not null && Uri.TryCreate(provider.BaseUrl, UriKind.Absolute, out _))
        {
            baseUrl = gateway.UrlFor(GatewayRoutes.Upstream);
            apiKey = gateway.Token;
        }

        // opencode runs in the worktree as its working directory; reads outside that root are gated by
        // the `external_directory` permission. This is opencode's equivalent of
        // claude's `--add-dir` (ADR-0011 parity): when the Chat Context grants an
        // extra worktree path, allow external-directory access so the agent can
        // reach that absolute path. With no grant it stays denied (scratch only).
        var grantExternalDirectory = !noTools && additionalAllowedDirectories is { Count: > 0 }
            && additionalAllowedDirectories.Any(d => !string.IsNullOrWhiteSpace(d));

        var config = new Dictionary<string, object?>
        {
            ["provider"] = new Dictionary<string, object?>
            {
                [providerId] = new Dictionary<string, object?>
                {
                    ["npm"] = "@ai-sdk/openai-compatible",
                    ["name"] = provider.Name,
                    ["options"] = new Dictionary<string, object?>
                    {
                        ["baseURL"] = baseUrl,
                        ["apiKey"] = apiKey,
                    },
                    ["models"] = new Dictionary<string, object?>
                    {
                        [modelId] = new Dictionary<string, object?> { ["name"] = modelId },
                    },
                },
            },
            ["permission"] = noTools ? BuildNoToolPermissions() : BuildPermissions(enabled, grantExternalDirectory),
        };

        // Inject MCP server entries so agents can reach tools they otherwise
        // couldn't: the ILD work-item API, plus any provider-scoped custom MCP
        // servers. The opencode child process inherits its *own* config via
        // OPENCODE_CONFIG_CONTENT, which means the user's
        // ~/.config/opencode/opencode.json (and any mcp entries it contains) is
        // ignored — we have to add every entry here ourselves.
        var mcp = new Dictionary<string, object?>();

        var selected = SelectMcpServers(TypeTraits, provider, selectedToolKeys, noTools, environment);
        var ildMcp = selected.Ild ? BuildIldMcpEntry(runContext, chatSessionId, environment) : null;
        if (ildMcp != null)
            mcp["ild"] = ildMcp;

        // Provider-scoped custom MCP servers apply to every repo this provider
        // runs in. The parser reserves the "ild" name, so these can never clobber
        // the entry above.
        foreach (var server in selected.Custom)
            mcp[server.Name] = BuildCustomMcpEntry(server);

        if (mcp.Count > 0)
            config["mcp"] = mcp;

        // opencode titles a new session with its small model, and with none configured it
        // picks a built-in one: under a provider id that is also one of its own (a provider
        // named "OpenCode" becomes "opencode"), that model goes to this provider's server,
        // which refuses it and fails the first message. Both point at the configured model.
        var modelRef = $"{providerId}/{modelId}";
        config["model"] = modelRef;
        config["small_model"] = modelRef;

        var merged = MergeCustomConfig(
            AiProviderConfig.Parse(provider.Config).OpencodeConfigJson,
            JsonSerializer.SerializeToNode(config)!.AsObject(),
            logger);
        return (modelRef, merged.ToJsonString());
    }

    public override void PrepareSettingsTerminal(SettingsTerminal terminal)
    {
        // A server of its own: a cached one would not read this home's config.
        terminal.Start.ArgumentList.Insert(0, Standalone);
        foreach (var name in new[] { "XDG_CONFIG_HOME", "XDG_STATE_HOME", "XDG_DATA_HOME", "OPENCODE_CONFIG", "OPENCODE_CONFIG_CONTENT" })
            terminal.Environment[name] = null;
    }

    /// <summary>
    /// Deep-merge the provider's custom opencode config underneath ILD's generated config: ILD's values win,
    /// user keys ILD does not set survive at any depth. Invalid or non-object JSON is ignored, never fatal.
    /// <c>permission</c> is ILD-only, also <c>permission</c> and <c>tools</c> inside <c>agent.*</c> and <c>mode.*</c> (opencode applies those after the global rules); <c>mcp.ild</c> stays reserved; an MCP entry ILD sets replaces the user's
    /// entry of that name wholesale.
    /// </summary>
    private static JsonObject MergeCustomConfig(string? customJson, JsonObject ild, ILogger? logger)
    {
        if (customJson is null) return ild;
        JsonObject? user;
        try
        {
            user = JsonNode.Parse(customJson) as JsonObject;
        }
        catch (JsonException)
        {
            user = null;
        }
        if (user is null)
        {
            logger?.LogWarning("The custom opencode config of the provider is not a valid JSON object, so it is ignored");
            return ild;
        }

        RemoveKey(user, "permission");
        // opencode applies an agent's own permissions after the global ones, so these
        // would re-enable tools ILD denies.
        foreach (var section in new[] { "agent", "mode" })
            foreach (var (_, entry) in user.Where(kv => string.Equals(kv.Key, section, StringComparison.OrdinalIgnoreCase)).ToList())
                if (entry is JsonObject agents)
                    foreach (var (_, agent) in agents.ToList())
                        if (agent is JsonObject agentObj)
                        {
                            RemoveKey(agentObj, "permission");
                            RemoveKey(agentObj, "tools");
                        }
        if (user["mcp"] is JsonObject userMcp)
        {
            RemoveKey(userMcp, "ild");
            if (ild["mcp"] is JsonObject ildMcp)
                foreach (var name in ildMcp.Select(kv => kv.Key).ToList())
                    RemoveKey(userMcp, name);
        }
        return DeepMerge(user, ild);
    }

    private static void RemoveKey(JsonObject obj, string key)
    {
        foreach (var k in obj.Select(kv => kv.Key).Where(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase)).ToList())
            obj.Remove(k);
    }

    internal static JsonObject DeepMerge(JsonObject baseObj, JsonObject over)
    {
        foreach (var (key, value) in over.ToList())
        {
            over.Remove(key);
            if (value is JsonObject o && baseObj[key] is JsonObject b)
                baseObj[key] = DeepMerge(b, o);
            else
                baseObj[key] = value;
        }
        return baseObj;
    }

    // opencode applies the last rule that matches, so the wildcard comes first: it
    // reaches tools the named list does not (todowrite, among others) and the named
    // denies after it change nothing.
    private static Dictionary<string, object?> BuildNoToolPermissions()
    {
        var permissions = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["*"] = "deny" };
        foreach (var name in BuildPermissions([]).Keys)
            permissions[name] = "deny";
        return permissions;
    }

    private static Dictionary<string, object?> BuildPermissions(HashSet<string> enabled, bool grantExternalDirectory = false)
        => new(StringComparer.OrdinalIgnoreCase)
        {
            ["read"] = enabled.Contains(AiToolCatalog.Read) ? "allow" : "deny",
            ["glob"] = enabled.Contains(AiToolCatalog.Read) ? "allow" : "deny",
            ["grep"] = enabled.Contains(AiToolCatalog.Read) ? "allow" : "deny",
            ["lsp"] = enabled.Contains(AiToolCatalog.Read) ? "allow" : "deny",
            ["edit"] = enabled.Contains(AiToolCatalog.Write) ? "allow" : "deny",
            ["bash"] = enabled.Contains(AiToolCatalog.Execute) ? "allow" : "deny",
            ["task"] = "deny",
            ["skill"] = "deny",
            ["question"] = "deny",
            // Code Mode runs JavaScript with a built-in fetch, which would get around the webfetch deny.
            ["execute"] = "deny",
            ["webfetch"] = "deny",
            ["websearch"] = "deny",
            ["external_directory"] = grantExternalDirectory ? "allow" : "deny",
            ["doom_loop"] = "deny",
        };

    /// <summary>
    /// Build the opencode <c>mcp.ild</c> entry pointing at the ILD MCP server.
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
            ["type"] = "local",
            ["command"] = new[] { command }.Concat(arguments).ToArray(),
            ["environment"] = IldMcpServer.BuildEnvironment(runContext, chatSessionId, environment),
        };
    }

    /// <summary>
    /// Format a normalized <see cref="CustomMcpServer"/> as an opencode
    /// <c>mcp.&lt;name&gt;</c> entry:
    /// <c>{ "type": "local", "command": [argv…], "environment": {…} }</c>, or
    /// <c>{ "type": "remote", "url": …, "headers": {…} }</c> for a server with an address.
    /// opencode's <c>command</c> is the full argv array, so the server's command
    /// tokens and args are concatenated. <c>environment</c>/<c>headers</c> are omitted when empty.
    /// </summary>
    public static Dictionary<string, object?> BuildCustomMcpEntry(CustomMcpServer server)
    {
        if (server.Url is not null)
        {
            var remote = new Dictionary<string, object?> { ["type"] = "remote", ["url"] = server.Url };
            if (server.Headers.Count > 0)
                remote["headers"] = server.Headers.ToDictionary(kv => kv.Key, kv => (object?)kv.Value);
            return remote;
        }

        var command = new List<string>(server.Command);
        command.AddRange(server.Args);

        var entry = new Dictionary<string, object?>
        {
            ["type"] = "local",
            ["command"] = command.ToArray(),
        };

        if (server.Env.Count > 0)
            entry["environment"] = server.Env.ToDictionary(kv => kv.Key, kv => (object?)kv.Value);

        return entry;
    }

    internal static string SanitizeProviderId(string name)
    {
        var sb = new StringBuilder();
        foreach (var c in name.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c) || c == '-' || c == '_')
                sb.Append(c);
            else if (c == ' ' || c == '.')
                sb.Append('-');
        }
        return sb.ToString() ?? "provider";
    }

    private static async Task<string> ReadAndStreamLinesAsync(
        System.IO.StreamReader reader,
        Func<string, Task>? progressCallback,
        Action<string>? onSessionId,
        CancellationToken ct)
    {
        var lines = new List<string>();
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            lines.Add(line);
            if (onSessionId != null)
            {
                var sid = ExtractSessionIdFromLine(line);
                if (!string.IsNullOrEmpty(sid))
                    onSessionId(sid!);
            }
            if (progressCallback != null)
            {
                var text = ExtractTextFromJsonLine(line);
                if (!string.IsNullOrEmpty(text))
                    await progressCallback(text).ConfigureAwait(false);
            }
        }
        return string.Join("\n", lines);
    }

    internal static string? ExtractSessionIdFromLine(string line)
    {
        var trimmed = line.Trim();
        if (string.IsNullOrEmpty(trimmed)) return null;
        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            return ExtractSessionIdFromElement(doc.RootElement);
        }
        catch
        {
            return null;
        }
    }

    internal static string? ExtractTextFromJsonLine(string line)
    {
        var trimmed = line.Trim();
        if (string.IsNullOrEmpty(trimmed)) return null;

        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            var type = doc.RootElement.ValueKind == JsonValueKind.Object
                ? GetString(doc.RootElement, "type")
                : null;

            // A tool event is never assistant prose, and its arguments routinely
            // carry a `content` field (a written file, an edit's replacement) that
            // the generic text walk below would spill into the live view whole.
            if (type == "tool_use")
                return FormatToolMarker(doc.RootElement);

            // opencode retries an unreachable model for a while before it gives up: progress, not the run's error.
            if (type == "retry")
                return doc.RootElement.TryGetProperty("error", out var retryError) && ExtractErrorMessage(retryError) is { Length: > 0 } retryMessage
                    ? $"[retry] {retryMessage}"
                    : "[retry]";

            var sb = new StringBuilder();
            ExtractTextFromElement(doc.RootElement, sb);
            if (sb.Length > 0) return sb.ToString();

            // No text content; surface the bare event type so the live view still
            // shows the session moving.
            return type != null ? $"[{type}]" : null;
        }
        catch
        {
            // Not valid JSON; pass through as-is for non-JSON output
            return trimmed;
        }
    }

    /// <summary>
    /// `opencode run --format json` emits a tool call as its SDK part wrapped in
    /// the event envelope: the tool name sits at <c>part.tool</c> and the call's
    /// arguments at <c>part.state.input</c>.
    /// </summary>
    private static string FormatToolMarker(JsonElement root)
    {
        if (!root.TryGetProperty("part", out var part) || part.ValueKind != JsonValueKind.Object)
            return ToolMarkerFormatter.Format(null);

        JsonElement arguments = default;
        if (part.TryGetProperty("state", out var state)
            && state.ValueKind == JsonValueKind.Object
            && state.TryGetProperty("input", out var stateInput))
            arguments = stateInput;

        return ToolMarkerFormatter.Format(GetString(part, "tool"), arguments);
    }
}
