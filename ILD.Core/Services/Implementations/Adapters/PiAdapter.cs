using ILD.Core.Services.Implementations.CliConfigure;
using ILD.Core.Services.Implementations.Files;
using ILD.Core.Services.RunHosts.Local;
using ILD.Core.Services.RunHosts;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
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

public sealed class PiAdapter : CliAgentAdapterBase
{
    private readonly ILogger _logger;

    public PiAdapter(IProcessEnvironment? environment = null, ILogger<PiAdapter>? logger = null)
        : base(environment)
    {
        _logger = logger ?? NullLogger<PiAdapter>.Instance;
    }

    public PiAdapter(IServiceScopeFactory scopeFactory, IProcessEnvironment? environment = null, ILogger<PiAdapter>? logger = null)
        : base(scopeFactory, environment)
    {
        _logger = logger ?? NullLogger<PiAdapter>.Instance;
    }

    public override string Name => "Pi";
    public override string[] SupportedProviderTypes => ["pi"];
    public override ConfigFieldDescriptor[] ConfigSchema => [ExtraArgsField];
    public override AdapterModelSupport ModelSupport => AdapterModelSupport.Required;
    public override AgentAdapterTraits Traits => TypeTraits;

    public override CredentialPath? CredentialPathFor(AiProvider provider)
    {
        if (!Uri.TryCreate(provider.BaseUrl, UriKind.Absolute, out _)) return CredentialPath.ReadOnlyCopy;
        return ModelCredentialSource.UpstreamKey(provider) is null ? null : CredentialPath.Gateway;
    }

    /// <summary>pi's own sign-in, kept in the credential store, which the run gets a copy of rather than the store.</summary>
    private static string? ReadStoredLogin(IProcessEnvironment environment) => ReadUserAgentFile(environment, "auth.json");

