using ILD.Api.Controllers;
using ILD.Api.Services;
using ILD.Core.Services.Interfaces;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Stores;
using ILD.Data.Stores.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ILD.Tests;

/// <summary>
/// A save that the database refuses is a 409 only when a concurrent save took
/// one of its tags or the default mark; any other failure keeps propagating as before.
/// </summary>
public class AiProvidersControllerTagConflictTests
{
    private static AiProvidersController Controller(TestDb db, IProviderStore store)
    {
        var registry = new Mock<IAgentAdapterRegistry>();
        registry.Setup(r => r.GetAllSupportedProviderTypes()).Returns(["claude-code"]);
        registry.Setup(r => r.GetModelSupport(It.IsAny<string>()))
            .Returns((string type) => DeclaredModelSupport.For(type));
        registry.Setup(r => r.GetTraits(It.IsAny<string?>()))
            .Returns((string? type) => DeclaredTraits.For(type));
        return new AiProvidersController(
            registry.Object,
            db.Context,
            store,
            new InteractiveProviderSessionService(NullLogger<InteractiveProviderSessionService>.Instance),
            Mock.Of<IManagedAgentProvisioner>());
    }

    /// <summary>A store whose create fails after <paramref name="meanwhile"/> ran.</summary>
    private static IProviderStore FailingCreate(Func<Task> meanwhile)
    {
        var store = new Mock<IProviderStore>();
        store.Setup(s => s.CreateAiProviderAsync(It.IsAny<AiProvider>(), It.IsAny<AiAgent>(), It.IsAny<IReadOnlyList<string>?>()))
            .Returns(async () =>
            {
                await meanwhile();
                throw new DbUpdateException("refused");
            });
        return store.Object;
    }

    private static AiProviderDto Dto(params string[] tags) => new()
    {
        Name = "mine",
        Type = "claude-code",
        BaseUrl = string.Empty,
        Model = string.Empty,
        Tags = [.. tags],
    };

    [Theory]
    [InlineData("providers", "create")]
    [InlineData("providers", "update")]
    [InlineData("providers", "set-default")]
    [InlineData("agents", "create")]
    [InlineData("agents", "update")]
    [InlineData("agents", "set-default")]
    public async Task A_save_refused_because_another_save_took_the_default_is_a_conflict(string route, string action)
    {
        using var db = new TestDb();
        var real = new ProviderStore(db.Context);
        var mine = new AiProvider { Id = Guid.NewGuid(), Name = "mine", Type = "claude-code", Model = "m" };
        var rival = new AiProvider { Id = Guid.NewGuid(), Name = "Rival", Type = "claude-code", Model = "m" };
        await real.CreateWithAgentAsync(new AiProvider { Id = Guid.NewGuid(), Name = "Old", Type = "claude-code", Model = "m" }, isDefault: true);
        await real.CreateWithAgentAsync(mine);
        await real.CreateWithAgentAsync(rival);

        async Task RivalWins()
        {
            await using var other = db.Fresh();
            await other.AiAgents.Where(a => a.IsDefault).ExecuteUpdateAsync(s => s.SetProperty(a => a.IsDefault, false));
            await other.AiAgents.Where(a => a.Id == rival.Id).ExecuteUpdateAsync(s => s.SetProperty(a => a.IsDefault, true));
            throw new DbUpdateException("refused");
        }

        var store = new Mock<IProviderStore>();
        store.Setup(s => s.GetAiProviderByIdAsync(It.IsAny<Guid>())).Returns((Guid id) => real.GetAiProviderByIdAsync(id));
        store.Setup(s => s.GetAiAgentByIdAsync(It.IsAny<Guid>())).Returns((Guid id) => real.GetAiAgentByIdAsync(id));
        store.Setup(s => s.GetAiAgentsOfProviderAsync(It.IsAny<Guid>())).Returns((Guid id) => real.GetAiAgentsOfProviderAsync(id));
        store.Setup(s => s.CreateAiProviderAsync(It.IsAny<AiProvider>(), It.IsAny<AiAgent>(), It.IsAny<IReadOnlyList<string>?>())).Returns(RivalWins);
        store.Setup(s => s.UpdateAiProviderAsync(It.IsAny<AiProvider>(), It.IsAny<AiAgent?>(), It.IsAny<IReadOnlyList<string>?>())).Returns(RivalWins);
        store.Setup(s => s.CreateAiAgentAsync(It.IsAny<AiAgent>(), It.IsAny<IReadOnlyList<string>?>())).Returns(RivalWins);
        store.Setup(s => s.UpdateAiAgentAsync(It.IsAny<AiAgent>(), It.IsAny<IReadOnlyList<string>?>())).Returns(RivalWins);
        var providers = Controller(db, store.Object);
        var agents = new AiAgentsController(new Mock<IAgentAdapterRegistry>().Object.WithDeclaredTraits(), db.Context, store.Object);
        var providerDto = Dto();
        providerDto.IsDefault = true;
        var agentDto = new AiAgentDto { AiProviderId = mine.Id, Name = "mine", IsDefault = true };

        var result = (route, action) switch
        {
            ("providers", "create") => await providers.Create(providerDto),
            ("providers", "update") => await providers.Update(mine.Id.ToString(), providerDto),
            ("providers", _) => await providers.SetDefault(mine.Id.ToString()),
            (_, "create") => await agents.Create(agentDto),
            (_, "update") => await agents.Update(mine.Id, agentDto),
            _ => await agents.SetDefault(mine.Id),
        };

        var conflict = Assert.IsType<ConflictObjectResult>(result);
        var error = System.Text.Json.JsonSerializer.SerializeToElement(conflict.Value).GetProperty("error").GetString();
        Assert.Contains("'Rival'", error);
        Assert.Contains("Reload and try again", error);
    }

