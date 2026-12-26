using ILD.Data.DTOs;
using Microsoft.Extensions.Logging;
using ILD.Data.Enums;
using ILD.Data.Entities;
namespace ILD.Core.Services.Interfaces;

public sealed record GitAuthOptions(string RemoteUrl, string? ApiKey, string? ProviderType = null)
{
    /// <summary>
    /// Asked by a push as the last thing before the remote is written to, since the pre-push hook ahead of it can run for
    /// minutes. It throws to keep the push from going out, and the push throws the same.
    /// </summary>
    public Func<CancellationToken, Task>? BeforePush { get; init; }
}

/// <summary>
/// Details inferred from a remote when adding a repository: the default branch
/// from the remote's advertised <c>HEAD</c> symref and a name derived from the
/// clone URL. Either field is null when it can't be determined.
/// </summary>
public sealed record RemoteRepositoryInfo(string? DefaultBranch, string? Name);

/// <summary>
/// What <see cref="IRepositoryManager.ProbeRemoteAsync"/> heard back: git's
/// <c>ls-remote --exit-code</c> status (0 the exact ref is listed, 2 the remote
/// answered without it, anything else no answer) and its stderr.
/// </summary>
public sealed record GitRemoteProbe(int ExitCode, string StdErr);

/// <summary>
/// Outcome of <see cref="IRepositoryManager.RebaseAsync"/>. On failure
/// <paramref name="ConflictedFiles"/> lists the paths git could not merge — empty
/// when the rebase was refused before it started (e.g. untracked files in the way),
/// in which case <paramref name="Error"/> carries git's own explanation.
/// </summary>
public sealed record RebaseResult(bool Success, IReadOnlyList<string> ConflictedFiles, string? Error);

public interface IRepositoryManager
{
    /// <summary>
    /// Clone <paramref name="cloneUrl"/> into <paramref name="targetPath"/>.
    /// Returns false on failure (caller decides whether to abort the run).
    /// </summary>
    Task<(bool Success, string? Error)> CloneAsync(string cloneUrl, string targetPath, CancellationToken cancellationToken = default, GitAuthOptions? auth = null);

    Task<string> CreateWorktreeAsync(string repoPath, string branchName, Guid repositoryId);
    Task DestroyWorktreeAsync(string worktreePath);
    Task<bool> ValidateWorktreeHealthAsync(string worktreePath);
    Task<bool> CheckoutBranchAsync(string worktreePath, string branchName);
    Task<bool> FetchAsync(string worktreePath, CancellationToken cancellationToken = default, GitAuthOptions? auth = null);

    /// <summary>
    /// Rebase the branch checked out in <paramref name="worktreePath"/> onto
    /// <paramref name="upstreamBranch"/>. A rebase that cannot complete is
    /// <em>aborted</em> before returning rather than left in place: a half-rebased
    /// worktree has no usable HEAD and would break every later node. The conflicted
    /// paths are captured first and returned to the caller.
    ///
    /// <para>
    /// The abort is <c>git rebase --abort</c> and therefore best-effort — git can
    /// itself fail to unwind (a stale <c>index.lock</c>, an unreadable object) — so
    /// this closes every path ILD controls, not the residual risk that git's own
    /// cleanup fails.
    /// </para>
    ///
    /// <para>Rebases local refs only — never contacts the remote, so it needs no auth.</para>
    /// </summary>
    Task<RebaseResult> RebaseAsync(string worktreePath, string upstreamBranch, CancellationToken cancellationToken = default);

    /// <summary>
    /// Hard-reset the working tree to <paramref name="revision"/> (e.g. <c>origin/main</c>).
    /// Useful for syncing a base repo without merging — works regardless of merge history.
    /// </summary>
    Task<bool> ResetHardAsync(string worktreePath, string revision, CancellationToken cancellationToken = default);
    Task<bool> CommitAsync(string worktreePath, string message);
    Task<(bool Success, string? Error)> PushAsync(string worktreePath, string branchName, CancellationToken cancellationToken = default, GitAuthOptions? auth = null);
    /// <summary>Whether the working tree differs from <c>HEAD</c>, staged or not. The diff itself is not read.</summary>
    Task<bool> HasUncommittedChangesAsync(string worktreePath);

    /// <summary>
    /// The file list behind <see cref="HasUncommittedChangesAsync"/>: tracked paths that differ
    /// from <c>HEAD</c>, staged or not. Untracked files are deliberately excluded —
    /// a rebase leaves them alone, and treating repository build output as "dirty"
    /// would block the operation for no gain.
    /// </summary>
    Task<IReadOnlyList<string>> GetUncommittedFilesAsync(string worktreePath);

    Task<int> GetCommitsAheadCountAsync(string worktreePath, string targetBranch);

    /// <summary>The commit the worktree's HEAD is at, or null if it cannot be read.</summary>
    Task<string?> GetHeadCommitAsync(string worktreePath);

