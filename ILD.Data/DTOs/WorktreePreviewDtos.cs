namespace ILD.Data.DTOs;

public sealed class WorktreePreviewStartRequest
{
    public string? ProfileName { get; set; }
    public bool SkipInstall { get; set; }
    public string? PublicHost { get; set; }
    public Dictionary<string, int>? PortOverrides { get; set; }

    /// <summary>
    /// Whether a full start answers only once every service has settled (the default).
    /// False answers at once with the in-progress status and continues in the background.
    /// Ignored when starting a single service.
    /// </summary>
    public bool Wait { get; set; } = true;

    /// <summary>
    /// When starting a single service from the UI: launch the services it references by
    /// port alias first, instead of refusing. Ignored for a full start and by the agent API.
    /// </summary>
    public bool StartDependencies { get; set; }
}

public sealed class WorktreePreviewResponse
{
    public bool Configured { get; set; }
    public string State { get; set; } = "notConfigured";
    public string WorktreePath { get; set; } = string.Empty;
    public string? ConfigPath { get; set; }
    public string? ProfileName { get; set; }
    public string? PublicHost { get; set; }
    public string? StateDirectory { get; set; }
    public string? Message { get; set; }

    /// <summary>The install step running now; null unless <see cref="State"/> is "installing".</summary>
    public WorktreePreviewInstallProgress? Install { get; set; }
    public List<WorktreePreviewServiceResponse> Services { get; set; } = new();

    /// <summary>
    /// Every profile in the config, with its services as stopped rows, so a person can pick which one to start.
    /// <see cref="ProfileName"/> is the one <see cref="Services"/> belongs to.
    /// </summary>
    public List<WorktreePreviewProfileResponse> Profiles { get; set; } = new();

    /// <summary>A deep-enough copy: new response and service rows, so changing one leaves the original (a shared snapshot) alone.</summary>
    public WorktreePreviewResponse Clone() => new()
    {
        Configured = Configured,
        State = State,
        WorktreePath = WorktreePath,
        ConfigPath = ConfigPath,
        ProfileName = ProfileName,
        PublicHost = PublicHost,
        StateDirectory = StateDirectory,
        Message = Message,
        Install = Install,
        Services = Services.Select(row => row.Clone()).ToList(),
        Profiles = Profiles.Select(profile => profile.Clone()).ToList(),
    };
}

/// <summary>A profile of <c>ild.config.json</c> and the services it starts, each as a stopped row.</summary>
public sealed class WorktreePreviewProfileResponse
{
    public string Name { get; set; } = string.Empty;
    public List<WorktreePreviewServiceResponse> Services { get; set; } = new();

    /// <summary>The profile never gets the repository's preview <c>.env</c> or kept preview data.</summary>
    public bool SelfContained { get; set; }

    public WorktreePreviewProfileResponse Clone() => new() { Name = Name, SelfContained = SelfContained, Services = Services.Select(row => row.Clone()).ToList() };
}

/// <summary>The install step a start is on: 1-based <see cref="Index"/> of <see cref="Total"/>, and its command as written in <c>ild.config.json</c>.</summary>
public sealed class WorktreePreviewInstallProgress
{
    public int Index { get; set; }
    public int Total { get; set; }
    public string Command { get; set; } = string.Empty;
}

public sealed class WorktreePreviewLogResponse
{
    public string Service { get; set; } = string.Empty;
    public string? Content { get; set; }
}

/// <summary>
/// One service's entry in the worktree's <c>ild.config.json</c>, returned as the
/// raw (pretty-printed) JSON of that service object so the Preview tab can edit it
/// in place. <see cref="Config"/> is null when the service has no config entry.
/// </summary>
public sealed class WorktreePreviewServiceConfigResponse
{
    public string Service { get; set; } = string.Empty;
    public string? Config { get; set; }
}

/// <summary>Edited JSON for a single service's <c>ild.config.json</c> entry.</summary>
public sealed class WorktreePreviewServiceConfigUpdateRequest
{
    public string Config { get; set; } = string.Empty;
}

public sealed class WorktreePreviewServiceResponse
{
    public string Name { get; set; } = string.Empty;
    public string PortAlias { get; set; } = string.Empty;
    public string Status { get; set; } = "stopped";
    public int? Port { get; set; }
    public int? SuggestedPort { get; set; }

    /// <summary>Whether the config marks the service <c>"public": true</c>: the one a person opens as the app.</summary>
    public bool Public { get; set; }
    public string? HealthUrl { get; set; }
    public string? PublicUrl { get; set; }

    /// <summary>The <c>hostname</c> the service was launched asking for; null when it asked for none or names are off.</summary>
    public string? Hostname { get; set; }

    /// <summary>The fixed address the service answers at while it has its <see cref="Hostname"/>.</summary>
    public string? HostnameUrl { get; set; }

    /// <summary>The work item that had the name when this service started.</summary>
    public string? HostnameTakenBy { get; set; }

    /// <summary><c>http://127.0.0.1:{port}</c> — the address that works from inside the run the service shares a network namespace with. Null without an allocated port.</summary>
    public string? LocalUrl { get; set; }

    /// <summary>The address the calling agent can open: <see cref="LocalUrl"/> inside the work item's own run, else <see cref="PublicUrl"/>. Set only on the agent API.</summary>
    public string? AgentUrl { get; set; }
    public string? LogFilePath { get; set; }
    public int? ProcessId { get; set; }
    public int? ExitCode { get; set; }
    public string? Error { get; set; }

    /// <summary>Names of the other services whose port aliases this one references; they must be running for it to start without starting them first.</summary>
    public IReadOnlyList<string> DependsOn { get; set; } = [];

    public WorktreePreviewServiceResponse Clone() => (WorktreePreviewServiceResponse)MemberwiseClone();
}