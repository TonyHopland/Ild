namespace ILD.Core.Services.Implementations;

/// <summary>
/// What makes a work item's custom branch name (<c>BranchNameOverride</c>)
/// legal. The name is used <em>verbatim</em> as both a git branch and — through
/// <c>RepositoryManager.CreateWorktreeAsync</c>, which appends it to the
/// repository's folder under the worktrees root — a directory path, so a deliberately typed name is either
/// accepted as written or refused with a reason. It is never sanitised into
/// something else: silently turning <c>release/1.0</c> into <c>release-1-0</c>
/// is worse than saying no.
/// </summary>
/// <remarks>
/// The rules are <c>git check-ref-format --branch</c>'s, plus two of our own:
/// a length cap matching <c>LoopRun.BranchName</c> (a name that cannot be
/// persisted on the run is no use), and a ban on backslashes, which git
/// tolerates but which would split the worktree path on a Windows host.
/// </remarks>
public static class BranchNameRules
{
    /// <summary>
    /// Longest name we accept, matching <c>LoopRun.BranchName</c>'s column and
    /// the work-item server's <c>BranchNameOverride</c> column.
    /// </summary>
    public const int MaxLength = 256;

    /// <summary>
    /// A custom branch name as it is stored and compared: trimmed, with blank
    /// collapsed to null so "no override" has exactly one representation.
    /// </summary>
    public static string? Normalize(string? raw)
        => string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();

    /// <summary>
    /// Why <paramref name="branchName"/> cannot be used as a branch name, or
    /// null when it can. The message is shown to a human as-is, so it names the
    /// offending construct rather than quoting git.
    /// </summary>
    /// <param name="subject">
    /// What the message calls the field, so the same rules can report against
    /// the field the human actually typed into — a work item's custom branch
    /// name or its base branch. Sentence-leading, so it is capitalised.
    /// </param>
    public static string? Validate(string? branchName, string subject = "Branch name")
    {
        var name = Normalize(branchName);
        if (name is null)
            return $"{subject} cannot be empty.";
        if (name.Length > MaxLength)
            return $"{subject} cannot be longer than {MaxLength} characters.";

        foreach (var c in name)
        {
            if (char.IsControl(c))
                return $"{subject} cannot contain control characters.";
            if (c == ' ')
                return $"{subject} cannot contain spaces.";
            if (c is '~' or '^' or ':' or '?' or '*' or '[' or '\\')
                return $"{subject} cannot contain '{c}'.";
        }

        if (name.Contains(".."))
            return $"{subject} cannot contain '..'.";
        if (name.Contains("@{"))
            return $"{subject} cannot contain '@{{'.";
        if (name == "@")
            return $"{subject} cannot be '@'.";
        if (name.StartsWith('-'))
            return $"{subject} cannot start with '-'.";
        if (name.StartsWith('/') || name.EndsWith('/'))
            return $"{subject} cannot start or end with '/'.";
        if (name.Contains("//"))
            return $"{subject} cannot contain '//'.";
        if (name.EndsWith('.'))
            return $"{subject} cannot end with '.'.";

        // Per-segment rules: git refuses a path component that begins with a
        // dot or ends with .lock, whatever depth it sits at.
        foreach (var segment in name.Split('/'))
        {
            if (segment.StartsWith('.'))
                return $"No part of {LowerSubject(subject)} can start with '.'.";
            if (segment.EndsWith(".lock", StringComparison.Ordinal))
                return $"No part of {LowerSubject(subject)} can end with '.lock'.";
        }

        return null;
    }

    /// <summary>
    /// Why a work item's custom branch name or base branch cannot be used, or null when each is absent or legal.
    /// The branch name is checked first.
    /// </summary>
    public static string? ValidateOverrides(string? branchNameOverride, string? baseBranchOverride)
    {
        if (Normalize(branchNameOverride) is { } branchName && Validate(branchName) is { } branchError)
            return branchError;
        if (Normalize(baseBranchOverride) is { } baseBranch && Validate(baseBranch, BaseBranchSubject) is { } baseError)
            return baseError;
        return null;
    }

    /// <summary>The default branch runs go by: the repository's stored one, or <c>main</c> when it has none.</summary>
    public static string EffectiveDefaultBranch(string? stored) => Normalize(stored) ?? "main";

    /// <summary>
    /// Why a custom branch name may not be the branch of a run: a run pushes to it, so it is neither the base branch
    /// nor the repository's default branch.
    /// </summary>
    public static string? RefuseReservedBranch(string? branchNameOverride, string? baseBranchOverride, string? defaultBranch)
    {
        if (Normalize(branchNameOverride) is not { } name)
            return null;
        var reserved = name == Normalize(baseBranchOverride) ? "base branch"
            : name == EffectiveDefaultBranch(defaultBranch) ? "repository's default branch"
            : null;
        return reserved is null
            ? null
            : $"Branch name cannot be `{name}`, the {reserved}: a run would push straight to it.";
    }

    /// <summary>
    /// <see cref="ValidateOverrides"/> and <see cref="RefuseReservedBranch"/> for an edit of an existing item, where a
    /// field that is not sent is the one the item already has.
    /// </summary>
    public static async Task<string?> ValidateEditAsync(
        Interfaces.IWorkItemManager workItems, Func<Guid, Task<string?>> defaultBranchOf, string workItemId,
        string? branchNameOverride, string? baseBranchOverride, Guid? repositoryId = null)
    {
        if (ValidateOverrides(branchNameOverride, baseBranchOverride) is { } error)
            return error;
        if (branchNameOverride is null && baseBranchOverride is null && repositoryId is null)
            return null;
        if (await workItems.GetWorkItemAsync(workItemId) is not { } item)
            return null;
        var defaultBranch = (repositoryId ?? item.RepositoryId) is { } id ? await defaultBranchOf(id) : null;
        return RefuseReservedBranch(
            branchNameOverride ?? item.BranchNameOverride, baseBranchOverride ?? item.BaseBranchOverride, defaultBranch);
    }

    /// <summary>The subject mid-sentence, e.g. "a branch name".</summary>
    private static string LowerSubject(string subject)
        => "a " + char.ToLowerInvariant(subject[0]) + subject[1..];

    /// <summary>
    /// What a work item's base branch — the ref its runs are built from — is
    /// called in validation messages. It is a ref name only, never a directory,
    /// but git's ref-format rules are the same either way.
    /// </summary>
    public const string BaseBranchSubject = "Base branch";
}