    private static string? ReadUserAgentFile(IProcessEnvironment environment, string name)
    {
        var home = environment.Get("HOME");
        var path = string.IsNullOrEmpty(home) ? null : Path.Combine(home, ".pi", "agent", name);
        try { return path is not null && File.Exists(path) ? File.ReadAllText(path) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    // The literal keys of a models.json. "$NAME" and "!command" only say where to get one, and are kept.
    private static string? WithoutKeys(string? modelsJson)
    {
        if (modelsJson is null) return null;
        try
        {
            var root = JsonNode.Parse(modelsJson, documentOptions: new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            Strip(root, header: false);
            return root?.ToJsonString();
        }
        // What cannot be read may hold a key anywhere, so none of it is passed on.
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return null;
        }

        static void Strip(JsonNode? node, bool header)
        {
            if (node is JsonArray array)
                foreach (var item in array)
                    Strip(item, header);
            if (node is not JsonObject obj) return;
            foreach (var (name, value) in obj.ToList())
                if (value is JsonValue text && text.TryGetValue<string>(out var literal)
                    && (header ? SecretHeader : SecretField).IsMatch(name)
                    && !literal.StartsWith('$') && !literal.StartsWith('!'))
                    // Not removed: pi refuses a provider with models and no apiKey.
                    obj[name] = "removed-by-ild";
                else
                    Strip(value, header || name == "headers");
        }
    }

    // The fields that hold a credential: "maxTokensField" and the like only name one. A header of the user's own is told
    // by any such word in its name.
    private static readonly Regex SecretField = new(
        "^(api[-_]?key|api[-_]?secret|(access|refresh|auth|bearer)?[-_]?token|(client[-_]?)?secret|authorization|cookie)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex SecretHeader = new(
        "authorization|cookie|key|token|secret", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    protected override string CliName => "pi";
    protected override string StartHelp => "install or update Pi from Settings → Tools, or make sure the pi binary is on PATH.";
    protected override ILogger Logger => _logger;

    protected override CliAgentTurn CreateTurn(AgentExecutionContext ctx, string worktreePath, Lazy<ModelGatewayLease?> gateway)
        => new Turn(this, ctx, worktreePath, gateway);

    public override async Task<bool> HasSessionAsync(AiProvider provider, Guid runId, string worktreePath, string sessionId, CancellationToken ct)
        => sessionId.Length > 0
            && (await base.HasSessionAsync(provider, runId, worktreePath, sessionId, ct)
                || await FindSessionFileAsync(SessionDirectory(runId, RunHost.RunHomeFor(worktreePath)), sessionId, ct) is not null);

    // A run in its own pod or container cannot see ILD's scratch directory: pi's files go to the run's home there.
    private static string SessionDirectory(Guid runId, string? runHome)
        => runHome is not null
            ? Path.Combine(runHome, ".pi", "sessions")
            : Path.Combine(AgentIsolation.ScratchRoot, SessionDirSegment, runId.ToString("N"));

    private sealed class Turn : CliAgentTurn
    {
        private readonly PiAdapter _adapter;
        private readonly AgentExecutionContext _ctx;
        private readonly string _worktreePath;
        private readonly PiAdapterSettings _settings;
        private readonly string _sessionDirectory;
        private readonly bool _ownsAgentDirectory;
        private string? _sessionPath;
        private StreamResult? _stdout;
        private readonly StringBuilder _raw = new();

        public Turn(PiAdapter adapter, AgentExecutionContext ctx, string worktreePath, Lazy<ModelGatewayLease?> gateway)
        {
            _adapter = adapter;
            _ctx = ctx;
            _worktreePath = worktreePath;
            var runHome = adapter.RunHost.RunHomeFor(worktreePath);
            _settings = ResolveSettings(ctx.Provider, ctx.RunContext, ctx.ToolAllowlist, ctx.ChatSessionId, adapter.RunFacingEnvironmentFor(ctx), ctx.NoTools, gateway.Value, runHome);
            _sessionDirectory = SessionDirectory(ctx.RunContext.LoopRunId, runHome);
            _ownsAgentDirectory = ctx.NoTools && runHome is not null;
        }

        public override string BinaryPath => _settings.BinaryPath;

        // ADR-0011 parity note: claude/opencode sandbox file tools to their
        // working directory and need an explicit grant (claude `--add-dir`,
        // opencode `external_directory`) to reach an extra path like the Chat
        // Context's open-work-item worktree. Pi's file tools take absolute
        // paths and are not directory-sandboxed, so the path supplied in the
        // turn's Chat Context preamble is already reachable — there is no
        // per-directory config to set for ctx.AdditionalAllowedDirectories.
        public override async Task PrepareAsync()
        {
            if (string.IsNullOrWhiteSpace(_settings.BinaryPath))
                throw Failed($"[pi-error] {LaunchRefusal.CustomCliPath(_ctx.Provider.Name)}");

            await _adapter.RunHost.CreateDirectoryAsync(_sessionDirectory, _ctx.Cancel);
            await _adapter.PrepareRuntimeFilesAsync(_settings, _ctx.Cancel);
            Files.Keep(_settings.IldExtensionPath);
        }

        // The settings hold the servers' secrets, so they go when the launch does.
        public override async ValueTask DisposeAsync()
        {
            try
            {
                await _adapter.RunHost.DeleteAsync(
                    _ownsAgentDirectory ? [_settings.AgentDirectory] : SettingsFiles(_settings.AgentDirectory));
            }
            catch (Exception ex) { _adapter._logger.LogWarning(ex, "Could not remove the pi settings in {Path}: {Reason}", _settings.AgentDirectory, ex.Message); }
        }

        // Reuses the file pi already has for the session, else writes the stored one back; false when there is neither.
        public override async Task<bool> RestoreSessionAsync(string sessionId)
        {
            var localSessionPath = await _adapter.FindSessionFileAsync(_sessionDirectory, sessionId, _ctx.Cancel);
            if (localSessionPath is not null)
            {
                _sessionPath = localSessionPath;
                return true;
            }

            var restoredPath = BuildSnapshotPath(_sessionDirectory, sessionId);
            if (!await _adapter.RestoreSessionFileAsync(_ctx, sessionId, restoredPath, SessionSnapshotFormats.PiJsonl))
                return false;
            _sessionPath = restoredPath;
            return true;
        }

        public override async Task<string?> SaveSessionAsync(string sessionId)
        {
            if (await _adapter.FindSessionFileAsync(_sessionDirectory, sessionId, _ctx.Cancel) is { } sessionPath)
                await _adapter.PersistSessionFileAsync(_ctx, sessionId, sessionPath, SessionSnapshotFormats.PiJsonl, _adapter._logger);
            return null;
        }

        public override Task<AgentLaunch> LaunchAsync()
            => Task.FromResult(new AgentLaunch(
                BuildRunProcessStartInfo(
                    _settings, _worktreePath, _sessionDirectory, ResumeSessionId, _sessionPath, ExtraCliArgs.ForLaunch(_ctx.Provider, _adapter._logger),
                    _ctx.Interactive, newSessionId: _ctx.Interactive && ResumeSessionId is null ? _ctx.SessionId : null),
                BuildRunEnvironment(_settings, _sessionDirectory)));

        // The directory is the run's own, so all in it are.
        protected override async Task<IReadOnlyDictionary<string, long?>> SessionStampsAsync(CancellationToken ct)
        {
            var stamps = new Dictionary<string, long?>(StringComparer.Ordinal);
            foreach (var (path, firstLine) in await _adapter.RunHost.ListFilesAsync(_sessionDirectory, "*.jsonl", ct))
                if (SessionHeaderId(firstLine) is { } id)
                    stamps[id] = await _adapter.RunHost.GetFileLengthAsync(path, ct);
            return stamps;
        }

        protected override async Task<bool> SaveInteractiveSessionAsync(string sessionId, CancellationToken ct)
            => await _adapter.FindSessionFileAsync(_sessionDirectory, sessionId, ct) is { } sessionPath
                && await _adapter.PersistSessionFileAsync(_ctx with { Cancel = ct }, sessionId, sessionPath, SessionSnapshotFormats.PiJsonl, _adapter._logger);

        private readonly TerminalSessionReader _usage = new();

        protected override async Task<Func<TokenUsage?>?> InteractiveUsageAsync(string sessionId, long? opened, CancellationToken ct)
            => await _adapter.FindSessionFileAsync(_sessionDirectory, sessionId, ct) is { } path
                ? await _adapter.ReadTerminalUsageAsync(_usage, sessionId, path, opened ?? 0,
                    () => Task.FromResult<AdapterUsageParser.SessionTally>(new AdapterUsageParser.PiTally(Terminal)), ct)
                : null;

        public override Task SendInputAsync(IRunProcess process) => WritePromptAsync(process, _ctx.Prompt, _ctx.Cancel);

        public override async Task ReadStdoutAsync(StreamReader stdout)
            => _stdout = await PiAdapter.ReadStdoutAsync(stdout, _ctx.ProgressCallback, _ctx.OnSessionId, _ctx.Cancel, _raw);

        public override StreamResult ParseStream() => _stdout!;

        public override Task<TokenUsage?> UsageAsync() => Task.FromResult(AdapterUsageParser.ParsePi(_stdout!.RawStdout));

        public override Task<TokenUsage?> StoppedUsageAsync(CancellationToken ct) => Task.FromResult(AdapterUsageParser.ParsePi(_raw.ToString()));
    }

    /// <summary>The flags a launch sets, headless or in a terminal, which a provider's extra CLI arguments may not repeat.</summary>
    internal static readonly string[] ReservedCliFlags =
        ["--mode", "--session-dir", "--no-tools", "-nt", "--tools", "-t", "--no-extensions", "-ne", "--extension", "-e", "--provider", "--api-key", "--session", "--session-id"];

    private static readonly Dictionary<string, string> LongFlagForms = new()
    {
        ["-a"] = "--approve",
        ["-c"] = "--continue",
        ["-h"] = "--help",
        ["-n"] = "--name",
        ["-na"] = "--no-approve",
        ["-nbt"] = "--no-builtin-tools",
        ["-nc"] = "--no-context-files",
        ["-np"] = "--no-prompt-templates",
        ["-ns"] = "--no-skills",
        ["-p"] = "--print",
        ["-r"] = "--resume",
        ["-v"] = "--version",
        ["-xt"] = "--exclude-tools",
    };

    /// <summary>
    /// Pi connects with a Base URL and API key and offers every workspace tool.
    /// Declared after <see cref="ReservedCliFlags"/>, which it reads.
    /// </summary>
    internal static readonly AgentAdapterTraits TypeTraits = new()
    {
        DisplayName = "Pi",
        SupportedTools = AiToolCatalog.DefaultTools,
        EmptyToolSelectionMeansNone = false,
        SupportsNoTools = true,
        SupportsSessionResume = true,
        ExtraCliArgs = ExtraCliArgsRules.None with { ReservedFlags = ReservedCliFlags, LongForms = LongFlagForms },
    };

    /// <summary>What pi is launched with: no update check or telemetry, its session and agent directories, and the provider's API key under the name its config reads.</summary>
    internal static Dictionary<string, string?> BuildRunEnvironment(PiAdapterSettings settings, string sessionDirectory)
    {
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal);
        ApplyQuietStart(environment);
        environment["PI_CODING_AGENT_SESSION_DIR"] = sessionDirectory;
        environment["PI_CODING_AGENT_DIR"] = settings.AgentDirectory;
        if (!string.IsNullOrWhiteSpace(settings.ApiKeyEnvironmentVariableName)
            && !string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            environment[settings.ApiKeyEnvironmentVariableName] = settings.ApiKey;
        }
        return environment;
    }

    private static void ApplyQuietStart(IDictionary<string, string?> environment)
    {
        environment["PI_SKIP_VERSION_CHECK"] = "1";
        environment["PI_TELEMETRY"] = "0";
    }

    private static void AddApiKey(ProcessStartInfo psi, string? apiKey)
    {
        if (string.IsNullOrWhiteSpace(apiKey)) return;
        psi.ArgumentList.Add("--api-key");
        psi.ArgumentList.Add(apiKey);
    }

    /// <summary>Pi writes a session's model picks only to its session file, so it is given one of a known name.</summary>
    internal const string SettingsSessionFile = "ild-session.jsonl";

    public override void PrepareSettingsTerminal(SettingsTerminal terminal)
    {
        ApplyQuietStart(terminal.Environment);
        terminal.Environment["PI_CODING_AGENT_DIR"] = $"{terminal.Home}/.pi/agent";
        terminal.Environment["PI_CODING_AGENT_SESSION_DIR"] = null;
        if (Uri.TryCreate(terminal.Provider.BaseUrl, UriKind.Absolute, out _))
            terminal.Environment[ProviderKeyVariable] = terminal.ModelKey;
        else
            AddApiKey(terminal.Start, terminal.ModelKey);
        terminal.Start.ArgumentList.Add("--session");
        terminal.Start.ArgumentList.Add($"{terminal.Home}/{SettingsSessionFile}");
        terminal.Files[SettingsSessionFile] = JsonSerializer.Serialize(new
        {
            type = "session",
            version = 3,
            id = Guid.NewGuid().ToString(),
            timestamp = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"),
            cwd = terminal.Home,
        }) + "\n";
    }

    /// <summary>The variable a written <c>models.json</c> reads the provider's key from.</summary>
    internal const string ProviderKeyVariable = "ILD_PI_PROVIDER_API_KEY";

    // The prompt is not an argument here — pi reads its turn from stdin (see
    // the StandardInput write in ExecuteAsync), so the extra arguments go last.
    internal static ProcessStartInfo BuildRunProcessStartInfo(
        PiAdapterSettings settings,
        string worktreePath,
        string sessionDirectory,
        string? sessionId,
        string? sessionPath,
        IReadOnlyList<string>? extraArgs = null,
        bool interactive = false,
        string? newSessionId = null)
    {
        var psi = new ProcessStartInfo(settings.BinaryPath)
        {
            RedirectStandardInput = !interactive,
            StandardInputEncoding = interactive ? null : new UTF8Encoding(false),
            RedirectStandardOutput = !interactive,
            RedirectStandardError = !interactive,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = worktreePath,
        };

        if (!interactive)
        {
            psi.ArgumentList.Add("--mode");
            psi.ArgumentList.Add("json");
        }
        // The terminal UI asks whether to load the repository's own pi files, which headless leaves out; extra arguments decide otherwise.
        else if (extraArgs?.Any(arg => arg is "--approve" or "-a" or "--no-approve" or "-na") != true)
        {
            psi.ArgumentList.Add("--no-approve");
        }
        psi.ArgumentList.Add("--session-dir");
        psi.ArgumentList.Add(sessionDirectory);

        // pi's file tools are not confined to its working directory, so a call that
        // must have no tools gets none, whatever allowlist it was handed.
        if (settings.NoTools)
        {
            psi.ArgumentList.Add("--no-tools");
        }
        else if (settings.ToolNames.Count > 0)
        {
            psi.ArgumentList.Add("--tools");
            psi.ArgumentList.Add(string.Join(',', settings.ToolNames));
        }

        // A discovered extension runs code of its own, an MCP registration among them.
        if (settings.NoTools)
            psi.ArgumentList.Add("--no-extensions");

        if (!string.IsNullOrWhiteSpace(settings.IldExtensionPath))
        {
            psi.ArgumentList.Add("-e");
            psi.ArgumentList.Add(settings.IldExtensionPath);
        }

        // pi 1.0.4 rejects --provider without --model: https://github.com/earendil-works/pi/issues/10236
        if (!string.IsNullOrWhiteSpace(settings.Provider) && !string.IsNullOrWhiteSpace(settings.Model))
        {
            psi.ArgumentList.Add("--provider");
            psi.ArgumentList.Add(settings.Provider);
        }

        if (!string.IsNullOrWhiteSpace(settings.Model))
        {
            psi.ArgumentList.Add("--model");
            psi.ArgumentList.Add(settings.Model);
        }

        if (settings.PassApiKeyViaCli)
            AddApiKey(psi, settings.ApiKey);

        if (!string.IsNullOrWhiteSpace(sessionPath))
        {
            psi.ArgumentList.Add("--session");
            psi.ArgumentList.Add(sessionPath);
        }
        else if (!string.IsNullOrWhiteSpace(sessionId))
        {
            psi.ArgumentList.Add("--session");
            psi.ArgumentList.Add(sessionId);
        }
        else if (!string.IsNullOrWhiteSpace(newSessionId))
        {
            psi.ArgumentList.Add("--session-id");
            psi.ArgumentList.Add(newSessionId);
        }

        foreach (var arg in extraArgs ?? [])
            psi.ArgumentList.Add(arg);

        return psi;
    }

    /// <param name="raw">Where the output is kept as it is read, for a caller that needs it when the read is cancelled.</param>
    internal static async Task<StreamResult> ReadStdoutAsync(
        StreamReader reader, Func<string, Task>? progressCallback, Action<string>? onSessionId, CancellationToken ct, StringBuilder? raw = null)
    {
        raw ??= new StringBuilder();
        var content = new StringBuilder();
        string? sessionId = null;
        string? completedAssistantText = null;
        var sawJsonEvents = false;
        var sawTurnEnd = false;

        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            raw.AppendLine(line);

            if (!TryParseJson(line, out var doc))
                continue;

            sawJsonEvents = true;
            using var jsonDoc = doc!;
            {
                var root = jsonDoc.RootElement;
                var hasEventType = TryGetString(root, "type", out var eventType);
                if (hasEventType && string.Equals(eventType, "session", StringComparison.OrdinalIgnoreCase))
                {
                    if (TryGetString(root, "id", out var headerSessionId))
                    {
                        var isFirst = sessionId is null;
                        sessionId = headerSessionId;
                        if (isFirst) FireSessionId(onSessionId, headerSessionId);
                    }
                    continue;
                }

                if (hasEventType
                    && string.Equals(eventType, "message_update", StringComparison.OrdinalIgnoreCase)
                    && root.TryGetProperty("assistantMessageEvent", out var assistantEvent)
                    && TryGetString(assistantEvent, "type", out var assistantEventType)
                    && string.Equals(assistantEventType, "text_delta", StringComparison.OrdinalIgnoreCase)
                    && TryGetString(assistantEvent, "delta", out var delta)
                    && !string.IsNullOrEmpty(delta))
                {
                    content.Append(delta);
                    if (progressCallback is not null)
                        await progressCallback(delta).ConfigureAwait(false);
                    continue;
                }

                // `pi --mode json` announces each tool call as its own event
                // carrying the tool's name and arguments. It belongs on the live
                // stream only — the node's output is the assistant's text.
                if (hasEventType
                    && string.Equals(eventType, "tool_execution_start", StringComparison.OrdinalIgnoreCase))
                {
                    if (progressCallback is not null)
                    {
                        var arguments = root.TryGetProperty("args", out var args) ? args : default;
                        var marker = ToolMarkerFormatter.Format(GetString(root, "toolName"), arguments);
                        await progressCallback($"\n{marker}\n").ConfigureAwait(false);
                    }
                    continue;
                }

                if (hasEventType
                    && (string.Equals(eventType, "message_end", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(eventType, "turn_end", StringComparison.OrdinalIgnoreCase)))
                {
                    sawTurnEnd = true;
                    if (root.TryGetProperty("message", out var message) && IsAssistantMessage(message))
                    {
                        var assistantText = ExtractAssistantText(message);
                        if (!string.IsNullOrWhiteSpace(assistantText))
                            completedAssistantText = assistantText;
                    }
                }
            }
        }

        var finalContent = content.Length > 0
            ? content.ToString()
            : completedAssistantText ?? string.Empty;

        // Pi sometimes exits 0 mid-turn (e.g. provider closed the stream
        // early) leaving the assistant message truncated. Without a
        // message_end/turn_end marker we cannot trust the partial text as
        // the final response; the base fails the turn rather than letting
        // downstream nodes consume half a sentence.
        return new StreamResult(
            finalContent, sessionId, null, sawJsonEvents, raw.ToString(),
            Truncation: sawJsonEvents && !sawTurnEnd ? "pi stream ended before message_end/turn_end (assistant turn was truncated)" : null);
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
            if (item.ValueKind == JsonValueKind.String)
            {
                sb.Append(item.GetString());
                continue;
            }

            if (item.ValueKind != JsonValueKind.Object)
                continue;

            if (TryGetString(item, "text", out var directText) && !string.IsNullOrWhiteSpace(directText))
            {
                sb.Append(directText);
                continue;
            }

            if (item.TryGetProperty("text", out var nestedText) && nestedText.ValueKind == JsonValueKind.Object
                && TryGetString(nestedText, "value", out var textValue) && !string.IsNullOrWhiteSpace(textValue))
            {
                sb.Append(textValue);
            }
        }

        return sb.Length > 0 ? sb.ToString() : null;
    }

    private static bool IsAssistantMessage(JsonElement message)
        => TryGetString(message, "role", out var role)
            && string.Equals(role, "assistant", StringComparison.OrdinalIgnoreCase);

    private static bool TryParseJson(string line, out JsonDocument? doc)
    {
        try
        {
            doc = JsonDocument.Parse(line);
            return true;
        }
        catch (JsonException)
        {
            doc = null;
            return false;
        }
    }

    private const string SessionDirSegment = "ild-pi-sessions";
    private const string AgentDirSegment = "ild-pi-agent";
    private const string ExtensionDirSegment = "ild-pi-ext";
    private const string IldMcpToolPrefix = "mcp__ild__";

    private static string BuildSnapshotPath(string sessionDirectory, string sessionId)
        => Path.Combine(sessionDirectory, $"{SanitizeFileName(sessionId)}.jsonl");

    // The session dir is the agent's to write, so it is listed and read as the
    // agent (see AgentWritableFiles), never by the orchestrator through a link.
    private async Task<string?> FindSessionFileAsync(string sessionDirectory, string sessionId, CancellationToken ct)
    {
        var files = await RunHost.ListFilesAsync(sessionDirectory, "*.jsonl", ct);

        var exactPath = BuildSnapshotPath(sessionDirectory, sessionId);
        if (files.Any(file => file.Path == exactPath))
            return exactPath;

        foreach (var (path, firstLine) in files)
        {
            if (Path.GetFileNameWithoutExtension(path).Contains(sessionId, StringComparison.OrdinalIgnoreCase)
                || SessionHeaderMatches(firstLine, sessionId))
                return path;
        }

        return null;
    }

    private static bool SessionHeaderMatches(string firstLine, string sessionId)
        => string.Equals(SessionHeaderId(firstLine), sessionId, StringComparison.OrdinalIgnoreCase);

    private static string? SessionHeaderId(string firstLine)
    {
        if (!TryParseJson(firstLine, out var doc))
            return null;

        using (doc!)
        {
            var root = doc!.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && TryGetString(root, "type", out var type)
                && string.Equals(type, "session", StringComparison.OrdinalIgnoreCase)
                && TryGetString(root, "id", out var id)
                    ? id
                    : null;
        }
    }

    private static string SanitizeFileName(string value)
    {
        var invalidChars = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            sb.Append(invalidChars.Contains(ch) ? '_' : ch);
        }

        return sb.ToString();
    }

