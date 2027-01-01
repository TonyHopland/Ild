using System.Net;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.Entities;

namespace ILD.Core.Services.Implementations;

/// <summary>Applying an approved work item edit request, once, and only to the item it was asked about.</summary>
internal sealed class WorkItemEdits
{
    private readonly IWorkItemServerClient _server;
    private readonly IWorkItemServerOptionsResolver _options;
    private readonly IWorkItemNotifier _notifier;
    private readonly IIssueLinkService _issueLinks;
    private readonly WorkItemReader _reader;
    private readonly WorkItemDependencies _dependencies;
    private readonly WorkItemNaming _naming;

    public WorkItemEdits(
        IWorkItemServerClient server,
        IWorkItemServerOptionsResolver options,
        IWorkItemNotifier notifier,
        IIssueLinkService issueLinks,
        WorkItemReader reader,
        WorkItemDependencies dependencies,
        WorkItemNaming naming)
    {
        _server = server;
        _options = options;
        _notifier = notifier;
        _issueLinks = issueLinks;
        _reader = reader;
        _dependencies = dependencies;
        _naming = naming;
    }

    public async Task<WorkItemEditResult> ApplyEditAsync(
        WorkItemActor actor, string workItemId, RequestPayloads.WorkItemEdit edit, RequestPayloads.WorkItemEditSnapshot expected,
        bool earlierWriteUnanswered = false, CancellationToken ct = default)
    {
        edit = edit with { Tags = WithoutBlank(edit.Tags) };
        expected = expected with { Tags = WithoutBlank(expected.Tags)! };
        var opts = await _options.ResolveForWorkItemAsync(workItemId, ct);
        if (await _server.GetAsync(opts, workItemId, ct) is not { } current)
            return new(WorkItemEditOutcome.Conflict, "The work item no longer exists.");
        // Checked first so a changed item is the answer that wins over a refusal; the write below checks again, atomically.
        if (!StillMatches(current, expected))
        {
            // The attempt that got no answer was applied after all: the item holds what the edit asks for, written by this request.
            if (earlierWriteUnanswered && AlreadyApplied(current, edit) && await WrittenAsAsync(opts, workItemId, actor, ct))
                return await AppliedAsync(current, edit);
            return new(WorkItemEditOutcome.Conflict, "The work item changed after this edit was asked for.");
        }
        if (await RefuseUnacceptableChangesAsync(current, edit, ct) is { } refused)
            return new(WorkItemEditOutcome.Refused, refused);

        var request = new RemoteUpdateWorkItemRequest
        {
            Title = edit.Title,
            Description = edit.Description,
            BranchNameOverride = edit.BranchNameOverride,
            BaseBranchOverride = edit.BaseBranchOverride,
            LinkedIssueUrl = edit.LinkedIssueUrl,
            AddDependencies = edit.AddDependencies,
            RemoveDependencies = edit.RemoveDependencies,
            Reason = edit.Rationale,
            Expected = new RemoteExpectedWorkItem
            {
                Title = expected.Title,
                Description = expected.Description,
                Tags = expected.Tags,
                BranchNameOverride = expected.BranchNameOverride,
                BaseBranchOverride = expected.BaseBranchOverride,
                LinkedIssueUrl = expected.LinkedIssueUrl,
                Dependencies = expected.Dependencies,
            },
        };
        RemoteWorkItem? updated;
        try
        {
            updated = await UpdateAsync(opts, request, current, edit, expected, actor, ct);
        }
        catch (WorkItemEditConflictException)
        {
            return new(WorkItemEditOutcome.Conflict, "The work item changed after this edit was asked for.");
        }
        catch (WorkItemBranchInUseException inUse)
        {
            return new(WorkItemEditOutcome.Refused, inUse.Message);
        }
        catch (Exception ex) when (SentWithoutAnswer(ex, ct))
        {
            return new(WorkItemEditOutcome.Unanswered, "The WorkItem Server did not answer, so the edit may have been made. Approve again to finish.");
        }
        if (updated is null)
            return new(WorkItemEditOutcome.Conflict, "The work item no longer exists.");
        return await AppliedAsync(updated, edit);
    }

    private static List<string>? WithoutBlank(IEnumerable<string>? tags)
        => tags?.Where(t => !string.IsNullOrWhiteSpace(t)).ToList();

