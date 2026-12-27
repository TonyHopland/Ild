using ILD.Data;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts;
using ILD.Core.Services.Remote;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations.Executors;

public sealed class PRNodeExecutor : INodeExecutor
{
    public NodeType NodeType => NodeType.PR;

    /// <summary>
    /// A template that uses global variables is written around their values, so
    /// a render that could not read them fails the node rather than sending the
    /// template's fallback; any other template keeps the fallback.
    /// </summary>
    private static bool UsesGlobals(string template)
        => PromptPlaceholderRegistry.GlobalVariableNames(template).Count > 0;

    public async IAsyncEnumerable<NodeOutcome> ExecuteAsync(NodeExecutionContext ctx)
    {
        var cfg = NodeConfig.Parse<NodeConfig.Pr>(ctx.Node.Config);
        var sp = ctx.Services;
        var providerStore = sp.GetRequiredService<IProviderStore>();
        var workItems = sp.GetRequiredService<IWorkItemManager>();
        var claim = new RunClaim(sp, ctx.Run, ctx.CancellationToken);
        await claim.WaitUntilHeldAsync();
        var wi = await workItems.GetWorkItemAsync(ctx.Run.WorkItemId);
        if (wi is null)
        {
            yield return new NodeOutcome.Fail(EdgeType.OnFailure, "WorkItem not found");
            yield break;
        }
        // Read the pinned repository straight off the run already in hand; the
        // work item's is only a fallback for a run that has no pinned repository.
        var repositoryId = ctx.Run.RepositoryId ?? wi.RepositoryId;
        if (repositoryId is null)
        {
            yield return new NodeOutcome.Fail(EdgeType.OnFailure, "PR node requires a repository on the work item");
            yield break;
        }
        var repo = await providerStore.GetRepositoryByIdAsync(repositoryId.Value);
        if (repo is null)
        {
            yield return new NodeOutcome.Fail(EdgeType.OnFailure, "Repository not found");
            yield break;
        }

        var branch = ctx.Run.BranchName ?? RunWorktreeNaming.BranchFor(wi.Id, ctx.Run.Id);
        // The PR targets the branch the run was built from, not the repository
        // default: an item that continues or hotfixes a branch is asking for its
        // work to go back to that branch, and the "no commits ahead" guard below
        // is only meaningful against the ref the worktree was rebased onto.
        var target = RunBaseBranch.Resolve(ctx.Run, repo);

        // Re-entry path: signal arrived. Skip NodeStarting to avoid creating
        // a second LoopRunNode — the existing WaitingHuman node covers this visit.
        var answeredOpenPrAsk = false;
        if (ctx.Run.ExternalActionResult is not null)
        {
            // No pull request yet: the signal answers the ask to open one. A no
            // leaves through on_rejected, as a review asking for changes does,
            // with the reason as its feedback; a yes carries on to open it.
            if (string.IsNullOrEmpty(ctx.Run.PrUrl))
            {
                if (ctx.Run.ExternalActionResultType == ExternalActionResultType.Reject)
                {
                    // A reject with no reason arrives as the signal's own error text.
                    var reason = string.IsNullOrWhiteSpace(ctx.Run.ExternalActionResult)
                        || ctx.Run.ExternalActionResult == NodeSignal.RejectedByUser
                        ? "No reason was given."
                        : ctx.Run.ExternalActionResult;
                    yield return new NodeOutcome.Success(EdgeType.Custom,
                        $"A person declined to open the pull request: {reason}", LoopOutputs.OnRejected);
                    yield break;
                }
                answeredOpenPrAsk = true;
            }
            else
            {
                // A signal with no text of its own (a human firing the edge from the
                // feedback UI) would hand the next node an empty
                // {{Node.Input}} — an agent wired to on_ci_failed would be
                // told nothing at all. Describe the edge from the last polled
                // snapshot instead, which is the same detail the heartbeat would
                // have sent had it got there first.
                var result = string.IsNullOrWhiteSpace(ctx.Run.ExternalActionResult)
                    ? PrNodeEdges.Describe(ctx.Run.ExternalActionEdgeName, PrSnapshotJson.TryParse(ctx.Run.PrSnapshot),
                        workItemId: ctx.Run.WorkItemId)
                    : ctx.Run.ExternalActionResult;
                yield return NodeOutcome.FromExternalAction(
                    result, ctx.Run.ExternalActionResultType, ctx.Run.ExternalActionEdgeName, "PR rejected");
                yield break;
            }
        }

        var rendering = sp.GetService<IPromptRenderingService>();
        string? renderedPrompt = cfg.Prompt;
        string? renderError = null;
        if (!string.IsNullOrEmpty(cfg.Prompt) && rendering is not null)
        {
            try { renderedPrompt = await rendering.RenderAsync(cfg.Prompt, ctx.Run.Id, wi, ctx.Run.PreviousNodeOutput); }
            catch (Exception ex) when (UsesGlobals(cfg.Prompt)) { renderError = ex.Message; }
            catch { }
        }
        if (renderError is not null)
        {
            yield return new NodeOutcome.Fail(EdgeType.OnFailure, $"Could not render the PR prompt: {renderError}");
            yield break;
        }

        // Once a person has approved opening the pull request, what they approved is what is sent: nothing is rendered or
        // read from the work item again, whether the answer just arrived or the step runs again after a retry or a restart.
        var approved = string.IsNullOrEmpty(ctx.Run.PrUrl) && sp.GetService<IRequestService>() is { } requestService
            && await requestService.ApprovedOpenPrAsync(wi.Id, ctx.Run.Id, ctx.Node.Id, ctx.CancellationToken) is { } found
            && found.Branch == branch && found.Target == target
                ? found
                : null;

        // What a person approved before the provider's maximum was known may be too long for it: it is not reused, so the step asks again
        // with the description as it renders now, which the person can have shortened.
        var maxDescription = string.IsNullOrEmpty(ctx.Run.PrUrl)
            ? await sp.GetRequiredService<IRemoteProvider>().MaxPullRequestDescriptionLengthAsync(repo.CloneUrl)
            : null;
        if (approved is not null && maxDescription is { } approvedMax && approved.Body.Length > approvedMax)
            approved = null;
        var title = approved?.Title ?? wi.Title;

        // The description is rendered ahead of the push so that a person asked
        // to open the pull request sees what would be sent, and so that a
        // template that cannot be rendered fails before anything leaves.
        var body = approved?.Body ?? wi.Description ?? string.Empty;
        if (approved is null && string.IsNullOrEmpty(ctx.Run.PrUrl)
            && !string.IsNullOrEmpty(cfg.PrDescriptionTemplate) && rendering is not null)
        {
            try { body = await rendering.RenderAsync(cfg.PrDescriptionTemplate, ctx.Run.Id, wi, ctx.Run.PreviousNodeOutput); }
            catch (Exception ex) when (UsesGlobals(cfg.PrDescriptionTemplate)) { renderError = ex.Message; }
            catch { }
        }
        if (renderError is not null)
        {
            yield return new NodeOutcome.Fail(EdgeType.OnFailure, $"Could not render the PR description: {renderError}");
            yield break;
        }

        if (maxDescription is { } max && body.Length > max)
        {
            yield return new NodeOutcome.Fail(EdgeType.OnFailure,
                $"The pull request description is {body.Length:N0} characters; the provider accepts at most {max:N0}. Shorten the text and retry. Nothing was pushed.");
            yield break;
        }

        if (!answeredOpenPrAsk)
            yield return new NodeOutcome.NodeStarting(renderedPrompt);

        // A yes with no approval that still holds behind it (an answer given to the run without its request) asks again
        // rather than sending text nobody approved.
        if (approved is null && OpenPrAsk.Applies(ctx.Run, wi))
        {
            var preview = new OpenPrPreview(branch, target, title, body);
            await sp.GetRequiredService<IRequestService>().CreateAsync(new NewRequest(
                RequestKinds.OpenPr, wi.Id, $"{RequestKinds.OpenPr}:{wi.Id}",
                new RequestPayloads.OpenPr(ctx.Run.Id, branch, target, title, body).ToJson(), null,
                RequesterKinds.Run, ctx.Run.Id, $"{ctx.Node.Label} (run {ctx.Run.Id})",
                RunNodeId: await sp.GetRequiredService<ILoopRunStore>().GetRunningNodeIdAsync(ctx.Run.Id)), ctx.CancellationToken);

            // Before the commit, the push and the pull request: until a person
            // says yes nothing of this run has left for the remote.
            yield return new NodeOutcome.WaitingAction(
                HumanFeedbackReasons.OpenPrAwaitingApproval,
                preview.ToMarkdown(),
                $"{nameof(EdgeType.OnSuccess)},{nameof(EdgeType.OnFailure)}");
            yield break;
        }

        var remoteProvider = await providerStore.GetRemoteProviderByIdAsync(repo.RemoteProviderId);
        var gitAuth = new GitAuthOptions(repo.CloneUrl, remoteProvider?.ApiKey, remoteProvider?.Type)
        {
            // Not waited for here: the push holds the repository's mirror, which other runs need.
            BeforePush = async _ =>
            {
                if (!await claim.IsHeldAsync()) throw new WorkItemServerNoAnswerException();
            },
        };
        var repoManager = sp.GetRequiredService<IRepositoryManager>();

        if (!string.IsNullOrEmpty(ctx.Run.WorktreePath) && await sp.GetRunFiles().DirectoryExistsAsync(ctx.Run.WorktreePath, ctx.CancellationToken))
        {
            string? prepError = null;
            var pushed = false;
            var prExisted = !string.IsNullOrEmpty(ctx.Run.PrUrl);
            try
            {
                var dirty = await repoManager.HasUncommittedChangesAsync(ctx.Run.WorktreePath);
                if (dirty
                    && !await repoManager.CommitAsync(ctx.Run.WorktreePath, title))
                {
                    prepError = "Failed to commit uncommitted changes";
                }
            }
            catch (Exception ex) { prepError = RepositoryManager.RedactUserInfo(ex.Message); }

            // A temporary forge failure is waited out here, in the running node,
            // rather than parking the run for a person to press Retry. Pushing a
            // commit the remote already has succeeds as "up to date", so an
            // attempt whose answer was lost does no harm when repeated.
            var pushBudget = new RetryBudget();
            while (prepError is null)
            {
                string? pushError;
                var transient = false;
                await claim.WaitUntilHeldAsync();
                try
                {
                    var pushResult = await repoManager.PushAsync(ctx.Run.WorktreePath, branch, ctx.CancellationToken, gitAuth);
                    pushError = pushResult.Success ? null : RepositoryManager.RedactUserInfo(pushResult.Error ?? "unknown error");
                    transient = pushError is not null && RemoteFailureClassifier.IsTransient(pushError);
                }
                catch (WorkItemServerNoAnswerException)
                {
                    continue;
                }
                catch (Exception ex) when (ex is not RunLostItemException)
                {
                    pushError = RepositoryManager.RedactUserInfo(ex.Message);
                    transient = RemoteFailureClassifier.IsTransient(ex, ctx.CancellationToken)
                        || RemoteFailureClassifier.IsTransient(pushError);
                }

                if (pushError is null)
                {
                    pushed = true;
                    break;
                }
                if (pushBudget.Next(pushError, transient) is not { } delay)
                {
                    prepError = $"Failed to push branch '{branch}': {pushError}";
                    break;
                }

                yield return new NodeOutcome.Retrying(pushBudget.Retries, RemoteRetryPolicy.MaxRetries, pushError, delay);
                await sp.GetRequiredService<IRemoteRetryDelay>().DelayAsync(delay, ctx.CancellationToken);
            }

            if (prepError is null && string.IsNullOrEmpty(ctx.Run.PrUrl))
            {
                try
                {
                    await repoManager.FetchAsync(ctx.Run.WorktreePath, ctx.CancellationToken, gitAuth);
                    var ahead = await repoManager.GetCommitsAheadCountAsync(ctx.Run.WorktreePath, $"origin/{target}");
                    if (ahead == 0)
                        prepError = $"Branch '{branch}' has no commits ahead of 'origin/{target}'";
                }
                catch (Exception ex) { prepError = RepositoryManager.RedactUserInfo(ex.Message); }
            }
            // The stored result belongs to the previous commit; the pushed one has none yet.
            if (pushed && prExisted)
                await RecordPrPushAsync(ctx, sp, repoManager);
            if (prepError is not null)
            {
                yield return new NodeOutcome.Fail(EdgeType.OnFailure, prepError);
                yield break;
            }
        }

        string? prUrl = ctx.Run.PrUrl;
        if (string.IsNullOrEmpty(prUrl))
        {
            var remote = sp.GetRequiredService<IRemoteProvider>();
            RemotePrResult? prResult = null;
            string? err = null;
            // Before the call, so the window it opens cannot start after a
            // comment that was posted while the pull request was being created.
            // Back-dated by the skew allowance: this stamp is ILD's clock and
            // what it is compared against is the forge's.
            var openedAt = DateTime.UtcNow - PrCommentLedger.ClockSkewAllowance;
            var createBudget = new RetryBudget();
            // A run continuing an existing branch may well find a pull request already
            // open for it; that one is picked up rather than refused as a duplicate.
            var reused = ctx.Run.UseExistingBranch
                ? await remote.FindOpenPullRequestAsync(repo.CloneUrl, branch)
                : null;
            if (reused is not null)
            {
                // The open pull request was made before this run, perhaps against a base the item has since
                // moved off. Pushing to it and carrying on would put the work under the wrong target.
                if (reused.TargetBranch is { Length: > 0 } openTarget && openTarget != target)
                {
                    yield return new NodeOutcome.Fail(EdgeType.OnFailure,
                        $"The open pull request for '{branch}' targets '{openTarget}', but this run's base branch is '{target}'. "
                        + "Retarget or close that pull request and retry this node, or send the item back to Backlog, change its base branch and start it again.");
                    yield break;
                }
                prResult = reused;
            }
            while (reused is null)
            {
                prResult = null;
                err = null;
                var transient = false;
                await claim.WaitUntilHeldAsync();
                try
                {
                    prResult = await remote.CreatePullRequestAsync(repo.CloneUrl, branch, target, title, body);
                    if (!string.IsNullOrEmpty(prResult.Error))
                        transient = RemoteFailureClassifier.IsTransient(prResult.Error);
                }
                catch (Exception ex)
                {
                    err = ex.Message;
                    transient = RemoteFailureClassifier.IsTransient(ex, ctx.CancellationToken)
                        || RemoteFailureClassifier.IsTransient(err);
                }

                var failure = err ?? prResult?.Error ?? string.Empty;
                if (createBudget.Next(failure, transient) is not { } delay)
                    break;

                yield return new NodeOutcome.Retrying(createBudget.Retries, RemoteRetryPolicy.MaxRetries, failure, delay);
                await sp.GetRequiredService<IRemoteRetryDelay>().DelayAsync(delay, ctx.CancellationToken);
            }
            if (err is not null || prResult is null || !string.IsNullOrEmpty(prResult.Error))
            {
                yield return new NodeOutcome.Fail(EdgeType.OnFailure, $"PR creation failed: {RepositoryManager.RedactUserInfo(err ?? prResult?.Error ?? "unknown")}");
                yield break;
            }
            prUrl = prResult.HtmlUrl ?? prResult.Url ?? string.Empty;
            yield return new NodeOutcome.PrCreated(prUrl);

            // Start watching from the moment this pull request existed.
            //
            // Without this the ledger stays null until the node posts something,
            // and the first heartbeat then treats EVERYTHING already on the pull
            // request as history it has seen — so anything said between creating
            // the pull request and that first poll is never handed over. Normally
            // that is up to one heartbeat interval; if polls fail it is unbounded.
            // A run that predates this still arrives with no ledger and still
            // seeds from what is there, which is right: it did not open that
            // pull request and has no claim to have been watching it.
            if (sp.GetService<ILoopRunStore>() is { } opening)
            {
                await PrCommentLedgerWriter.MutateAsync(opening, ctx.Run.Id, state =>
                    state ?? PrCommentLedger.Empty with { WatchedFrom = openedAt });
            }

            if (await HasQueuedWritesAsync(ctx, sp) && RemotePrUrl.ExtractPrNumber(prUrl) is { Length: > 0 } createdNumber)
                await DrainQueuedWritesAsync(ctx, sp, claim, remote, repo.CloneUrl, createdNumber);
        }
        else if (await HasQueuedWritesAsync(ctx, sp))
        {
            // PR already exists for this run, and the round has things to say on
            // it. This is where they go out: agents record what they intend to
            // write and nothing reaches the pull request until here, so a human
            // has the whole round to see it and drop any of it. The node posts
            // nothing of its own: only the round knows whether it has anything
            // general to say, so it queues a comment when it does.
            var remote = sp.GetRequiredService<IRemoteProvider>();
            var prNumber = RemotePrUrl.ExtractPrNumber(prUrl);
            if (string.IsNullOrEmpty(prNumber))
            {
                yield return new NodeOutcome.Fail(EdgeType.OnFailure, $"Cannot derive PR number from '{prUrl}' to send the round's answers");
                yield break;
            }

            await DrainQueuedWritesAsync(ctx, sp, claim, remote, repo.CloneUrl, prNumber);
        }

        // Surface the rendered prompt template to the work item as the parked
        // node's content — mirrors the Human node, which parks on its rendered
        // prompt. Falls back to the PR URL when the node has no prompt template.
        yield return new NodeOutcome.WaitingAction(HumanFeedbackReasons.PrAwaitingMerge, renderedPrompt ?? prUrl);
    }

