using ILD.Core.Services.Remote;
using ILD.WorkItemServer.Domain;
using ILD.WorkItemServer.Dtos;
using ILD.WorkItemServer.Services;
using ILD.WorkItemServer;
using WorkItemActor = ILD.Core.Services.Remote.WorkItemActor;

namespace ILD.Tests;

/// <summary>
/// In-memory fake implementing <see cref="IWorkItemServerClient"/> by
/// delegating to a real <see cref="IWorkItemService"/> instance. Tests get
/// the full server semantics (atomic claims, dep validation, conversation
/// appends, stale reclaim) without standing up an HTTP listener. Each mutation
/// hands its actor to the shared DbContext, as the server's X-ILD-Actor
/// middleware does for a request.
/// </summary>
public sealed class FakeWorkItemServerClient : IWorkItemServerClient
{
    private readonly IWorkItemService _svc;
    private readonly IWorkItemAttachmentService _attachments;
    private readonly IWorkItemEditProposalService _proposals;
    private readonly WorkItemServerDbContext _db;

    public FakeWorkItemServerClient(WorkItemServerDbContext db, IWorkItemService svc, IWorkItemAttachmentService attachments, IWorkItemEditProposalService proposals)
    {
        _db = db;
        _svc = svc;
        _attachments = attachments;
        _proposals = proposals;
    }

    private static ILD.WorkItemServer.Domain.WorkItemStatus Map(RemoteWorkItemStatus s) => (ILD.WorkItemServer.Domain.WorkItemStatus)(int)s;
    private static RemoteWorkItemStatus MapBack(ILD.WorkItemServer.Domain.WorkItemStatus s) => (RemoteWorkItemStatus)(int)s;

    private void ActAs(WorkItemActor actor)
        => _db.HistoryActor = new ILD.WorkItemServer.Domain.WorkItemActor(
            actor.Username, (WorkItemActorKind)(int)actor.Kind, actor.Detail, actor.WorkItemId);

    private static readonly System.Text.Json.JsonSerializerOptions IldJson = new() { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase };

    /// <summary>Moves an Ild block between the server's DTO and the client's mirror through JSON, the form both share on the wire.</summary>
    private static T? Convert<T>(object? block) where T : class
        => block == null ? null : System.Text.Json.JsonSerializer.Deserialize<T>(System.Text.Json.JsonSerializer.Serialize(block, IldJson), IldJson);

    private static RemoteWorkItem ToRemote(WorkItemDto dto) => new()
    {
        Id = dto.Id,
        Title = dto.Title,
        Description = dto.Description,
        CreatedBy = dto.CreatedBy,
        CreatedAt = dto.CreatedAt,
        UpdatedAt = dto.UpdatedAt,
        Priority = dto.Priority,
        Status = MapBack(dto.Status),
        Tags = dto.Tags,
        Dependencies = dto.Dependencies,
        PullRequests = dto.PullRequests
            .Select(p => new RemoteWorkItemPullRequest(p.Url, p.LoopRunId, p.Merged, p.CreatedAt))
            .ToList(),
        Attachments = dto.Attachments
            .Select(a => new RemoteWorkItemAttachment(a.Id, a.FileName, a.ContentType, a.SizeBytes, a.CreatedAt))
            .ToList(),
        HumanFeedbackActions = dto.HumanFeedbackActions,
        CreatedByLoopRunId = dto.CreatedByLoopRunId,
        CreatedByChatSessionId = dto.CreatedByChatSessionId,
        CreatedByExternalGrantId = dto.CreatedByExternalGrantId,
        RepositoryId = dto.RepositoryId,
        BranchNameOverride = dto.BranchNameOverride,
        BaseBranchOverride = dto.BaseBranchOverride,
        UseExistingBranch = dto.UseExistingBranch,
        LinkedIssueUrl = dto.LinkedIssueUrl,
        Ild = Convert<RemoteIldBlock>(dto.Ild),
        AiProviderOverride = (RemoteAiProviderOverrideMode)(int)dto.AiProviderOverride,
        AiProviderOverrideId = dto.AiProviderOverrideId,
        PendingEditProposalCount = dto.PendingEditProposalCount,
    };

