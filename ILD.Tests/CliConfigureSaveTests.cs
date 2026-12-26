using System.Text.Json.Nodes;
using ILD.Api.Controllers;
using ILD.Api.Services;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Core.Services.Implementations.CliConfigure;
using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ILD.Tests;

public sealed class CliConfigureSaveTests : IDisposable
{
    private const string ProviderSettings = """{"model":"sonnet","mcpServers":{"shared":{"command":"npx"},"old":{"command":"npx"}}}""";

    private readonly TestDb _db = new();
    private readonly CliReviewStore _reviews = new();

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private AiAgentsController Agents(IProviderStore? store = null)
    {
        _db.Context.ChangeTracker.Clear();
        var registry = new Mock<IAgentAdapterRegistry>().Object.WithDeclaredTraits();
        return new(registry, _db.Context, store ?? _db.Providers, new AiUsageLeases(), Moq.Mock.Of<ILD.Core.Services.Interfaces.ILocalNameChanges>());
    }

    private async Task<(AiProvider Provider, AiAgent Agent)> SeedAsync()
    {
        var provider = new AiProvider { Id = Guid.NewGuid(), Name = "Claude", Type = "claude-code", Settings = ProviderSettings };
        var agent = new AiAgent { Id = Guid.NewGuid(), AiProviderId = provider.Id, Name = "Reviewer", IsDefault = true };
        _db.Context.Add(provider);
        _db.Context.Add(agent);
        await _db.Context.SaveChangesAsync(Ct);
        return (provider, agent);
    }

    // What a terminal leaves that opened on these settings and changed them as the patch says.
    private CliReview Held(CliTarget target, string opened, string patch)
    {
        var after = JsonNode.Parse(opened)!.AsObject();
        AiAgentSettings.MergePatch(after, JsonNode.Parse(patch)!.AsObject());
        var changes = new CliChanges("claude-code", JsonNode.Parse(opened)!.AsObject(), after, []);
        var review = new CliReview(Guid.NewGuid(), changes, new SettingsAtOpen(JsonNode.Parse(opened)!.AsObject()), []);
        _reviews.Complete(target, _reviews.Begin(target), review);
        return review;
    }

    private const string Change = """{"model":"opus","neverHeardOf":true,"mcpServers":{"mine":{"command":"npx"},"old":null}}""";

    private CliReview HeldForAgent(AiProvider provider, AiAgent agent, string patch = Change)
        => Held(new CliTarget(true, agent.Id), AiAgentSettings.MergedSettings(provider, agent).ToJsonString(), patch);

    private CliReview HeldForProvider(AiProvider provider, string patch = Change)
        => Held(new CliTarget(false, provider.Id), provider.Settings!, patch);

    private async Task<(AiProvider Provider, AiAgent Agent)> StoredAsync()
    {
        _db.Context.ChangeTracker.Clear();
        return (await _db.Context.AiProviders.SingleAsync(Ct), await _db.Context.AiAgents.SingleAsync(Ct));
    }

    [Fact]
    public async Task An_agent_saves_only_what_differs_and_leaves_its_provider_alone()
    {
        var (provider, agent) = await SeedAsync();
        var review = HeldForAgent(provider, agent);

        Assert.IsType<OkObjectResult>(await Agents().SaveReview(agent.Id, review.Id, _reviews));

        var (storedProvider, stored) = await StoredAsync();
        AssertJson(Change, stored.Settings);
        Assert.Equal(ProviderSettings, storedProvider.Settings);
    }

    [Fact]
    public async Task A_model_equal_to_the_providers_stays_inherited()
    {
        var (provider, agent) = await SeedAsync();
        agent.Settings = """{"model":"haiku"}""";
        await _db.Context.SaveChangesAsync(Ct);
        var review = HeldForAgent(provider, agent, """{"model":"sonnet"}""");

        Assert.IsType<OkObjectResult>(await Agents().SaveReview(agent.Id, review.Id, _reviews));

        Assert.Null((await StoredAsync()).Agent.Settings);
    }

