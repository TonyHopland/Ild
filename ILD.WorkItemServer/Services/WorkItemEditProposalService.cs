using ILD.WorkItemServer.Domain;
using ILD.WorkItemServer.Dtos;
using Microsoft.EntityFrameworkCore;

namespace ILD.WorkItemServer.Services;

public sealed record EditProposalCreateResult(
    EditProposalCreateOutcome Outcome,
    string? Error,
    WorkItemEditProposalDto? Proposal)
{
    public static EditProposalCreateResult Refused(EditProposalCreateOutcome outcome, string error)
        => new(outcome, error, null);
}

public sealed record EditProposalDecisionResult(
    EditProposalDecisionOutcome Outcome,
    WorkItemEditProposalDto? Proposal,
    WorkItemDto? WorkItem);

public interface IWorkItemEditProposalService
{
    /// <summary>
    /// Store a pending proposal with a snapshot of the item's editable fields,
    /// and of its dependency set when the proposal changes it. Nothing on the
    /// item changes.
    /// </summary>
    Task<EditProposalCreateResult> CreateAsync(string workItemId, CreateEditProposalRequest req, CancellationToken ct = default);

    /// <summary>The item's proposals, newest first. Null when there is no such work item.</summary>
    Task<IReadOnlyList<WorkItemEditProposalDto>?> ListForItemAsync(string workItemId, CancellationToken ct = default);

    /// <summary>
    /// Proposals across items, newest first. <paramref name="undeliveredOnly"/>
    /// keeps the decided ones whose decision the proposing chat has not been told.
    /// <paramref name="createdByLoopRunIds"/> keeps those made by any of these runs:
    /// null does not filter, and an empty set matches nothing.
    /// </summary>
    Task<IReadOnlyList<WorkItemEditProposalDto>> ListAsync(
        WorkItemEditProposalStatus? status, Guid? createdByChatSessionId, Guid? createdByExternalGrantId, bool undeliveredOnly,
        IReadOnlyCollection<Guid>? createdByLoopRunIds, CancellationToken ct = default);

    /// <summary>
    /// Apply a pending proposal if, and only if, the item's editable fields (and,
    /// for a proposal that changes them, its dependencies) still equal its
    /// snapshot — checked and written in one statement, so a human edit
    /// landing at any moment is never overwritten. Otherwise the proposal goes
    /// Stale. Either way no other proposal on the item stays pending once one has
    /// been applied.
    /// </summary>
    Task<EditProposalDecisionResult> ApproveAsync(string workItemId, Guid proposalId, CancellationToken ct = default);

    Task<EditProposalDecisionResult> RejectAsync(string workItemId, Guid proposalId, string? reason, CancellationToken ct = default);

    /// <summary>
    /// Record that the proposing chat has been told these decisions. A proposal
    /// still pending is left alone: it has no decision yet, and acknowledging it
    /// now would swallow the one it gets later.
    /// </summary>
    Task MarkDecisionsDeliveredAsync(IReadOnlyList<Guid> proposalIds, CancellationToken ct = default);
}

public sealed class WorkItemEditProposalService : IWorkItemEditProposalService
{
    public const int MaxPendingPerWorkItem = 20;
    public const int MaxTitleLength = 512;
    public const int MaxBranchRefLength = 256;
    public const int MaxLinkedIssueUrlLength = 2048;
    public const int MaxRationaleLength = 2000;
    public const int MaxRejectionReasonLength = 2000;

    private readonly WorkItemServerDbContext _db;
    private readonly IWorkItemService _workItems;
    private readonly TimeProvider _clock;

    public WorkItemEditProposalService(WorkItemServerDbContext db, IWorkItemService workItems, TimeProvider clock)
    {
        _db = db;
        _workItems = workItems;
        _clock = clock;
    }