    public async Task<RemoteWorkItem> CreateAsync(WorkItemServerOptions opts, RemoteCreateWorkItemRequest req, WorkItemActor actor, CancellationToken ct = default)
    {
        ActAs(actor);
        var dto = await _svc.CreateAsync(new CreateWorkItemRequest
        {
            Title = req.Title,
            Description = req.Description,
            CreatedBy = req.CreatedBy,
            Tags = req.Tags?.ToList() ?? new List<string>(),
            Dependencies = req.Dependencies?.ToList() ?? new List<string>(),
            ForceStatus = req.ForceStatus.HasValue ? Map(req.ForceStatus.Value) : null,
            CreatedByLoopRunId = req.CreatedByLoopRunId,
            CreatedByChatSessionId = req.CreatedByChatSessionId,
            CreatedByExternalGrantId = req.CreatedByExternalGrantId,
            RepositoryId = req.RepositoryId,
            BranchNameOverride = req.BranchNameOverride,
            BaseBranchOverride = req.BaseBranchOverride,
            UseExistingBranch = req.UseExistingBranch,
            LinkedIssueUrl = req.LinkedIssueUrl,
            Ild = Convert<IldBlockDto>(req.Ild),
        }, ct);
        return ToRemote(dto);
    }

    public async Task<RemoteWorkItem?> GetAsync(WorkItemServerOptions opts, string id, CancellationToken ct = default)
    {
        var dto = await _svc.GetAsync(id, ct);
        return dto == null ? null : ToRemote(dto);
    }

    /// <summary>
    /// Called with the status of every list read (null for the whole board)
    /// before it is answered; a test records the reads with it, or throws
    /// from it to fail one.
    /// </summary>
    public Action<RemoteWorkItemStatus?>? OnList { get; set; }

    public async Task<IReadOnlyList<RemoteWorkItem>> ListAsync(WorkItemServerOptions opts, RemoteWorkItemStatus? status, IReadOnlyList<string>? tags, CancellationToken ct = default)
    {
        OnList?.Invoke(status);
        var list = await _svc.ListAsync(status.HasValue ? Map(status.Value) : null, tags, ct);
        return list.Select(ToRemote).ToList();
    }

    public async Task<RemoteWorkItem?> UpdateAsync(WorkItemServerOptions opts, string id, RemoteUpdateWorkItemRequest req, WorkItemActor actor, CancellationToken ct = default)
    {
        ActAs(actor);
        WorkItemDto? dto;
        try
        {
            dto = await _svc.UpdateAsync(id, new UpdateWorkItemRequest
            {
                Title = req.Title,
                Description = req.Description,
                Tags = req.Tags?.ToList(),
                BranchNameOverride = req.BranchNameOverride,
                BaseBranchOverride = req.BaseBranchOverride,
                UseExistingBranch = req.UseExistingBranch,
                LinkedIssueUrl = req.LinkedIssueUrl,
                Ild = Convert<IldBlockDto>(req.Ild),
                ExpectedIld = Convert<IldBlockDto>(req.ExpectedIld),
                ExpectNoIld = req.ExpectNoIld,
                RepositoryId = req.RepositoryId,
                Priority = req.Priority,
                AiProviderOverride = req.AiProviderOverride is { } mode ? (AiProviderOverrideMode)(int)mode : null,
                AiProviderOverrideId = req.AiProviderOverrideId,
            }, ct);
        }
        catch (IldBlockConflictException)
        {
            throw new WorkItemIldConflictException(id);
        }
        return dto == null ? null : ToRemote(dto);
    }

    public Task<bool> DeleteAsync(WorkItemServerOptions opts, string id, WorkItemActor actor, CancellationToken ct = default)
    {
        ActAs(actor);
        return _svc.DeleteAsync(id, ct);
    }

    public async Task<RemoteTransitionResponse> TransitionAsync(WorkItemServerOptions opts, string id, RemoteTransitionRequest req, WorkItemActor actor, CancellationToken ct = default)
    {
        ActAs(actor);
        var resp = await _svc.TransitionAsync(id, new TransitionRequest
        {
            TargetStatus = Map(req.TargetStatus),
            Actions = req.Actions,
            Reason = req.Reason,
        }, ct);
        return new RemoteTransitionResponse
        {
            Success = resp.Success,
            ActualStatus = MapBack(resp.ActualStatus),
            Reason = resp.Reason,
        };
    }