    /// <summary>
    /// One step's retry allowance: how many retries it has used and how long it
    /// has waited. Only decides; the iterator yields the outcome and does the wait.
    /// </summary>
    private sealed class RetryBudget
    {
        private TimeSpan _waited;

        public int Retries { get; private set; }

        /// <summary>
        /// The wait before the next attempt, or null when the step should stop
        /// retrying: the failure is not transient, the retries are used up, or
        /// the server's Retry-After rules the retry out (see <see cref="RemoteRetryPolicy.AllowsRetry"/>).
        /// </summary>
        public TimeSpan? Next(string error, bool transient)
        {
            if (!transient || Retries >= RemoteRetryPolicy.MaxRetries)
                return null;
            var delay = RemoteRetryPolicy.DelayFor(Retries + 1, error);
            if (!RemoteRetryPolicy.AllowsRetry(_waited, delay, error))
                return null;
            Retries++;
            _waited += delay;
            return delay;
        }
    }

    /// <summary>Attempts before a contended claim gives up; each re-reads the row it lost to.</summary>
    private const int QueueClaimAttempts = 5;

    /// <summary>
    /// Whether anything is waiting to go out, read from the row rather than from
    /// the instance the engine has been carrying since the iteration began. An
    /// agent queues its answers DURING the round — after that instance was
    /// loaded — so the in-memory copy says "nothing waiting" for exactly the
    /// replies this node exists to send, and the node would skip the branch
    /// that sends them entirely.
    /// </summary>
    private static async Task<bool> HasQueuedWritesAsync(NodeExecutionContext ctx, IServiceProvider sp)
    {
        // With no store there is no row, and so no queue: the intents an agent
        // records live nowhere else.
        if (sp.GetService<ILoopRunStore>() is not { } runs)
            return false;
        return PrCommentQueueJson.TryParse(await runs.GetPrCommentQueueAsync(ctx.Run.Id)).Count > 0;
    }

