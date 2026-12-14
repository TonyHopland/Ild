using System.Security.Cryptography;
using ILD.Core.Services.Interfaces;
using ILD.Data;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Security;
using Microsoft.EntityFrameworkCore;

namespace ILD.Core.Services.Implementations;

public sealed class ExternalAgentGrantService(AppDbContext db, IWorkItemManager? workItems = null) : IExternalAgentGrantService
{
    public const string TokenPrefix = "ildg_";

    private static readonly TimeSpan EndedGrantRetention = TimeSpan.FromDays(7);
    private static readonly TimeSpan ActivityRetention = TimeSpan.FromDays(30);

    public async Task<IssuedExternalAgentGrant> CreateAsync(
        string name, TimeSpan lifetime, ActorPermissions permissions, string createdBy, CancellationToken ct = default)
    {
        if (IExternalAgentGrantService.ValidateLifetime(lifetime) is { } problem)
            throw new ArgumentOutOfRangeException(nameof(lifetime), problem);
        var trimmed = name.Trim();
        if (trimmed.Length == 0)
            throw new ArgumentException("A grant needs a name.", nameof(name));
        if (trimmed.Length > IExternalAgentGrantService.MaxNameLength)
            throw new ArgumentException($"A name may be at most {IExternalAgentGrantService.MaxNameLength} characters.", nameof(name));

        var token = NewToken();
        var now = DateTime.UtcNow;
        var grant = new ExternalAgentGrant
        {
            Id = Guid.NewGuid(),
            Name = trimmed,
            TokenHash = SessionTokenHasher.Hash(token),
            CreatedBy = createdBy,
            CreatedAt = now,
            ExpiresAt = now + lifetime,
            Permissions = permissions.Copy(),
        };
        db.ExternalAgentGrants.Add(grant);
        await db.SaveChangesAsync(ct);

        var activityCutoff = now - ActivityRetention;
        await db.ExternalAgentGrantActivities.Where(a => a.At < activityCutoff).ExecuteDeleteAsync(ct);
        return new IssuedExternalAgentGrant(grant, token);
    }

    public async Task<IssuedExternalAgentGrant?> RenewAsync(
        Guid id, TimeSpan lifetime, ActorPermissions? permissions, string? newName, string renewedBy, CancellationToken ct = default)
    {
        if (IExternalAgentGrantService.ValidateLifetime(lifetime) is { } problem)
            throw new ArgumentOutOfRangeException(nameof(lifetime), problem);
        var trimmed = newName?.Trim();
        if (trimmed is { Length: > IExternalAgentGrantService.MaxNameLength })
            throw new ArgumentException($"A name may be at most {IExternalAgentGrantService.MaxNameLength} characters.", nameof(newName));

        var grant = await db.ExternalAgentGrants.FirstOrDefaultAsync(g => g.Id == id, ct);
        if (grant is null)
            return null;

        var now = DateTime.UtcNow;
        var previous = IExternalAgentGrantService.StatusOf(grant, now);
        var token = NewToken();
        if (!string.IsNullOrEmpty(trimmed))
            grant.Name = trimmed;
        grant.TokenHash = SessionTokenHasher.Hash(token);
        grant.ExpiresAt = now + lifetime;
        var changes = permissions is null ? [] : ActorPermissionChanges.Between(grant.Permissions, permissions);
        if (permissions is not null)
            grant.Permissions.CopyFrom(permissions);
        grant.RevokedAt = null;

        var summary = $"renewed by {renewedBy}: expires {grant.ExpiresAt:O}"
            + (previous == ExternalAgentGrantStatus.Active ? "" : $", reactivated from {previous.ToString().ToLowerInvariant()}")
            + (changes.Count == 0 ? "" : $", permissions: {string.Join("; ", changes.Select(c => $"{c.Setting} {c.OldValue} -> {c.NewValue}"))}");
        db.ExternalAgentGrantActivities.Add(new ExternalAgentGrantActivity
        {
            Id = Guid.NewGuid(),
            GrantId = id,
            At = now,
            Method = "RENEW",
            Path = Truncate(summary, 512),
            StatusCode = 200,
        });
        await db.SaveChangesAsync(ct);
        return new IssuedExternalAgentGrant(grant, token);
    }

    private static string NewToken()
        => TokenPrefix + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');

    public async Task<ExternalAgentGrantIdentity?> AuthenticateAsync(string token, CancellationToken ct = default)
    {
        var hash = SessionTokenHasher.Hash(token);
        var now = DateTime.UtcNow;
        return await db.ExternalAgentGrants.AsNoTracking()
            .Where(g => g.TokenHash == hash && g.RevokedAt == null && g.ExpiresAt > now)
            .Select(g => new ExternalAgentGrantIdentity(g.Id, g.Name))
            .FirstOrDefaultAsync(ct);
    }

    public async Task<IReadOnlyList<ExternalAgentGrant>> ListAsync(CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var cutoff = now - EndedGrantRetention;
        return await db.ExternalAgentGrants.AsNoTracking()
            .Where(g => g.ExpiresAt > cutoff && (g.RevokedAt == null || g.RevokedAt > cutoff))
            .OrderByDescending(g => g.CreatedAt)
            .ToListAsync(ct);
    }

    public Task<ExternalAgentGrant?> GetAsync(Guid id, CancellationToken ct = default)
        => db.ExternalAgentGrants.AsNoTracking().FirstOrDefaultAsync(g => g.Id == id, ct);