    private static readonly string[] SettingsFileNames = ["settings.json", "mcp.json", "models.json"];

    /// <summary>Where the agent directories are under the scratch root, and the files in one that hold a launch's settings.</summary>
    internal static (string Segment, string[] Files) SettingsFilesInHome => (AgentDirSegment, SettingsFileNames);

    private static string[] SettingsFiles(string agentDirectory)
        => SettingsFileNames.Select(name => Path.Combine(agentDirectory, name)).ToArray();

    private async Task PrepareRuntimeFilesAsync(PiAdapterSettings settings, CancellationToken ct)
    {
        await RunHost.CreateDirectoryAsync(settings.AgentDirectory, ct);
        var files = SettingsFiles(settings.AgentDirectory);
        await RunHost.WritePrivateFileAsync(files[0], settings.SettingsJson, ct);
        await RunHost.WritePrivateFileAsync(files[1], settings.McpJson, ct);

        // Older builds wrote an HTTP-calling ild.ts here, and the agent dir is
        // reused by later turns of the same run or chat. pi loads it before any
        // `-e` path and keeps the first tool of a name, so a leftover would
        // shadow the MCP tools; it also still holds the token of its day.
        // Whatever is there goes, and what cannot go never holds up the launch.
        await RunHost.DeleteAsync([LegacyExtensionPath(settings.AgentDirectory)], ct);

        if (!string.IsNullOrWhiteSpace(settings.ReadOnlyAuthJson))
            await RunHost.WriteReadOnlyFileAsync(
                Path.Combine(settings.AgentDirectory, "auth.json"), settings.ReadOnlyAuthJson, ct);

        if (!string.IsNullOrWhiteSpace(settings.ModelsJsonContent))
            await RunHost.WritePrivateFileAsync(files[2], settings.ModelsJsonContent, ct);

        if (!string.IsNullOrWhiteSpace(settings.IldExtensionPath)
            && !string.IsNullOrWhiteSpace(settings.IldExtensionContent))
            AgentIsolation.WriteAgentReadableFile(settings.IldExtensionPath, Encoding.UTF8.GetBytes(settings.IldExtensionContent));
    }

