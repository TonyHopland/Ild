using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations;

/// <inheritdoc cref="IPreviewDataService"/>
public sealed class PreviewDataService(PreviewDataClaims claims, IConfiguration config, ILogger<PreviewDataService> logger) : IPreviewDataService
{
    public async Task<PreviewDataDeletion> DeleteAsync(Guid repositoryId)
    {
        if (!claims.TryBeginReset(repositoryId, out var refusal))
            return new PreviewDataDeletion(PreviewDataDeletionOutcome.Refused, refusal);

        try
        {
            if (await new PreviewDataStore(PreviewVolumes.Root(config), logger).ResetAsync(repositoryId))
                return new PreviewDataDeletion(PreviewDataDeletionOutcome.Deleted);

            logger.LogWarning("Could not fully delete the preview data of repository {RepositoryId}", repositoryId);
            return new PreviewDataDeletion(PreviewDataDeletionOutcome.Failed, "The preview data could not be fully deleted.");
        }
        finally
        {
            claims.EndReset(repositoryId);
        }
    }
}
