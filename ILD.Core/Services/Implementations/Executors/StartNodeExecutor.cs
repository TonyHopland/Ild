using ILD.Data.Enums;
using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;
using ILD.Core.Services.Implementations.PackageFeeds;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations.Executors;

public sealed class StartNodeExecutor : INodeExecutor
{
    public NodeType NodeType => NodeType.Start;

    public async IAsyncEnumerable<NodeOutcome> ExecuteAsync(NodeExecutionContext ctx)
    {
        var sp = ctx.Services;
        var providerStore = sp.GetRequiredService<IProviderStore>();
        var workItems = sp.GetRequiredService<IWorkItemManager>();
        var repoManager = sp.GetRequiredService<IRepositoryManager>();
        var files = sp.GetRunFiles();
        var lifecycle = sp.GetRunLifecycle();

        var wi = await workItems.GetWorkItemAsync(ctx.Run.WorkItemId);
        var repositoryId = RunRepository.IdOf(ctx.Run, wi);
        if (wi is null || repositoryId is null)
        {
            yield return new NodeOutcome.NodeStarting("{\"nodeType\":\"Start\"}");
            yield return new NodeOutcome.Fail(EdgeType.OnFailure,
                "WorkItem has no repository attached; refusing to run loop without an isolated worktree.");
            yield break;
        }

        var repo = await providerStore.GetRepositoryByIdAsync(repositoryId.Value);
        if (repo is null)
        {
            yield return new NodeOutcome.NodeStarting("{\"nodeType\":\"Start\"}");
            yield return new NodeOutcome.Fail(EdgeType.OnFailure, "Repository not found");
            yield break;
        }

        var remoteProvider = await providerStore.GetRemoteProviderByIdAsync(repo.RemoteProviderId);
        var gitAuth = new GitAuthOptions(repo.CloneUrl, remoteProvider?.ApiKey, remoteProvider?.Type);

        yield return new NodeOutcome.NodeStarting(
            System.Text.Json.JsonSerializer.Serialize(new { nodeType = "Start", message = "initialized" }));

        var hasHealthyWorktree = !string.IsNullOrEmpty(ctx.Run.WorktreePath)
            && await files.DirectoryExistsAsync(ctx.Run.WorktreePath, ctx.CancellationToken)
            && await repoManager.ValidateWorktreeHealthAsync(ctx.Run.WorktreePath);

        string worktreePath;
        string branchName;
        if (!hasHealthyWorktree)
        {
            var (ok, path, branch, error) = await EnsureWorktreeAsync(ctx, sp, repoManager, lifecycle, ctx.Run, repo, wi, gitAuth);
            if (!ok)
            {
                yield return new NodeOutcome.Fail(EdgeType.OnFailure, error ?? "worktree setup failed");
                yield break;
            }
            worktreePath = path!;
            branchName = branch!;
            yield return new NodeOutcome.WorktreeReady(worktreePath, branchName);
        }
        else
        {
            worktreePath = ctx.Run.WorktreePath ?? string.Empty;
            branchName = ctx.Run.BranchName ?? string.Empty;
            yield return new NodeOutcome.WorktreeReady(worktreePath, branchName);
        }

        if (ctx.Run.UseExistingBranch && string.IsNullOrEmpty(ctx.Run.PrUrl))
        {
            var watchStart = OpenPullRequest.WatchStart();
            if (await FindOpenPullRequestUrlAsync(ctx, sp, repo, branchName) is { } prUrl)
            {
                yield return new NodeOutcome.PrCreated(prUrl);
                await OpenPullRequest.WatchFromAsync(sp, ctx.Run.Id, watchStart);
            }
        }

        var config = NodeConfig.Parse<NodeConfig.Start>(ctx.Node.Config);
        // Resolved at every run start, installing or not, so what is wrong with the
        // repository's feeds is said once, up front, for every process that follows.
        var feeds = await sp.GetRequiredService<IPackageFeedResolver>().ResolveAsync(repo.Id, ctx.CancellationToken);
        var warnings = new List<string>();
        if (feeds.Missing.Count > 0)
            warnings.Add($"selected package feed(s) no longer exist and were skipped: {string.Join(", ", feeds.Missing)}");
        if (feeds.CredentialProviderMissing)
            warnings.Add(NuGetCredentialProvider.MissingWarning);

        if (config.RunInstall == true)
        {
            var preview = sp.GetService<IWorktreePreviewService>();
            if (preview is null)
            {
                yield return new NodeOutcome.Fail(EdgeType.OnFailure,
                    "install requested but the worktree preview service is unavailable.");
                yield break;
            }

            var volumes = new PreviewVolumeScope(repo.Id, repo.KeepPreviewData, wi.Id, wi.Title);
            var (installError, warning) = await RunInstallAsync(preview, worktreePath, repo.PreviewEnv, feeds.Feeds, volumes, ctx.CancellationToken);
            if (installError is not null)
            {
                yield return new NodeOutcome.Fail(EdgeType.OnFailure, $"ild.config.json install failed: {installError}");
                yield break;
            }
            if (warning is not null)
                warnings.Add(warning);
        }

        var successOutput = string.Join("; ", warnings.Select(w => $"warning: {w}").Prepend($"worktree={worktreePath}"));
        yield return new NodeOutcome.Success(EdgeType.OnSuccess, successOutput);
    }

