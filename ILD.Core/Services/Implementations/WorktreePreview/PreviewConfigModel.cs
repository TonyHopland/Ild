using System.Text.Json.Serialization;

namespace ILD.Core.Services.Implementations;

/// <summary>A worktree's <c>ild.config.json</c> as read: whether it defines previews at all, and if so the parsed document.</summary>
internal sealed record LoadedPreviewConfig(bool Configured, string WorktreePath, string ConfigPath, IldWorkspaceConfig? Config, string? Message);

/// <summary>One profile of a worktree's config, selected and validated: what a start is given to run.</summary>
internal sealed record PreviewProfile(LoadedPreviewConfig Loaded, string Name, PreviewProfileConfig Config)
{
    public string ConfigPath => Loaded.ConfigPath;
    public IReadOnlyList<PreviewServiceConfig> Services => Config.Services;
}

internal sealed class IldWorkspaceConfig
{
    public PreviewRootConfig? Preview { get; set; }

    /// <summary>The repository's test suites by name: what a run's checks service runs and stores the results of.</summary>
    public Dictionary<string, CheckConfig> Checks { get; set; } = new();
}

/// <summary>
/// One test suite. <see cref="Paths"/> limits which files make up its cache key (the whole tree without it),
/// <see cref="Aliases"/> are the command lines a PATH shim answers from the stored result, and <see cref="Report"/>
/// says where the suite writes a machine-readable report and in which format.
/// </summary>
internal sealed class CheckConfig
{
    public string? Cwd { get; set; }
    public string Command { get; set; } = string.Empty;
    public List<string>? Paths { get; set; }
    public List<string>? Aliases { get; set; }
    public CheckReportConfig? Report { get; set; }

    // Fields added to a definition stay out of its JSON while unset, so the hash of a check that does not use them holds.

    /// <summary>The self-contained preview profile a throwaway copy of which is started for the check.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Preview { get; set; }

    /// <summary>The check runs only when it is named; "all checks" leaves it out.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool OnDemand { get; set; }

    /// <summary>The definition of the profile <see cref="Preview"/> names, attached when the file is read.</summary>
    internal PreviewProfileConfig? PreviewProfile { get; set; }
}

internal sealed class CheckReportConfig
{
    public string Format { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
}

internal sealed class PreviewRootConfig
{
    public string? DefaultProfile { get; set; }
    public Dictionary<string, PreviewProfileConfig> Profiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

internal sealed class PreviewProfileConfig
{
    /// <summary>The profile brings all it needs: it never gets the repository's preview <c>.env</c> or kept preview data.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SelfContained { get; set; }
    public List<string>? Volumes { get; set; }
    public List<PreviewCommandConfig> Install { get; set; } = new();
    public List<PreviewServiceConfig> Services { get; set; } = new();

    /// <summary>Steps run once every service of a whole start is healthy.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<PreviewCommandConfig>? AfterStart { get; set; }
}

internal class PreviewCommandConfig
{
    public string? Cwd { get; set; }
    public string Command { get; set; } = string.Empty;
    public Dictionary<string, string>? Env { get; set; }
}

internal sealed class PreviewServiceConfig : PreviewCommandConfig
{
    public string Name { get; set; } = string.Empty;
    public string Port { get; set; } = string.Empty;
    public int? SuggestedPort { get; set; }
    public string? HealthUrl { get; set; }

    /// <summary>How long to wait for the service to become healthy; the default applies when unset.</summary>
    public int? HealthTimeoutSeconds { get; set; }
    public bool Public { get; set; }
    public string? PublicUrl { get; set; }

    /// <summary>The DNS label of the fixed preview address the service asks for; see <see cref="PreviewHostnames"/>.</summary>
    public string? Hostname { get; set; }

    /// <summary>
    /// Whether the preview proxy replaces the <c>Host</c> header with the
    /// loopback authority it forwards to. Defaults to true because dev servers
    /// that validate the host (Vite, webpack-dev-server, Rails, Django) reject a
    /// request arriving as <c>wi-12.ild.example</c> outright. Set false for a
    /// service that needs to see the real browser-facing host — one that builds
    /// absolute links or issues host-bound redirects — and add the preview
    /// wildcard to that service's own allowed-hosts list instead.
    /// </summary>
    public bool RewriteHost { get; set; } = true;
}