    /// <summary>
    /// Claims the whole queue in one step — reads the column and clears it only
    /// if it still holds what was read, retrying when it does not — and hands
    /// back what it took.
    ///
    /// Claiming BEFORE anything goes out is what makes dropping a real stop. The
    /// instance the engine carries was loaded when the iteration began, which on
    /// a round that did any work at all is long before this; posting from it
    /// would send a list that no longer describes what the human wants said, and
    /// clearing the column afterwards would throw away an intent queued in
    /// between. A drop that lands before the claim changes what is claimed; one
    /// that lands after is late by definition, and the panel now says so.
    ///
    /// The claim is therefore irreversible, and that is the trade, not an
    /// oversight (D25). A crash between here and the writes loses those intents
    /// while their findings stay marked delivered: the round's answers are gone
    /// and the round looks finished. Holding them in an in-flight state instead
    /// would trade that for a DOUBLE-POSTED answer — a crash after the forge
    /// accepted a reply but before the entry cleared reposts it on restart — and
    /// a comment on a public pull request cannot be un-posted, while a lost
    /// intent is recoverable both by a human reading the queue and by the next
    /// review raising the finding again.
    /// </summary>
    private static async Task<IReadOnlyList<PrQueuedWrite>> ClaimQueuedWritesAsync(
        ILoopRunStore runs, IRequestStore? requests, LoopRun run, bool asks)
    {
        for (var attempt = 0; attempt < QueueClaimAttempts; attempt++)
        {
            var current = await runs.GetPrCommentQueueAsync(run.Id);
            var queued = PrCommentQueueJson.TryParse(current);
            if (queued.Count == 0)
                return queued;

            // What stays is left exactly as it is, in the same compare-and-set that takes the rest.
            var sendable = new List<PrQueuedWrite>();
            var held = new List<PrQueuedWrite>();
            foreach (var write in queued)
                (await IsSendableAsync(write, requests, asks) ? sendable : held).Add(write);
            if (sendable.Count == 0)
                return sendable;

            if (await runs.TrySetPrCommentQueueAsync(run.Id, current, held.Count == 0 ? null : PrCommentQueueJson.Serialize(held)))
                return sendable;
        }

        return Array.Empty<PrQueuedWrite>();
    }

