using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;

namespace ILD.Tests;

internal static class AiAgentSeeding
{
    /// <summary>The provider's one agent, sharing its id, as <c>POST /aiproviders</c> makes it.</summary>
    public static AiAgent Agent(this AiProvider provider, bool isDefault = false) => new()
    {
        Id = provider.Id,
        AiProviderId = provider.Id,
        AiProvider = provider,
        Name = provider.Name,
        IsDefault = isDefault,
        CreatedAt = provider.CreatedAt,
    };

    public static AiSlot Slot(this AiProvider provider) => AiSlot.For(provider.Agent());

    public static Task CreateWithAgentAsync(this IProviderStore store, AiProvider provider, IReadOnlyList<string>? tags = null, bool isDefault = false)
        => store.CreateAiProviderAsync(provider, provider.Agent(isDefault), tags);
}
