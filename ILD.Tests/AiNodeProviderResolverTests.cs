using ILD.Core.Services.Implementations.Executors;
using ILD.Core.Services.Remote;
using ILD.Data.Entities;

namespace ILD.Tests;

public class AiNodeProviderResolverTests
{
    [Theory]
    [MemberData(nameof(AiNodeProviderResolutionScenarios.Cases), MemberType = typeof(AiNodeProviderResolutionScenarios))]
    public async Task Resolves_the_tag_holder_the_default_or_the_override(
        string nodeConfig, RemoteAiProviderOverrideMode mode, bool overrideTargetSet, string expected)
    {
        using var db = new TestDb();
        var seeded = await AiNodeProviderResolutionScenarios.SeedAsync(db.Providers);
        var tag = NodeConfig.Parse<NodeConfig.Ai>(nodeConfig).AiProviderTag;

        var (provider, error) = await AiNodeProviderResolver.ResolveAsync(
            db.Providers, tag, new AiAgentOverride(mode, overrideTargetSet ? seeded.Bravo.Id : null));

        Assert.Null(error);
        Assert.Equal(expected, provider?.Name);
    }

    [Theory]
    [MemberData(nameof(AiNodeProviderResolutionScenarios.NoDefaultCases), MemberType = typeof(AiNodeProviderResolutionScenarios))]
    public async Task With_no_default_provider_resolves_the_override_or_the_tag_holder(
        string nodeConfig, RemoteAiProviderOverrideMode mode, bool overrideTargetSet, string expected)
    {
        using var db = new TestDb();
        var seeded = await AiNodeProviderResolutionScenarios.SeedAsync(db.Providers, withDefault: false);
        var tag = NodeConfig.Parse<NodeConfig.Ai>(nodeConfig).AiProviderTag;

        var (provider, error) = await AiNodeProviderResolver.ResolveAsync(
            db.Providers, tag, new AiAgentOverride(mode, overrideTargetSet ? seeded.Bravo.Id : null));

        Assert.Null(error);
        Assert.Equal(expected, provider?.Name);
    }

    [Theory]
    [InlineData("Nightly", RemoteAiProviderOverrideMode.None)]
    [InlineData("Nightly", RemoteAiProviderOverrideMode.OverrideAll)]
    [InlineData(null, RemoteAiProviderOverrideMode.None)]
    public async Task With_no_default_provider_and_no_applicable_override_fails_naming_the_tag(
        string? tag, RemoteAiProviderOverrideMode mode)
    {
        using var db = new TestDb();
        await AiNodeProviderResolutionScenarios.SeedAsync(db.Providers, withDefault: false);

        var (provider, error) = await AiNodeProviderResolver.ResolveAsync(db.Providers, tag, new AiAgentOverride(mode, null));

        Assert.Null(provider);
        Assert.NotNull(error);
        Assert.Contains("no default agent", error, StringComparison.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(tag))
            Assert.Contains(tag, error);
    }

    [Theory]
    [InlineData(true, RemoteAiProviderOverrideMode.OverrideDefault, false)]
    [InlineData(false, RemoteAiProviderOverrideMode.OverrideAll, false)]
    [InlineData(true, RemoteAiProviderOverrideMode.OverrideAll, true)]
    public async Task An_applicable_override_naming_no_provider_fails_saying_it_was_deleted(
        bool withDefault, RemoteAiProviderOverrideMode mode, bool nameNotHere)
    {
        using var db = new TestDb();
        await AiNodeProviderResolutionScenarios.SeedAsync(db.Providers, withDefault: withDefault);
        var missing = nameNotHere ? new AiAgentOverride(mode, null, IsMissing: true) : new AiAgentOverride(mode, Guid.NewGuid());

        var (provider, error) = await AiNodeProviderResolver.ResolveAsync(
            db.Providers, "Nightly", missing);

        Assert.Null(provider);
        Assert.NotNull(error);
        Assert.Contains("agent override names a deleted agent", error);
    }
}
