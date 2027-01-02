namespace ILD.Data.DTOs;

/// <summary>
/// Version state for a managed coding agent, surfaced under Settings → Tools.
/// Drives the install/update button: it is shown enabled only when
/// <see cref="UpdateAvailable"/> is true. When <see cref="InstalledVersion"/> is
/// null the button installs the latest version (fresh deployment); otherwise it
/// updates the existing install.
/// </summary>
/// <param name="Key">Stable identifier (e.g. <c>pi</c>, <c>opencode</c>).</param>
/// <param name="DisplayName">Human-facing name.</param>
/// <param name="NpmPackage">npm package the agent is installed from; null for an agent downloaded as a release.</param>
/// <param name="InstalledVersion">Currently installed version, or null when not installed/unreadable.</param>
/// <param name="LatestVersion">Latest published version, or null when the lookup failed.</param>
/// <param name="UpdateAvailable">
/// True when an install or update is actionable: the latest version is known and
/// either nothing is installed yet or the installed version is behind.
/// </param>
/// <param name="Error">Human-readable note when version state could not be fully determined.</param>
/// <param name="PreviousVersion">The version a rollback would switch back to, or null when there is none.</param>
/// <param name="HeldVersion">
/// The version rolled back from, which auto-update skips (and anything older); null when nothing is held.
/// </param>
/// <param name="AutoInstallVersion">The version auto-update will install once its cooldown has passed, when known.</param>
/// <param name="AutoInstallAfter">When <paramref name="AutoInstallVersion"/> has passed its cooldown.</param>
/// <param name="Installing">Whether an install or update of the agent is queued or running.</param>
/// <param name="InstallError">Why the last install or update failed, whether or not an earlier version is still selected; forgotten on a restart.</param>
/// <param name="FromRunnerImage">Runs get the agents of the runner image, so there is nothing here to install or roll back.</param>
public sealed record ManagedAgentStatus(
    string Key,
    string DisplayName,
    string? NpmPackage,
    string? InstalledVersion,
    string? LatestVersion,
    bool UpdateAvailable,
    string? Error,
    string? PreviousVersion = null,
    string? HeldVersion = null,
    string? AutoInstallVersion = null,
    DateTimeOffset? AutoInstallAfter = null,
    bool Installing = false,
    string? InstallError = null,
    bool FromRunnerImage = false);
