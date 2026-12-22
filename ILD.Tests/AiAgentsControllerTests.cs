using System.Text.Json;
using ILD.Api.Controllers;
using ILD.Api.Services;
using ILD.Core.Services.Interfaces;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ILD.Tests;

public sealed class AiAgentsControllerTests : IDisposable
{
    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static IAgentAdapterRegistry Registry()
    {
        var registry = new Mock<IAgentAdapterRegistry>();
        registry.Setup(r => r.GetAllSupportedProviderTypes()).Returns(["claude-code", "codex"]);
        return registry.Object.WithDeclaredTraits();
    }

    /// <summary>Each call sees the database the way a fresh request would.</summary>
    private AiAgentsController Agents()
    {
        _db.Context.ChangeTracker.Clear();
        return new(Registry(), _db.Context, _db.Providers);
    }

    private AiProvidersController Providers()
    {
        _db.Context.ChangeTracker.Clear();
        return new(Registry(), _db.Context, _db.Providers,
            new InteractiveProviderSessionService(NullLogger<InteractiveProviderSessionService>.Instance),
            Mock.Of<IManagedAgentProvisioner>());
    }

    private static JsonElement Body(IActionResult result) => JsonSerializer.SerializeToElement(((ObjectResult)result).Value);

    private static string Error<T>(IActionResult result) where T : ObjectResult
        => Body(Assert.IsType<T>(result)).GetProperty("error").GetString()!;

    private static AiProviderDto ProviderDto(string name = "Claude", string? extraArgs = null, string? servers = null, string type = "claude-code") => new()
    {
        Name = name,
        Type = type,
        IsDefault = true,
        ExtraArgs = extraArgs,
        CustomMcpServersJson = servers,
    };

    private async Task<Guid> CreateProviderAsync(AiProviderDto? dto = null)
        => Body(Assert.IsType<CreatedAtActionResult>(await Providers().Create(dto ?? ProviderDto()))).GetProperty("id").GetGuid();

    private async Task<Guid> CreateAgentAsync(AiAgentDto dto)
        => Body(Assert.IsType<CreatedAtActionResult>(await Agents().Create(dto))).GetProperty("id").GetGuid();

    private Task<List<AiAgent>> StoredAsync()
        => _db.Fresh().AiAgents.Include(a => a.Tags).OrderBy(a => a.Name).ToListAsync(Ct);

    [Fact]
    public async Task Creating_a_provider_creates_an_agent_with_its_id_and_name_and_the_first_is_the_default()
    {
        var first = await CreateProviderAsync(ProviderDto("First"));
        var dto = ProviderDto("Second");
        dto.IsDefault = false;
        var second = await CreateProviderAsync(dto);

        var agents = await StoredAsync();

        Assert.Equal([(first, first, "First", true), (second, second, "Second", false)],
            agents.Select(a => (a.Id, a.AiProviderId, a.Name, a.IsDefault)));
    }

    [Fact]
    public async Task An_agent_needs_only_a_name_and_keeps_what_it_is_given()
    {
        var provider = await CreateProviderAsync();

        var bare = await CreateAgentAsync(new() { AiProviderId = provider, Name = "Bare" });
        var full = await CreateAgentAsync(new()
        {
            AiProviderId = provider, Name = "Sonnet", Model = "sonnet", Parallelism = 2, ExtraArgs = "--effort low",
            CustomMcpServersJson = """{"a":{"command":"a"}}""", OpencodeConfigJson = "{}", Tags = ["Fast"],
        });

        var read = Body(await Agents().GetById(bare));
        Assert.Equal(JsonValueKind.Null, read.GetProperty("model").ValueKind);
        Assert.Equal(JsonValueKind.Null, read.GetProperty("parallelism").ValueKind);
        var stored = (await StoredAsync()).Single(a => a.Id == full);
        Assert.Equal(("sonnet", 2, "--effort low", "Fast"), (stored.Model, stored.Parallelism, stored.ExtraArgs, Assert.Single(stored.Tags).Name));
        Assert.Equal(3, Body(await Agents().GetAll()).GetArrayLength());

        // A blank value on update takes the agent's own value away.
        Assert.IsType<OkObjectResult>(await Agents().Update(full, new() { Name = "Sonnet", Model = " ", Parallelism = 0 }));
        stored = (await StoredAsync()).Single(a => a.Id == full);
        Assert.Equal((null, null, null, "Fast"), (stored.Model, stored.Parallelism, stored.ExtraArgs, Assert.Single(stored.Tags).Name));
    }