    private static string LegacyExtensionPath(string agentDirectory) => Path.Combine(agentDirectory, "extensions", "ild.ts");

    /// <summary>
    /// Remove what pi keeps for a loop run or chat session (chat turns run under the
    /// session id). The ILD extension holds secrets (the API token among them) and lives where only the
    /// orchestrator can write, so failing to remove it throws, for the caller to keep
    /// its run or chat and retry. The agent and session directories are the agent's
    /// and may hold anything it planted; they are cleared without following links and never fail
    /// the caller. Returns whether those are fully gone.
    /// </summary>
    public static async Task<bool> DeleteRunFilesAsync(Guid loopRunId, CancellationToken ct = default)
    {
        var id = loopRunId.ToString("N");
        var extension = Path.Combine(AgentIsolation.AgentReadRoot, ExtensionDirSegment, id);
        if (Directory.Exists(extension))
            Directory.Delete(extension, recursive: true);

        return await AgentWritableFiles.DeleteAsync(
            [Path.Combine(AgentIsolation.ScratchRoot, AgentDirSegment, id), Path.Combine(AgentIsolation.ScratchRoot, SessionDirSegment, id)],
            ct);
    }

    /// <summary>
    /// Delete the HTTP-calling <c>extensions/ild.ts</c> older builds left, with the
    /// token of its day, in every pi agent directory, including those of runs and
    /// chats that will never launch again. Returns whether they are all gone.
    /// </summary>
    internal static Task<bool> SweepLegacyExtensionsAsync(string scratchRoot, CancellationToken ct)
        => AgentWritableFiles.DeleteInSubdirectoriesAsync(
            Path.Combine(scratchRoot, AgentDirSegment), LegacyExtensionPath(string.Empty), ct);

