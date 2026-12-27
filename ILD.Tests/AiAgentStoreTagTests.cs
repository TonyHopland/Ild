using ILD.Data.Entities;
using ILD.Data.Stores;
using Microsoft.EntityFrameworkCore;

namespace ILD.Tests;

public class AiAgentStoreTagTests
{
    private static AiProvider MakeProvider(string name) => new()
    {
        Id = Guid.NewGuid(),
        Name = name,
        Type = "claude-code",
        Model = "m",
        CreatedAt = DateTime.UtcNow,
    };

    private static List<string> TagsOf(AppDbContext db, Guid agentId)
        => db.Set<AiAgentTag>().Where(t => t.AiAgentId == agentId).Select(t => t.Name).ToList();

    [Fact]
    public async Task The_database_refuses_a_second_holder_of_the_same_tag_whatever_its_case()
    {
        using var db = new TestDb();
        var a = MakeProvider("a");
        var b = MakeProvider("b");
        db.Context.AiAgents.AddRange(a.Agent(), b.Agent());
        await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Straight past the store: the invariant has to hold for any writer.
        await using var raw = db.Fresh();
        raw.Set<AiAgentTag>().Add(new AiAgentTag
        {
            Id = Guid.NewGuid(), AiAgentId = a.Id, Name = "qa", NormalizedName = "QA", CreatedAt = DateTime.UtcNow,
        });
        await raw.SaveChangesAsync(TestContext.Current.CancellationToken);
        raw.Set<AiAgentTag>().Add(new AiAgentTag
        {
            Id = Guid.NewGuid(), AiAgentId = b.Id, Name = "QA", NormalizedName = "QA", CreatedAt = DateTime.UtcNow,
        });

        await Assert.ThrowsAsync<DbUpdateException>(() => raw.SaveChangesAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_failed_save_does_not_move_the_tag_off_its_holder()
    {
        using var db = new TestDb();
        var store = new ProviderStore(db.Context);
        var holder = MakeProvider("holder");
        var victim = MakeProvider("victim");
        await store.CreateWithAgentAsync(holder, ["QA", "Fast"]);
        await store.CreateWithAgentAsync(victim);

        // Collide with `victim`'s id so the save fails after the move has been
        // staged — without one transaction around both, holder loses "QA".
        var collision = MakeProvider("collision");
        collision.Id = victim.Id;
        await Assert.ThrowsAnyAsync<Exception>(() => store.CreateWithAgentAsync(collision, ["qa"]));

        await using var verify = db.Fresh();
        Assert.Equal(["Fast", "QA"], TagsOf(verify, holder.Id).Order(StringComparer.OrdinalIgnoreCase));
        Assert.Single(verify.Set<AiAgentTag>().AsEnumerable(),
            t => string.Equals(t.Name, "qa", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Deleting_an_agent_deletes_its_tags_and_frees_the_names()
    {
        using var db = new TestDb();
        var gone = MakeProvider("gone");
        await new ProviderStore(db.Context).CreateWithAgentAsync(gone, ["QA", "Fast"]);

        await using (var other = db.Fresh())
        {
            var store = new ProviderStore(other);
            await other.AiAgents.Where(a => a.Id == gone.Id).ExecuteDeleteAsync(TestContext.Current.CancellationToken);
            await store.DeleteAiProviderAsync((await store.GetAiProviderByIdAsync(gone.Id))!);
        }

        await using (var verify = db.Fresh())
            Assert.Empty(verify.Set<AiAgentTag>());

        var next = MakeProvider("next");
        await using (var other = db.Fresh())
            await new ProviderStore(other).CreateWithAgentAsync(next, ["qa"]);

        await using var check = db.Fresh();
        Assert.Equal(["qa"], TagsOf(check, next.Id));
    }
}