    public async Task<EditProposalCreateResult> CreateAsync(string workItemId, CreateEditProposalRequest req, CancellationToken ct = default)
    {
        if (Validate(workItemId, req) is { } error)
            return EditProposalCreateResult.Refused(EditProposalCreateOutcome.Invalid, error);

        var key = await WorkItemRows.ResolveKeyAsync(_db, workItemId, ct);
        if (key is null)
            return EditProposalCreateResult.Refused(EditProposalCreateOutcome.NotFound, "No such work item.");

        // The cap is a count-then-insert, so two proposals arriving together are
        // serialised on the owning row, as attachment uploads are.
        await using var transaction = await _db.Database.BeginTransactionAsync(ct);
        if (await WorkItemRows.ClaimAsync(_db, key.Value, ct) == 0)
            return EditProposalCreateResult.Refused(EditProposalCreateOutcome.NotFound, "No such work item.");

        var pending = await _db.WorkItemEditProposals
            .CountAsync(p => p.WorkItemId == key.Value && p.Status == WorkItemEditProposalStatus.Pending, ct);
        if (pending >= MaxPendingPerWorkItem)
            return EditProposalCreateResult.Refused(
                EditProposalCreateOutcome.TooManyPending,
                $"This work item already has {MaxPendingPerWorkItem} pending edit proposals. "
                + "Wait for a human to decide them before proposing another.");

        var item = await _db.WorkItems.AsNoTracking()
            .Where(w => w.InternalId == key.Value)
            .Select(w => new { w.Title, w.Description, w.TagsJson, w.BranchNameOverride, w.BaseBranchOverride, w.UseExistingBranch, w.LinkedIssueUrl, w.DependenciesJson })
            .SingleAsync(ct);

        var proposal = new WorkItemEditProposal
        {
            Id = Guid.NewGuid(),
            WorkItemId = key.Value,
            ProposedTitle = req.Title?.Trim(),
            ProposedDescription = req.Description,
            ProposedTagsJson = req.Tags is null ? null : WorkItemMapper.SerializeTags(req.Tags),
            ProposedBranchNameOverride = req.BranchNameOverride?.Trim(),
            ProposedBaseBranchOverride = req.BaseBranchOverride?.Trim(),
            ProposedUseExistingBranch = req.UseExistingBranch,
            ProposedLinkedIssueUrl = req.LinkedIssueUrl?.Trim(),
            ProposedAddDependenciesJson = req.AddDependencies is null ? null : WorkItemMapper.SerializeDependencies(req.AddDependencies),
            ProposedRemoveDependenciesJson = req.RemoveDependencies is null ? null : WorkItemMapper.SerializeDependencies(req.RemoveDependencies),
            SnapshotTitle = item.Title,
            SnapshotDescription = item.Description,
            SnapshotTagsJson = item.TagsJson,
            SnapshotBranchNameOverride = item.BranchNameOverride,
            SnapshotBaseBranchOverride = item.BaseBranchOverride,
            SnapshotUseExistingBranch = item.UseExistingBranch,
            SnapshotLinkedIssueUrl = item.LinkedIssueUrl,
            SnapshotDependenciesJson = req.AddDependencies is null && req.RemoveDependencies is null ? null : item.DependenciesJson,
            Rationale = string.IsNullOrWhiteSpace(req.Rationale) ? null : req.Rationale.Trim(),
            CreatedByLoopRunId = req.CreatedByLoopRunId,
            CreatedByChatSessionId = req.CreatedByChatSessionId,
            CreatedByExternalGrantId = req.CreatedByExternalGrantId,
            CreatedByRunNodeId = req.CreatedByRunNodeId,
            ChatReplySequence = req.ChatReplySequence,
            Status = WorkItemEditProposalStatus.Pending,
            CreatedAt = _clock.GetUtcNow().UtcDateTime,
        };
        _db.WorkItemEditProposals.Add(proposal);
        await _db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        return new EditProposalCreateResult(EditProposalCreateOutcome.Created, null, await ToDtoAsync(proposal, workItemId, ct));
    }