    /// <summary>
    /// How many commits <paramref name="upstreamRef"/> holds that <c>HEAD</c> does
    /// not — i.e. what a rebase onto it would replay. Zero means <c>HEAD</c> already
    /// contains everything the ref does.
    /// </summary>
    Task<int> GetCommitsBehindCountAsync(string worktreePath, string upstreamRef);
    Task<string?> ReadFileAsync(string worktreePath, string relativePath);

    /// <summary>
    /// List every file in the worktree (tracked and untracked, ignoring
    /// <c>.gitignore</c>d paths), each tagged with its change status relative
    /// to the default branch's fork point. Files deleted on the branch are
    /// included so a PR-style diff view can still surface them. Returns an
    /// empty list if <paramref name="worktreePath"/> is not a valid worktree.
    /// The diff is anchored on <paramref name="defaultBranch"/> (the repository's
    /// stored default branch) when supplied, falling back to <c>origin/HEAD</c>.
    /// A <paramref name="range"/> narrows the statuses to the changes it spans.
    /// </summary>
    Task<IReadOnlyList<WorktreeFileEntry>> ListWorktreeFilesAsync(string worktreePath, string? defaultBranch = null, WorktreeDiffRange? range = null);

    /// <summary>
    /// Read a single worktree file's full content together with its unified
    /// diff against the default branch's fork point. Content is null for binary
    /// or missing files, except that a binary image small enough to inline also
    /// carries its bytes as base64 plus a media type so the file viewer can
    /// render it; the diff is null when the file is unchanged. Returns
    /// null if the path escapes the worktree. The diff is anchored on
    /// <paramref name="defaultBranch"/> (the repository's stored default branch)
    /// when supplied, falling back to <c>origin/HEAD</c>. A <paramref name="range"/>
    /// narrows the status and diff to the changes it spans; a file it changed
    /// that is no longer on disk still answers, with null content.
    /// A file the orchestrator is denied throws
    /// <see cref="ILD.Core.Services.Implementations.WorktreeFileUnreadableException"/>.
    /// </summary>
    Task<WorktreeFileContentResponse?> ReadWorktreeFileAsync(string worktreePath, string relativePath, string? defaultBranch = null, WorktreeDiffRange? range = null);

    /// <summary>
    /// The run branch's own first-parent commits after its fork point with
    /// <paramref name="defaultBranch"/>, newest first, together with that fork
    /// point — the same one the file diffs anchor on. When no fork point
    /// resolves or the worktree is not healthy the base is null and the list empty.
    /// </summary>
    Task<WorktreeCommitsResponse> ListWorktreeCommitsAsync(string worktreePath, string? defaultBranch);

    /// <summary>
    /// Open a single worktree file for reading exactly as it is stored, for a
    /// caller that wants its bytes rather than a description of them. Returns
    /// null when the path leads outside the worktree or names no regular file
    /// there — the same answer either way, as for the read and the write. The
    /// stream's <see cref="FileStream.Name"/> is where the path led, so a caller
    /// naming the file names what was opened, not how the path was spelled. The
    /// caller owns the stream.
    /// If the orchestrator is denied it throws
    /// <see cref="ILD.Core.Services.Implementations.WorktreeFileUnreadableException"/>.
    /// </summary>
    Task<Stream?> OpenWorktreeFileAsync(string worktreePath, string relativePath);

    /// <summary>
    /// Replace a single worktree file's contents with <paramref name="content"/>
    /// and read it straight back, so the answer carries the change status and
    /// diff the write produced rather than the ones the caller started from.
    /// Only an existing text file is written — the file is opened, never
    /// created, so a path with nothing at it stays that way — and anything else
    /// is refused, saying which: callers answer a path that names nothing
    /// differently from bytes that cannot take text. A file that goes away
    /// underneath the write is refused too rather than raised, so no caller has
    /// to catch to be correct. The write lands on disk and nowhere else;
    /// committing it stays the run's business. The file read back is described
    /// under <paramref name="range"/>.
    /// </summary>
    Task<WorktreeFileWriteResult> WriteWorktreeFileAsync(string worktreePath, string relativePath, string content, string? defaultBranch = null, WorktreeDiffRange? range = null);

    /// <summary>
    /// Inspect a remote without cloning to infer the default branch (from the
    /// remote's advertised <c>HEAD</c> symref) and a name (from the clone URL).
    /// Honors the same <paramref name="auth"/> as clone. Returns null when the
    /// remote can't be reached (private without creds, offline, local path).
    /// </summary>
    Task<RemoteRepositoryInfo?> InspectRemoteAsync(string cloneUrl, CancellationToken cancellationToken = default, GitAuthOptions? auth = null);

    /// <summary>
    /// Ask the remote at <paramref name="cloneUrl"/> directly whether it already
    /// publishes <paramref name="branchName"/>. Unlike
    /// <see cref="RemoteBranchExistsAsync"/> this needs no local clone and no
    /// prior fetch, so it can be asked before a run — and its worktree — exists.
    /// </summary>
    /// <returns>
    /// Null when the remote could not be reached. Callers must not read that as
    /// "absent": it means the question went unanswered.
    /// </returns>
    Task<bool?> RemoteHasBranchAsync(string cloneUrl, string branchName, CancellationToken cancellationToken = default, GitAuthOptions? auth = null);