    public async Task<RemoteReorderWorkItemResponse> ReorderAsync(WorkItemServerOptions opts, string id, RemoteReorderWorkItemRequest req, WorkItemActor actor, CancellationToken ct = default)
    {
        ActAs(actor);
        var resp = await _svc.ReorderAsync(id, new ReorderWorkItemRequest
        {
            AboveId = req.AboveId,
            BelowId = req.BelowId,
            TargetStatus = req.TargetStatus.HasValue ? Map(req.TargetStatus.Value) : null,
            Actions = req.Actions,
            Reason = req.Reason,
        }, ct);
        return new RemoteReorderWorkItemResponse
        {
            Outcome = (RemoteReorderOutcome)(int)resp.Outcome,
            Item = resp.Item == null ? null : ToRemote(resp.Item),
            Renumbered = resp.Renumbered,
            Reason = resp.Reason,
        };
    }

    public Task<bool> AddDependencyAsync(WorkItemServerOptions opts, string id, string dependencyId, WorkItemActor actor, CancellationToken ct = default)
    {
        ActAs(actor);
        return _svc.AddDependencyAsync(id, dependencyId, ct);
    }

    public Task<bool> RemoveDependencyAsync(WorkItemServerOptions opts, string id, string dependencyId, WorkItemActor actor, CancellationToken ct = default)
    {
        ActAs(actor);
        return _svc.RemoveDependencyAsync(id, dependencyId, ct);
    }

    /// <summary>
    /// Mirrors the HTTP client, which reports success as the status code: only
    /// a recorded PR is a success, and every failure — 400/404/409 — is false.
    /// </summary>
    public async Task<bool> RecordPullRequestAsync(WorkItemServerOptions opts, string id, string url, Guid? loopRunId, bool merged, DateTime? createdAt, WorkItemActor actor, CancellationToken ct = default)
    {
        ActAs(actor);
        return await _svc.RecordPullRequestAsync(id, new RecordPullRequestRequest
        {
            Url = url,
            LoopRunId = loopRunId,
            Merged = merged,
            CreatedAt = createdAt,
        }, ct) == RecordPullRequestOutcome.Recorded;
    }

    public async Task<IReadOnlyList<RemoteWorkItemHistoryEntry>?> GetHistoryAsync(WorkItemServerOptions opts, string id, CancellationToken ct = default)
        => (await _svc.GetHistoryAsync(id, ct))?.Select(e => new RemoteWorkItemHistoryEntry
        {
            SaveId = e.SaveId,
            Timestamp = e.Timestamp,
            Kind = (RemoteWorkItemHistoryKind)(int)e.Kind,
            Username = e.Username,
            ActorKind = (RemoteWorkItemActorKind?)(int?)e.ActorKind,
            ActorDetail = e.ActorDetail,
            ActorWorkItemId = e.ActorWorkItemId,
            Field = e.Field,
            OldValue = e.OldValue,
            NewValue = e.NewValue,
            Reason = e.Reason,
        }).ToList();

    public async Task<IReadOnlyList<RemoteWorkItemAttachment>?> ListAttachmentsAsync(WorkItemServerOptions opts, string workItemId, CancellationToken ct = default)
    {
        var listed = await _attachments.ListAsync(workItemId, ct);
        return listed?.Select(ToRemote).ToList();
    }

    /// <summary>
    /// Mirrors the HTTP client's mapping of the server's answers: 404 for an
    /// unknown work item, and a 400 whose message says which limit was broken.
    /// </summary>
    public async Task<AttachmentUploadResult> UploadAttachmentsAsync(WorkItemServerOptions opts, string workItemId, IReadOnlyList<RemoteAttachmentUpload> files, WorkItemActor actor, CancellationToken ct = default)
    {
        ActAs(actor);
        var result = await _attachments.AddAsync(
            workItemId,
            files.Select(f => new IncomingAttachment(
                f.FileName, f.ContentType, f.Content.LongLength, _ => Task.FromResult(f.Content))).ToList(),
            ct);

        var outcome = result.Outcome switch
        {
            AddAttachmentsOutcome.Created => AttachmentUploadOutcome.Created,
            AddAttachmentsOutcome.NotFound => AttachmentUploadOutcome.NotFound,
            _ => AttachmentUploadOutcome.Rejected,
        };
        return new AttachmentUploadResult(outcome, result.Error, result.Created.Select(ToRemote).ToList());
    }

