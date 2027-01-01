using Microsoft.EntityFrameworkCore;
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
    private readonly WorkItemServerDbContext _db;

    public FakeWorkItemServerClient(WorkItemServerDbContext db, IWorkItemService svc, IWorkItemAttachmentService attachments)
    {
        _db = db;
        _svc = svc;
        _attachments = attachments;
    }

    private static ILD.WorkItemServer.Domain.WorkItemStatus Map(RemoteWorkItemStatus s) => (ILD.WorkItemServer.Domain.WorkItemStatus)(int)s;
    private static RemoteWorkItemStatus MapBack(ILD.WorkItemServer.Domain.WorkItemStatus s) => (RemoteWorkItemStatus)(int)s;

    private readonly Guid _instanceId = Guid.NewGuid();

    private void ActAs(WorkItemActor actor)
    {
        _db.CallerInstanceId = _instanceId;
        _db.HistoryActor = new ILD.WorkItemServer.Domain.WorkItemActor(
            actor.Username, (WorkItemActorKind)(int)actor.Kind, actor.Detail, actor.WorkItemId);
    }

    private static readonly System.Text.Json.JsonSerializerOptions IldJson = new() { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase };

    /// <summary>Moves an Ild block between the server's DTO and the client's mirror through JSON, the form both share on the wire.</summary>
    private static T? Convert<T>(object? block) where T : class
        => block == null ? null : System.Text.Json.JsonSerializer.Deserialize<T>(System.Text.Json.JsonSerializer.Serialize(block, IldJson), IldJson);

    /// <summary>The stored id is one of the ILD that wrote the item, so code that looks a repository up by it finds none here.</summary>
    private static readonly Guid AnotherIldsRepositoryId = Guid.NewGuid();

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
        StatusReason = dto.StatusReason,
        Claim = Convert<RemoteWorkItemClaim>(dto.Claim),
        CreatedByLoopRunId = dto.CreatedByLoopRunId,
        CreatedByChatSessionId = dto.CreatedByChatSessionId,
        CreatedByExternalGrantId = dto.CreatedByExternalGrantId,
        RepositoryId = dto.RepositoryId,
        StoredRepositoryId = dto.RepositoryId is null ? null : AnotherIldsRepositoryId,
        BranchNameOverride = dto.BranchNameOverride,
        BaseBranchOverride = dto.BaseBranchOverride,
        LinkedIssueUrl = dto.LinkedIssueUrl,
        Ild = Convert<RemoteIldBlock>(dto.Ild),
        AiProviderOverride = (RemoteAiProviderOverrideMode)(int)dto.AiProviderOverride,
        AiProviderOverrideId = dto.AiProviderOverrideId,
        StoredAiProviderOverrideId = dto.AiProviderOverrideId,
    };

    public async Task<RemoteWorkItem> CreateAsync(WorkItemServerOptions opts, RemoteCreateWorkItemRequest req, WorkItemActor actor, CancellationToken ct = default)
    {
        ActAs(actor);
        var create = new CreateWorkItemRequest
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
            LinkedIssueUrl = req.LinkedIssueUrl,
            Ild = Convert<IldBlockDto>(req.Ild),
        };
        var dto = req.IdempotencyKey is { } key
            ? (await _svc.CreateOnceAsync(create, key, ct)).Item
            : await _svc.CreateAsync(create, ct);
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
                LinkedIssueUrl = req.LinkedIssueUrl,
                Ild = Convert<IldBlockDto>(req.Ild),
                ExpectedIld = Convert<IldBlockDto>(req.ExpectedIld),
                ExpectNoIld = req.ExpectNoIld,
                RepositoryId = req.RepositoryId,
                Priority = req.Priority,
                AiProviderOverride = req.AiProviderOverride is { } mode ? (AiProviderOverrideMode)(int)mode : null,
                AiProviderOverrideId = req.AiProviderOverrideId,
                Reason = req.Reason,
                AddDependencies = req.AddDependencies,
                RemoveDependencies = req.RemoveDependencies,
                Expected = req.Expected is not { } expected ? null : new ExpectedWorkItemDto
                {
                    Title = expected.Title,
                    Description = expected.Description,
                    Tags = expected.Tags,
                    BranchNameOverride = expected.BranchNameOverride,
                    BaseBranchOverride = expected.BaseBranchOverride,
                    LinkedIssueUrl = expected.LinkedIssueUrl,
                    Dependencies = expected.Dependencies,
                },
            }, ct);
        }
        catch (IldBlockConflictException)
        {
            throw req.Expected is not null ? new WorkItemEditConflictException(id) : new WorkItemIldConflictException(id);
        }
        catch (WorkItemFieldsConflictException)
        {
            throw new WorkItemEditConflictException(id);
        }
        return dto == null ? null : ToRemote(dto);
    }

    public async Task<int> WriteIldDefaultsAsync(WorkItemServerOptions opts, IReadOnlyList<RemoteIldDefault> defaults, WorkItemActor actor, CancellationToken ct = default)
    {
        ActAs(actor);
        var written = await _svc.WriteIldDefaultsAsync(defaults.Select(d => new IldDefaultDto
        {
            Id = d.Id, Ild = Convert<IldBlockDto>(d.Ild), ExpectedRepositoryId = d.ExpectedRepositoryId,
            RepositoryId = d.RepositoryId, ExpectedTags = d.ExpectedTags,
            ExpectedAiProviderOverrideId = d.ExpectedAiProviderOverrideId,
        }).ToList(), ct);
        // The batch writes around the tracker, as the server does; its next request reads with a context of its own.
        _db.ChangeTracker.Clear();
        return written;
    }

    /// <summary>The next deletes are made, and their answers never arrive.</summary>
    public bool LoseDeleteAnswer { get; set; }

    public async Task DeleteAsync(WorkItemServerOptions opts, string id, WorkItemActor actor, CancellationToken ct = default)
    {
        ActAs(actor);
        await _svc.DeleteAsync(id, ct);
        if (LoseDeleteAnswer) throw new HttpRequestException("The answer was lost.");
    }

    public async Task<RemoteTransitionResponse> TransitionAsync(WorkItemServerOptions opts, string id, RemoteTransitionRequest req, WorkItemActor actor, CancellationToken ct = default)
    {
        ActAs(actor);
        var resp = await _svc.TransitionAsync(id, new TransitionRequest
        {
            TargetStatus = Map(req.TargetStatus),
            Actions = req.Actions,
            Reason = req.Reason,
            Release = req.Release,
            ClaimNumber = req.ClaimNumber,
            ServerId = req.ServerId,
            Branch = req.Branch,
        }, ct);
        return ToRemote(resp);
    }

    private static RemoteTransitionResponse ToRemote(TransitionResponse resp) => new()
    {
        Success = resp.Success,
        ActualStatus = MapBack(resp.ActualStatus),
        Reason = resp.Reason,
        ClaimNumber = resp.ClaimNumber,
        ClaimedBy = resp.ClaimedBy,
        Refusal = resp.Refusal,
    };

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
            Release = req.Release,
            ClaimNumber = req.ClaimNumber,
            ServerId = req.ServerId,
            Branch = req.Branch,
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


    /// <summary>Set to make the handover answer fail as an unreachable server does.</summary>
    public bool HandoverUnreachable { get; set; }

    public async Task<IReadOnlyList<RemoteEditRequestHandover>> ListEditRequestHandoverAsync(WorkItemServerOptions opts, CancellationToken ct = default)
    {
        if (HandoverUnreachable) throw new HttpRequestException("WorkItemServer unreachable");
        var rows = await _db.EditRequestHandovers.AsNoTracking().OrderBy(h => h.CreatedAt).ToListAsync(ct);
        return rows.Select(h => new RemoteEditRequestHandover
        {
            Id = h.Id,
            WorkItemId = h.WorkItemId,
            State = h.State,
            Payload = System.Text.Json.JsonDocument.Parse(h.Payload).RootElement.Clone(),
            Snapshot = h.Snapshot is null ? default : System.Text.Json.JsonDocument.Parse(h.Snapshot).RootElement.Clone(),
            RequesterKind = h.RequesterKind,
            RequesterId = h.RequesterId,
            RunNodeId = h.RunNodeId,
            ChatReplySequence = h.ChatReplySequence,
            Reason = h.Reason,
            CreatedAt = h.CreatedAt,
            DecidedAt = h.DecidedAt,
            DecisionDeliveredAt = h.DecisionDeliveredAt,
        }).ToList();
    }

    public async Task AcknowledgeEditRequestHandoverAsync(WorkItemServerOptions opts, IReadOnlyList<Guid> ids, WorkItemActor actor, CancellationToken ct = default)
    {
        if (HandoverUnreachable) throw new HttpRequestException("WorkItemServer unreachable");
        var list = ids.ToList();
        await _db.EditRequestHandovers.Where(h => list.Contains(h.Id)).ExecuteDeleteAsync(ct);
    }

    public async Task<IReadOnlyList<RemoteWorkItemBrief>> GetBriefsAsync(WorkItemServerOptions opts, IReadOnlyList<string> ids, CancellationToken ct = default)
        => (await _svc.GetBriefsAsync(ids, ct)).Select(b => new RemoteWorkItemBrief(b.Id, b.Title, b.RepositoryId, Status: MapBack(b.Status))).ToList();

    public async Task<IReadOnlyList<RemoteWorkItemDependent>> GetDependentsAsync(WorkItemServerOptions opts, string id, CancellationToken ct = default)
        => (await _svc.GetDependentsAsync(id, ct)).Select(d => new RemoteWorkItemDependent(d.Id, d.Title)).ToList();

    public async Task<RemoteHeartbeatResponse?> HeartbeatAsync(WorkItemServerOptions opts, IReadOnlyList<RemoteHeldItem> held, WorkItemActor actor, CancellationToken ct = default)
    {
        ActAs(actor);
        var resp = await _svc.HeartbeatAsync(new HeartbeatRequest { Held = held.Select(h => new HeldItemDto(h.Id, h.Number) { Branch = h.Branch, ServerId = h.ServerId }).ToList() }, ct);
        return new RemoteHeartbeatResponse
        {
            ServerId = resp.ServerId,
            Items = resp.Items.Select(i => new RemoteHeldItemState(i.Id, i.State, i.Status is { } status ? MapBack(status) : null, i.ClaimedBy, i.BranchInUse)).ToList(),
        };
    }

    public async Task<RemoteTransitionResponse> ResumeClaimAsync(WorkItemServerOptions opts, string id, RemoteResumeClaimRequest req, WorkItemActor actor, CancellationToken ct = default)
    {
        ActAs(actor);
        var resp = await _svc.ResumeClaimAsync(id, new ResumeClaimRequest { Number = req.Number, ServerId = req.ServerId, Branch = req.Branch, Status = Map(req.Status), Actions = req.Actions, Reason = req.Reason }, ct);
        return resp is null ? new RemoteTransitionResponse { Reason = "Not found" } : ToRemote(resp);
    }

    public Task<IReadOnlyList<RemoteInstance>> ListInstancesAsync(WorkItemServerOptions opts, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<RemoteInstance>>([]);

    public Task<RemoteWorkItemChanges?> GetChangesAsync(WorkItemServerOptions opts, long? after, CancellationToken ct = default)
        => Task.FromResult<RemoteWorkItemChanges?>(new RemoteWorkItemChanges());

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
