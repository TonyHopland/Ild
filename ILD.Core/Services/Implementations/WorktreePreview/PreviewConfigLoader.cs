using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts;
using ILD.Data.Entities;

namespace ILD.Core.Services.Implementations;

/// <summary>
/// Reads a worktree's <c>ild.config.json</c> and answers with a validated <see cref="PreviewProfile"/>:
/// the one place a preview's config is loaded, selected, validated and edited. It holds no state of its own.
/// </summary>
internal sealed class PreviewConfigLoader(IRunFiles files)
{
    internal const string ConfigFileName = "ild.config.json";

    /// <summary>Health wait for a service that sets no <c>healthTimeoutSeconds</c>; generous so a slow first build is not reported as a failure.</summary>
    internal const int DefaultHealthTimeoutSeconds = 300;

    /// <summary>The largest <c>healthTimeoutSeconds</c> a service may set.</summary>
    internal const int MaxHealthTimeoutSeconds = 3600;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public async Task<LoadedPreviewConfig> LoadAsync(string worktreePath, CancellationToken cancellationToken)
    {
        var configPath = Path.Combine(worktreePath, ConfigFileName);
        await using var stream = await files.OpenFileForReadAsync(configPath, cancellationToken);
        if (stream is null)
        {
            return new LoadedPreviewConfig(false, worktreePath, configPath, null, $"No {ConfigFileName} found in worktree root.");
        }

        var config = await JsonSerializer.DeserializeAsync<IldWorkspaceConfig>(stream, JsonOptions, cancellationToken);
        if (config?.Preview?.Profiles == null || config.Preview.Profiles.Count == 0)
        {
            return new LoadedPreviewConfig(false, worktreePath, configPath, null, "ild.config.json does not define any preview profiles.");
        }

        return new LoadedPreviewConfig(true, worktreePath, configPath, config, null);
    }

    /// <summary>
    /// As <see cref="LoadAsync"/>, for showing and stopping a preview, which a half-edited file must not prevent: one that is
    /// not valid JSON reads as configured with no config, and says why.
    /// </summary>
    public async Task<LoadedPreviewConfig> LoadForStatusAsync(string worktreePath, CancellationToken cancellationToken)
    {
        try
        {
            return await LoadAsync(worktreePath, cancellationToken);
        }
        catch (JsonException ex)
        {
            return new LoadedPreviewConfig(true, worktreePath, Path.Combine(worktreePath, ConfigFileName), null, $"{ConfigFileName} is not valid: {ex.Message}");
        }
    }