    private static void AssertJson(string expected, string? actual)
        => Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), JsonNode.Parse(actual!)), actual);

    private AiProvidersController Providers(IProviderStore? store = null)
    {
        _db.Context.ChangeTracker.Clear();
        var registry = new Mock<IAgentAdapterRegistry>().Object.WithDeclaredTraits();
        Mock.Get(registry).Setup(r => r.GetAllSupportedProviderTypes()).Returns(["claude-code"]);
        return new(
            registry, _db.Context, store ?? _db.Providers, new InteractiveProviderSessionService(NullLogger<InteractiveProviderSessionService>.Instance),
            new Mock<IManagedAgentProvisioner>().Object, new AiUsageLeases());
    }

    [Fact]
    public async Task A_provider_saves_the_changes_into_its_settings()
    {
        var (provider, _) = await SeedAsync();
        var review = HeldForProvider(provider);

        Assert.IsType<OkObjectResult>(await Providers().SaveReview(provider.Id, review.Id, _reviews));

        AssertJson(
            """{"model":"opus","neverHeardOf":true,"mcpServers":{"shared":{"command":"npx"},"mine":{"command":"npx"}}}""",
            (await StoredAsync()).Provider.Settings);
    }

    [Theory]
    [InlineData("changed meanwhile")]
    [InlineData("breaks an agent")]
    public async Task A_provider_save_that_is_refused_changes_nothing(string why)
    {
        var (provider, agent) = await SeedAsync();
        if (why == "breaks an agent")
        {
            // The agent only adds to a server, so it has no command once the provider's is gone.
            agent.Settings = """{"mcpServers":{"shared":{"args":["mine"]}}}""";
            await _db.Context.SaveChangesAsync(Ct);
        }
        var review = HeldForProvider(provider, """{"model":"opus","mcpServers":{"shared":null}}""");
        var before = ProviderSettings;
        if (why == "changed meanwhile")
        {
            _db.Context.ChangeTracker.Clear();
            before = """{"model":"haiku"}""";
            (await _db.Context.AiProviders.SingleAsync(Ct)).Settings = before;
            await _db.Context.SaveChangesAsync(Ct);
        }

        var result = await Providers().SaveReview(provider.Id, review.Id, _reviews);

        if (why == "changed meanwhile") Assert.IsType<ConflictObjectResult>(result);
        else Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal(before, (await StoredAsync()).Provider.Settings);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_setting_that_could_not_be_converted_is_not_saved_over(bool onAgent)
    {
        var (provider, agent) = await SeedAsync();
        var review = onAgent ? HeldForAgent(provider, agent) : HeldForProvider(provider);
        _db.Context.ChangeTracker.Clear();
        if (onAgent) (await _db.Context.AiAgents.SingleAsync(Ct)).Unconverted = "Custom MCP servers: {";
        else (await _db.Context.AiProviders.SingleAsync(Ct)).Unconverted = "Custom MCP servers: {";
        await _db.Context.SaveChangesAsync(Ct);

        var result = onAgent
            ? await Agents().SaveReview(agent.Id, review.Id, _reviews)
            : await Providers().SaveReview(provider.Id, review.Id, _reviews);

        var after = await StoredAsync();
        Assert.Equal(ProviderSettings, after.Provider.Settings);
        Assert.Null(after.Agent.Settings);
        var refused = Assert.IsAssignableFrom<ObjectResult>(result);
        Assert.Contains("could not be converted", System.Text.Json.JsonSerializer.Serialize(refused.Value));
    }

    [Fact]
    public async Task A_review_of_another_type_is_not_saved()
    {
        var (provider, agent) = await SeedAsync();
        var review = HeldForAgent(provider, agent);
        _db.Context.ChangeTracker.Clear();
        (await _db.Context.AiProviders.SingleAsync(Ct)).Type = "codex";
        await _db.Context.SaveChangesAsync(Ct);

        var refused = Assert.IsType<ConflictObjectResult>(await Agents().SaveReview(agent.Id, review.Id, _reviews));

        Assert.Contains("claude-code", System.Text.Json.JsonSerializer.Serialize(refused.Value));
        Assert.Null((await StoredAsync()).Agent.Settings);
    }

    [Fact]
    public async Task An_agent_moved_while_its_review_was_being_saved_is_told_so()
    {
        var (provider, agent) = await SeedAsync();
        var other = new AiProvider { Id = Guid.NewGuid(), Name = "Other", Type = "claude-code" };
        _db.Context.Add(other);
        await _db.Context.SaveChangesAsync(Ct);
        var review = HeldForAgent(provider, agent);
        var store = new Mock<IProviderStore>();
        store.Setup(s => s.GetAiAgentByIdAsync(agent.Id)).Returns(() => _db.Providers.GetAiAgentByIdAsync(agent.Id));
        store.Setup(s => s.UpdateAiAgentAsync(It.IsAny<AiAgent>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<bool>()))
            .Returns(async (AiAgent saved, IReadOnlyList<string>? tags, bool makeDefault) =>
            {
                await _db.Fresh().AiAgents.ExecuteUpdateAsync(s => s.SetProperty(a => a.AiProviderId, other.Id), Ct);
                await _db.Providers.UpdateAiAgentAsync(saved, tags, makeDefault);
            });

        var refused = Assert.IsType<ConflictObjectResult>(await Agents(store.Object).SaveReview(agent.Id, review.Id, _reviews));

        Assert.Contains("moved or deleted at the same time", System.Text.Json.JsonSerializer.Serialize(refused.Value));
        Assert.Null((await _db.Fresh().AiAgents.SingleAsync(Ct)).Settings);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_provider_deleted_while_it_was_being_saved_is_told_so(bool byPut)
    {
        var (provider, _) = await SeedAsync();
        var review = HeldForProvider(provider);
        var store = new Mock<IProviderStore>();
        store.Setup(s => s.GetAiProviderByIdAsync(provider.Id)).Returns(() => _db.Providers.GetAiProviderByIdAsync(provider.Id));
        store.Setup(s => s.GetAiAgentsOfProviderAsync(provider.Id)).Returns(() => _db.Providers.GetAiAgentsOfProviderAsync(provider.Id));
        store.Setup(s => s.UpdateAiProviderAsync(It.IsAny<AiProvider>()))
            .Returns(async (AiProvider saved) =>
            {
                await _db.Fresh().AiAgents.ExecuteDeleteAsync(Ct);
                await _db.Fresh().AiProviders.ExecuteDeleteAsync(Ct);
                await _db.Providers.UpdateAiProviderAsync(saved);
            });

        var result = byPut
            ? await Providers(store.Object).Update(provider.Id.ToString(), new() { Name = "Renamed", Type = provider.Type })
            : await Providers(store.Object).SaveReview(provider.Id, review.Id, _reviews);

        var refused = Assert.IsType<ConflictObjectResult>(result);
        Assert.Contains("deleted at the same time", System.Text.Json.JsonSerializer.Serialize(refused.Value));
    }

    [Fact]
    public async Task Discard_saves_nothing()
    {
        var (provider, agent) = await SeedAsync();
        var review = HeldForAgent(provider, agent);

        Agents().DiscardReview(agent.Id, review.Id, _reviews);

        Assert.IsType<NotFoundObjectResult>(await Agents().SaveReview(agent.Id, review.Id, _reviews));
        Assert.Null((await StoredAsync()).Agent.Settings);
    }

    [Fact]
    public async Task A_setting_changed_in_ILD_meanwhile_is_not_overwritten()
    {
        var (provider, agent) = await SeedAsync();
        var review = HeldForAgent(provider, agent);
        _db.Context.ChangeTracker.Clear();
        (await _db.Context.AiProviders.SingleAsync(Ct)).Settings = """{"model":"haiku"}""";
        await _db.Context.SaveChangesAsync(Ct);

        var refused = Assert.IsType<ConflictObjectResult>(await Agents().SaveReview(agent.Id, review.Id, _reviews));

        Assert.Contains("model", System.Text.Json.JsonSerializer.Serialize(refused.Value));
        Assert.Null((await StoredAsync()).Agent.Settings);
    }
}
