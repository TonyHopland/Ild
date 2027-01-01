using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts;
using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace ILD.Core.Services.Implementations;

/// <summary>The commit identity a person saved for a repository's runs.</summary>
public static class SavedCommitIdentity
{
    /// <summary>The one of the repository's remote provider, else the one in Settings; null when neither has one.</summary>
    public static async Task<CommitIdentity?> ForRepositoryAsync(IServiceScopeFactory scopes, Guid repositoryId, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var provider = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Repositories.AsNoTracking()
            .Where(r => r.Id == repositoryId)
            .Select(r => new { r.RemoteProvider!.CommitName, r.RemoteProvider.CommitEmail })
            .FirstOrDefaultAsync(ct);
        if (provider is { CommitName: { } name, CommitEmail: { } email }) return new CommitIdentity(name, email);

        var saved = await scope.ServiceProvider.GetRequiredService<IAppSettingStore>().GetByKeyAsync(AppSettingKeys.CommitIdentity, ct);
        return CommitIdentity.Parse(saved?.Value);
    }
}
