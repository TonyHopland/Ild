using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;

namespace ILD.Tests;

/// <summary>
/// AI node provider-resolution cases. The full tables prove the rule on
/// AiNodeProviderResolver; the wiring tables run through both AINodeExecutor
/// (which provider it runs on) and RemoteWorkItemCoordinator (which provider its
/// resume gate peeks), so the two cannot drift apart and strand or flap a run.
///
/// Providers: Alpha holds tag "QA", Dflt is the default, Bravo is the work
/// item's override target. In a node config, {Alpha}/{Dflt}/{Missing} stand
/// for Alpha's id, the default's id and an id no provider has.
/// </summary>
public static class AiNodeProviderResolutionScenarios
{
    public const string Alpha = "Alpha";
    public const string Dflt = "Dflt";
    public const string Bravo = "Bravo";

    public static TheoryData<string, RemoteAiProviderOverrideMode, bool, string> Cases => new()
    {
        { @"{""aiProviderTag"":""qa""}", RemoteAiProviderOverrideMode.None, true, Alpha },
        { @"{""aiProviderTag"":""  QA  ""}", RemoteAiProviderOverrideMode.None, true, Alpha },
        { @"{""aiProviderTag"":""Nobody""}", RemoteAiProviderOverrideMode.None, true, Dflt },
        { @"{""aiProviderTag"":""   ""}", RemoteAiProviderOverrideMode.None, true, Dflt },
        { @"{}", RemoteAiProviderOverrideMode.None, true, Dflt },
        { @"{""aiProviderTag"":""QA""}", RemoteAiProviderOverrideMode.OverrideAll, true, Bravo },
        // OverrideDefault leaves a node alone only when its tag matched a provider.
        { @"{""aiProviderTag"":""QA""}", RemoteAiProviderOverrideMode.OverrideDefault, true, Alpha },
        { @"{""aiProviderTag"":""Nobody""}", RemoteAiProviderOverrideMode.OverrideDefault, true, Bravo },
        { @"{}", RemoteAiProviderOverrideMode.OverrideDefault, true, Bravo },
        // An override mode without a target is a no-op.
        { @"{""aiProviderTag"":""QA""}", RemoteAiProviderOverrideMode.OverrideAll, false, Alpha },
        { @"{}", RemoteAiProviderOverrideMode.OverrideAll, false, Dflt },
    };

    /// <summary>
    /// Cases seeded with <c>withDefault: false</c>, so no provider is the
    /// default: an override that applies must still win, and OverrideDefault
    /// counts an unset or unmatched tag as falling back to the missing default.
    /// </summary>
    public static TheoryData<string, RemoteAiProviderOverrideMode, bool, string> NoDefaultCases => new()
    {
        { @"{}", RemoteAiProviderOverrideMode.OverrideAll, true, Bravo },
        { @"{""aiProviderTag"":""QA""}", RemoteAiProviderOverrideMode.OverrideAll, true, Bravo },
        { @"{""aiProviderTag"":""Nobody""}", RemoteAiProviderOverrideMode.OverrideDefault, true, Bravo },
        { @"{}", RemoteAiProviderOverrideMode.OverrideDefault, true, Bravo },
        { @"{""aiProviderTag"":""QA""}", RemoteAiProviderOverrideMode.OverrideDefault, true, Alpha },
        { @"{""aiProviderTag"":""QA""}", RemoteAiProviderOverrideMode.None, true, Alpha },
    };

    /// <summary>What the callers of the resolver hand it: the node's tag and the work item's override.</summary>
    public static TheoryData<string, RemoteAiProviderOverrideMode, bool, string> WiringCases => new()
    {
        { @"{""aiProviderTag"":""qa""}", RemoteAiProviderOverrideMode.None, true, Alpha },
        // The legacy per-node provider id is ignored.
        { @"{""aiProviderId"":""{Alpha}""}", RemoteAiProviderOverrideMode.None, true, Dflt },
        { @"{""aiProviderTag"":""QA""}", RemoteAiProviderOverrideMode.OverrideAll, true, Bravo },
        { @"{""aiProviderTag"":""QA""}", RemoteAiProviderOverrideMode.OverrideDefault, true, Alpha },
        { @"{}", RemoteAiProviderOverrideMode.OverrideDefault, true, Bravo },
        { @"{}", RemoteAiProviderOverrideMode.OverrideAll, false, Dflt },
    };

