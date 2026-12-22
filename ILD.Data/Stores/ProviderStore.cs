using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace ILD.Data.Stores;

public class ProviderStore : IProviderStore
{
    private readonly AppDbContext _db;

    public ProviderStore(AppDbContext db)
    {
        _db = db;
    }

    public async Task<AiProvider?> GetAiProviderByIdAsync(Guid id)
        => await _db.AiProviders.FirstOrDefaultAsync(p => p.Id == id);

    public async Task<IReadOnlyList<AiProvider>> GetAllAiProvidersAsync()
        => await _db.AiProviders.ToListAsync();

    private IQueryable<AiAgent> Agents => _db.AiAgents.Include(a => a.AiProvider).Include(a => a.Tags);

    public async Task<AiAgent?> GetAiAgentByIdAsync(Guid id)
        => await Agents.FirstOrDefaultAsync(a => a.Id == id);

    public async Task<AiAgent?> GetDefaultAiAgentAsync()
        => await Agents.FirstOrDefaultAsync(a => a.IsDefault);

    public async Task<AiAgent?> GetAiAgentByTagAsync(string tag)
    {
        var normalized = AiAgentTag.Normalize(tag);
        return await Agents.FirstOrDefaultAsync(a => a.Tags.Any(t => t.NormalizedName == normalized));
    }

    public async Task<IReadOnlyList<AiAgent>> GetAiAgentsOfProviderAsync(Guid providerId)
        => await Agents.Where(a => a.AiProviderId == providerId).OrderBy(a => a.Name).ThenBy(a => a.Id).ToListAsync();

    public Task CreateAiProviderAsync(AiProvider provider, AiAgent agent, IReadOnlyList<string>? tags = null)
        => SaveAsync(() =>
        {
            _db.AiProviders.Add(provider);
            _db.AiAgents.Add(agent);
        }, agent, tags);

    public Task UpdateAiProviderAsync(AiProvider provider, AiAgent? agent = null, IReadOnlyList<string>? tags = null)
        => SaveAsync(() =>
        {
            // Only these two rows: marking the agent's loaded tag rows modified too would
            // fail the save when a concurrent save has moved one of them away.
            _db.Entry(provider).State = EntityState.Modified;
            if (agent is not null) StageAgent(agent);
        }, agent, tags);

    public Task CreateAiAgentAsync(AiAgent agent, IReadOnlyList<string>? tags = null)
        => SaveAsync(() => _db.AiAgents.Add(agent), agent, tags);

    public Task UpdateAiAgentAsync(AiAgent agent, IReadOnlyList<string>? tags = null)
        => SaveAsync(() => StageAgent(agent), agent, tags);

    // The mark is only ever written to set it: a save holding an old "not default" must
    // not take it off an agent another save has just made the default.
    private void StageAgent(AiAgent agent)
    {
        var entry = _db.Entry(agent);
        entry.State = EntityState.Modified;
        if (!agent.IsDefault) entry.Property(a => a.IsDefault).IsModified = false;
    }

    /// <summary>
    /// Saves in one transaction with the moves that keep a single default agent and a
    /// single holder per tag, so a failed save leaves the other agents' default mark
    /// and tags where they were.
    /// </summary>
    private async Task SaveAsync(Action stage, AiAgent? agent, IReadOnlyList<string>? tags)
    {
        await using var tx = await _db.Database.BeginTransactionAsync();
        if (agent is { IsDefault: true })
        {
            await _db.AiAgents
                .Where(a => a.IsDefault && a.Id != agent.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.IsDefault, false));
        }
        stage();
        if (agent is not null && tags is not null)
            await StageTagsAsync(agent, tags);
        await _db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    private async Task StageTagsAsync(AiAgent agent, IReadOnlyList<string> tags)
    {
        var wanted = tags.ToDictionary(AiAgentTag.Normalize, t => t, StringComparer.Ordinal);
        var wantedNames = wanted.Keys.ToList();
        await _db.AiAgentTags
            .Where(t => t.AiAgentId != agent.Id && wantedNames.Contains(t.NormalizedName))
            .ExecuteDeleteAsync();

        var own = await _db.AiAgentTags.Where(t => t.AiAgentId == agent.Id).ToListAsync();
        foreach (var tag in own)
        {
            if (wanted.Remove(tag.NormalizedName, out var spelling))
            {
                tag.Name = spelling;
            }
            else
            {
                agent.Tags.Remove(tag);
                _db.AiAgentTags.Remove(tag);
            }
        }
        foreach (var (normalized, name) in wanted)
        {
            _db.AiAgentTags.Add(new AiAgentTag
            {
                Id = Guid.NewGuid(),
                AiAgentId = agent.Id,
                Name = name,
                NormalizedName = normalized,
                CreatedAt = DateTime.UtcNow,
            });
        }
    }

    public async Task DeleteAiProviderAsync(AiProvider provider)
    {
        _db.AiProviders.Remove(provider);
        await _db.SaveChangesAsync();
    }

    public async Task<RemoteProvider?> GetRemoteProviderByIdAsync(Guid id)
        => await _db.RemoteProviders.FindAsync(id).AsTask();

    public async Task<IReadOnlyList<RemoteProvider>> GetAllRemoteProvidersAsync()
        => await _db.RemoteProviders.ToListAsync();

    public async Task CreateRemoteProviderAsync(RemoteProvider provider)
    {
        _db.RemoteProviders.Add(provider);
        await _db.SaveChangesAsync();
    }

    public async Task UpdateRemoteProviderAsync(RemoteProvider provider)
    {
        _db.RemoteProviders.Update(provider);
        await _db.SaveChangesAsync();
    }

    public async Task DeleteRemoteProviderAsync(RemoteProvider provider)
    {
        _db.RemoteProviders.Remove(provider);
        await _db.SaveChangesAsync();
    }

    public async Task<Repository?> GetRepositoryByIdAsync(Guid id)
        => await _db.Repositories.FindAsync(id).AsTask();

    public async Task<IReadOnlyList<Repository>> GetAllRepositoriesAsync()
        => await _db.Repositories.ToListAsync();

    public async Task CreateRepositoryAsync(Repository repository)
    {
        _db.Repositories.Add(repository);
        await _db.SaveChangesAsync();
    }

    public async Task UpdateRepositoryAsync(Repository repository)
    {
        _db.Repositories.Update(repository);
        await _db.SaveChangesAsync();
    }

    public async Task DeleteRepositoryAsync(Repository repository)
    {
        _db.Repositories.Remove(repository);
        await _db.SaveChangesAsync();
    }
}
