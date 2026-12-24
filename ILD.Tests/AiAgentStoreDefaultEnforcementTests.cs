using ILD.Data.Entities;
using ILD.Data.Stores;
using Microsoft.EntityFrameworkCore;

namespace ILD.Tests;

public class AiAgentStoreDefaultEnforcementTests
{
    private static AiAgent MakeAgent(string name, bool isDefault) => new AiProvider
    {
        Id = Guid.NewGuid(),
        Name = name,
        Type = "opencode",
        BaseUrl = "https://example.com",
        Model = "gpt-test",
        CreatedAt = DateTime.UtcNow,
    }.Agent(isDefault);

    private static Task CreateAsync(ProviderStore store, AiAgent agent) => store.CreateAiProviderAsync(agent.AiProvider!, agent);

    [Fact]
    public async Task Creating_agent_as_default_clears_previous_default()
    {
        using var db = new TestDb();
        var store = new ProviderStore(db.Context);

        var first = MakeAgent("first", isDefault: true);
        await CreateAsync(store, first);

        var second = MakeAgent("second", isDefault: true);
        await CreateAsync(store, second);

        using var verify = db.Fresh();
        var firstReloaded = await verify.AiAgents.FindAsync([first.Id], TestContext.Current.CancellationToken);
        var secondReloaded = await verify.AiAgents.FindAsync([second.Id], TestContext.Current.CancellationToken);
        Assert.False(firstReloaded!.IsDefault);
        Assert.True(secondReloaded!.IsDefault);
    }

    [Fact]
    public async Task Creating_non_default_agent_leaves_existing_default_intact()
    {
        using var db = new TestDb();
        var store = new ProviderStore(db.Context);

        var first = MakeAgent("first", isDefault: true);
        await CreateAsync(store, first);

        var second = MakeAgent("second", isDefault: false);
        await CreateAsync(store, second);

        using var verify = db.Fresh();
        var firstReloaded = await verify.AiAgents.FindAsync([first.Id], TestContext.Current.CancellationToken);
        var secondReloaded = await verify.AiAgents.FindAsync([second.Id], TestContext.Current.CancellationToken);
        Assert.True(firstReloaded!.IsDefault);
        Assert.False(secondReloaded!.IsDefault);
    }

    [Fact]
    public async Task Updating_agent_to_default_clears_previous_default()
    {
        using var db = new TestDb();
        var store = new ProviderStore(db.Context);

        var first = MakeAgent("first", isDefault: true);
        var second = MakeAgent("second", isDefault: false);
        await CreateAsync(store, first);
        await CreateAsync(store, second);

        // Promote second to default via update.
        var loaded = (await store.GetAiAgentByIdAsync(second.Id))!;
        await store.UpdateAiAgentAsync(loaded, makeDefault: true);

        using var verify = db.Fresh();
        var firstReloaded = await verify.AiAgents.FindAsync([first.Id], TestContext.Current.CancellationToken);
        var secondReloaded = await verify.AiAgents.FindAsync([second.Id], TestContext.Current.CancellationToken);
        Assert.False(firstReloaded!.IsDefault);
        Assert.True(secondReloaded!.IsDefault);
        Assert.Single(verify.AiAgents.Where(p => p.IsDefault));
    }

    [Fact]
    public async Task Failed_create_rolls_back_clearing_of_previous_default()
    {
        using var db = new TestDb();
        var store = new ProviderStore(db.Context);

        var currentDefault = MakeAgent("currentDefault", isDefault: true);
        var victim = MakeAgent("victim", isDefault: false);
        await CreateAsync(store, currentDefault);
        await CreateAsync(store, victim);

        // Collide with `victim` (not the default) so the ExecuteUpdate inside
        // the transaction actually demotes `currentDefault` before Add throws —
        // otherwise the test would pass even without rollback.
        var collision = MakeAgent("collision", isDefault: true);
        collision.Id = victim.Id;

        await Assert.ThrowsAnyAsync<Exception>(() => CreateAsync(store, collision));

        using var verify = db.Fresh();
        var reloaded = await verify.AiAgents.FindAsync([currentDefault.Id], TestContext.Current.CancellationToken);
        Assert.True(reloaded!.IsDefault);
        Assert.Single(verify.AiAgents.Where(p => p.IsDefault));
    }

