namespace ILD.Core.Services.Interfaces;

/// <summary>A link change that was refused: the message says why and is safe to show a person or an agent.</summary>
public sealed class IssueLinkRefusedException(string message) : InvalidOperationException(message);

/// <param name="Url">The work item's link after the call; null when it has none.</param>
/// <param name="Changed">Whether the call changed the link.</param>
public sealed record IssueLinkResult(string? Url, bool Changed, string? Error)
{
    public bool Ok => Error is null;
}

/// <summary>
/// The rules of the link between a work item and an issue (ADR-0046): it is validated against the provider of
/// the work item's repository wherever it is set, written under a per-work-item lock, and a change to it
/// makes the work item's pending issue comment proposals stale.
/// </summary>
public interface IIssueLinkService
{
    Task<string?> GetAsync(string workItemId, CancellationToken ct = default);

    Task<IssueUrlCheck> ValidateAsync(Guid? repositoryId, string url, CancellationToken ct = default);

    /// <summary>Holds the work item's link lock until disposed, for a change that must read and write the link as one.</summary>
    Task<IDisposable> LockAsync(string workItemId, CancellationToken ct = default);

    /// <summary>Link the work item to <paramref name="url"/>, or unlink it when that is null or blank.</summary>
    Task<IssueLinkResult> SetAsync(string workItemId, Guid? repositoryId, string? url, string updatedBy, CancellationToken ct = default);

    /// <summary><see cref="SetAsync"/> for a caller already holding <see cref="LockAsync"/>.</summary>
    Task<IssueLinkResult> SetLockedAsync(string workItemId, Guid? repositoryId, string? url, string updatedBy, CancellationToken ct = default);

    /// <summary>Drop everything kept for a work item that no longer exists.</summary>
    Task ForgetAsync(string workItemId, CancellationToken ct = default);
}
