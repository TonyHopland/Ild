using System.Text.Json.Nodes;
using ILD.Api.Controllers;
using ILD.Api.Services;
using ILD.Core.Services.Implementations.CliConfigure;
using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace ILD.Tests;

public sealed class CliConfigureSaveTests : IDisposable
{
    private const string ProviderServers = """{"shared":{"command":"npx","args":["shared"]},"old":{"command":"npx","args":["old"]}}""";

    private readonly TestDb _db = new();
    private readonly CliReviewStore _reviews = new();

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private AiAgentsController Agents()
    {
        _db.Context.ChangeTracker.Clear();
        var registry = new Mock<IAgentAdapterRegistry>().Object.WithDeclaredTraits();
        return new(registry, _db.Context, _db.Providers, new AiUsageLeases());
    }

    private async Task<(AiProvider Provider, AiAgent Agent)> SeedAsync()
    {
        var provider = new AiProvider
        {
            Id = Guid.NewGuid(),
            Name = "Claude",
            Type = "claude-code",
            Model = "sonnet",
            Config = new JsonObject { ["customMcpServersJson"] = ProviderServers }.ToJsonString(),
        };
        var agent = new AiAgent { Id = Guid.NewGuid(), AiProviderId = provider.Id, Name = "Reviewer", IsDefault = true };
        _db.Context.Add(provider);
        _db.Context.Add(agent);
        await _db.Context.SaveChangesAsync(Ct);
        return (provider, agent);
    }

    // What a terminal opened on the agent leaves when its CLI picked a model, added a server and removed one.
    private CliReview Held(AiProvider provider, AiAgent agent, string model = "opus")
    {
        var added = JsonNode.Parse("""{"command":"npx","args":["mine"]}""")!.AsObject();
        var changes = new CliChanges(
            model,
            new Dictionary<string, JsonObject> { ["mine"] = added },
            new Dictionary<string, JsonObject>(),
            new Dictionary<string, JsonObject> { ["old"] = [] },
            ConfigPatch: null,
            NotKept: []);
        var target = new CliTarget(true, agent.Id);
        var review = new CliReview(
            Guid.NewGuid(), changes, new SettingsAtOpen(provider.Model, ProviderServers, null), []);
        _reviews.Complete(target, _reviews.Begin(target), review);
        return review;
    }

    private async Task<(AiProvider Provider, AiAgent Agent)> StoredAsync()
    {
        _db.Context.ChangeTracker.Clear();
        return (await _db.Context.AiProviders.SingleAsync(Ct), await _db.Context.AiAgents.SingleAsync(Ct));
    }

    [Fact]
    public async Task An_agent_saves_only_what_differs_and_leaves_its_provider_alone()
    {
        var (provider, agent) = await SeedAsync();
        var review = Held(provider, agent);
        var before = provider.Config;

        Assert.IsType<OkObjectResult>(await Agents().SaveReview(agent.Id, review.Id, _reviews));

        var (storedProvider, stored) = await StoredAsync();
        Assert.Equal("opus", stored.Model);
        var own = JsonNode.Parse(stored.CustomMcpServersJson!)!.AsObject();
        Assert.Equal(["old", "mine"], own.Select(p => p.Key));
        Assert.Null(own["old"]);
        Assert.Null(stored.OpencodeConfigJson);
        Assert.Equal(before, storedProvider.Config);
        Assert.Equal("sonnet", storedProvider.Model);
    }

    [Fact]
    public async Task A_model_equal_to_the_providers_stays_inherited()
    {
        var (provider, agent) = await SeedAsync();
        var review = Held(provider, agent, model: "sonnet");

        await Agents().SaveReview(agent.Id, review.Id, _reviews);

        Assert.Null((await StoredAsync()).Agent.Model);
    }

    [Fact]
    public async Task Discard_saves_nothing()
    {
        var (provider, agent) = await SeedAsync();
        var review = Held(provider, agent);

        Agents().DiscardReview(agent.Id, review.Id, _reviews);

        Assert.IsType<NotFoundObjectResult>(await Agents().SaveReview(agent.Id, review.Id, _reviews));
        var stored = (await StoredAsync()).Agent;
        Assert.Null(stored.Model);
        Assert.Null(stored.CustomMcpServersJson);
    }

    [Fact]
    public async Task A_setting_changed_in_ILD_meanwhile_is_not_overwritten()
    {
        var (provider, agent) = await SeedAsync();
        var review = Held(provider, agent);
        _db.Context.ChangeTracker.Clear();
        (await _db.Context.AiProviders.SingleAsync(Ct)).Model = "haiku";
        await _db.Context.SaveChangesAsync(Ct);

        var refused = Assert.IsType<ConflictObjectResult>(await Agents().SaveReview(agent.Id, review.Id, _reviews));

        Assert.Contains("the model", System.Text.Json.JsonSerializer.Serialize(refused.Value));
        Assert.Null((await StoredAsync()).Agent.CustomMcpServersJson);
    }
}