    [Fact]
    public async Task A_tag_has_one_holder_across_all_agents_and_there_is_one_default()
    {
        var provider = await CreateProviderAsync(new() { Name = "Claude", Type = "claude-code", Tags = ["QA"] });
        var agent = await CreateAgentAsync(new() { AiProviderId = provider, Name = "Other", Tags = ["qa"] });

        Assert.IsType<OkObjectResult>(await Agents().SetDefault(agent));

        var agents = await StoredAsync();
        Assert.Equal(agent, Assert.Single(agents, a => a.IsDefault).Id);
        Assert.Equal(agent, Assert.Single(agents, a => a.Tags.Count > 0).Id);
        Assert.False(Body(await Providers().GetById(provider.ToString())).GetProperty("isDefault").GetBoolean());
    }

    [Fact]
    public async Task The_mark_cannot_be_taken_off_the_only_default()
    {
        var provider = await CreateProviderAsync();
        var dto = ProviderDto();
        dto.IsDefault = false;

        Assert.Contains("another default first", Error<BadRequestObjectResult>(await Providers().Update(provider.ToString(), dto)));
        Assert.Contains("another default first", Error<BadRequestObjectResult>(await Agents().Update(provider, new() { Name = "Claude" })));
        Assert.True(Assert.Single(await StoredAsync()).IsDefault);
    }

    [Fact]
    public async Task An_agent_is_refused_for_a_bad_value_of_its_own_or_of_the_merge_and_cannot_move()
    {
        var provider = await CreateProviderAsync();
        var other = await CreateProviderAsync(ProviderDto("Other"));
        var agent = await CreateAgentAsync(new() { AiProviderId = provider, Name = "Agent" });

        Assert.Contains("--model", Error<BadRequestObjectResult>(await Agents().Create(new() { AiProviderId = provider, Name = "a", ExtraArgs = "--model x" })));
        Assert.Contains("no command", Error<BadRequestObjectResult>(await Agents().Update(agent, new() { Name = "Agent", CustomMcpServersJson = """{"x":{}}""" })));
        Assert.Contains("aiProviderId", Error<BadRequestObjectResult>(await Agents().Create(new() { Name = "a" })));
        Assert.Contains("moved", Error<BadRequestObjectResult>(await Agents().Update(agent, new() { Name = "Agent", AiProviderId = other })));
        Assert.Equal(3, (await StoredAsync()).Count);
        Assert.Null((await StoredAsync()).Single(a => a.Id == agent).CustomMcpServersJson);
    }

    [Fact]
    public async Task Saving_a_provider_renames_the_agent_that_shares_its_id()
    {
        var provider = await CreateProviderAsync();
        var sibling = await CreateAgentAsync(new() { AiProviderId = provider, Name = "Sibling" });

        Assert.IsType<OkObjectResult>(await Providers().Update(provider.ToString(), ProviderDto("Renamed")));

        Assert.Equal([(provider, "Renamed"), (sibling, "Sibling")], (await StoredAsync()).Select(a => (a.Id, a.Name)));
    }

    [Theory]
    [InlineData("""{"other":{"command":"o"}}""", "no command")]
    [InlineData("not json", "not a JSON object")]
    public async Task A_provider_save_that_would_break_an_agent_is_refused_and_names_it(string servers, string expected)
    {
        const string before = """{"docs":{"command":"docs"}}""";
        var provider = await CreateProviderAsync(ProviderDto(servers: before));
        await CreateAgentAsync(new()
        {
            AiProviderId = provider, Name = "Picky", ExtraArgs = "--effort low",
            CustomMcpServersJson = """{"docs":{"env":{"A":"1"}}}""",
        });

        var error = Error<BadRequestObjectResult>(await Providers().Update(provider.ToString(), ProviderDto(servers: servers)));

        Assert.Contains(expected, error);
        Assert.Contains("'Picky'", error);
        Assert.Contains("docs", (await _db.Fresh().AiProviders.SingleAsync(Ct)).Config);
    }

    [Fact]
    public async Task A_provider_cannot_change_to_a_type_that_refuses_an_agents_arguments()
    {
        var provider = await CreateProviderAsync();
        await CreateAgentAsync(new() { AiProviderId = provider, Name = "Picky", ExtraArgs = "-c mcp_servers.x=1" });

        var error = Error<BadRequestObjectResult>(await Providers().Update(provider.ToString(), ProviderDto(type: "codex")));

        Assert.Contains("'Picky'", error);
    }
}