    public async Task<(byte[] Content, string ContentType, string FileName)?> GetAttachmentAsync(WorkItemServerOptions opts, string workItemId, Guid attachmentId, CancellationToken ct = default)
    {
        var stored = await _attachments.GetContentAsync(workItemId, attachmentId, ct);
        return stored == null ? null : (stored.Content, stored.ContentType, stored.FileName);
    }

    public Task<bool> DeleteAttachmentAsync(WorkItemServerOptions opts, string workItemId, Guid attachmentId, WorkItemActor actor, CancellationToken ct = default)
    {
        ActAs(actor);
        return _attachments.DeleteAsync(workItemId, attachmentId, ct);
    }

    private static RemoteWorkItemAttachment ToRemote(WorkItemAttachmentDto dto)
        => new(dto.Id, dto.FileName, dto.ContentType, dto.SizeBytes, dto.CreatedAt);


    /// <summary>
    /// Mirrors the HTTP client's mapping of the server's answers: 404 for an
    /// unknown item, 400 for an invalid proposal and 409 past the pending cap,
    /// each carrying the server's reason.
    /// </summary>
    public async Task<ILD.Core.Services.Remote.EditProposalCreateResult> CreateEditProposalAsync(WorkItemServerOptions opts, string workItemId, RemoteCreateEditProposalRequest req, WorkItemActor actor, CancellationToken ct = default)
    {
        ActAs(actor);
        var result = await _proposals.CreateAsync(workItemId, new CreateEditProposalRequest
        {
            Title = req.Title,
            Description = req.Description,
            Tags = req.Tags?.ToList(),
            BranchNameOverride = req.BranchNameOverride,
            BaseBranchOverride = req.BaseBranchOverride,
            UseExistingBranch = req.UseExistingBranch,
            LinkedIssueUrl = req.LinkedIssueUrl,
            AddDependencies = req.AddDependencies?.ToList(),
            RemoveDependencies = req.RemoveDependencies?.ToList(),
            Rationale = req.Rationale,
            CreatedByLoopRunId = req.CreatedByLoopRunId,
            CreatedByChatSessionId = req.CreatedByChatSessionId,
            CreatedByExternalGrantId = req.CreatedByExternalGrantId,
            CreatedByRunNodeId = req.CreatedByRunNodeId,
            ChatReplySequence = req.ChatReplySequence,
        }, ct);
        return new ILD.Core.Services.Remote.EditProposalCreateResult(
            (ILD.Core.Services.Remote.EditProposalCreateOutcome)(int)result.Outcome,
            result.Error,
            result.Proposal is null ? null : ToRemote(result.Proposal));
    }

    public async Task<IReadOnlyList<RemoteWorkItemEditProposal>?> ListEditProposalsAsync(WorkItemServerOptions opts, string workItemId, CancellationToken ct = default)
        => (await _proposals.ListForItemAsync(workItemId, ct))?.Select(ToRemote).ToList();

    public async Task<IReadOnlyList<RemoteWorkItemEditProposal>> QueryEditProposalsAsync(WorkItemServerOptions opts, RemoteEditProposalQuery query, CancellationToken ct = default)
        => (await _proposals.ListAsync(
                query.Status is { } status ? (WorkItemEditProposalStatus)(int)status : null,
                query.CreatedByChatSessionId,
                query.CreatedByExternalGrantId,
                query.UndeliveredOnly,
                query.CreatedByLoopRunIds,
                ct))
            .Select(ToRemote).ToList();

    public async Task<ILD.Core.Services.Remote.EditProposalDecisionResult> ApproveEditProposalAsync(WorkItemServerOptions opts, string workItemId, Guid proposalId, WorkItemActor actor, CancellationToken ct = default)
    {
        ActAs(actor);
        return ToRemote(await _proposals.ApproveAsync(workItemId, proposalId, ct));
    }

