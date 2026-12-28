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
public sealed record UserToolRequest(
    Guid ToolId, string Name, UserToolKind Kind, string? Spec, string? Script, string BinFolder, bool Installed, string? InstalledVersion);

public enum UserToolOutcome
{
    Installed,
    NothingNewer,
    Failed,
}

/// <summary>How an install of a listed tool ended. <see cref="Tool"/> is set when it installed a version, <see cref="Error"/> when it failed.</summary>
public sealed record UserToolResult(UserToolOutcome Outcome, RunUserTool? Tool = null, string? Error = null, string Log = "");

/// <summary>The listed tools' installs this ILD made and no longer wants, which pruning removes.</summary>
public interface IRetiredInstalls
{
    /// <summary>Those let go at or before <paramref name="before"/>.</summary>
    Task<IReadOnlyList<Guid>> RetiredBeforeAsync(DateTimeOffset before, CancellationToken ct);

    /// <summary>Drops the records of installs whose zones are gone.</summary>
    Task ForgetAsync(IReadOnlyCollection<Guid> installs, CancellationToken ct);
}

/// <summary>The part of the run host that keeps the tools listed in Settings in the store.</summary>
public interface IUserToolHost
{
    /// <summary>Whether runs and chats mount the store, so that listed tools reach them.</summary>
    bool Enabled { get; }

    /// <summary>How often an installed tool is looked at again; null for never.</summary>
    TimeSpan? Refresh { get; }

    /// <summary>Installs a version into a zone of its own. What is installed is untouched, whatever happens.</summary>
    Task<UserToolResult> InstallAsync(UserToolRequest request, CancellationToken ct);

    /// <summary>
    /// Whether the store still holds the installed version, which also tells pruning it is wanted. Asked of the store at most
    /// once a day. Throws when it cannot be told.
    /// </summary>
    Task<bool> CheckAsync(RunUserTool tool, CancellationToken ct);
}