    /// <summary>
    /// A write goes out when its request was approved, or, with no request, when the work item does not ask or a chat's override cleared the write (ADR-0052). A write whose
    /// request is pending, rejected or stale never goes out, and neither does one with no request while the item asks:
    /// that is a write queued before the permission changed, which is asked about instead.
    /// </summary>
    private static async Task<bool> IsSendableAsync(PrQueuedWrite write, IRequestStore? requests, bool asks)
    {
        if (write.RequestId is not { } requestId)
            return !asks || write.ClearedByActor;
        return requestId != PrQueuedWrite.RequestPending
            && requests is not null
            && (await requests.GetAsync(requestId, CancellationToken.None))?.State == RequestStates.Approved;
    }

    /// <summary>
    /// What a claimed intent is called in the record: the handle it was aimed
    /// at, where that is in the diff, and enough of what it said to recognise.
    /// The id comes first and always — it is the only part a person can act on
    /// afterwards, and a general comment has no place in the diff at all.
    /// </summary>
    private static string Describe(PrQueuedWrite write)
    {
        var target = string.IsNullOrEmpty(write.TargetId) ? "the pull request" : write.TargetId;
        var where = write.Path is null ? string.Empty : $" ({write.Path}:{write.Line?.ToString() ?? "?"})";
        var said = string.IsNullOrWhiteSpace(write.Body)
            ? string.Empty
            : ": " + (write.Body!.Length <= ClaimRecordBodyLength ? write.Body : write.Body[..ClaimRecordBodyLength] + "…");
        return $"{write.Kind} on {target}{where}{said}";
    }

