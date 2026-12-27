using ILD.Data.Entities;
using ILD.Data.Enums;

namespace ILD.Data.Stores.Interfaces;

public interface IProviderStore
{
    Task<AiProvider?> GetAiProviderByIdAsync(Guid id);
    Task<IReadOnlyList<AiProvider>> GetAllAiProvidersAsync();
    /// <summary>The agent with its provider and tags, as the other agent reads return it.</summary>
    Task<AiAgent?> GetAiAgentByIdAsync(Guid id);
    /// <summary>The agent as the database holds it now, never a copy loaded earlier. Not for saving back.</summary>
    Task<AiAgent?> ReadAiAgentAsync(Guid id);
    Task<AiAgent?> GetDefaultAiAgentAsync();
    Task<AiAgent?> GetAiAgentByTagAsync(string tag);
    Task<IReadOnlyList<AiAgent>> GetAiAgentsOfProviderAsync(Guid providerId);
    /// <summary>Saves a new provider and its first agent together.</summary>
    Task CreateAiProviderAsync(AiProvider provider, AiAgent agent, IReadOnlyList<string>? tags = null);
    Task UpdateAiProviderAsync(AiProvider provider);
    /// <param name="tags">
    /// The agent's tags, trimmed and without case-duplicates; a tag another
    /// agent holds moves to this one. Null leaves the tags as they are.
    /// </param>
    Task CreateAiAgentAsync(AiAgent agent, IReadOnlyList<string>? tags = null);
    /// <inheritdoc cref="CreateAiAgentAsync"/>
    Task UpdateAiAgentAsync(AiAgent agent, IReadOnlyList<string>? tags = null, bool makeDefault = false);
    Task DeleteAiProviderAsync(AiProvider provider);
    Task<RemoteProvider?> GetRemoteProviderByIdAsync(Guid id);
    Task<IReadOnlyList<RemoteProvider>> GetAllRemoteProvidersAsync();
    Task CreateRemoteProviderAsync(RemoteProvider provider);
    Task UpdateRemoteProviderAsync(RemoteProvider provider);
    Task DeleteRemoteProviderAsync(RemoteProvider provider);
    Task<Repository?> GetRepositoryByIdAsync(Guid id);
    Task<IReadOnlyList<Repository>> GetAllRepositoriesAsync();
    Task CreateRepositoryAsync(Repository repository);
    Task UpdateRepositoryAsync(Repository repository);
    Task DeleteRepositoryAsync(Repository repository);
}