    [Fact]
    public async Task A_save_read_before_the_agent_became_the_default_does_not_take_the_mark_off()
    {
        using var db = new TestDb();
        var store = new ProviderStore(db.Context);
        await CreateAsync(store, MakeAgent("first", isDefault: true));
        var second = MakeAgent("second", isDefault: false);
        await CreateAsync(store, second);
        var stale = (await store.GetAiAgentByIdAsync(second.Id))!;

        await using (var other = db.Fresh())
        {
            var otherStore = new ProviderStore(other);
            var promoted = (await otherStore.GetAiAgentByIdAsync(second.Id))!;
            await otherStore.UpdateAiAgentAsync(promoted, makeDefault: true);
        }
        stale.Name = "renamed";
        await store.UpdateAiAgentAsync(stale);

        using var verify = db.Fresh();
        var marked = Assert.Single(verify.AiAgents.Where(a => a.IsDefault));
        Assert.Equal((second.Id, "renamed"), (marked.Id, marked.Name));
    }

    [Fact]
    public async Task A_save_read_while_the_agent_was_the_default_does_not_take_the_mark_back()
    {
        using var db = new TestDb();
        var store = new ProviderStore(db.Context);
        var first = MakeAgent("first", isDefault: true);
        await CreateAsync(store, first);
        var second = MakeAgent("second", isDefault: false);
        await CreateAsync(store, second);
        var stale = (await store.GetAiAgentByIdAsync(first.Id))!;

        await using (var other = db.Fresh())
        {
            var otherStore = new ProviderStore(other);
            var promoted = (await otherStore.GetAiAgentByIdAsync(second.Id))!;
            await otherStore.UpdateAiAgentAsync(promoted, makeDefault: true);
        }
        stale.Name = "renamed";
        await store.UpdateAiAgentAsync(stale);

        using var verify = db.Fresh();
        Assert.Equal(second.Id, Assert.Single(verify.AiAgents.Where(a => a.IsDefault)).Id);
        Assert.Equal("renamed", verify.AiAgents.Single(a => a.Id == first.Id).Name);
    }

    // The 409 for two saves taking the default at once rests on this.
    [Fact]
    public async Task The_database_refuses_a_second_default()
    {
        using var db = new TestDb();
        await CreateAsync(new ProviderStore(db.Context), MakeAgent("first", isDefault: true));

        // Straight past the store: the invariant has to hold for any writer.
        await using var raw = db.Fresh();
        raw.AiAgents.Add(MakeAgent("second", isDefault: true));

        await Assert.ThrowsAsync<DbUpdateException>(() => raw.SaveChangesAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task At_most_one_default_after_multiple_promotions()
    {
        using var db = new TestDb();
        var store = new ProviderStore(db.Context);

        var a = MakeAgent("a", isDefault: true);
        var b = MakeAgent("b", isDefault: false);
        var c = MakeAgent("c", isDefault: false);
        await CreateAsync(store, a);
        await CreateAsync(store, b);
        await CreateAsync(store, c);

        var bLoaded = (await store.GetAiAgentByIdAsync(b.Id))!;
        await store.UpdateAiAgentAsync(bLoaded, makeDefault: true);

        var cLoaded = (await store.GetAiAgentByIdAsync(c.Id))!;
        await store.UpdateAiAgentAsync(cLoaded, makeDefault: true);

        using var verify = db.Fresh();
        var defaults = verify.AiAgents.Where(p => p.IsDefault).ToList();
        Assert.Single(defaults);
        Assert.Equal(c.Id, defaults[0].Id);
    }
}
