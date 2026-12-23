using System.Text.Json.Nodes;
using ILD.Api.Controllers;
using ILD.Api.Services;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Core.Services.Implementations.CliConfigure;
using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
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
            Guid.NewGuid(), changes, new SettingsAtOpen(agent.Model ?? provider.Model, ProviderServers, null), []);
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
        var tooLong = Held(provider, agent, new string('m', AiAgent.MaxModelLength + 1));
        Assert.IsType<BadRequestObjectResult>(await Agents().SaveReview(agent.Id, tooLong.Id, _reviews));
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
        agent.Model = "haiku";
        await _db.Context.SaveChangesAsync(Ct);
        var review = Held(provider, agent, model: "sonnet");

        Assert.IsType<OkObjectResult>(await Agents().SaveReview(agent.Id, review.Id, _reviews));

        Assert.Null((await StoredAsync()).Agent.Model);
    }

    private AiProvidersController Providers()
    {
        _db.Context.ChangeTracker.Clear();
        var registry = new Mock<IAgentAdapterRegistry>().Object.WithDeclaredTraits();
        return new(
            registry, _db.Context, _db.Providers, new InteractiveProviderSessionService(NullLogger<InteractiveProviderSessionService>.Instance),
            new Mock<IManagedAgentProvisioner>().Object, new AiUsageLeases());
    }

    // What a terminal opened on the provider leaves.
    private CliReview HeldForProvider(AiProvider provider, string[] removed, string model = "opus")
    {
        var changes = new CliChanges(
            model,
            new Dictionary<string, JsonObject> { ["mine"] = JsonNode.Parse("""{"command":"npx","args":["mine"]}""")!.AsObject() },
            new Dictionary<string, JsonObject>(),
            removed.ToDictionary(name => name, _ => new JsonObject()),
            ConfigPatch: new JsonObject { ["theme"] = "dark" },
            NotKept: []);
        var target = new CliTarget(false, provider.Id);
        var review = new CliReview(Guid.NewGuid(), changes, new SettingsAtOpen(provider.Model, ProviderServers, null), []);
        _reviews.Complete(target, _reviews.Begin(target), review);
        return review;
    }

    [Fact]
    public async Task A_provider_saves_the_model_the_servers_and_the_OpenCode_config()
    {
        var (provider, _) = await SeedAsync();
        var review = HeldForProvider(provider, ["old"]);

        Assert.IsType<OkObjectResult>(await Providers().SaveReview(provider.Id, review.Id, _reviews));

        var stored = (await StoredAsync()).Provider;
        Assert.Equal("opus", stored.Model);
        var config = AiProviderConfig.Parse(stored.Config);
        Assert.Equal(["shared", "mine"], JsonNode.Parse(config.CustomMcpServersJson!)!.AsObject().Select(p => p.Key));
        Assert.Equal("""{"theme":"dark"}""", JsonNode.Parse(config.OpencodeConfigJson!)!.ToJsonString());
    }

    [Theory]
    [InlineData("changed meanwhile")]
    [InlineData("breaks an agent")]
    [InlineData("model too long")]
    public async Task A_provider_save_that_is_refused_changes_nothing(string why)
    {
        var (provider, agent) = await SeedAsync();
        if (why == "breaks an agent")
        {
            // The agent only adds to a server, so it has no command once the provider's is gone.
            agent.CustomMcpServersJson = """{"shared":{"args":["mine"]}}""";
            await _db.Context.SaveChangesAsync(Ct);
        }
        var review = why == "model too long"
            ? HeldForProvider(provider, [], new string('m', AiAgent.MaxModelLength + 1))
            : HeldForProvider(provider, ["shared"]);
        if (why == "changed meanwhile")
        {
            _db.Context.ChangeTracker.Clear();
            (await _db.Context.AiProviders.SingleAsync(Ct)).Model = "haiku";
            await _db.Context.SaveChangesAsync(Ct);
        }

        var result = await Providers().SaveReview(provider.Id, review.Id, _reviews);

        if (why == "changed meanwhile") Assert.IsType<ConflictObjectResult>(result);
        else Assert.IsType<BadRequestObjectResult>(result);
        var stored = (await StoredAsync()).Provider;
        Assert.Equal(why == "changed meanwhile" ? "haiku" : "sonnet", stored.Model);
        Assert.Equal(provider.Config, stored.Config);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_stored_value_that_cannot_be_read_is_not_saved_over(bool onAgent)
    {
        var (provider, agent) = await SeedAsync();
        var review = onAgent ? Held(provider, agent) : HeldForProvider(provider, ["old"]);
        const string broken = """{"mine":{"command":"npx"},}""";
        _db.Context.ChangeTracker.Clear();
        if (onAgent) (await _db.Context.AiAgents.SingleAsync(Ct)).CustomMcpServersJson = broken;
        else (await _db.Context.AiProviders.SingleAsync(Ct)).Config = new JsonObject { ["customMcpServersJson"] = broken }.ToJsonString();
        await _db.Context.SaveChangesAsync(Ct);
        var before = await StoredAsync();

        var result = onAgent
            ? await Agents().SaveReview(agent.Id, review.Id, _reviews)
            : await Providers().SaveReview(provider.Id, review.Id, _reviews);

        var after = await StoredAsync();
        Assert.Equal(before.Provider.Config, after.Provider.Config);
        Assert.Equal(before.Agent.CustomMcpServersJson, after.Agent.CustomMcpServersJson);
        var refused = Assert.IsAssignableFrom<ObjectResult>(result);
        Assert.Contains("cannot be read", System.Text.Json.JsonSerializer.Serialize(refused.Value));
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