    /// <summary>Enough of an answer to recognise it in the event log, and no more.</summary>
    private const int ClaimRecordBodyLength = 200;

    /// <summary>
    /// Write down what the claim took. Best-effort, and deliberately so: a store
    /// that will not take the record must not stop the answers going out, which
    /// is the thing the round actually owes the pull request.
    /// </summary>
    private static async Task RecordClaimAsync(
        NodeExecutionContext ctx, IServiceProvider sp, IReadOnlyList<PrQueuedWrite> queued)
    {
        if (sp.GetService<IEventLogService>() is not { } events)
            return;

        try
        {
            await events.AppendAsync(ctx.Run.Id, EventType.PrQueuedWritesClaimed,
                string.Join("\n", queued.Select(Describe)));
        }
        catch (Exception ex)
        {
            sp.GetService<ILogger<PRNodeExecutor>>()?.LogWarning(
                ex, "Could not record the PR write claim for run {RunId}", ctx.Run.Id);
        }
    }

    /// <summary>
    /// Drops the previous commit's stored result and records the commit just pushed, so the
    /// heartbeat stores nothing until the forge reports that commit, or one past it, as the
    /// pull request's head. The detail dialog is told; the board card shows no PR badges outside the PR node.
    /// </summary>
    private static async Task RecordPrPushAsync(NodeExecutionContext ctx, IServiceProvider sp, IRepositoryManager repoManager)
    {
        if (sp.GetService<ILoopRunStore>() is not { } runs)
            return;
        var log = sp.GetService<ILogger<PRNodeExecutor>>();
        string? head = null;
        try { head = await repoManager.GetHeadCommitAsync(ctx.Run.WorktreePath!); }
        catch (Exception ex)
        {
            log?.LogWarning(ex, "Could not read HEAD of {Worktree} after pushing run {RunId}", ctx.Run.WorktreePath, ctx.Run.Id);
        }
        if (head is null)
            log?.LogWarning(
                "No pushed commit recorded for run {RunId}: the heartbeat cannot tell the old head from the new one",
                ctx.Run.Id);
        ctx.Run.PrSnapshot = null;
        await runs.RecordPrPushAsync(ctx.Run.Id, head);
        if (sp.GetService<IRunNotifier>() is { } runNotifier)
            await runNotifier.PrSnapshotChangedAsync(ctx.Run.Id);
    }

