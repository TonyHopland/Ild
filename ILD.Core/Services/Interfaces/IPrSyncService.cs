using ILD.Data.DTOs;
using Microsoft.Extensions.Logging;
using ILD.Data.Enums;
using ILD.Data.Entities;
namespace ILD.Core.Services.Interfaces;

public interface IPrSyncService
{
    /// <summary>Acts only on a run whose repository is on one of <paramref name="providerIds"/>, the providers the delivery proved itself to.</summary>
    Task HandleWebhookAsync(WebhookPayload payload, IReadOnlyCollection<Guid> providerIds);
    Task<bool> IsPullRequestMergedAsync(string prUrl);
    Task SyncPullRequestCommentsAsync(string workItemId, string prUrl);
    Task RegisterWorkItemPrLinkAsync(string workItemId, string prUrl);
    Task<string?> GetPrUrlForWorkItemAsync(string workItemId);
}