    private static string? Validate(string workItemId, CreateEditProposalRequest req)
    {
        if (req.Title is null && req.Description is null && req.Tags is null
            && req.BranchNameOverride is null && req.BaseBranchOverride is null && req.UseExistingBranch is null
            && req.LinkedIssueUrl is null && req.AddDependencies is null && req.RemoveDependencies is null)
            return "Propose at least one of title, description, tags, branchNameOverride, baseBranchOverride, useExistingBranch, linkedIssueUrl, addDependencies or removeDependencies.";
        if (req.AddDependencies is { Count: 0 } || req.RemoveDependencies is { Count: 0 })
            return "A dependency list, when given, must name at least one work item.";
        var dependencyIds = (req.AddDependencies ?? []).Concat(req.RemoveDependencies ?? []).ToList();
        if (dependencyIds.Any(string.IsNullOrWhiteSpace))
            return "A dependency id cannot be blank.";
        if (dependencyIds.Contains(workItemId))
            return "A work item cannot depend on itself.";
        if (dependencyIds.Distinct().Count() != dependencyIds.Count)
            return "Each dependency may appear only once across addDependencies and removeDependencies.";
        if (req.Title is not null && string.IsNullOrWhiteSpace(req.Title))
            return "A proposed title cannot be blank.";
        if (req.Title?.Trim().Length > MaxTitleLength)
            return $"A title may be at most {MaxTitleLength} characters.";
        if (req.BranchNameOverride?.Trim().Length > MaxBranchRefLength)
            return $"A branch name may be at most {MaxBranchRefLength} characters.";
        if (req.BaseBranchOverride?.Trim().Length > MaxBranchRefLength)
            return $"A base branch may be at most {MaxBranchRefLength} characters.";
        if (req.LinkedIssueUrl?.Trim().Length > MaxLinkedIssueUrlLength)
            return $"A linked issue address may be at most {MaxLinkedIssueUrlLength} characters.";
        if (req.Rationale?.Trim().Length > MaxRationaleLength)
            return $"A rationale may be at most {MaxRationaleLength} characters.";
        if ((req.CreatedByLoopRunId is not null ? 1 : 0) + (req.CreatedByChatSessionId is not null ? 1 : 0) + (req.CreatedByExternalGrantId is not null ? 1 : 0) > 1)
            return "A proposal comes from a loop run, a chat session or an external-agent grant, never more than one.";
        if (req.CreatedByRunNodeId is not null && req.CreatedByLoopRunId is null)
            return "Only a proposal from a loop run can name the run step that made it.";
        if (req.ChatReplySequence is not null && req.CreatedByChatSessionId is null)
            return "Only a proposal from a chat session can name the chat reply it follows.";
        if (req.ChatReplySequence < 0)
            return "A chat reply sequence cannot be negative.";
        return null;
    }

    public async Task<IReadOnlyList<WorkItemEditProposalDto>?> ListForItemAsync(string workItemId, CancellationToken ct = default)
    {
        var key = await WorkItemRows.ResolveKeyAsync(_db, workItemId, ct);
        if (key is null) return null;
        var rows = await _db.WorkItemEditProposals.AsNoTracking()
            .Where(p => p.WorkItemId == key.Value)
            .OrderByDescending(p => p.CreatedAt)
            .ToListAsync(ct);
        var titles = await DependencyTitlesAsync(rows, ct);
        return rows.Select(p => ToDto(p, workItemId, titles)).ToList();
    }

    public async Task<IReadOnlyList<WorkItemEditProposalDto>> ListAsync(
        WorkItemEditProposalStatus? status, Guid? createdByChatSessionId, Guid? createdByExternalGrantId, bool undeliveredOnly,
        IReadOnlyCollection<Guid>? createdByLoopRunIds, CancellationToken ct = default)
    {
        IQueryable<WorkItemEditProposal> q = _db.WorkItemEditProposals.AsNoTracking();
        if (status is { } s) q = q.Where(p => p.Status == s);
        if (createdByChatSessionId is { } chat) q = q.Where(p => p.CreatedByChatSessionId == chat);
        if (createdByExternalGrantId is { } grant) q = q.Where(p => p.CreatedByExternalGrantId == grant);
        if (createdByLoopRunIds is not null)
            q = q.Where(p => p.CreatedByLoopRunId != null && createdByLoopRunIds.Contains(p.CreatedByLoopRunId.Value));
        if (undeliveredOnly)
            q = q.Where(p => p.Status != WorkItemEditProposalStatus.Pending && p.DecisionDeliveredAt == null);

        var rows = await q
            .Join(_db.WorkItems, p => p.WorkItemId, w => w.InternalId, (p, w) => new { Proposal = p, WorkItemId = w.Id })
            .OrderByDescending(r => r.Proposal.CreatedAt)
            .ToListAsync(ct);
        var titles = await DependencyTitlesAsync(rows.Select(r => r.Proposal).ToList(), ct);
        return rows.Select(r => ToDto(r.Proposal, r.WorkItemId, titles)).ToList();
    }