    /// <summary>The server refuses an over-long reason with a 400, which the HTTP client throws on.</summary>
    public async Task<ILD.Core.Services.Remote.EditProposalDecisionResult> RejectEditProposalAsync(WorkItemServerOptions opts, string workItemId, Guid proposalId, string? reason, WorkItemActor actor, CancellationToken ct = default)
    {
        ActAs(actor);
        if (reason?.Trim().Length > WorkItemEditProposalService.MaxRejectionReasonLength)
            throw new HttpRequestException("The reject was refused: 400 Bad Request.", null, System.Net.HttpStatusCode.BadRequest);
        return ToRemote(await _proposals.RejectAsync(workItemId, proposalId, reason, ct));
    }

    public Task MarkEditProposalDecisionsDeliveredAsync(WorkItemServerOptions opts, IReadOnlyList<Guid> proposalIds, WorkItemActor actor, CancellationToken ct = default)
    {
        ActAs(actor);
        return _proposals.MarkDecisionsDeliveredAsync(proposalIds, ct);
    }

    private static ILD.Core.Services.Remote.EditProposalDecisionResult ToRemote(ILD.WorkItemServer.Services.EditProposalDecisionResult result)
        => new(
            (ILD.Core.Services.Remote.EditProposalDecisionOutcome)(int)result.Outcome,
            result.Proposal is null ? null : ToRemote(result.Proposal),
            result.WorkItem is null ? null : ToRemote(result.WorkItem));

    private static RemoteWorkItemEditProposal ToRemote(WorkItemEditProposalDto dto) => new()
    {
        Id = dto.Id,
        WorkItemId = dto.WorkItemId,
        Status = (RemoteEditProposalStatus)(int)dto.Status,
        Proposed = ToRemote(dto.Proposed),
        Snapshot = ToRemote(dto.Snapshot),
        Rationale = dto.Rationale,
        CreatedByLoopRunId = dto.CreatedByLoopRunId,
        CreatedByChatSessionId = dto.CreatedByChatSessionId,
        CreatedByExternalGrantId = dto.CreatedByExternalGrantId,
        CreatedByRunNodeId = dto.CreatedByRunNodeId,
        ChatReplySequence = dto.ChatReplySequence,
        RejectionReason = dto.RejectionReason,
        CreatedAt = dto.CreatedAt,
        DecidedAt = dto.DecidedAt,
    };

    private static RemoteEditProposalFields ToRemote(EditProposalFieldsDto dto) => new()
    {
        Title = dto.Title,
        Description = dto.Description,
        Tags = dto.Tags,
        BranchNameOverride = dto.BranchNameOverride,
        BaseBranchOverride = dto.BaseBranchOverride,
        UseExistingBranch = dto.UseExistingBranch,
        LinkedIssueUrl = dto.LinkedIssueUrl,
        AddDependencies = dto.AddDependencies?.Select(ToRemote).ToList(),
        RemoveDependencies = dto.RemoveDependencies?.Select(ToRemote).ToList(),
        Dependencies = dto.Dependencies,
    };

    private static RemoteEditProposalDependency ToRemote(EditProposalDependencyDto dto) => new() { Id = dto.Id, Title = dto.Title };

    public async Task<RemotePollResponse> PollAsync(WorkItemServerOptions opts, IReadOnlyList<string> activeIds, WorkItemActor actor, CancellationToken ct = default)
    {
        ActAs(actor);
        var resp = await _svc.PollAsync(activeIds, ct);
        return new RemotePollResponse
        {
            ActiveItems = resp.ActiveItems.Select(ToRemote).ToList(),
            ReadyItems = resp.ReadyItems.Select(ToRemote).ToList(),
        };
    }
}

/// <summary>
/// Stub options resolver returning a static value. Production code resolves
/// per-repository; tests don't care about routing.
/// </summary>
public sealed class StubWorkItemServerOptionsResolver : IWorkItemServerOptionsResolver
{
    public Task<WorkItemServerOptions> ResolveForRepositoryAsync(Guid? repositoryId, CancellationToken ct = default)
        => Task.FromResult(new WorkItemServerOptions { BaseUrl = "http://localhost", ApiKey = "test-key" });

    public Task<WorkItemServerOptions> ResolveForWorkItemAsync(string workItemId, CancellationToken ct = default)
        => Task.FromResult(new WorkItemServerOptions { BaseUrl = "http://localhost", ApiKey = "test-key" });
}