    public async Task<ActorPermissionsView?> GetPermissionsAsync(Guid id, CancellationToken ct = default)
        => await db.ExternalAgentGrants.AsNoTracking().Where(g => g.Id == id).Select(g => g.Permissions).FirstOrDefaultAsync(ct) is { } permissions
            ? new ActorPermissionsView(permissions, await ActorSelectedLists.IdsAsync(db, ActorKey.Grant(id), ct))
            : null;

    public async Task<ActorPermissionsView?> ChangePermissionsAsync(
        Guid id, ActorPermissionsPatch patch, IReadOnlyList<string>? addWorkItemIds, IReadOnlyList<string>? removeWorkItemIds,
        string changedBy, CancellationToken ct = default)
    {
        if (!patch.IsDefined())
            throw new InvalidOperationException("Unknown permission state or scope.");
        var add = await ActorSelectedLists.ValidIdsAsync(workItems, addWorkItemIds);
        var remove = ActorSelectedLists.Clean(removeWorkItemIds);

        // One transaction, so a change is never applied without its audit entry. The row is read inside it, so the patch is
        // applied to what is stored now, and only the columns it changes are written.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var before = await db.ExternalAgentGrants.AsNoTracking().Where(g => g.Id == id).Select(g => g.Permissions).FirstOrDefaultAsync(ct);
        if (before is null)
            return null;

        var after = patch.AppliedTo(before);
        var now = DateTime.UtcNow;
        var changes = ActorPermissionChanges.Between(before, after).Select(c => $"{c.Setting} {c.OldValue} -> {c.NewValue}").ToList();
        if (changes.Count > 0)
            await db.ExternalAgentGrants.Where(g => g.Id == id).ExecuteUpdateAsync(s =>
            {
                if (after.ActOnWorkItems != before.ActOnWorkItems) s.SetProperty(g => g.Permissions.ActOnWorkItems, after.ActOnWorkItems);
                if (after.CreateWorkItems != before.CreateWorkItems) s.SetProperty(g => g.Permissions.CreateWorkItems, after.CreateWorkItems);
                if (after.ControlRuns != before.ControlRuns) s.SetProperty(g => g.Permissions.ControlRuns, after.ControlRuns);
                if (after.AnswerRuns != before.AnswerRuns) s.SetProperty(g => g.Permissions.AnswerRuns, after.AnswerRuns);
                if (after.ChangeGlobalVariables != before.ChangeGlobalVariables) s.SetProperty(g => g.Permissions.ChangeGlobalVariables, after.ChangeGlobalVariables);
                if (after.ChangeLoopTemplates != before.ChangeLoopTemplates) s.SetProperty(g => g.Permissions.ChangeLoopTemplates, after.ChangeLoopTemplates);
                if (after.Scope != before.Scope) s.SetProperty(g => g.Permissions.Scope, after.Scope);
            }, ct);
        if (add.Count > 0 || remove.Count > 0)
        {
            var (list, added, removed) = await ActorSelectedLists.ChangeAsync(db, ActorKey.Grant(id), add, remove, now, ct);
            if (added.Count > 0 || removed.Count > 0)
                changes.Add($"Selected list {ListName(list)} -> {ListName(list.Except(removed).Concat(added))}");
        }
        if (changes.Count > 0)
        {
            db.ExternalAgentGrantActivities.Add(new ExternalAgentGrantActivity
            {
                Id = Guid.NewGuid(),
                GrantId = id,
                At = now,
                Method = "PERMISSIONS",
                Path = Truncate($"changed by {changedBy}: {string.Join("; ", changes)}", 512),
                StatusCode = 200,
            });
            await db.SaveChangesAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return new ActorPermissionsView(after, await ActorSelectedLists.IdsAsync(db, ActorKey.Grant(id), ct));
    }

    public async Task<bool> RevokeAsync(Guid id, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        return await db.ExternalAgentGrants
            .Where(g => g.Id == id && g.RevokedAt == null && g.ExpiresAt > now)
            .ExecuteUpdateAsync(s => s.SetProperty(g => g.RevokedAt, now), ct) > 0;
    }

    public async Task<int> RevokeAllAsync(CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        return await db.ExternalAgentGrants
            .Where(g => g.RevokedAt == null && g.ExpiresAt > now)
            .ExecuteUpdateAsync(s => s.SetProperty(g => g.RevokedAt, now), ct);
    }

    public async Task RecordActivityAsync(
        Guid grantId, string method, string path, int statusCode, string? from, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        db.ExternalAgentGrantActivities.Add(new ExternalAgentGrantActivity
        {
            Id = Guid.NewGuid(),
            GrantId = grantId,
            At = now,
            Method = Truncate(method, 16),
            Path = Truncate(path, 512),
            StatusCode = statusCode,
            From = from is null ? null : Truncate(from, 64),
        });
        await db.SaveChangesAsync(ct);

        var grants = db.ExternalAgentGrants.Where(g => g.Id == grantId);
        if (from is null)
            await grants.ExecuteUpdateAsync(s => s.SetProperty(g => g.LastUsedAt, now), ct);
        else
            await grants.ExecuteUpdateAsync(s => s.SetProperty(g => g.LastUsedAt, now).SetProperty(g => g.LastUsedFrom, Truncate(from, 64)), ct);

    }

    public async Task<IReadOnlyList<ExternalAgentGrantActivity>> ListActivityAsync(Guid grantId, int take, CancellationToken ct = default)
        => await db.ExternalAgentGrantActivities.AsNoTracking()
            .Where(a => a.GrantId == grantId)
            .OrderByDescending(a => a.At)
            .Take(take)
            .ToListAsync(ct);

    private static string ListName(IEnumerable<string> items)
        => items.ToList() is { Count: > 0 } list ? string.Join(", ", list) : "none";

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];
}