    public async Task<EditProposalDecisionResult> ApproveAsync(string workItemId, Guid proposalId, CancellationToken ct = default)
    {
        await using var transaction = await _db.Database.BeginTransactionAsync(ct);
        var proposal = await FindAsync(workItemId, proposalId, ct);
        if (proposal is null) return NotFound();
        if (proposal.Status != WorkItemEditProposalStatus.Pending)
            return new EditProposalDecisionResult(EditProposalDecisionOutcome.NotPending, await ToDtoAsync(proposal, workItemId, ct), null);

        var now = _clock.GetUtcNow().UtcDateTime;
        var proposedTags = proposal.ProposedTagsJson;
        var (expectedDependencies, proposedDependencies) = await DependencyWriteAsync(proposal, ct);
        var applied = await _db.WorkItems
            .Where(w => w.InternalId == proposal.WorkItemId
                && w.Title == proposal.SnapshotTitle
                && w.Description == proposal.SnapshotDescription
                && w.TagsJson == proposal.SnapshotTagsJson
                && w.BranchNameOverride == proposal.SnapshotBranchNameOverride
                && w.BaseBranchOverride == proposal.SnapshotBaseBranchOverride
                && w.UseExistingBranch == proposal.SnapshotUseExistingBranch
                && w.LinkedIssueUrl == proposal.SnapshotLinkedIssueUrl
                && (expectedDependencies == null || w.DependenciesJson == expectedDependencies))
            .ExecuteUpdateAsync(s =>
            {
                if (proposal.ProposedTitle is { } title)
                    s.SetProperty(w => w.Title, title);
                if (proposal.ProposedDescription is { } description)
                    s.SetProperty(w => w.Description, description);
                if (proposedTags is not null)
                    s.SetProperty(w => w.TagsJson, proposedTags);
                if (proposal.ProposedBranchNameOverride is { } branch)
                    s.SetProperty(w => w.BranchNameOverride, WorkItemMapper.NormalizeBranchRef(branch));
                if (proposal.ProposedBaseBranchOverride is { } baseBranch)
                    s.SetProperty(w => w.BaseBranchOverride, WorkItemMapper.NormalizeBranchRef(baseBranch));
                if (ProposedUseExistingBranch(proposal) is { } useExisting)
                    s.SetProperty(w => w.UseExistingBranch, useExisting);
                if (proposal.ProposedLinkedIssueUrl is { } linkedIssueUrl)
                    s.SetProperty(w => w.LinkedIssueUrl, WorkItemMapper.NormalizeIssueUrl(linkedIssueUrl));
                if (proposedDependencies is not null)
                    s.SetProperty(w => w.DependenciesJson, proposedDependencies);
                s.SetProperty(w => w.UpdatedAt, now);
            }, ct);

        if (applied == 0)
        {
            // The item changed since the snapshot (or was deleted, which takes
            // the proposal with it).
            if (await DecideAsync(proposal.Id, WorkItemEditProposalStatus.Stale, null, now, ct) == 0)
                return await RefusedAsync(workItemId, proposalId, ct);
            await transaction.CommitAsync(ct);
            return new EditProposalDecisionResult(
                EditProposalDecisionOutcome.Stale, await ReadAsync(workItemId, proposalId, ct), null);
        }

        // Decided concurrently (a reject, or a sibling's approve): undo the write.
        if (await DecideAsync(proposal.Id, WorkItemEditProposalStatus.Approved, null, now, ct) == 0)
        {
            await transaction.RollbackAsync(ct);
            return await RefusedAsync(workItemId, proposalId, ct);
        }

        var changed = AppliedChanges(proposal, expectedDependencies, proposedDependencies);
        if (changed.Count > 0)
        {
            _db.AddHistorySave(workItemId, WorkItemHistoryKind.Changed, changed, proposal.Rationale);
            await _db.SaveChangesAsync(ct);
        }

        // Every other pending proposal was made against the fields just replaced.
        await _db.WorkItemEditProposals
            .Where(p => p.WorkItemId == proposal.WorkItemId && p.Status == WorkItemEditProposalStatus.Pending)
            .ExecuteUpdateAsync(s => s
                .SetProperty(p => p.Status, WorkItemEditProposalStatus.Stale)
                .SetProperty(p => p.DecidedAt, now), ct);
        await transaction.CommitAsync(ct);

        // The write went straight to the row, so a copy this scope tracks is stale.
        var tracked = _db.ChangeTracker.Entries<WorkItem>().FirstOrDefault(e => e.Entity.InternalId == proposal.WorkItemId);
        if (tracked is not null) await tracked.ReloadAsync(ct);
        return new EditProposalDecisionResult(
            EditProposalDecisionOutcome.Applied,
            await ReadAsync(workItemId, proposalId, ct),
            await _workItems.GetAsync(workItemId, ct));
    }