    /// <summary>
    /// Sends a report with images (<c>publish_pr_artifact</c>): reads each image the Markdown refers to from the run's work item,
    /// then hands the provider the report and the bytes, which it hosts. An image that cannot be read is taken out of the text
    /// and warned about; whatever the provider reports back as a warning is recorded on the run. The report goes out stamped,
    /// so it never fires <c>on_comment</c> back at the loop.
    /// </summary>
    private static async Task<RemotePrWriteResult> PublishArtifactAsync(
        NodeExecutionContext ctx, IServiceProvider sp, IRemoteProvider remote, string cloneUrl, string prNumber, PrQueuedWrite write)
    {
        var markdown = write.Body ?? string.Empty;
        var workItems = sp.GetRequiredService<IWorkItemManager>();
        var images = new List<PrArtifactImage>();
        var warnings = new List<string>();
        foreach (var found in PrArtifactReferences.In(markdown).OrderByDescending(f => f.Reference.Length))
        {
            try
            {
                if (await workItems.GetAttachmentAsync(ctx.Run.WorkItemId, found.AttachmentId) is { } file)
                {
                    images.Add(new PrArtifactImage(found.Reference, file.FileName, file.ContentType, file.Content));
                    continue;
                }
                warnings.Add($"Image {found.AttachmentId} is no longer on the work item.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                sp.GetService<ILogger<PRNodeExecutor>>()?.LogWarning(ex, "Could not read attachment {Attachment} for report {Name}", found.AttachmentId, write.TargetId);
                warnings.Add($"Image {found.AttachmentId} could not be read from the work item.");
            }

            markdown = PrArtifactReferences.ReplaceReference(markdown, found.Reference, "_(image unavailable)_");
        }

        var result = await remote.PublishPullRequestArtifactAsync(
            cloneUrl, prNumber, ctx.Run.PrPushedCommit, write.TargetId, PrCommentMarker.Stamp(markdown, ctx.Run.Id), images);
        if (!string.IsNullOrEmpty(result.Message))
            warnings.Add(result.Message);
        if (warnings.Count > 0)
            await RecordArtifactWarningAsync(ctx, sp, write.TargetId, string.Join(" ", warnings));
        return result;
    }

    /// <summary>Best-effort, like the claim record: a store that will not take it costs the warning, not the report.</summary>
    private static async Task RecordArtifactWarningAsync(NodeExecutionContext ctx, IServiceProvider sp, string name, string message)
    {
        if (sp.GetService<IEventLogService>() is not { } events)
            return;
        try { await events.AppendAsync(ctx.Run.Id, EventType.PrArtifactWarning, $"Report \"{name}\": {message}"); }
        catch (Exception ex)
        {
            sp.GetService<ILogger<PRNodeExecutor>>()?.LogWarning(ex, "Could not record the report warning for run {RunId}", ctx.Run.Id);
        }
    }

    /// <summary>
    /// Write what the round said it intended to write. This is the ONLY place
    /// anything reaches the pull request: the agent tools record intents, a
    /// human can drop any of them up to this moment, and whatever is still
    /// queued goes out here — every piece of it stamped, so nothing the round
    /// writes fires <c>on_comment</c> back at the loop. That includes the
    /// round's own general comment, which it queues like any other write; the
    /// node has no comment of its own to post.
    ///
    /// A refused write does not fail the node. Nothing is lost by it: the thread
    /// stays open and the finding stays undelivered, so the next review raises
    /// it again — whereas failing here would park the run on something no human
    /// asked for. The claim happens either way, so a provider that keeps
    /// refusing cannot make the node retry for ever.
    ///
    /// A write that was not tried, because the run was stopped or lost its work
    /// item first, goes back on the queue.
    /// </summary>
    private static async Task DrainQueuedWritesAsync(
        NodeExecutionContext ctx, IServiceProvider sp, RunClaim claim, IRemoteProvider remote, string cloneUrl, string prNumber)
    {
        if (sp.GetService<ILoopRunStore>() is not { } runs)
            return;

        await claim.WaitUntilHeldAsync();

        // Read again here, not taken from the start of the node: the permission may have changed since.
        var asks = (await sp.GetRequiredService<IWorkItemManager>().GetWorkItemAsync(ctx.Run.WorkItemId))?.Permissions?.PrComments
            == RemoteWorkItemPermissionState.Ask;
        var queued = await ClaimQueuedWritesAsync(runs, sp.GetService<IRequestStore>(), ctx.Run, asks);

        // Writes left behind with no request (queued before the permission changed) are asked about, not sent.
        if (asks && sp.GetService<IRequestService>() is { } requestService)
            await requestService.HoldQueuedPrWritesAsync(ctx.Run.WorkItemId, CancellationToken.None);

        if (queued.Count == 0)
            return;

        // Say what was taken, before a line of it goes out. The claim cannot be
        // undone, so this is the only thing standing between "the process died
        // here" and answers that are simply gone — the queue is empty, the round
        // reads as finished, and nothing else records that they ever existed.
        await RecordClaimAsync(ctx, sp, queued);

        // The claim emptied the queue, so the panel is now offering to stop
        // answers that are on their way out. Same signal the service sends when
        // an agent queues or a person drops: the column changed, re-read it.
        if (sp.GetService<IRunNotifier>() is { } notifier)
            await notifier.PrQueueChangedAsync(ctx.Run.Id);

        var log = sp.GetService<ILogger<PRNodeExecutor>>();
        var posted = new List<string>();

        // Findings whose answer never arrived. The poll path marked each one
        // delivered when it handed it over, so leaving them marked would mean a
        // refused answer quietly retires the finding: the thread stays open on
        // the pull request and nothing ever raises it again.
        var unanswered = new List<string>();

        var tried = 0;
        try
        {
            foreach (var write in queued)
            {
                await claim.WaitUntilHeldAsync();
                tried++;
                await SendAsync(write);
            }
        }
        finally
        {
            if (tried < queued.Count)
                await PutBackAsync(runs, ctx.Run.Id, queued.Skip(tried).ToList());
            await RecordSentAsync();
        }

        async Task SendAsync(PrQueuedWrite write)
        {
            try
            {
                var stamped = PrCommentMarker.Stamp(write.Body ?? string.Empty, ctx.Run.Id);
                var result = write.Kind switch
                {
                    PrQueuedWrite.Resolve => await remote.ResolveReviewThreadAsync(cloneUrl, prNumber, write.TargetId),
                    // Nothing to reply on, so it goes out as a comment of its own.
                    PrQueuedWrite.Comment => await remote.CreatePullRequestCommentAsync(cloneUrl, prNumber, stamped),
                    PrQueuedWrite.Artifact => await PublishArtifactAsync(ctx, sp, remote, cloneUrl, prNumber, write),
                    _ => await remote.ReplyToReviewThreadAsync(cloneUrl, prNumber, write.TargetId, stamped),
                };

                if (!result.Ok)
                {
                    log?.LogWarning("Queued PR {Kind} on {Target} was refused: {Message}",
                        write.Kind, write.TargetId, result.Message);
                    if (write.SourceHash is { } refusedHash)
                        unanswered.Add(refusedHash);
                }
                else if (result.Id is not null && write.Kind != PrQueuedWrite.Resolve)
                {
                    // Keyed by the space it landed in: a thread reply is a review
                    // comment, a standalone answer is a pull-request comment.
                    posted.Add(PrCommentLedger.KeyFor(
                        write.Kind is PrQueuedWrite.Comment or PrQueuedWrite.Artifact ? "issue" : "review", result.Id));
                }
            }
            catch (Exception ex)
            {
                log?.LogWarning(ex, "Queued PR {Kind} on {Target} could not be written", write.Kind, write.TargetId);
                if (write.Kind == PrQueuedWrite.Artifact)
                    await RecordArtifactWarningAsync(ctx, sp, write.TargetId, "The report could not be published.");
                if (write.SourceHash is { } thrownHash)
                    unanswered.Add(thrownHash);
            }
        }

        async Task RecordSentAsync()
        {
            if (posted.Count == 0 && unanswered.Count == 0)
                return;

            // Against the ledger as it stands: this node has been executing for the
            // length of a round, and the heartbeat has been writing this column
            // throughout it.
            await PrCommentLedgerWriter.MutateAsync(runs, ctx.Run.Id, state =>
            {
                var ledger = state ?? PrCommentLedger.Empty with { WatchedFrom = DateTime.UtcNow };
                foreach (var key in posted)
                    ledger = ledger.WithPosted(key);
                foreach (var hash in unanswered)
                    ledger = ledger.ForgetDeliveredContent(hash);
                return ledger;
            });
        }
    }

    private static async Task PutBackAsync(ILoopRunStore runs, Guid runId, IReadOnlyList<PrQueuedWrite> untried)
    {
        for (var attempt = 0; attempt < QueueClaimAttempts; attempt++)
        {
            var current = await runs.GetPrCommentQueueAsync(runId);
            if (await runs.TrySetPrCommentQueueAsync(runId, current, PrCommentQueueJson.Serialize([.. untried, .. PrCommentQueueJson.TryParse(current)])))
                return;
        }
    }
}