    /// <summary>
    /// The worktree's checks, validated; empty when it has no config file or no <c>checks</c> section. Unlike <see cref="LoadAsync"/>
    /// this does not need a preview profile, and an invalid check is an error naming it rather than a missing config.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, CheckConfig>> LoadChecksAsync(string worktreePath, CancellationToken cancellationToken)
    {
        await using var stream = await files.OpenFileForReadAsync(Path.Combine(worktreePath, ConfigFileName), cancellationToken);
        if (stream is null)
            return new Dictionary<string, CheckConfig>();

        IldWorkspaceConfig? config;
        try
        {
            config = await JsonSerializer.DeserializeAsync<IldWorkspaceConfig>(stream, JsonOptions, cancellationToken);
        }
        catch (JsonException ex)
        {
            throw new CheckUnavailableException($"{ConfigFileName} is not valid: {ex.Message}");
        }

        // Copied into a case-insensitive dictionary by hand: the deserializer hands back a case-sensitive one.
        var checks = new Dictionary<string, CheckConfig>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, check) in config?.Checks ?? [])
        {
            if (check is null)
                throw new CheckUnavailableException($"Check '{name}' is not an object.");
            if (!checks.TryAdd(name, check))
                throw new CheckUnavailableException($"Check name '{name}' is defined twice (names are not case-sensitive).");
            ValidateCheck(name, check);
            AttachPreview(name, check, config?.Preview);
        }
        return checks;
    }

    /// <summary>
    /// The checks as written in a config's text, unvalidated and in a case-insensitive dictionary: for comparing a
    /// definition with another copy of the file, where an invalid or unreadable one simply differs. Empty when the text has none.
    /// </summary>
    public static IReadOnlyDictionary<string, CheckConfig> ReadDefinitions(string json)
    {
        var checks = new Dictionary<string, CheckConfig>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(json))
            return checks;
        try
        {
            var config = JsonSerializer.Deserialize<IldWorkspaceConfig>(json, JsonOptions);
            foreach (var (name, check) in config?.Checks ?? [])
                if (check is not null)
                {
                    check.PreviewProfile = ProfileOf(config!.Preview, check);
                    checks[name] = check;
                }
        }
        catch (JsonException) { /* an unreadable file defines nothing */ }
        return checks;
    }

    private static PreviewProfileConfig? ProfileOf(PreviewRootConfig? preview, CheckConfig check)
        => check.Preview is { } name && preview?.Profiles is { } profiles && profiles.TryGetValue(name.Trim(), out var profile) ? profile : null;

    /// <summary>Attaches the profile a check's <c>preview</c> names, which must be a valid self-contained one that has every port the command asks for.</summary>
    private static void AttachPreview(string name, CheckConfig check, PreviewRootConfig? preview)
    {
        if (check.Preview is null)
            return;
        var profile = ProfileOf(preview, check)
            ?? throw new CheckUnavailableException($"Check '{name}' names preview profile '{check.Preview}', which {ConfigFileName} does not define.");
        if (!profile.SelfContained)
            throw new CheckUnavailableException($"Check '{name}' names preview profile '{check.Preview}', which is not \"selfContained\": true. A check's preview gets no .env, so it must bring everything it needs.");
        try
        {
            ValidateProfile(check.Preview.Trim(), profile);
        }
        catch (InvalidOperationException ex)
        {
            throw new CheckUnavailableException($"Check '{name}' cannot use preview profile '{check.Preview}': {ex.Message}");
        }

        foreach (var alias in PreviewTemplates.PortAliasesOf(check.Command))
            if (!profile.Services.Any(s => string.Equals(s.Port, alias, StringComparison.OrdinalIgnoreCase)))
                throw new CheckUnavailableException($"Check '{name}' uses ${{PORT:{alias}}}, but preview profile '{check.Preview}' has no port '{alias}'.");
        check.PreviewProfile = profile;
    }

    public static LoadedPreviewConfig RequireConfigured(LoadedPreviewConfig loaded)
        => loaded.Configured && loaded.Config != null
            ? loaded
            : throw new InvalidOperationException(loaded.Message ?? "No ild.config.json preview profile found.");

    /// <summary>The profile <paramref name="requestedProfile"/> names (or the default one), found and validated.</summary>
    public static PreviewProfile Resolve(LoadedPreviewConfig loaded, string? requestedProfile)
    {
        var profile = Find(loaded, requestedProfile);
        ValidateProfile(profile.Name, profile.Config);
        return profile;
    }

    /// <summary>The profile <paramref name="requestedProfile"/> names (or the default one), found but not validated.</summary>
    public static PreviewProfile Find(LoadedPreviewConfig loaded, string? requestedProfile)
    {
        var name = SelectProfileName(loaded.Config!, requestedProfile);
        if (!loaded.Config!.Preview!.Profiles.TryGetValue(name, out var profile) || profile == null)
            throw new InvalidOperationException($"Preview profile '{name}' not found.");

        return new PreviewProfile(loaded, name, profile);
    }

    public static string SelectProfileName(IldWorkspaceConfig config, string? requestedProfile)
    {
        if (!string.IsNullOrWhiteSpace(requestedProfile))
            return requestedProfile.Trim();

        if (!string.IsNullOrWhiteSpace(config.Preview?.DefaultProfile))
            return config.Preview.DefaultProfile.Trim();

        return config.Preview!.Profiles.Keys.First();
    }

    /// <summary>One service's entry as written in the config, or null when it has none; the raw JSON keeps fields the model does not surface.</summary>
    public async Task<string?> ReadServiceConfigAsync(string worktreePath, string serviceName, string? requestedProfile, CancellationToken cancellationToken)
    {
        var loaded = await LoadAsync(worktreePath, cancellationToken);
        if (!loaded.Configured || loaded.Config == null)
            return null;

        var node = await LoadNodeAsync(loaded.ConfigPath, cancellationToken);
        var serviceNode = FindServiceNode(node, SelectProfileName(loaded.Config, requestedProfile), serviceName);
        return serviceNode?.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>Replaces one service's entry in place, after the edited service passes the rules a start applies.</summary>
    public async Task WriteServiceConfigAsync(
        string worktreePath, string serviceName, string serviceConfigJson, string? requestedProfile, CancellationToken cancellationToken)
    {
        var loaded = RequireConfigured(await LoadAsync(worktreePath, cancellationToken));
        var resolvedProfileName = SelectProfileName(loaded.Config!, requestedProfile);

        // Parse and validate the edited service through the same model and rules the
        // preview-start path uses, so a config that would fail to start is rejected
        // here rather than silently written to disk.
        PreviewServiceConfig edited;
        try
        {
            edited = JsonSerializer.Deserialize<PreviewServiceConfig>(serviceConfigJson, JsonOptions)
                ?? throw new InvalidOperationException("Service config is empty.");
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Service config is not valid JSON: {ex.Message}");
        }

        if (!string.Equals(edited.Name, serviceName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Service config name '{edited.Name}' must match '{serviceName}'; this editor updates a service in place.");

        ValidateService(resolvedProfileName, edited);
        if (loaded.Config!.Preview!.Profiles.TryGetValue(resolvedProfileName, out var editedProfile) && editedProfile != null)
        {
            RejectSharedHostname(resolvedProfileName, edited, editedProfile.Services.Where(other =>
                other != null && !string.Equals(other.Name, serviceName, StringComparison.OrdinalIgnoreCase)));
            PreviewVolumes.Validate(resolvedProfileName, editedProfile.Volumes, PreviewTemplates.Tokens(PreviewTemplates.Templates(edited)));
        }

        var node = await LoadNodeAsync(loaded.ConfigPath, cancellationToken);
        if (node?["preview"]?["profiles"]?[resolvedProfileName]?["services"] is not JsonArray services)
            throw new InvalidOperationException($"Preview profile '{resolvedProfileName}' not found.");

        var index = -1;
        for (var i = 0; i < services.Count; i++)
        {
            if (string.Equals(services[i]?["name"]?.GetValue<string>(), serviceName, StringComparison.OrdinalIgnoreCase))
            {
                index = i;
                break;
            }
        }

        if (index < 0)
            throw new InvalidOperationException($"Preview service '{serviceName}' not found in profile '{resolvedProfileName}'.");

        services[index] = JsonNode.Parse(serviceConfigJson);
        await files.WriteFileAsync(loaded.ConfigPath, node!.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), cancellationToken);
    }

    // Parses ild.config.json into a mutable DOM so a single service entry can be read
    // or replaced without re-serializing the strongly-typed model (which would drop
    // fields the model does not surface). Tolerates comments and trailing commas, the
    // same as the strongly-typed loader.
    private async Task<JsonNode?> LoadNodeAsync(string configPath, CancellationToken cancellationToken)
    {
        await using var stream = await files.OpenFileForReadAsync(configPath, cancellationToken)
            ?? throw new FileNotFoundException(configPath);
        return await JsonNode.ParseAsync(
            stream,
            nodeOptions: null,
            documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true },
            cancellationToken);
    }

    private static JsonNode? FindServiceNode(JsonNode? root, string profileName, string serviceName)
    {
        if (root?["preview"]?["profiles"]?[profileName]?["services"] is not JsonArray services)
            return null;

        return services.FirstOrDefault(node =>
            string.Equals(node?["name"]?.GetValue<string>(), serviceName, StringComparison.OrdinalIgnoreCase));
    }

    public static void ValidateProfile(string profileName, PreviewProfileConfig profile)
    {
        if (profile.Services is not { Count: > 0 })
            throw new InvalidOperationException($"Preview profile '{profileName}' does not define any services.");
        if (profile.Services.Any(s => s is null))
            throw new InvalidOperationException($"Preview profile '{profileName}' has a service that is null.");
        if (profile.Install is null || profile.Install.Any(s => s is null))
            throw new InvalidOperationException($"Preview profile '{profileName}' has \"install\" or an install step that is null.");
        if (profile.AfterStart?.Any(s => s is null) == true)
            throw new InvalidOperationException($"Preview profile '{profileName}' has an afterStart step that is null.");

        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (index, service) in profile.Services.Index())
        {
            ValidateService(profileName, service);
            RejectSharedHostname(profileName, service, profile.Services.Take(index));
            if (!seenNames.Add(service.Name))
                throw new InvalidOperationException($"Preview profile '{profileName}' defines duplicate service name '{service.Name}'.");
        }

        ValidateVolumes(profileName, profile);
    }

    private static void RejectSharedHostname(string profileName, PreviewServiceConfig service, IEnumerable<PreviewServiceConfig> others)
    {
        if (service.Hostname is { } name && others.FirstOrDefault(other => string.Equals(other.Hostname, name, StringComparison.OrdinalIgnoreCase)) is { } sharing)
            throw new InvalidOperationException($"Preview service '{service.Name}' has the hostname '{name}', which '{sharing.Name}' in profile '{profileName}' already has.");
    }

    public static void ValidateVolumes(string profileName, PreviewProfileConfig profile)
        => PreviewVolumes.Validate(
            profileName,
            profile.Volumes,
            PreviewTemplates.Tokens(profile.Install.Concat(profile.Services).Concat(profile.AfterStart ?? []).SelectMany(PreviewTemplates.Templates)));

    private static readonly Regex SafeServiceNameRegex = new(@"^[A-Za-z0-9][A-Za-z0-9._-]*\z", RegexOptions.Compiled);

    /// <summary>
    /// A service name becomes the file name of its log, so it must be a bare name: no separator, no
    /// <c>..</c>, nothing rooted. The one rule for the write side (validation) and the read side.
    /// </summary>
    internal static bool IsSafeServiceName(string? name) => name != null && SafeServiceNameRegex.IsMatch(name);

    /// <summary>
    /// True for an absolute http(s) URL, or a tcp URL with a port, whose host, as parsed, is the service's own loopback. The health probe is
    /// made from ILD's network position, so it may only ever name the run's own address, never a host the agent chose.
    /// </summary>
    internal static bool IsOwnLoopbackHealthUrl(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri)
           && (uri.Scheme is "http" or "https" || (uri.Scheme == "tcp" && uri.Port > 0))
           && uri.Host is "127.0.0.1" or "localhost" or "[::1]" or "0.0.0.0";

    internal static string HealthUrlNotLoopbackMessage(string serviceName)
        => $"Preview service '{serviceName}' healthUrl must name the service's own loopback (127.0.0.1, localhost, [::1] or 0.0.0.0).";

    /// <summary>Replaces template tokens with values of the right shape, to check a URL's host before the launch resolves it.</summary>
    private static string StandInTokens(string value)
        => PreviewTemplates.TokenRegex.Replace(value, match =>
        {
            var token = match.Groups[1].Value;
            if (string.Equals(token, "HOST", StringComparison.OrdinalIgnoreCase))
                return "0.0.0.0";
            if (string.Equals(token, "PORT", StringComparison.OrdinalIgnoreCase)
                || token.StartsWith("PORT:", StringComparison.OrdinalIgnoreCase))
                return "1";
            return "x";
        });

    /// <summary>
    /// Per-service validation shared by <see cref="ValidateProfile"/> and the config
    /// editor's <see cref="WriteServiceConfigAsync"/> — every rule a service must
    /// satisfy to be started. Duplicate-name detection across a profile stays in
    /// <see cref="ValidateProfile"/> since it is inherently cross-service.
    /// </summary>
    internal static void ValidateService(string profileName, PreviewServiceConfig service)
    {
        if (string.IsNullOrWhiteSpace(service.Name))
            throw new InvalidOperationException($"Preview profile '{profileName}' has a service with no name.");
        if (!IsSafeServiceName(service.Name))
            throw new InvalidOperationException($"Preview service name '{service.Name}' must start with a letter or digit and contain only letters, digits, '.', '_' and '-'.");
        if (string.IsNullOrWhiteSpace(service.Command))
            throw new InvalidOperationException($"Preview service '{service.Name}' has no command.");
        if (string.IsNullOrWhiteSpace(service.Port))
            throw new InvalidOperationException($"Preview service '{service.Name}' has no port alias.");
        if (string.IsNullOrWhiteSpace(service.HealthUrl))
            throw new InvalidOperationException($"Preview service '{service.Name}' must define healthUrl.");
        if (!IsOwnLoopbackHealthUrl(StandInTokens(service.HealthUrl)))
            throw new InvalidOperationException(HealthUrlNotLoopbackMessage(service.Name));
        if (service.SuggestedPort is <= 0)
            throw new InvalidOperationException($"Preview service '{service.Name}' has invalid suggestedPort '{service.SuggestedPort}'.");
        if (service.HealthTimeoutSeconds is { } healthTimeout and (< 1 or > MaxHealthTimeoutSeconds))
            throw new InvalidOperationException($"Preview service '{service.Name}' has invalid healthTimeoutSeconds '{healthTimeout}': it must be between 1 and {MaxHealthTimeoutSeconds}.");
        if (service.Hostname is { } hostname)
        {
            if (hostname.Length > 63 || !PreviewUrls.IsDnsLabelSegment(hostname))
                throw new InvalidOperationException($"Preview service '{service.Name}' has invalid hostname '{hostname}': it must be one DNS label, 1 to 63 letters, digits and '-', with no '-' at either end.");
            if (hostname.StartsWith("wi-", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Preview service '{service.Name}' has invalid hostname '{hostname}': it must not start with 'wi-', which names a work item's preview.");
        }
    }

    internal static readonly string[] ReportFormats = ["junit", "trx"];

    /// <summary>Every rule a check must satisfy to be run; each error names the check.</summary>
    internal static void ValidateCheck(string name, CheckConfig check)
    {
        if (name.Length > CheckExecution.MaxCheckLength)
            throw new CheckUnavailableException($"Check name '{name}' is longer than {CheckExecution.MaxCheckLength} characters.");
        if (!IsSafeServiceName(name))
            throw new CheckUnavailableException($"Check name '{name}' must start with a letter or digit and contain only letters, digits, '.', '_' and '-'.");
        if (string.IsNullOrWhiteSpace(check.Command))
            throw new CheckUnavailableException($"Check '{name}' has no command.");
        if (check.Cwd is not null)
            RequireRelative(name, "cwd", check.Cwd);
        foreach (var path in check.Paths ?? [])
            RequireRelative(name, "paths entry", path);
        foreach (var alias in check.Aliases ?? [])
            if (string.IsNullOrWhiteSpace(alias))
                throw new CheckUnavailableException($"Check '{name}' has an empty alias.");
        if (check.Report is { } report)
        {
            if (!ReportFormats.Contains(report.Format, StringComparer.OrdinalIgnoreCase))
                throw new CheckUnavailableException($"Check '{name}' has report format '{report.Format}': it must be one of {string.Join(", ", ReportFormats)}.");
            RequireRelative(name, "report path", report.Path);
            if (report.Path.Split('/', '\\')[..^1].Any(s => s.AsSpan().IndexOfAny('*', '?') >= 0))
                throw new CheckUnavailableException($"Check '{name}' has report path '{report.Path}': only its last segment may contain '*' or '?'.");
        }
    }

    private static void RequireRelative(string check, string what, string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new CheckUnavailableException($"Check '{check}' has an empty {what}.");
        if (value.StartsWith('/') || value.StartsWith('\\') || Path.IsPathRooted(value) || value.Split('/', '\\').Contains(".."))
            throw new CheckUnavailableException($"Check '{check}' has {what} '{value}': it must be a relative path inside the worktree, without '..'.");
    }
}