    /// <summary>
    /// The open pull request from the run's branch into its base branch, or null. A failed lookup is null too:
    /// the run goes on without a link and the PR node looks again.
    /// </summary>
    private static async Task<string?> FindOpenPullRequestUrlAsync(
        NodeExecutionContext ctx, IServiceProvider sp, Repository repo, string branch)
    {
        try
        {
            var found = await sp.GetRequiredService<IRemoteProvider>().FindOpenPullRequestAsync(repo.CloneUrl, branch);
            if (found is null || !string.IsNullOrEmpty(found.Error) || !OpenPullRequest.Targets(found, RunBaseBranch.Resolve(ctx.Run, repo)))
                return null;
            var url = found.HtmlUrl ?? found.Url;
            return string.IsNullOrEmpty(url) ? null : url;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            sp.GetService<ILogger<StartNodeExecutor>>()?.LogWarning(
                "Looking up the open pull request for run {RunId} failed: {Error}", ctx.Run.Id, RepositoryManager.RedactUserInfo(ex.Message));
            return null;
        }
    }

    private static async Task<(string? Error, string? Warning)> RunInstallAsync(
        IWorktreePreviewService preview, string worktreePath, string? customEnv,
        IReadOnlyList<PackageFeedCredential> packageFeeds, PreviewVolumeScope volumes, CancellationToken ct)
    {
        try
        {
            var result = await preview.InstallAsync(
                worktreePath, customEnv: customEnv, packageFeeds: packageFeeds, volumes: volumes, cancellationToken: ct);
            // A missing ild.config.json is expected for most projects — surface a
            // warning rather than failing the run on it.
            return result.Installed
                ? (null, null)
                : (null, $"ild.config.json install skipped: {result.Message}");
        }
        catch (Exception ex)
        {
            return (ex.Message, null);
        }
    }

    private static async Task<(bool Ok, string? Path, string? Branch, string? Error)> EnsureWorktreeAsync(
        NodeExecutionContext ctx, IServiceProvider sp, IRepositoryManager repoManager, IRunLifecycle host,
        LoopRun run, Repository repo, WorkItemView wi, GitAuthOptions? gitAuth)
    {
        var branch = run.BranchName ?? RunWorktreeNaming.BranchFor(wi.Id, run.Id);
        var baseBranch = RunBaseBranch.Resolve(run, repo);
        // A run that continues an existing branch starts from that branch's tip,
        // not from the base, and is never rebased onto the base: the base is only
        // where its PR points.
        var continuing = run.UseExistingBranch && run.BranchName is not null;

        // The worktree shares the base clone's refs, so adding it and fetching in
        // it are held under the repository's lock with the base clone's own work.
        string path;
        using (await BaseRepoClone.LockAsync(repo.Id, ctx.CancellationToken))
        {
            var (baseOk, basePath, baseError) = await PrepareBaseRepoAsync(
                ctx, sp, repoManager, run, repo, baseBranch, gitAuth);
            if (!baseOk) return (false, null, null, baseError);

            // The base clone stays on the base, so the run's default branch is the
            // real one; the continued branch is set to its origin tip and the
            // worktree attaches it, replacing any stale local branch of that name.
            if (continuing && !await repoManager.ResetLocalBranchToOriginAsync(basePath!, branch))
                return (false, null, null, $"could not set the local branch '{branch}' to origin/{branch}");

            path = (await CreateEnvironmentAsync(ctx, sp, host, wi.Id,
                new RunEnvironmentRequest(run.Id, basePath!, branch, repo.Id, KeepPreviewData: repo.KeepPreviewData))).WorkingDirectory;
            await repoManager.FetchAsync(path, ctx.CancellationToken, gitAuth);
        }
        if (continuing)
            return (true, path, branch, null);
        try
        {
            var rebase = await repoManager.RebaseAsync(path, $"origin/{baseBranch}", ctx.CancellationToken);
            if (!rebase.Success)
                return (false, null, null, $"rebase onto origin/{baseBranch} failed — worktree may be stale: {rebase.Error ?? "unknown error"}");
        }
        catch (Exception ex)
        {
            return (false, null, null, $"rebase onto origin/{baseBranch} failed: {ex.Message}");
        }
        return (true, path, branch, null);
    }

