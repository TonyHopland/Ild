using ILD.Core.Services.Implementations.Adapters;
using ILD.Data.DTOs;

namespace ILD.Core.Services.Interfaces;

/// <summary>
/// Reports version state for the managed coding agents (Pi, OpenCode, Claude Code)
/// and performs installs, updates and rollbacks of them. Agents are not baked into ILD's image. Under <c>dotnet run</c>
/// ILD installs them on its data volume and launches that install; in containers and pods the toolchain store installs
/// them, and ILD only records which versions are selected.
/// </summary>
public interface IManagedAgentService
{
    /// <summary>The agents this service manages.</summary>
    IReadOnlyList<ManagedAgent> Agents { get; }

    /// <summary>Current + latest version state for every managed agent.</summary>
    Task<IReadOnlyList<ManagedAgentStatus>> GetStatusesAsync(CancellationToken ct = default);

    /// <summary>Current + latest version state for a single managed agent.</summary>
    Task<ManagedAgentStatus> GetStatusAsync(ManagedAgent agent, CancellationToken ct = default);

    /// <summary>
    /// Install the latest published version of <paramref name="agentKey"/> and, once that works, make it the selected
    /// version, and lift any hold a rollback put on newer versions. A failed or interrupted install leaves the previously
    /// selected version untouched.
    /// </summary>
    /// <exception cref="KeyNotFoundException">No managed agent has the given key.</exception>
    /// <exception cref="InvalidOperationException">The install failed (e.g. npm error, registry unreachable).</exception>
    Task<ManagedAgentStatus> UpdateAsync(string agentKey, CancellationToken ct = default);

    /// <summary>
    /// Install <paramref name="agentKey"/> only if no version of it is installed
    /// (under <c>dotnet run</c> on the data volume or PATH) or selected. A present-but-behind one is
    /// left untouched — updating an existing agent stays a user-triggered action.
    /// Used to auto-provision the agents that configured AI providers need, so a
    /// fresh or upgraded deployment doesn't fail the first AI run on a missing CLI.
    /// </summary>
    /// <exception cref="KeyNotFoundException">No managed agent has the given key.</exception>
    /// <exception cref="InvalidOperationException">An install was needed but failed (e.g. npm error, registry unreachable).</exception>
    Task<ManagedAgentStatus> EnsureInstalledAsync(string agentKey, CancellationToken ct = default);

    /// <summary>
    /// What auto-update would do for <paramref name="agentKey"/> now, read from the registry and
    /// changing nothing: the newest stable version published at least <paramref name="cooldown"/>
    /// before <paramref name="now"/>, not newer than the registry's <c>latest</c> tag and newer than
    /// any version a rollback holds back, and the next release that is still inside the cooldown
    /// and when it passes it. Null when the registry cannot be read.
    /// </summary>
    /// <exception cref="KeyNotFoundException">No managed agent has the given key.</exception>
    Task<AutoUpdatePlan?> GetAutoUpdatePlanAsync(string agentKey, TimeSpan cooldown, DateTimeOffset now, CancellationToken ct = default);

    /// <summary>
    /// Install exactly <paramref name="version"/> of <paramref name="agentKey"/> and make it active
    /// at once, whether or not the agent is in use: a process already running keeps the install it
    /// was launched from, and only new launches follow the switch. Does nothing and returns
    /// <see cref="AutoUpdateResult.NotNewer"/> when the installed version is already
    /// <paramref name="version"/> or newer (a manual update may have got there first), and
    /// <see cref="AutoUpdateResult.HeldBack"/> when a rollback holds <paramref name="version"/> back.
    /// </summary>
    /// <exception cref="KeyNotFoundException">No managed agent has the given key.</exception>
    /// <exception cref="InvalidOperationException">The install failed (e.g. npm error).</exception>
    Task<AutoUpdateResult> AutoUpdateAsync(string agentKey, string version, CancellationToken ct = default);

    /// <summary>
    /// Switch <paramref name="agentKey"/> back to the version selected before its last update, even while the agent is in
    /// use (a run in progress keeps the install it started in). In containers and pods the store installs that version
    /// again first when it no longer has it, and nothing changes if that fails. The version rolled back from is held: auto-update installs only something newer than it,
    /// until the next manual update. A second rollback is
    /// refused until the next update.
    /// </summary>
    /// <exception cref="KeyNotFoundException">No managed agent has the given key.</exception>
    /// <param name="expectedPreviousVersion">
    /// The version the caller was shown it would roll back to. When given and the previous version is
    /// no longer that one (an update landed meanwhile), nothing is rolled back.
    /// </param>
    /// <exception cref="InvalidOperationException">There is no previous version to roll back to, it is not the expected one, or it cannot be installed again.</exception>
    Task<ManagedAgentStatus> RollbackAsync(string agentKey, string? expectedPreviousVersion = null, CancellationToken ct = default);

    /// <summary>
    /// Deletes ILD's installs of <paramref name="agentKey"/> that are not needed: in containers and pods all of them, once
    /// their versions are recorded; under <c>dotnet run</c> those other than the active one and the one a
    /// rollback would return to, if no run or terminal is using the agent right now, and otherwise
    /// nothing is deleted and a later call gets another chance. Does nothing while an install or
    /// rollback of the agent is in progress, or when there is nothing to delete.
    /// </summary>
    /// <exception cref="KeyNotFoundException">No managed agent has the given key.</exception>
    Task RemoveOldVersionsWhenIdleAsync(string agentKey, CancellationToken ct = default);
}

/// <summary>What <see cref="IManagedAgentService.GetAutoUpdatePlanAsync"/> found.</summary>
/// <param name="Target">The version to install now, or null when there is none.</param>
/// <param name="Next">A newer release that is still inside the cooldown, or null.</param>
/// <param name="NextAfter">When <paramref name="Next"/> passes the cooldown.</param>
public sealed record AutoUpdatePlan(string? Target, string? Next, DateTimeOffset? NextAfter);

public enum AutoUpdateResult
{
    Installed,
    NotNewer,
    HeldBack,
}