    public async Task<EditProposalDecisionResult> RejectAsync(string workItemId, Guid proposalId, string? reason, CancellationToken ct = default)
    {
        var proposal = await FindAsync(workItemId, proposalId, ct);
        if (proposal is null) return NotFound();

        var trimmed = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        var now = _clock.GetUtcNow().UtcDateTime;
        if (await DecideAsync(proposal.Id, WorkItemEditProposalStatus.Rejected, trimmed, now, ct) == 0)
            return await RefusedAsync(workItemId, proposalId, ct);
        return new EditProposalDecisionResult(
            EditProposalDecisionOutcome.Rejected, await ReadAsync(workItemId, proposalId, ct), null);
    }

    public async Task MarkDecisionsDeliveredAsync(IReadOnlyList<Guid> proposalIds, CancellationToken ct = default)
    {
        if (proposalIds.Count == 0) return;
        var now = _clock.GetUtcNow().UtcDateTime;
        await _db.WorkItemEditProposals
            .Where(p => proposalIds.Contains(p.Id)
                && p.Status != WorkItemEditProposalStatus.Pending
                && p.DecisionDeliveredAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.DecisionDeliveredAt, now), ct);
    }

    /// <summary>
    /// Move a proposal out of Pending, compared against Pending so that exactly
    /// one decision ever lands on it. Returns the rows written: 0 means it was
    /// no longer pending, or no longer there.
    /// </summary>
    private Task<int> DecideAsync(Guid proposalId, WorkItemEditProposalStatus to, string? rejectionReason, DateTime now, CancellationToken ct)
        => _db.WorkItemEditProposals
            .Where(p => p.Id == proposalId && p.Status == WorkItemEditProposalStatus.Pending)
            .ExecuteUpdateAsync(s => s
                .SetProperty(p => p.Status, to)
                .SetProperty(p => p.RejectionReason, rejectionReason)
                .SetProperty(p => p.DecidedAt, now), ct);

    /// <summary>A decision that did not land: the proposal was decided first, or has gone.</summary>
    private async Task<EditProposalDecisionResult> RefusedAsync(string workItemId, Guid proposalId, CancellationToken ct)
    {
        var current = await ReadAsync(workItemId, proposalId, ct);
        return current is null
            ? NotFound()
            : new EditProposalDecisionResult(EditProposalDecisionOutcome.NotPending, current, null);
    }

    private static EditProposalDecisionResult NotFound() => new(EditProposalDecisionOutcome.NotFound, null, null);

    private async Task<WorkItemEditProposal?> FindAsync(string workItemId, Guid proposalId, CancellationToken ct)
    {
        var key = await WorkItemRows.ResolveKeyAsync(_db, workItemId, ct);
        if (key is null) return null;
        return await _db.WorkItemEditProposals.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == proposalId && p.WorkItemId == key.Value, ct);
    }

    private async Task<WorkItemEditProposalDto?> ReadAsync(string workItemId, Guid proposalId, CancellationToken ct)
    {
        var proposal = await FindAsync(workItemId, proposalId, ct);
        return proposal is null ? null : await ToDtoAsync(proposal, workItemId, ct);
    }

    /// <summary>
    /// For a proposal that changes dependencies: the DependenciesJson the row
    /// must still hold for the approve to apply, and the value it writes — the
    /// snapshot set minus the removals, plus the additions. The expected value is
    /// the row's own when it holds the snapshot's set in another order, so only a
    /// change to the set makes the proposal stale. Both null for any other proposal.
    /// </summary>
    private async Task<(string? Expected, string? Proposed)> DependencyWriteAsync(WorkItemEditProposal proposal, CancellationToken ct)
    {
        if (proposal.SnapshotDependenciesJson is not { } snapshotJson) return (null, null);

        var snapshot = DeserializeIds(snapshotJson);
        var current = await _db.WorkItems.AsNoTracking()
            .Where(w => w.InternalId == proposal.WorkItemId)
            .Select(w => w.DependenciesJson)
            .FirstOrDefaultAsync(ct);
        var expected = current is not null && DeserializeIds(current).ToHashSet().SetEquals(snapshot) ? current : snapshotJson;

        var removals = DeserializeIds(proposal.ProposedRemoveDependenciesJson);
        var result = snapshot.Where(id => !removals.Contains(id)).ToList();
        result.AddRange(DeserializeIds(proposal.ProposedAddDependenciesJson).Where(id => !result.Contains(id)));
        return (expected, WorkItemMapper.SerializeDependencies(result));
    }

    /// <summary>
    /// The fields an applied approve changed, with their new values. The write
    /// only landed because the row still held the snapshot (and, for a
    /// dependency change, <paramref name="expectedDependencies"/>), so those are
    /// the values it replaced.
    /// </summary>
    private static IReadOnlyList<(string Field, string? Value)> AppliedChanges(
        WorkItemEditProposal proposal, string? expectedDependencies, string? proposedDependencies)
    {
        var changes = new List<(string Field, string? Value)>();
        void Compare(string field, string? before, string? after)
        {
            if (before != after) changes.Add((field, after));
        }
        if (proposal.ProposedTitle is { } title)
            Compare(WorkItemHistoryFields.Title, proposal.SnapshotTitle, title);
        if (proposal.ProposedDescription is { } description)
            Compare(WorkItemHistoryFields.Description, proposal.SnapshotDescription, description);
        if (proposal.ProposedTagsJson is { } tags)
            Compare(WorkItemHistoryFields.Tags, proposal.SnapshotTagsJson, tags);
        if (proposal.ProposedBranchNameOverride is { } branch)
            Compare(WorkItemHistoryFields.BranchNameOverride, proposal.SnapshotBranchNameOverride, WorkItemMapper.NormalizeBranchRef(branch));
        if (proposal.ProposedBaseBranchOverride is { } baseBranch)
            Compare(WorkItemHistoryFields.BaseBranchOverride, proposal.SnapshotBaseBranchOverride, WorkItemMapper.NormalizeBranchRef(baseBranch));
        if (ProposedUseExistingBranch(proposal) is { } useExisting)
            Compare(WorkItemHistoryFields.UseExistingBranch,
                WorkItemHistoryFields.Encode(proposal.SnapshotUseExistingBranch), WorkItemHistoryFields.Encode(useExisting));
        if (proposal.ProposedLinkedIssueUrl is { } linkedIssueUrl)
            Compare(WorkItemHistoryFields.LinkedIssueUrl, proposal.SnapshotLinkedIssueUrl, WorkItemMapper.NormalizeIssueUrl(linkedIssueUrl));
        if (proposedDependencies is not null)
            Compare(WorkItemHistoryFields.Dependencies, expectedDependencies, proposedDependencies);
        return changes;
    }

    /// <summary>
    /// What approving the proposal makes the item's flag, or null when it leaves it alone. The flag only means
    /// something beside a branch name, so a proposal that clears the name clears the flag with it.
    /// </summary>
    private static bool? ProposedUseExistingBranch(WorkItemEditProposal proposal)
        => proposal.ProposedBranchNameOverride is { } branch && WorkItemMapper.NormalizeBranchRef(branch) == null
            ? false
            : proposal.ProposedUseExistingBranch;

    private static IReadOnlyList<string> DeserializeIds(string? json)
        => json is null ? [] : WorkItemMapper.DeserializeDependencies(json);

    private async Task<IReadOnlyDictionary<string, string>> DependencyTitlesAsync(
        IReadOnlyList<WorkItemEditProposal> proposals, CancellationToken ct)
    {
        var ids = proposals
            .SelectMany(p => DeserializeIds(p.ProposedAddDependenciesJson).Concat(DeserializeIds(p.ProposedRemoveDependenciesJson)))
            .Distinct()
            .ToList();
        if (ids.Count == 0) return new Dictionary<string, string>();
        return await _db.WorkItems.AsNoTracking()
            .Where(w => ids.Contains(w.Id))
            .ToDictionaryAsync(w => w.Id, w => w.Title, ct);
    }

    private async Task<WorkItemEditProposalDto> ToDtoAsync(WorkItemEditProposal p, string workItemId, CancellationToken ct)
        => ToDto(p, workItemId, await DependencyTitlesAsync([p], ct));

    private static IReadOnlyList<EditProposalDependencyDto>? NamedDependencies(
        string? json, IReadOnlyDictionary<string, string> titles)
        => json is null
            ? null
            : DeserializeIds(json).Select(id => new EditProposalDependencyDto { Id = id, Title = titles.GetValueOrDefault(id) }).ToList();

    private static WorkItemEditProposalDto ToDto(
        WorkItemEditProposal p, string workItemId, IReadOnlyDictionary<string, string> titles) => new()
    {
        Id = p.Id,
        WorkItemId = workItemId,
        Status = p.Status,
        Proposed = new EditProposalFieldsDto
        {
            Title = p.ProposedTitle,
            Description = p.ProposedDescription,
            Tags = p.ProposedTagsJson is null ? null : WorkItemMapper.DeserializeTags(p.ProposedTagsJson),
            BranchNameOverride = p.ProposedBranchNameOverride,
            BaseBranchOverride = p.ProposedBaseBranchOverride,
            LinkedIssueUrl = p.ProposedLinkedIssueUrl,
            UseExistingBranch = p.ProposedUseExistingBranch,
            AddDependencies = NamedDependencies(p.ProposedAddDependenciesJson, titles),
            RemoveDependencies = NamedDependencies(p.ProposedRemoveDependenciesJson, titles),
        },
        Snapshot = new EditProposalFieldsDto
        {
            Title = p.SnapshotTitle,
            Description = p.SnapshotDescription,
            Tags = WorkItemMapper.DeserializeTags(p.SnapshotTagsJson),
            BranchNameOverride = p.SnapshotBranchNameOverride,
            BaseBranchOverride = p.SnapshotBaseBranchOverride,
            LinkedIssueUrl = p.SnapshotLinkedIssueUrl,
            UseExistingBranch = p.SnapshotUseExistingBranch,
            Dependencies = p.SnapshotDependenciesJson is null ? null : DeserializeIds(p.SnapshotDependenciesJson),
        },
        Rationale = p.Rationale,
        CreatedByLoopRunId = p.CreatedByLoopRunId,
        CreatedByChatSessionId = p.CreatedByChatSessionId,
        CreatedByExternalGrantId = p.CreatedByExternalGrantId,
        CreatedByRunNodeId = p.CreatedByRunNodeId,
        ChatReplySequence = p.ChatReplySequence,
        RejectionReason = p.RejectionReason,
        CreatedAt = p.CreatedAt,
        DecidedAt = p.DecidedAt,
    };
}

/// <summary>
/// How many pending proposals each item carries, for the work item reads that
/// show the count. One grouped query for any number of items.
/// </summary>
internal static class PendingEditProposalCounts
{
    public static async Task<IReadOnlyDictionary<int, int>> ReadAsync(
        WorkItemServerDbContext db, IReadOnlyList<int> workItemKeys, CancellationToken ct)
    {
        if (workItemKeys.Count == 0) return new Dictionary<int, int>();
        return await db.WorkItemEditProposals
            .Where(p => workItemKeys.Contains(p.WorkItemId) && p.Status == WorkItemEditProposalStatus.Pending)
            .GroupBy(p => p.WorkItemId)
            .Select(g => new { WorkItemId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.WorkItemId, x => x.Count, ct);
    }
}