    /// <summary>
    /// Creates the run's environment, showing the work item as preparing its
    /// container while an isolated host does. A failure propagates unchanged
    /// after the mark is cleared.
    /// </summary>
    private static async Task<RunEnvironment> CreateEnvironmentAsync(
        NodeExecutionContext ctx, IServiceProvider sp, IRunLifecycle host, string workItemId, RunEnvironmentRequest request)
    {
        var preparations = host.Kind == RunHostKind.Local ? null : sp.GetService<RunPreparations>();
        if (preparations is null) return await host.CreateAsync(request, ctx.CancellationToken);

        var notifier = sp.GetService<IWorkItemNotifier>();
        preparations.Begin(workItemId);
        try
        {
            await AnnounceAsync(notifier, workItemId);
            return await host.CreateAsync(request, ctx.CancellationToken);
        }
        finally
        {
            preparations.End(workItemId);
            await AnnounceAsync(notifier, workItemId);
        }
    }

    private static async Task AnnounceAsync(IWorkItemNotifier? notifier, string workItemId)
    {
        if (notifier is null) return;
        try { await notifier.RunProgressedAsync(workItemId); }
        catch { /* a missed refresh must not fail the run */ }
    }

    /// <summary>
    /// Leaves the base repository present and checked out at
    /// <c>origin/&lt;baseBranch&gt;</c>, also for a run continuing an existing
    /// branch, or says why it could not be.
    /// </summary>
    /// <remarks>
    /// One step rather than four, because the worktree is created from whatever
    /// this leaves at HEAD: <c>git worktree add -b</c> takes no start point, so
    /// any path out of here that does not land on the base hands the run — and
    /// the PR it opens against that base — history nobody asked for. Cloning is
    /// the path that used to get this wrong: a fresh clone checks out the
    /// remote's default branch, which is the right answer only when the run has
    /// no base override.
    /// </remarks>
    private static async Task<(bool Ok, string? Path, string? Error)> PrepareBaseRepoAsync(
        NodeExecutionContext ctx, IServiceProvider sp, IRepositoryManager repoManager,
        LoopRun run, Repository repo, string baseBranch, GitAuthOptions? gitAuth)
    {
        var (ok, path, error) = await BaseRepoClone.EnsureAsync(
            repoManager, repo, sp.GetService<IConfiguration>(), gitAuth, ctx.CancellationToken,
            sp.GetService<ILogger<StartNodeExecutor>>());
        if (!ok)
            return (false, null, $"could not bring the base repo up to date ({error}) — refusing to start run without a current origin/{baseBranch}");
        var basePath = path!;

        // A continued branch is the starting point, so it has to be there. Never
        // fall back to creating it: the run was started to continue work that exists.
        if (run.UseExistingBranch && run.BranchName is { } existing
            && !await repoManager.RemoteBranchExistsInBaseRepoAsync(basePath, existing))
            return (false, null,
                $"branch 'origin/{existing}' does not exist on the remote — "
                + "push it again or start a new run, which creates it from the base branch");

        // A base the human typed can simply not be there. Say so once, plainly,
        // instead of letting it surface as a reset or rebase failure — and never
        // fall back to the default branch, which would silently build the run on
        // top of the wrong history. The repository's own default branch is
        // discovered from the remote rather than typed, so only an override is
        // worth the round trip.
        if (run.BaseBranchOverride is not null
            && !await repoManager.RemoteBranchExistsInBaseRepoAsync(basePath, baseBranch))
        {
            return (false, null,
                $"The base branch '{baseBranch}' does not exist on the remote. Push it and retry this node, "
                + "or send the item back to Backlog, change its base branch and start it again.");
        }

        // Unconditional: a fresh clone sits on the remote's default branch, so
        // skipping this for a just-cloned repo is exactly the case that starts
        // an overridden run from the wrong ref.
        var resetOk = await repoManager.ResetHardAsync(basePath, $"origin/{baseBranch}", ctx.CancellationToken);
        if (!resetOk)
            return (false, null, $"failed to reset base repo to origin/{baseBranch}");

        return (true, basePath, null);
    }
}