    public static TheoryData<string, RemoteAiProviderOverrideMode, bool, string> NoDefaultWiringCases => new()
    {
        { @"{}", RemoteAiProviderOverrideMode.OverrideAll, true, Bravo },
        { @"{""aiProviderTag"":""QA""}", RemoteAiProviderOverrideMode.OverrideDefault, true, Alpha },
    };

    /// <summary>
    /// The default agent and a sibling under one provider: each limit, how many launches
    /// of each agent are already running, and whether the default agent's next one waits.
    /// </summary>
    public static TheoryData<int, int?, int, int, bool> LimitCases => new()
    {
        // Agents that together reach the provider's limit wait.
        { 2, null, 1, 1, true },
        { 2, null, 2, 0, true },
        { 2, null, 1, 0, false },
        // The default agent shares its provider's id and must not count twice against it.
        { 2, null, 0, 1, false },
        // An agent at its own limit waits while a sibling runs.
        { 0, 1, 0, 1, true },
        { 3, 1, 1, 1, true },
        { 0, 1, 5, 0, false },
        { 3, 1, 2, 0, false },
    };

    public static async Task<AiProviderConcurrencyTracker> SeedLimitsAsync(
        IProviderStore store, int providerLimit, int? agentLimit, int siblingRunning, int ownRunning)
    {
        var provider = new AiProvider { Id = Guid.NewGuid(), Name = "Shared", Type = "stub", Model = "m", Parallelism = providerLimit };
        var own = provider.Agent(isDefault: true);
        own.Parallelism = agentLimit;
        await store.CreateAiProviderAsync(provider, own);
        var sibling = new AiAgent { Id = Guid.NewGuid(), AiProviderId = provider.Id, AiProvider = provider, Name = "Sibling" };
        await store.CreateAiAgentAsync(sibling);

        var tracker = new AiProviderConcurrencyTracker();
        for (var i = 0; i < siblingRunning; i++) Assert.True(tracker.TryEnter(AiSlot.For(sibling)));
        for (var i = 0; i < ownRunning; i++) Assert.True(tracker.TryEnter(AiSlot.For(own)));
        return tracker;
    }

    public sealed record Seeded(AiProvider Alpha, AiProvider Dflt, AiProvider Bravo)
    {
        public IReadOnlyList<AiProvider> All => [Alpha, Dflt, Bravo];

        public AiProvider ByName(string name) => All.Single(p => p.Name == name);

        public string Expand(string nodeConfig) => nodeConfig
            .Replace("{Alpha}", Alpha.Id.ToString())
            .Replace("{Dflt}", Dflt.Id.ToString())
            .Replace("{Missing}", Guid.NewGuid().ToString());
    }

    /// <summary>
    /// Seeds the three providers, each with one concurrency slot. With
    /// <paramref name="withDefault"/> false, Dflt exists but is not the default.
    /// </summary>
    public static async Task<Seeded> SeedAsync(IProviderStore store, string providerType = "stub", bool withDefault = true)
    {
        AiProvider Make(string name) => new()
        {
            Id = Guid.NewGuid(),
            Name = name,
            Type = providerType,
            Model = "m",
            Parallelism = 1,
            CreatedAt = DateTime.UtcNow,
        };

        var alpha = Make(Alpha);
        var dflt = Make(Dflt);
        var bravo = Make(Bravo);
        await store.CreateWithAgentAsync(alpha, ["QA"]);
        await store.CreateWithAgentAsync(dflt, isDefault: withDefault);
        await store.CreateWithAgentAsync(bravo);
        return new Seeded(alpha, dflt, bravo);
    }
}