    /// <summary>Makes the edit, again when only the item's Ild block changed since it was read: the edit does not depend on that.</summary>
    private async Task<RemoteWorkItem?> UpdateAsync(
        WorkItemServerOptions opts, RemoteUpdateWorkItemRequest request, RemoteWorkItem current, RequestPayloads.WorkItemEdit edit,
        RequestPayloads.WorkItemEditSnapshot expected, WorkItemActor actor, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            await _naming.CompleteAsync(request, current, new WorkItemNamedChanges(edit.Tags));
            try
            {
                return await _server.UpdateAsync(opts, current.Id, request, actor, ct);
            }
            catch (WorkItemEditConflictException) when (request.Ild is not null && attempt < WorkItemNaming.MaxAttempts)
            {
                if (await _server.GetAsync(opts, current.Id, ct) is not { } reread) return null;
                if (!StillMatches(reread, expected)) throw;
                current = reread;
            }
        }
    }

    /// <summary>An applied edit is an edit like any other, so the board hears of it the way UpdateAsync announces one.</summary>
    private async Task<WorkItemEditResult> AppliedAsync(RemoteWorkItem updated, RequestPayloads.WorkItemEdit edit)
    {
        await _notifier.WorkItemStateChangedAsync(updated.Id, updated.Status, updated.Status);
        foreach (var dependency in (edit.AddDependencies ?? []).Concat(edit.RemoveDependencies ?? []))
            await _notifier.DependentsChangedAsync(dependency);
        if (edit.LinkedIssueUrl is not null)
            await _issueLinks.StaleCommentRequestsAsync(updated.Id, updated.LinkedIssueUrl, CancellationToken.None);
        return new(WorkItemEditOutcome.Applied);
    }

    /// <summary>
    /// Whether the item's history holds a change made as <paramref name="actor"/>, whose detail names the request: the write
    /// that got no answer landed, rather than someone else making the same change. A history without attribution proves nothing.
    /// </summary>
    private async Task<bool> WrittenAsAsync(WorkItemServerOptions opts, string workItemId, WorkItemActor actor, CancellationToken ct)
        => actor.Detail is { Length: > 0 } detail
            && (await _server.GetHistoryAsync(opts, workItemId, ct))?.Any(e => e.ActorDetail == detail) == true;

    /// <summary>
    /// The WorkItem Server knows nothing of cycles or of issue providers, so ILD checks an edit's dependency additions and
    /// its linked issue before sending it. The check is not atomic with the write, the same as a human adding an edge.
    /// </summary>
    private async Task<string?> RefuseUnacceptableChangesAsync(RemoteWorkItem item, RequestPayloads.WorkItemEdit edit, CancellationToken ct)
    {
        var link = edit.LinkedIssueUrl ?? string.Empty;
        if (link.Length > 0 && await _issueLinks.CheckApprovalAsync(await _reader.IssueRepositoryIdAsync(item), link, ct) is { } linkProblem)
            return linkProblem;
        foreach (var addition in edit.AddDependencies ?? [])
        {
            if (await _dependencies.CheckNewDependencyAsync(item.Id, addition) is { } problem)
                return problem;
        }
        return null;
    }

    /// <summary>
    /// Whether a request failed after it may have reached the server: it timed out, its answer broke off, or a proxy answered
    /// 502 or 504 in its place. A refused connection or another error status is an answer, or nothing sent.
    /// </summary>
    internal static bool SentWithoutAnswer(Exception ex, CancellationToken ct) => ex switch
    {
        TaskCanceledException => !ct.IsCancellationRequested,
        HttpRequestException { StatusCode: HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout } => true,
        HttpRequestException http => http.StatusCode is null
            && http.HttpRequestError is not (HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError or HttpRequestError.SecureConnectionError),
        _ => false,
    };

    /// <summary>
    /// Whether the item holds what the edit asks for, compared as the WorkItem Server stores each value: text and tags as
    /// sent, a branch or issue address trimmed with blank as none. An edit that asks for nothing is never "already applied".
    /// </summary>
    private static bool AlreadyApplied(RemoteWorkItem item, RequestPayloads.WorkItemEdit edit)
    {
        static bool Same(string? held, string asked) => string.IsNullOrWhiteSpace(asked) ? string.IsNullOrWhiteSpace(held) : held?.Trim() == asked.Trim();
        var asksSomething = edit.Title is not null || edit.Description is not null || edit.Tags is not null
            || edit.BranchNameOverride is not null || edit.BaseBranchOverride is not null
            || edit.LinkedIssueUrl is not null || edit.ChangesDependencies;
        return asksSomething
            && (edit.Title is null || item.Title == edit.Title)
            && (edit.Description is null || item.Description == edit.Description)
            && (edit.Tags is null || item.Tags.SequenceEqual(edit.Tags))
            && (edit.BranchNameOverride is null || Same(item.BranchNameOverride, edit.BranchNameOverride))
            && (edit.BaseBranchOverride is null || Same(item.BaseBranchOverride, edit.BaseBranchOverride))
            && (edit.LinkedIssueUrl is null || Same(item.LinkedIssueUrl, edit.LinkedIssueUrl))
            && (edit.AddDependencies ?? []).All(item.Dependencies.Contains)
            && !(edit.RemoveDependencies ?? []).Any(item.Dependencies.Contains);
    }

    private static bool StillMatches(RemoteWorkItem item, RequestPayloads.WorkItemEditSnapshot snapshot)
        => item.Title == snapshot.Title
        && item.Description == snapshot.Description
        && item.Tags.SequenceEqual(snapshot.Tags)
        && item.BranchNameOverride == snapshot.BranchNameOverride
        && item.BaseBranchOverride == snapshot.BaseBranchOverride
        && item.LinkedIssueUrl == snapshot.LinkedIssueUrl
        && (snapshot.Dependencies is null || item.Dependencies.ToHashSet().SetEquals(snapshot.Dependencies));
}