    /// <summary>
    /// The ILD extension directory of every run and chat not in <paramref name="keep"/>
    /// that was written before <paramref name="writtenBeforeUtc"/>, for the startup
    /// sweep to delete. The extensions live in the agent read root, where only the
    /// orchestrator writes, so they are deleted by path.
    ///
    /// The age is half the test, exactly as it is for the MCP configs
    /// (<see cref="IldMcpServer.StaleConfigFiles"/>): what the sweep exists to
    /// collect is what a killed process left, and a directory written since this
    /// process started belongs to a launch happening right now — one whose id no
    /// database knew when the active set was read.
    /// </summary>
    internal static IEnumerable<string> StaleExtensions(string agentReadRoot, IReadOnlySet<Guid> keep, DateTime writtenBeforeUtc)
    {
        var extensions = Path.Combine(agentReadRoot, ExtensionDirSegment);
        return Directory.Exists(extensions)
            ? Directory.EnumerateDirectories(extensions)
                .Where(directory => !(Guid.TryParseExact(Path.GetFileName(directory), "N", out var id) && keep.Contains(id))
                    && Directory.GetLastWriteTimeUtc(directory) < writtenBeforeUtc)
            : [];
    }

    internal static PiAdapterSettings ResolveSettings(
        AiProvider provider, LoopRunContext runContext, IReadOnlyList<string>? selectedToolKeys, Guid? chatSessionId,
        IProcessEnvironment environment, bool noTools, ModelGatewayLease? gateway = null, string? runHome = null)
    {
        var loopRunId = runContext.LoopRunId;
        // In a run's or chat's home a call without tools (a chat title) runs beside the next turn, so it has a directory of its own.
        var runAgentDirectory = runHome is not null
            ? Path.Combine(runHome, ".pi", noTools ? $"agent-{loopRunId:N}" : "agent")
            : Path.Combine(AgentIsolation.ScratchRoot, AgentDirSegment, loopRunId.ToString("N"));
        var config = AiProviderConfig.Parse(provider.Config);
        var binaryPath = config.BinaryPathOr(ManagedAgentInstall.ResolveCommand(ManagedAgentCatalog.Pi, environment));
        var apiKey = config.ApiKey ?? provider.ApiKey;
        var providerName = config.Provider;
        var model = provider.Model;
        var api = config.Api ?? "openai-completions";
        var hasAbsoluteBaseUrl = Uri.TryCreate(provider.BaseUrl, UriKind.Absolute, out _);
        var enabledToolKeys = noTools ? [] : AiToolCatalog.NormalizeSelectedToolKeys(TypeTraits, selectedToolKeys);
        // Pi is given its servers through a generated extension (ADR-0024).
        var selected = SelectMcpServers(TypeTraits, provider, selectedToolKeys, noTools, environment);
        var ildServer = selected.Ild
            ? ClaudeCodeAdapter.BuildIldMcpEntry(runContext, chatSessionId, environment)
            : null;
        // The DLL its tool names are read from, whether the entry starts it through dotnet or its apphost.
        var ildServerDll = ildServer is null ? null : IldMcpServer.ResolveServerDll(environment);
        var servers = selected.Custom;
        foreach (var (name, entry) in servers.ToList())
            if (entry is JsonObject server)
            {
                if (CliSettingsJson.Flag(server["disabled"]) == true || CliSettingsJson.Flag(server["enabled"]) == false)
                    servers.Remove(name);
                // Without it pi offers a server's tools through a proxy tool, which --tools hides.
                else if (!server.ContainsKey("exposure"))
                    server["exposure"] = "direct";
            }
        var toolNames = BuildPiToolNames(enabledToolKeys, ildServerDll, servers.Select(server => server.Key).ToList());

        // Loaded with `-e` from its own directory rather than from the agent dir,
        // which only exists for an absolute BaseUrl: ILD tools must not depend on it.
        string? ildExtensionPath = null;
        string? ildExtensionContent = null;
        if (ildServer is not null)
        {
            ildExtensionPath = Path.Combine(
                AgentIsolation.CreateAgentReadDirectory(ExtensionDirSegment, loopRunId.ToString("N")), "ild.ts");
            ildExtensionContent = BuildIldExtensionContent(ildServer);
        }

        if (!string.IsNullOrWhiteSpace(provider.BaseUrl)
            && !Uri.TryCreate(provider.BaseUrl, UriKind.Absolute, out _)
            && !provider.BaseUrl.Contains('/'))
        {
            binaryPath = provider.BaseUrl;
        }

        var agentDirectory = runAgentDirectory;
        string? modelsJsonContent = null;
        string? apiKeyEnvironmentVariableName = null;
        var passApiKeyViaCli = true;

        if (hasAbsoluteBaseUrl)
        {
            providerName ??= BuildSyntheticProviderName(provider);
            model = StripProviderPrefix(model, providerName);

            apiKeyEnvironmentVariableName = ProviderKeyVariable;
            var baseUrl = provider.BaseUrl;
            if (gateway is not null)
            {
                baseUrl = gateway.UrlFor(GatewayRoutes.Upstream);
                apiKey = gateway.Token;
            }
            modelsJsonContent = BuildModelsJson(baseUrl, providerName!, [model], api, apiKeyEnvironmentVariableName, apiKey);
            passApiKeyViaCli = false;
        }

        // pi's own sign-in and model list are in ILD's home, which this launch's directory stands in for.
        string? readOnlyAuthJson = null;
        if (!hasAbsoluteBaseUrl)
        {
            readOnlyAuthJson = ReadStoredLogin(environment);
            modelsJsonContent = ReadUserAgentFile(environment, "models.json");
            // On ILD's machine the agent can read the file itself; a run elsewhere is not handed the keys in it.
            if (runHome is not null)
                modelsJsonContent = WithoutKeys(modelsJsonContent);
        }

        model = StripProviderPrefix(model, providerName);

        var user = LaunchSettings(provider);
        var settings = CliSettingsJson.WithoutServers(provider.Type, user);
        if (!string.IsNullOrWhiteSpace(providerName))
        {
            settings["defaultProvider"] = providerName;
            if (!string.IsNullOrWhiteSpace(model)) settings["defaultModel"] = model;
        }

        return new PiAdapterSettings(
            binaryPath,
            providerName,
            model,
            apiKey,
            passApiKeyViaCli,
            agentDirectory,
            modelsJsonContent,
            apiKeyEnvironmentVariableName,
            ildExtensionPath,
            ildExtensionContent,
            toolNames,
            noTools,
            settings.ToJsonString(),
            new JsonObject { ["mcpServers"] = servers }.ToJsonString(),
            readOnlyAuthJson);
    }

