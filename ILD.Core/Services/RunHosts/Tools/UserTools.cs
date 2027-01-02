using ILD.Data.Enums;

namespace ILD.Core.Services.RunHosts.Tools;

/// <summary>A tool listed in Settings as runs and chats get it: the installed version, and what it adds to their environment.</summary>
public sealed record RunUserTool(string Name, Guid Install, string Version, IReadOnlyList<string> Path, IReadOnlyDictionary<string, string> Variables)
{
    /// <summary>The zone holding this version.</summary>
    public RunToolMount Mount => new(RunToolZone.UserTool, Install, Name);
}

/// <summary>A listed tool to install, or to look for a newer version of.</summary>
/// <param name="Installed">Whether a version of this same definition is installed, so that nothing need be installed when none is newer.</param>
/// <param name="LacksCredentialProvider">Whether the installed version is a .NET SDK that still waits for its credential provider.</param>
/// <param name="ByHand">Whether a person asked for it, so that a newer version is adopted however recent it is.</param>
public sealed record UserToolRequest(
    Guid ToolId, string Name, UserToolKind Kind, string? Spec, string? Script, string BinFolder, bool Installed, string? InstalledVersion,
    bool LacksCredentialProvider = false, bool ByHand = false);

public enum UserToolOutcome
{
    Installed,
    NothingNewer,
    Failed,
}

/// <summary>How an install of a listed tool ended. <see cref="Tool"/> is set when it installed a version, <see cref="Error"/> when it failed.</summary>
public sealed record UserToolResult(UserToolOutcome Outcome, RunUserTool? Tool = null, string? Error = null, string Log = "");

/// <summary>The listed tools' installs this ILD made and no longer wants, removed once nothing mounts them, also with pruning off.</summary>
public interface IRetiredInstalls
{
    /// <summary>Those let go at or before <paramref name="before"/>.</summary>
    Task<IReadOnlyList<Guid>> RetiredBeforeAsync(DateTimeOffset before, CancellationToken ct);

    /// <summary>Drops the records of installs whose zones are gone.</summary>
    Task ForgetAsync(IReadOnlyCollection<Guid> installs, CancellationToken ct);
}

/// <summary>One thing the store holds: a tool or agent version, or a listed tool's install (<see cref="Type"/> <c>tool</c>, <c>agent</c> or <c>usertool</c>).</summary>
/// <param name="Named">Whether a manifest names it, so that runs still get it.</param>
/// <param name="Bytes">Null when never measured.</param>
public sealed record HeldItem(string Type, string Name, string Version, string Path, DateTimeOffset? Asked, bool Named, long? Bytes);

/// <summary>
/// What one part of the store held when last read. <see cref="Key"/> is <c>agents</c>, <c>toolchains</c>,
/// <c>repo/&lt;repository id&gt;/&lt;folder&gt;</c> or <c>user/&lt;install id&gt;</c>. <see cref="OtherBytes"/>, the caches, is null when
/// never measured; <see cref="Cut"/> says something was left out of the list.
/// </summary>
public sealed record HeldStore(string Key, DateTimeOffset ReadAt, IReadOnlyList<HeldItem> Items, long? OtherBytes, bool Cut = false);

/// <summary>Where ILD keeps what the store held, so that it can be shown without reading the store.</summary>
public interface IStoreHoldings
{
    Task<IReadOnlyList<HeldStore>> ReadAsync(CancellationToken ct);

    Task WriteAsync(IReadOnlyList<HeldStore> save, IReadOnlyList<string> remove, CancellationToken ct);
}

/// <summary>The part of a run host with containers or pods that installs the coding agents into the store.</summary>
public interface IAgentStoreHost
{
    /// <summary>Whether runs get the agents from the store; where they do not, they have what the runner image has.</summary>
    bool AgentsFromStore { get; }

    /// <summary>
    /// Installs <paramref name="agent"/> into the store when it lacks it and starts it (<c>--version</c>), and returns the
    /// version installed. A release agent's may be newer than asked for, which <paramref name="exact"/> refuses.
    /// Throws <see cref="InvalidOperationException"/> when the install fails or the CLI does not start.
    /// </summary>
    Task<string> InstallAgentAsync(RunAgent agent, bool exact, CancellationToken ct);
}

/// <summary>The part of the run host that keeps the tools listed in Settings in the store.</summary>
public interface IUserToolHost
{
    /// <summary>Whether runs and chats mount the store, so that listed tools reach them.</summary>
    bool Enabled { get; }

    /// <summary>The toolchain store's settings as the environment gives them, before those saved in Settings.</summary>
    Isolated.ToolchainStoreSettings Environment { get; }

    /// <summary>How often an installed tool is looked at again, with what is saved in Settings; null for never.</summary>
    Task<TimeSpan?> RefreshAsync(CancellationToken ct);

    /// <summary>Installs a version into a zone of its own. What is installed is untouched, whatever happens.</summary>
    Task<UserToolResult> InstallAsync(UserToolRequest request, CancellationToken ct);

    /// <summary>
    /// Whether the store still holds the installed version, which also tells pruning it is wanted. Asked of the store at most
    /// once a day. Throws when it cannot be told.
    /// </summary>
    Task<bool> CheckAsync(RunUserTool tool, CancellationToken ct);
}
