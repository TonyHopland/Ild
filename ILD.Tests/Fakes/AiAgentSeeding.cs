using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Moq;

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

    /// <summary>
    /// Makes <paramref name="agent"/> the default. A launch reads its agent again under a lease,
    /// so that read has to find the same one, or the agent counts as deleted.
    /// </summary>
    public static void SetupDefaultAgent(this Mock<IProviderStore> store, AiAgent agent)
    {
        store.Setup(s => s.GetDefaultAiAgentAsync()).ReturnsAsync(agent);
        store.Setup(s => s.ReadAiAgentAsync(agent.Id)).ReturnsAsync(agent);
    }

    /// <summary>What an AI node needs to launch an agent: the provider store, and the leases.</summary>
    public static IServiceCollection AddAgentLaunch(this IServiceCollection services, IProviderStore store)
        => services.AddSingleton(store).AddSingleton<IAiUsageLeases, AiUsageLeases>();

    public static AiSlot Slot(this AiProvider provider) => AiSlot.For(provider.Agent());

    public static Task CreateWithAgentAsync(this IProviderStore store, AiProvider provider, IReadOnlyList<string>? tags = null, bool isDefault = false)
        => store.CreateAiProviderAsync(provider, provider.Agent(isDefault), tags);

    /// <summary>A second agent under the provider, sharing neither its id nor its name.</summary>
    public static async Task<AiAgent> CreateSiblingAsync(this IProviderStore store, AiProvider provider, string name, string model, params string[] tags)
    {
        var agent = new AiAgent { Id = Guid.NewGuid(), AiProviderId = provider.Id, Name = name, CreatedAt = DateTime.UtcNow,
            Settings = string.IsNullOrEmpty(model) ? null : new System.Text.Json.Nodes.JsonObject { ["model"] = model }.ToJsonString(),
        };
        await store.CreateAiAgentAsync(agent, tags);
        return agent;
    }
}
