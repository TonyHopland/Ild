using ILD.Api.Controllers;
using ILD.Api.Services;
using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;
using ILD.Data.Stores;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ILD.Tests;

/// <summary>
/// The browser pages through every provider and every agent, so each page must
/// continue exactly where the last one ended, even when names repeat.
/// </summary>
public class AiProvidersControllerPagingTests
{
    private static AiProvidersController Controller(TestDb db) => new(
        Mock.Of<IAgentAdapterRegistry>().WithDeclaredTraits(),
        db.Context,
        new ProviderStore(db.Context),
        new InteractiveProviderSessionService(NullLogger<InteractiveProviderSessionService>.Instance),
        Mock.Of<IManagedAgentProvisioner>(), new AiUsageLeases());

    [Fact]
    public async Task Providers_sharing_a_name_page_in_a_stable_order_each_exactly_once()
    {
        using var db = new TestDb();
        foreach (var id in new[] { "ffffffff", "88888888", "11111111" })
        {
            db.Context.AiProviders.Add(new AiProvider
            {
                Id = Guid.Parse($"{id}-0000-0000-0000-000000000000"),
                Name = "Same",
                Type = "claude-code",
                Model = "m",
            });
            await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        var controller = Controller(db);

        var paged = new List<Guid>();
        for (var skip = 0; skip < 3; skip++)
        {
            var page = Assert.IsType<OkObjectResult>(await controller.GetAll(skip, take: 1));
            paged.AddRange(((IEnumerable<object>)page.Value!)
                .Select(p => (Guid)p.GetType().GetProperty("id")!.GetValue(p)!));
        }

        var byId = await db.Context.AiProviders.OrderBy(p => p.Id).Select(p => p.Id).ToListAsync(TestContext.Current.CancellationToken);
        Assert.Equal(byId, paged);
    }

    [Fact]
    public async Task Agents_sharing_a_name_page_in_a_stable_order_each_exactly_once()
    {
        using var db = new TestDb();
        var provider = new AiProvider { Id = Guid.NewGuid(), Name = "Claude", Type = "claude-code", Model = "m" };
        db.Context.AiProviders.Add(provider);
        foreach (var id in new[] { "ffffffff", "88888888", "11111111" })
        {
            db.Context.AiAgents.Add(new AiAgent
            {
                Id = Guid.Parse($"{id}-0000-0000-0000-000000000000"),
                AiProviderId = provider.Id,
                Name = "Same",
            });
            await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        var controller = new AiAgentsController(Mock.Of<IAgentAdapterRegistry>().WithDeclaredTraits(), db.Context, new ProviderStore(db.Context), new AiUsageLeases(), Moq.Mock.Of<ILD.Core.Services.Interfaces.ILocalNameChanges>());

        var paged = new List<Guid>();
        for (var skip = 0; skip < 3; skip++)
        {
            var page = Assert.IsType<OkObjectResult>(await controller.GetAll(skip, take: 1));
            paged.AddRange(((IEnumerable<object>)page.Value!)
                .Select(a => (Guid)a.GetType().GetProperty("id")!.GetValue(a)!));
        }

        var byId = await db.Context.AiAgents.OrderBy(a => a.Id).Select(a => a.Id).ToListAsync(TestContext.Current.CancellationToken);
        Assert.Equal(byId, paged);
    }
}
