using System.Text.Json;
using ILD.Api.Controllers;
using ILD.Api.Services;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Core.Services.Interfaces;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;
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
        registry.Setup(r => r.GetAllSupportedProviderTypes()).Returns(["claude-code", "codex", "opencode"]);
        return registry.Object.WithDeclaredTraits();
    }

    /// <summary>Each call sees the database the way a fresh request would.</summary>
    private AiAgentsController Agents()
    {
        _db.Context.ChangeTracker.Clear();
        return new(Registry(), _db.Context, _db.Providers, new AiUsageLeases(), Moq.Mock.Of<ILD.Core.Services.Interfaces.ILocalNameChanges>());
    }

    private AiProvidersController Providers()
    {
        _db.Context.ChangeTracker.Clear();
        return new(Registry(), _db.Context, _db.Providers,
            new InteractiveProviderSessionService(NullLogger<InteractiveProviderSessionService>.Instance),
            Mock.Of<IManagedAgentProvisioner>(), new AiUsageLeases());
    }

    private static JsonElement Body(IActionResult result) => JsonSerializer.SerializeToElement(((ObjectResult)result).Value);

    private static string Error<T>(IActionResult result) where T : ObjectResult
        => Body(Assert.IsType<T>(result)).GetProperty("error").GetString()!;

    private static AiProviderDto ProviderDto(string name = "Claude", string? extraArgs = null, string? settings = null, string type = "claude-code") => new()
    {
        Name = name,
        Type = type,
        IsDefault = true,
        ExtraArgs = extraArgs,
        Settings = settings,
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
            AiProviderId = provider, Name = "Sonnet", Parallelism = 2, ExtraArgs = "--effort low",
            Settings = """{"model":"sonnet","hooks":{}}""", Tags = ["Fast"],
        });

        var read = Body(await Agents().GetById(bare));
        Assert.Equal(JsonValueKind.Null, read.GetProperty("settings").ValueKind);
        Assert.Equal(JsonValueKind.Null, read.GetProperty("parallelism").ValueKind);
        var stored = (await StoredAsync()).Single(a => a.Id == full);
        Assert.Equal(("""{"model":"sonnet","hooks":{}}""", 2, "--effort low", "Fast"), (stored.Settings, stored.Parallelism, stored.ExtraArgs, Assert.Single(stored.Tags).Name));
        Assert.Equal(3, Body(await Agents().GetAll()).GetArrayLength());

        // A blank value on update takes the agent's own value away.
        Assert.IsType<OkObjectResult>(await Agents().Update(full, new() { Name = "Sonnet", Settings = " ", Parallelism = 0 }));
        stored = (await StoredAsync()).Single(a => a.Id == full);
        Assert.Equal((null, null, null, "Fast"), (stored.Settings, stored.Parallelism, stored.ExtraArgs, Assert.Single(stored.Tags).Name));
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
    }

    [Fact]
    public async Task The_mark_cannot_be_taken_off_the_only_default()
    {
        var provider = await CreateProviderAsync();
        Assert.Contains("another default first", Error<BadRequestObjectResult>(await Agents().Update(provider, new() { Name = "Claude", IsDefault = false })));
        Assert.True(Assert.Single(await StoredAsync()).IsDefault);
    }

    [Fact]
    public async Task An_update_that_leaves_out_the_mark_leaves_it_where_it_is_and_true_moves_it()
    {
        var first = await CreateProviderAsync();
        var second = await CreateAgentAsync(new() { AiProviderId = first, Name = "Second" });

        Assert.IsType<OkObjectResult>(await Agents().Update(first, new() { Name = "Renamed" }));
        Assert.IsType<OkObjectResult>(await Agents().Update(second, new() { Name = "Second" }));
        Assert.Equal(first, Assert.Single(await StoredAsync(), a => a.IsDefault).Id);

        Assert.IsType<OkObjectResult>(await Agents().Update(second, new() { Name = "Second", IsDefault = true }));
        Assert.Equal(second, Assert.Single(await StoredAsync(), a => a.IsDefault).Id);
    }

    [Fact]
    public async Task Setting_an_unknown_agent_as_default_is_not_found()
    {
        var provider = await CreateProviderAsync();

        Assert.IsType<NotFoundResult>(await Agents().SetDefault(Guid.NewGuid()));
        Assert.Equal(provider, Assert.Single(await StoredAsync(), a => a.IsDefault).Id);
    }

    [Fact]
    public async Task Every_agent_is_read_with_what_its_providers_type_declares_about_tools_and_its_display_name()
    {
        foreach (var (name, type) in new[] { ("Gh", "copilot"), ("Cx", "codex"), ("Pi", "pi"), ("Other", "OpenAI") })
            await _db.Providers.CreateWithAgentAsync(new AiProvider { Id = Guid.NewGuid(), Name = name, Type = type, BaseUrl = "https://x" });

        var listed = Body(await Agents().GetAll()).EnumerateArray().ToDictionary(a => a.GetProperty("name").GetString()!);

        foreach (var (name, displayName, emptyMeansNone, noTools, tools) in new[]
                 {
                     ("Gh", "Copilot", true, false, new[] { "ild" }),
                     ("Cx", "Codex", true, false, new[] { "ild" }),
                     ("Pi", "Pi", false, true, new[] { "read", "write", "execute", "ild" }),
                     ("Other", "", false, true, Array.Empty<string>()),
                 })
        {
            var agent = listed[name];
            Assert.Equal(displayName, agent.GetProperty("typeDisplayName").GetString());
            Assert.Equal(emptyMeansNone, agent.GetProperty("emptyToolSelectionMeansNone").GetBoolean());
            Assert.Equal(noTools, agent.GetProperty("supportsNoTools").GetBoolean());
            Assert.Equal(tools, agent.GetProperty("supportedTools").EnumerateArray().Select(t => t.GetProperty("Key").GetString()));
        }
    }

    [Fact]
    public async Task An_agent_is_refused_for_a_bad_value_of_its_own_or_of_the_merge_and_cannot_move()
    {
        var provider = await CreateProviderAsync();
        var other = await CreateProviderAsync(ProviderDto("Other"));
        var agent = await CreateAgentAsync(new() { AiProviderId = provider, Name = "Agent" });

        Assert.Contains("--model", Error<BadRequestObjectResult>(await Agents().Create(new() { AiProviderId = provider, Name = "a", ExtraArgs = "--model x" })));
        Assert.Contains("no command", Error<BadRequestObjectResult>(await Agents().Update(agent, new() { Name = "Agent", Settings = """{"mcpServers":{"x":{}}}""" })));
        Assert.Contains("aiProviderId", Error<BadRequestObjectResult>(await Agents().Create(new() { Name = "a" })));
        Assert.Contains("moved", Error<BadRequestObjectResult>(await Agents().Update(agent, new() { Name = "Agent", AiProviderId = other })));
        Assert.Equal(3, (await StoredAsync()).Count);
        Assert.Null((await StoredAsync()).Single(a => a.Id == agent).Settings);
    }

    [Fact]
    public async Task A_save_that_read_its_agent_before_a_move_is_told_so()
    {
        var provider = await CreateProviderAsync();
        var other = await CreateProviderAsync(ProviderDto("Other"));
        var agent = await CreateAgentAsync(new() { AiProviderId = provider, Name = "Agent" });
        var store = new Mock<IProviderStore>();
        store.Setup(s => s.GetAiAgentByIdAsync(agent)).Returns(() => _db.Providers.GetAiAgentByIdAsync(agent));
        store.Setup(s => s.UpdateAiAgentAsync(It.IsAny<AiAgent>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<bool>()))
            .Returns(async (AiAgent saved, IReadOnlyList<string>? tags, bool makeDefault) =>
            {
                await _db.Fresh().AiAgents.Where(a => a.Id == agent).ExecuteUpdateAsync(s => s.SetProperty(a => a.AiProviderId, other), Ct);
                await _db.Providers.UpdateAiAgentAsync(saved, tags, makeDefault);
            });
        _db.Context.ChangeTracker.Clear();
        var controller = new AiAgentsController(Registry(), _db.Context, store.Object, new AiUsageLeases(), Moq.Mock.Of<ILD.Core.Services.Interfaces.ILocalNameChanges>());

        var error = Error<ConflictObjectResult>(await controller.Update(agent, new() { Name = "Renamed" }));

        Assert.Equal("The agent was moved or deleted at the same time. Reload and try again.", error);
        Assert.Equal(other, (await StoredAsync()).Single(a => a.Id == agent).AiProviderId);
    }

    [Fact]
    public async Task A_tag_taken_while_it_was_being_removed_is_named_as_the_conflict()
    {
        var provider = await CreateProviderAsync();
        var agent = await CreateAgentAsync(new() { AiProviderId = provider, Name = "Agent", Tags = ["Fast"] });
        var taker = await CreateAgentAsync(new() { AiProviderId = provider, Name = "Taker" });
        _db.Context.ChangeTracker.Clear();

        var conflict = await AiAgentTagSaving.SaveReportingConflictAsync(_db.Context, agent, setsDefault: false, ["Fast"], async () =>
        {
            var row = await _db.Context.AiAgentTags.SingleAsync(t => t.AiAgentId == agent, Ct);
            var elsewhere = _db.Fresh();
            await elsewhere.AiAgentTags.Where(t => t.Id == row.Id).ExecuteDeleteAsync(Ct);
            elsewhere.AiAgentTags.Add(new AiAgentTag
            {
                Id = Guid.NewGuid(), AiAgentId = taker, Name = "Fast", NormalizedName = row.NormalizedName, CreatedAt = DateTime.UtcNow,
            });
            await elsewhere.SaveChangesAsync(Ct);
            _db.Context.AiAgentTags.Remove(row);
            await _db.Context.SaveChangesAsync(Ct);
        });

        Assert.Equal("tags", conflict!.Field);
        Assert.Contains("'Taker'", conflict.Error);
    }

    [Fact]
    public async Task Saving_a_provider_leaves_its_agents_as_they_are()
    {
        var provider = await CreateProviderAsync();
        var sibling = await CreateAgentAsync(new() { AiProviderId = provider, Name = "Sibling" });

        var dto = ProviderDto("Renamed");
        dto.IsDefault = false;
        dto.Tags = ["QA"];
        dto.AgentName = "Ignored";
        var saved = Body(Assert.IsType<OkObjectResult>(await Providers().Update(provider.ToString(), dto)));

        Assert.Equal("Renamed", saved.GetProperty("name").GetString());
        Assert.Equal([(provider, "Claude", true, 0), (sibling, "Sibling", false, 0)],
            (await StoredAsync()).Select(a => (a.Id, a.Name, a.IsDefault, a.Tags.Count)));
    }

    [Fact]
    public async Task A_providers_type_changes_only_once_no_settings_of_the_old_CLI_are_left()
    {
        var provider = await CreateProviderAsync(ProviderDto(settings: """{"model":"opus","apiKeyHelper":"x"}"""));
        var agent = await CreateAgentAsync(new() { AiProviderId = provider, Name = "Own", Settings = """{"model":"haiku"}""" });
        // What a launch leaves out is named, and saved all the same.
        Assert.Equal("apiKeyHelper", Body(await Providers().GetById(provider.ToString())).GetProperty("notUsed")[0].GetString());

        var dto = ProviderDto(type: "codex");
        var refused = Error<BadRequestObjectResult>(await Providers().Update(provider.ToString(), dto));
        Assert.Contains("the provider, agent 'Own'", refused);
        // A value still waiting to be converted would be converted as the new type's.
        await _db.Context.AiAgents.Where(a => a.Id == agent).ExecuteUpdateAsync(a => a.SetProperty(x => x.LegacyModel, "haiku"), Ct);
        Assert.Contains("not converted: save or dismiss the message of agent 'Own'", Error<BadRequestObjectResult>(await Providers().Update(provider.ToString(), dto)));

        Assert.IsType<OkObjectResult>(await Agents().Update(agent, new() { Name = "Own", Settings = "" }));
        dto.Settings = "";
        Assert.IsType<OkObjectResult>(await Providers().Update(provider.ToString(), dto));
    }

    [Fact]
    public async Task Settings_of_an_OpenCode_provider_being_renamed_are_checked_as_the_save_will_write_them()
    {
        var dto = ProviderDto("Local", type: "opencode");
        dto.BaseUrl = "https://models.example.com/v1";
        var provider = await CreateProviderAsync(dto);

        var found = Body(await Providers().NotUsed(new()
        {
            Id = provider, Name = "Renamed", Type = "opencode", BaseUrl = dto.BaseUrl, Settings = """{"small_model":"local/tiny"}""",
        }));

        Assert.Empty(found.GetProperty("notUsed").EnumerateArray());
    }

    [Theory]
    [InlineData("Opus", "Opus")]
    [InlineData(" ", "Claude")]
    [InlineData(null, "Claude")]
    public async Task The_first_agent_is_named_as_asked_or_after_its_provider(string? agentName, string expected)
    {
        var dto = ProviderDto();
        dto.AgentName = agentName;

        var id = await CreateProviderAsync(dto);

        Assert.Equal(expected, Assert.Single(await StoredAsync()).Name);
        Assert.Equal("Claude", Body(await Providers().GetById(id.ToString())).GetProperty("name").GetString());
    }

    [Fact]
    public async Task An_agent_is_read_with_its_providers_name_type_and_the_model_it_ends_up_with()
    {
        var provider = await CreateProviderAsync(ProviderDto(settings: """{"model":"opus"}"""));
        var own = await CreateAgentAsync(new() { AiProviderId = provider, Name = "Own", Settings = """{"model":"sonnet"}""" });

        var agents = Body(await Agents().GetAll()).EnumerateArray().ToDictionary(a => a.GetProperty("id").GetGuid());

        Assert.Equal(("Claude", "claude-code", "opus"), (agents[provider].GetProperty("providerName").GetString(),
            agents[provider].GetProperty("providerType").GetString(), agents[provider].GetProperty("effectiveModel").GetString()));
        Assert.Equal("sonnet", agents[own].GetProperty("effectiveModel").GetString());
    }

    [Fact]
    public async Task A_preview_shows_what_a_launch_would_get_and_saves_nothing()
    {
        var provider = await CreateProviderAsync(ProviderDto(extraArgs: "--effort high", settings: """{"model":"opus","mcpServers":{"docs":{"command":"docs"}}}"""));

        var preview = Body(await Agents().Preview(new()
        {
            AiProviderId = provider, ExtraArgs = "--effort low", Settings = """{"mcpServers":{"web":{"command":"web"}}}""",
        }));

        Assert.Equal("opus", preview.GetProperty("model").GetString());
        Assert.Equal("--effort low", preview.GetProperty("extraArgs").GetString());
        Assert.Equal("""{"model":"opus","mcpServers":{"docs":{"command":"docs"},"web":{"command":"web"}}}""", preview.GetProperty("settings").GetString());
        Assert.Empty(preview.GetProperty("problems").EnumerateArray());
        Assert.Null(Assert.Single(await StoredAsync()).Settings);

        // Under a key that opens nothing, what is stored is never shown as if it were the settings.
        await _db.Context.AiProviders.ExecuteUpdateAsync(p => p.SetProperty(x => x.Settings, "enc.v1.AAAA"), Ct);
        var unread = Body(await Agents().Preview(new() { AiProviderId = provider }));
        Assert.Equal(JsonValueKind.Null, unread.GetProperty("settings").ValueKind);
        Assert.Contains("cannot be decrypted", Assert.Single(unread.GetProperty("problems").EnumerateArray()).GetProperty("message").GetString());
    }

    [Fact]
    public async Task Refusals_name_the_setting_they_are_about_and_a_preview_names_every_one()
    {
        var provider = await CreateProviderAsync();
        const string servers = """{"mcpServers":{"x":{}}}""";

        var preview = Body(await Agents().Preview(new() { AiProviderId = provider, Settings = servers, ExtraArgs = "--model x" }));
        var saved = Body(Assert.IsType<BadRequestObjectResult>(
            await Agents().Create(new() { AiProviderId = provider, Name = "a", ExtraArgs = "--model x" })));
        var tags = Body(Assert.IsType<BadRequestObjectResult>(
            await Agents().Create(new() { AiProviderId = provider, Name = "a", Tags = ["a,b"] })));
        var broken = ProviderDto(extraArgs: "--print");
        var providerSaved = Body(Assert.IsType<BadRequestObjectResult>(await Providers().Update(provider.ToString(), broken)));

        Assert.Equal(["settings", "extraArgs"],
            preview.GetProperty("problems").EnumerateArray().Select(p => p.GetProperty("field").GetString()));
        Assert.Equal("extraArgs", saved.GetProperty("field").GetString());
        Assert.Equal("tags", tags.GetProperty("field").GetString());
        Assert.Equal("extraArgs", providerSaved.GetProperty("field").GetString());
    }

    [Theory]
    [InlineData("""{"mcpServers":{"other":{"command":"o"}}}""", "no command")]
    public async Task A_provider_save_that_would_break_an_agent_is_refused_and_names_it(string servers, string expected)
    {
        const string before = """{"mcpServers":{"docs":{"command":"docs"}}}""";
        var provider = await CreateProviderAsync(ProviderDto(settings: before));
        await CreateAgentAsync(new()
        {
            AiProviderId = provider, Name = "Picky", ExtraArgs = "--effort low",
            Settings = """{"mcpServers":{"docs":{"env":{"A":"1"}}}}""",
        });

        var error = Error<BadRequestObjectResult>(await Providers().Update(provider.ToString(), ProviderDto(settings: servers)));

        Assert.Contains(expected, error);
        Assert.Contains("'Picky'", error);
        Assert.Equal(before, (await _db.Fresh().AiProviders.SingleAsync(Ct)).Settings);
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