    /// <summary>
    /// Ask the git server at <paramref name="cloneUrl"/> for
    /// <paramref name="branch"/> (the remote's <c>HEAD</c> when blank), with the
    /// same <paramref name="auth"/> fetch uses, never prompting. Unlike
    /// <see cref="RemoteHasBranchAsync"/> it hands back git's own exit code and
    /// stderr, so a caller can say why the remote did not answer. Runs where no
    /// other user can plant repository config or hooks.
    /// </summary>
    Task<GitRemoteProbe> ProbeRemoteAsync(string cloneUrl, string? branch, CancellationToken cancellationToken = default, GitAuthOptions? auth = null);

    /// <summary>
    /// Whether commit <paramref name="ancestor"/> is <paramref name="descendant"/> or one of its ancestors, asked of
    /// ILD's own mirror of <paramref name="cloneUrl"/> without contacting the remote. Null when the mirror cannot say,
    /// as when it does not hold <paramref name="descendant"/>.
    /// </summary>
    Task<bool?> IsAncestorAsync(string cloneUrl, string ancestor, string descendant, CancellationToken cancellationToken = default);

    /// <summary>
    /// Rename the branch <paramref name="oldName"/> checked out in <paramref name="worktreePath"/> to <paramref name="newName"/>
    /// with <c>git branch -m</c>, so the worktree's HEAD follows. Never forces: a <paramref name="newName"/> that exists
    /// is an error, not an overwrite. Runs where the run's code is (the host), so an isolated run's own branch is renamed too.
    /// </summary>
    Task<(bool Success, string? Error)> RenameBranchAsync(string worktreePath, string oldName, string newName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Delete a local branch from the repository at <paramref name="repoPath"/>.
    /// </summary>
    Task<bool> DeleteLocalBranchAsync(string repoPath, string branchName);

    /// <summary>
    /// Create or move the local branch <paramref name="branchName"/> in the repository at
    /// <paramref name="repoPath"/> to <c>origin/&lt;branchName&gt;</c>, without tracking it.
    /// Refused while that branch is checked out.
    /// </summary>
    Task<bool> ResetLocalBranchToOriginAsync(string repoPath, string branchName);

    /// <summary>
    /// True if <paramref name="branchName"/> exists as a local branch in the
    /// repository at <paramref name="repoPath"/>.
    /// </summary>
    Task<bool> LocalBranchExistsAsync(string repoPath, string branchName);

    /// <summary>
    /// True if <paramref name="branchName"/> exists as an <c>origin</c> remote-tracking
    /// branch in the repository at <paramref name="repoPath"/>. Reflects the last
    /// <see cref="FetchAsync"/>, so fetch first when the answer must be current.
    /// </summary>
    Task<bool> RemoteBranchExistsAsync(string repoPath, string branchName);

    /// <summary>
    /// <see cref="RemoteBranchExistsAsync"/> for ILD's own base clone, which runs on ILD's machine whatever the run host is; a run's worktree goes through <see cref="RemoteBranchExistsAsync"/>.
    /// </summary>
    Task<bool> RemoteBranchExistsInBaseRepoAsync(string repoPath, string branchName);

    /// <summary>
    /// Run <c>git worktree prune</c> in the repository at <paramref name="repoPath"/>.
    /// Clears stale worktree registrations whose directories no longer exist —
    /// a stale registration pins its branch and blocks <c>git branch -D</c>.
    /// </summary>
    Task PruneWorktreesAsync(string repoPath);

    /// <summary>
    /// Resolve the base (main) repository path from a worktree path.
    /// Returns null if the worktree is not a valid git worktree.
    /// </summary>
    Task<string?> ResolveBaseRepoPathAsync(string worktreePath);

    /// <summary>
    /// Run one read-only git command (<paramref name="args"/>, exactly as given, no shell) in the worktree, agent-scoped,
    /// with git's optional locks, fsmonitor and pager off. At most <paramref name="maxBytes"/> of stdout are kept;
    /// the rest is counted, not held. The caller owns what <paramref name="args"/> may contain.
    /// </summary>
    Task<CappedGitOutput> ReadGitAsync(string worktreePath, IReadOnlyList<string> args, int maxBytes, CancellationToken ct = default);

    /// <summary>
    /// The first <paramref name="maxBytes"/> of a working-tree file, read through the same link-resolving boundary as
    /// <see cref="ReadWorktreeFileAsync"/>; null when the path is not a file inside the worktree, or resolves into <c>.git</c>.
    /// </summary>
    Task<CappedFileRead?> ReadWorktreeFileCappedAsync(string worktreePath, string relativePath, int maxBytes);
}

/// <summary>What <see cref="IRepositoryManager.ReadGitAsync"/> heard back: stdout up to the cap, the bytes beyond it, and stderr.</summary>
public sealed record CappedGitOutput(int ExitCode, string StdOut, long OmittedBytes, string StdErr);

/// <summary>A working-tree file's head: its text (null for a binary) and the whole file's length, which exceeds the text when it was cut short.</summary>
public sealed record CappedFileRead(string? Text, bool IsBinary, long TotalBytes);