    private static IReadOnlyList<string> BuildPiToolNames(
        IReadOnlyList<string> enabledToolKeys, string? ildServerDll, IReadOnlyList<string> customServers)
    {
        var enabled = new HashSet<string>(enabledToolKeys, StringComparer.OrdinalIgnoreCase);
        var toolNames = new List<string>();

        if (enabled.Contains(AiToolCatalog.Read))
            toolNames.AddRange(["read", "grep", "find", "ls"]);

        if (enabled.Contains(AiToolCatalog.Write))
            toolNames.AddRange(["edit", "write"]);

        if (enabled.Contains(AiToolCatalog.Execute))
            toolNames.Add("bash");

        if (ildServerDll is not null)
            toolNames.AddRange(IldMcpToolNames.Read(ildServerDll).Select(name => IldMcpToolPrefix + name));

        // --tools hides what it does not name, and what a custom server offers is only known once it runs.
        // pi writes `-` as `_` in tool names. A name pi refuses is left out: a `,` or `*` in it would widen the allowlist.
        // With no --tools at all, nothing is hidden.
        if (toolNames.Count > 0)
            toolNames.AddRange(customServers
                .Where(name => name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                .Select(name => $"mcp__{name.Replace('-', '_')}__*"));

        return toolNames
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string StripProviderPrefix(string? model, string? providerName)
    {
        if (string.IsNullOrWhiteSpace(providerName) || string.IsNullOrWhiteSpace(model))
            return model!;

        if (model.StartsWith(providerName + "/", StringComparison.OrdinalIgnoreCase))
            return model[(providerName.Length + 1)..];

        return model;
    }

    internal static string BuildSyntheticProviderName(AiProvider provider)
    {
        var seed = provider.Id != Guid.Empty ? provider.Id.ToString("N") : provider.Name;
        seed = string.IsNullOrWhiteSpace(seed) ? "provider" : seed;
        return "ild-" + SanitizeProviderKey(seed);
    }

    private static string SanitizeProviderKey(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            sb.Append(char.IsLetterOrDigit(ch) ? char.ToLowerInvariant(ch) : '-');
        }

        return sb.ToString().Trim('-');
    }

    internal static string BuildModelsJson(
        string baseUrl,
        string providerName,
        IEnumerable<string> models,
        string api,
        string apiKeyEnvironmentVariableName,
        string? apiKey)
    {
        var providerNode = new JsonObject
        {
            ["baseUrl"] = baseUrl,
            ["api"] = api,
            // Pi treats a plain uppercase apiKey (e.g. "ILD_PI_PROVIDER_API_KEY")
            // as a *literal* key; a "$"-prefix tells it to interpolate the named
            // environment variable instead. We set that env var to the real key
            // in BuildRunProcessStartInfo, so reference it with "$" — otherwise
            // Pi sends the literal variable name as the credential and the
            // backend (e.g. vLLM) rejects it with 401. The "ild" literal mirrors
            // Pi's own "apiKey": "ollama" placeholder for keyless backends.
            ["apiKey"] = string.IsNullOrWhiteSpace(apiKey) ? "ild" : "$" + apiKeyEnvironmentVariableName,
            ["models"] = new JsonArray(models.Select(model => (JsonNode)new JsonObject { ["id"] = model }).ToArray()),
        };

        return new JsonObject
        {
            ["providers"] = new JsonObject
            {
                [providerName] = providerNode,
            }
        }.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>
    /// Build the <c>ild.ts</c> pi extension: it registers the ILD MCP server's launch
    /// entry (<see cref="ClaudeCodeAdapter.BuildIldMcpEntry"/>) with pi's own MCP
    /// client, which starts it and exposes every tool it lists as
    /// <c>mcp__ild__&lt;name&gt;</c> (ADR-0024). The servers of the settings are in pi's <c>mcp.json</c>.
    /// </summary>
    private static string BuildIldExtensionContent(Dictionary<string, object?> ildServer)
    {
        var env = ((Dictionary<string, object?>)ildServer["env"]!)
            .ToDictionary(kv => kv.Key, kv => PiLiteral((string)kv.Value!));
        var server = JsonSerializer.Serialize(new Dictionary<string, object?>(ildServer)
        {
            ["env"] = env,
            ["exposure"] = "direct",
            ["timeout"] = 330,
        });

        return $$"""
            import type { ExtensionAPI } from "@earendil-works/pi-coding-agent";

            const SERVER = {{server}};

            export default function (pi: ExtensionAPI) {
                pi.registerMcpServer("ild", SERVER);
            }

            """;
    }

    // pi resolves MCP env and header values: `$NAME`/`${NAME}` expand and a leading `!` runs a
    // shell command, while `$$` and `$!` read back as `$` and `!`. See
    // docs/adr/0024-pi-ild-tools-through-native-mcp.md (pi 1.0.4 dist/core/resolve-config-value.js).
    private static string PiLiteral(string value)
    {
        var escaped = value.Replace("$", "$$");
        return escaped.StartsWith('!') ? "$" + escaped : escaped;
    }

    internal sealed record PiAdapterSettings(
        string BinaryPath,
        string? Provider,
        string Model,
        string? ApiKey,
        bool PassApiKeyViaCli,
        string AgentDirectory,
        string? ModelsJsonContent,
        string? ApiKeyEnvironmentVariableName,
        string? IldExtensionPath,
        string? IldExtensionContent,
        IReadOnlyList<string> ToolNames,
        bool NoTools,
        string SettingsJson,
        string McpJson,
        string? ReadOnlyAuthJson = null);
}
