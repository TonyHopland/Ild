using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Core.Services.Implementations.ModelGateway;
using ILD.Data.DTOs;
using ILD.Data.Entities;

namespace ILD.Core.Services.Implementations.CliConfigure;

/// <param name="Provider">The provider with the settings to load: merged with its agent's own for an agent.</param>
/// <param name="Home">The throwaway home, as the CLI sees it.</param>
/// <param name="Gateway">Null when the CLI reaches its model with no credential of ILD's.</param>
/// <param name="TlsPort">The port of the gateway's HTTPS listener, which Copilot needs.</param>
/// <param name="CaPem">That listener's certificate.</param>
/// <param name="Models">What an OpenCode or Pi provider's server lists.</param>
/// <param name="StoredLogins">The login files the CLI reads itself, by name relative to the home.</param>
public sealed record CliLaunchRequest(
    AiProvider Provider,
    string Home,
    ModelGatewayLease? Gateway,
    int? TlsPort,
    string? CaPem,
    IReadOnlyList<string> Models,
    IReadOnlyDictionary<string, string> StoredLogins,
    IReadOnlyList<string> ExtraArgs);

/// <summary>
/// A CLI opened to change its settings: a normal session, with the provider's settings in its own files rather than on
/// its command line, so what the user changes there is what the files say afterwards.
/// </summary>
/// <param name="Files">What to write into the home before the CLI starts, by name relative to it.</param>
/// <param name="Baseline">What those files say, to measure changes from.</param>
/// <param name="Environment">A null value unsets.</param>
public sealed record CliConfigureLaunch(
    CliFormat Format,
    CliContext Context,
    IReadOnlyDictionary<string, string> Files,
    CliSettings Baseline,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string?> Environment)
{
    /// <summary>Pi writes a session's model picks only to its session file, so it is given one of a known name.</summary>
    public const string PiSessionFile = "ild-session.jsonl";

    public const string PiKeyVariable = "ILD_PI_PROVIDER_API_KEY";

    private const string CaFile = ".ild/ca.pem";

    public static CliConfigureLaunch Build(CliLaunchRequest request)
    {
        var provider = request.Provider;
        var config = AiProviderConfig.Parse(provider.Config);
        var type = provider.Type.ToLowerInvariant();
        var home = request.Home.TrimEnd('/');
        var format = CliFormat.For(type);
        var absoluteUrl = Uri.TryCreate(provider.BaseUrl, UriKind.Absolute, out _);
        var model = AdapterModel(provider);

        var modelProvider = type switch
        {
            "opencode" => OpenCodeAdapter.SanitizeProviderId(provider.Name),
            "pi" when absoluteUrl => config.Provider ?? PiAdapter.BuildSyntheticProviderName(provider),
            "pi" => config.Provider,
            _ => null,
        };
        if (type == "pi" && modelProvider is not null && model?.StartsWith(modelProvider + "/", StringComparison.Ordinal) == true)
            model = model[(modelProvider.Length + 1)..];
        var context = new CliContext(home, modelProvider);

        var baseUrl = !absoluteUrl ? null : request.Gateway?.UrlFor(GatewayRoutes.Upstream) ?? provider.BaseUrl;
        var apiKey = request.Gateway?.Token ?? ModelCredentialSource.UpstreamKey(provider);
        var seed = new CliSeed(
            model,
            CustomMcpServers.Parse(config.CustomMcpServersJson),
            type == "opencode" ? Object(config.OpencodeConfigJson) : [],
            type is "opencode" or "pi" ? baseUrl : null,
            apiKey,
            model is null ? request.Models : [.. request.Models.Prepend(model).Distinct(StringComparer.Ordinal)],
            config.Api ?? "openai-completions",
            provider.Name);

        var files = new Dictionary<string, string>(format.Write(seed, context), StringComparer.Ordinal);
        var baseline = format.Read(files.Where(f => format.Files.Contains(f.Key)).ToDictionary(), context);
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal) { ["HOME"] = home };
        var psi = new ProcessStartInfo();
        foreach (var argument in request.ExtraArgs) psi.ArgumentList.Add(argument);
        foreach (var (name, content) in request.StoredLogins) files[name] = content;

        switch (type)
        {
            case "claude-code":
                if (request.Gateway is { } anthropic)
                {
                    ClaudeCodeAdapter.ApplyGateway(environment, anthropic, provider);
                    if (environment.GetValueOrDefault("ANTHROPIC_API_KEY") is { Length: > 0 } key)
                    {
                        // Claude Code remembers an approved key by its last 20 characters.
                        var state = Object(files[".claude.json"]);
                        state["customApiKeyResponses"] = new JsonObject { ["approved"] = new JsonArray(key[^Math.Min(20, key.Length)..]) };
                        files[".claude.json"] = state.ToJsonString();
                    }
                }
                break;
            case "codex":
                psi.ArgumentList.Insert(0, "check_for_update_on_startup=false");
                psi.ArgumentList.Insert(0, "-c");
                psi.ArgumentList.Insert(0, "--no-daemon");
                if (request.Gateway is { } chatGpt)
                    CodexAdapter.ApplyGateway(psi, environment, chatGpt, $"{home}/.codex", interactive: true);
                environment["CODEX_HOME"] = $"{home}/.codex";
                break;
            case "copilot":
                environment["COPILOT_HOME"] = null;
                if (request.Gateway is { } github)
                {
                    if (request.CaPem is null || !CopilotAdapter.TryApplyGateway(psi, environment, github, request.TlsPort, $"{home}/{CaFile}"))
                        throw new InvalidOperationException(
                            $"The model gateway's HTTPS listener, which the Copilot CLI needs, is switched off or its certificate could not be read: set {GatewayTlsEndpoint.PortVariable} to a free port other than 0.");
                    files[CaFile] = request.CaPem;
                }
                break;
            case "agy":
                if (ModelCredentialSource.UpstreamKey(provider) is not null)
                {
                    if (request.Gateway is { } google) AgyAdapter.ApplyGateway(environment, google);
                }
                else
                    environment[AgyAdapter.ForceFileTokenStorage] = "1";
                files[".gemini/antigravity-cli/cache/onboarding.json"] =
                    """{"onboardingComplete":true,"consumerOnboardingComplete":true,"enterpriseOnboardingComplete":true}""";
                break;
            case "opencode":
                psi.ArgumentList.Insert(0, "--standalone");
                foreach (var name in new[] { "XDG_CONFIG_HOME", "XDG_STATE_HOME", "XDG_DATA_HOME", "OPENCODE_CONFIG", "OPENCODE_CONFIG_CONTENT" })
                    environment[name] = null;
                break;
            case "pi":
                environment["PI_CODING_AGENT_DIR"] = $"{home}/.pi/agent";
                environment["PI_CODING_AGENT_SESSION_DIR"] = null;
                environment["PI_SKIP_VERSION_CHECK"] = "1";
                environment["PI_TELEMETRY"] = "0";
                if (absoluteUrl)
                    environment[PiKeyVariable] = apiKey;
                else if (apiKey is not null)
                {
                    psi.ArgumentList.Add("--api-key");
                    psi.ArgumentList.Add(apiKey);
                }
                psi.ArgumentList.Add("--session");
                psi.ArgumentList.Add($"{home}/{PiSessionFile}");
                files[PiSessionFile] = JsonSerializer.Serialize(new
                {
                    type = "session",
                    version = 3,
                    id = Guid.NewGuid().ToString(),
                    timestamp = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"),
                    cwd = home,
                }) + "\n";
                break;
        }

        return new CliConfigureLaunch(format, context, files, baseline, psi.ArgumentList.ToList(), environment);
    }

    // Pi takes a model from the config blob over the provider's.
    private static string? AdapterModel(AiProvider provider)
        => AiAgentSettings.Own(AiAgentSettings.EffectiveModel(new AiAgent(), provider));

    private static JsonObject Object(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonNode.Parse(json) as JsonObject ?? []; }
        catch (JsonException) { return []; }
    }
}