    [Fact]
    public async Task A_save_refused_because_another_save_took_its_tag_is_a_conflict_naming_both()
    {
        using var db = new TestDb();
        var store = FailingCreate(() => new ProviderStore(db.Context).CreateWithAgentAsync(
            new AiProvider { Id = Guid.NewGuid(), Name = "Rival", Type = "claude-code", Model = "m" },
            ["fast"]));

        var result = await Controller(db, store).Create(Dto("QA", "Fast"));

        var conflict = Assert.IsType<ConflictObjectResult>(result);
        var error = System.Text.Json.JsonSerializer.SerializeToElement(conflict.Value).GetProperty("error").GetString();
        Assert.Contains("'Fast'", error);
        Assert.Contains("'Rival'", error);
    }

    [Fact]
    public async Task A_save_refused_for_another_reason_is_not_reported_as_a_tag_conflict()
    {
        using var db = new TestDb();
        var store = FailingCreate(() => Task.CompletedTask);

        await Assert.ThrowsAsync<DbUpdateException>(() => Controller(db, store).Create(Dto("QA", "Fast")));
    }

    [Fact]
    public async Task A_save_taking_the_default_that_fails_for_another_reason_is_not_a_default_conflict()
    {
        using var db = new TestDb();
        await new ProviderStore(db.Context).CreateWithAgentAsync(
            new AiProvider { Id = Guid.NewGuid(), Name = "Old", Type = "claude-code", Model = "m" },
            isDefault: true);
        var store = FailingCreate(() => Task.CompletedTask);
        var dto = Dto();
        dto.IsDefault = true;

        await Assert.ThrowsAsync<DbUpdateException>(() => Controller(db, store).Create(dto));
    }

    [Fact]
    public async Task A_save_moving_a_held_tag_that_fails_for_another_reason_is_not_a_tag_conflict()
    {
        using var db = new TestDb();
        await new ProviderStore(db.Context).CreateWithAgentAsync(
            new AiProvider { Id = Guid.NewGuid(), Name = "Holder", Type = "claude-code", Model = "m" },
            ["fast"]);
        var store = FailingCreate(() => Task.CompletedTask);

        await Assert.ThrowsAsync<DbUpdateException>(() => Controller(db, store).Create(Dto("QA", "Fast")));
    }
}
