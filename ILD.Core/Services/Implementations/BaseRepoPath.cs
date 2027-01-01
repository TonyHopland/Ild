using ILD.Data.Entities;
using Microsoft.Extensions.Configuration;

namespace ILD.Core.Services.Implementations;

/// <summary>
/// Where a repository's base clone lives on disk — the repo the Start node adds
/// per-run worktrees to: <c>{App:DataPath}/repos/{id:N}</c>. Four readers must
/// agree on it: the Start node, which clones there; the run reclaimer, which
/// deletes branches there; the branch-name conflict check, which reads branches
/// there before a run exists; and Settings &gt; Storage, which measures it.
/// </summary>
internal static class BaseRepoPath
{
    /// <summary>The repository's base clone, whether or not anything is there yet.</summary>
    public static string Of(Guid repositoryId, IConfiguration? config)
        => Path.Combine(StoreRoot(config), repositoryId.ToString("N"));

    /// <summary>The directory every base clone lives under, one per repository id.</summary>
    public static string StoreRoot(IConfiguration? config) => DataFolder(config, "repos");

    /// <summary>The directory the orchestrator's per-remote git mirrors live under (ADR-0014).</summary>
    public static string MirrorRoot(IConfiguration? config) => DataFolder(config, "git-mirrors");

    private static string DataFolder(IConfiguration? config, string name)
    {
        var dataPath = config?["App:DataPath"];
        return Path.GetFullPath(Path.Combine(string.IsNullOrWhiteSpace(dataPath) ? "data" : dataPath, name));
    }

    /// <summary>
    /// Whether <paramref name="path"/> is where a repository's base clone lives. Decided by the path alone,
    /// never by what is in the folder.
    /// </summary>
    public static bool IsBaseClone(string path, IConfiguration? config)
    {
        var full = Path.GetFullPath(path);
        return Path.GetDirectoryName(full) == StoreRoot(config) && Guid.TryParseExact(Path.GetFileName(full), "N", out _);
    }

    /// <summary>
    /// The base clone that actually exists on disk for <paramref name="repo"/>,
    /// or null when it has not been cloned yet — which callers must read as
    /// "nothing local to inspect", not as an error.
    /// </summary>
    public static string? Existing(Repository repo, IConfiguration? config)
    {
        var path = Of(repo.Id, config);
        return Directory.Exists(Path.Combine(path, ".git")) ? path : null;
    }
}
