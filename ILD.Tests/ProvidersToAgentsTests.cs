using ILD.Core.Services.Remote;
using ILD.Data.Entities;
using ILD.Data.Migrations;
using Microsoft.EntityFrameworkCore;

namespace ILD.Tests;

/// <summary>
/// The copy of providers into agents (ADR-0054) as SQLite runs it, over the columns and table the next migration drops.
/// This is not the PostgreSQL migration: how the SQL behaves on PostgreSQL is untested.
/// </summary>
public sealed class ProvidersToAgentsTests : IDisposable
{
    private static readonly DateTime At = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<Guid> ProviderAsync(string name, bool isDefault, int age, params string[] tags)
    {
        var provider = new AiProvider { Id = Guid.NewGuid(), Name = name, Type = "claude-code", LegacyModel = "m", Parallelism = 2, CreatedAt = At.AddDays(-age) };
        _db.Context.AiProviders.Add(provider);
        await _db.Context.SaveChangesAsync(Ct);
        await _db.Context.Database.ExecuteSqlInterpolatedAsync($@"UPDATE ""AiProviders"" SET ""IsDefault"" = {isDefault} WHERE ""Id"" = {provider.Id}", Ct);
        foreach (var tag in tags)
            await _db.Context.Database.ExecuteSqlInterpolatedAsync(
                $@"INSERT INTO ""AiProviderTags"" VALUES ({Guid.NewGuid()}, {provider.Id}, {tag}, {AiAgentTag.Normalize(tag)}, {At})", Ct);
        return provider.Id;
    }

    private Task CreateOldSchemaAsync()
        => _db.Context.Database.ExecuteSqlRawAsync(@"
            ALTER TABLE ""AiProviders"" ADD COLUMN ""IsDefault"" INTEGER NOT NULL DEFAULT 0;
            CREATE TABLE ""AiProviderTags"" (""Id"" TEXT PRIMARY KEY, ""AiProviderId"" TEXT, ""Name"" TEXT, ""NormalizedName"" TEXT, ""CreatedAt"" TEXT)", Ct);

    private Task MigrateAsync() => _db.Context.Database.ExecuteSqlRawAsync(ProvidersToAgents.Sql, Ct);

    [Fact]
    public async Task Every_provider_gets_one_agent_with_its_id_name_tags_and_default_mark_and_no_settings()
    {
        await CreateOldSchemaAsync();
        var plain = await ProviderAsync("Plain", isDefault: false, age: 9);
        var marked = await ProviderAsync("Marked", isDefault: true, age: 1, "QA", "Fast");

        await MigrateAsync();

        await using var db = _db.Fresh();
        var agents = await db.AiAgents.Include(a => a.Tags).Include(a => a.AiProvider).ToListAsync(Ct);
        Assert.Equal(2, agents.Count);
        Assert.All(agents, a =>
        {
            Assert.Equal(a.Id, a.AiProviderId);
            Assert.Equal(a.AiProvider!.Name, a.Name);
            Assert.Equal(a.AiProvider.CreatedAt, a.CreatedAt);
            Assert.Equal((null, null, null, null, null), (a.Parallelism, a.LegacyModel, a.LegacyMcpServersJson, a.ExtraArgs, a.LegacyOpencodeConfigJson));
        });
        Assert.Equal(marked, Assert.Single(agents, a => a.IsDefault).Id);
        Assert.Equal(["Fast", "QA"], agents.Single(a => a.Id == marked).Tags.Select(t => t.Name).Order());
        Assert.Empty(agents.Single(a => a.Id == plain).Tags);

        // A chat stores the id it was started on, and a work item its override: both still resolve.
        var store = new ILD.Data.Stores.ProviderStore(db);
        Assert.Equal("Plain", (await store.GetAiAgentByIdAsync(plain))!.Name);
        var (overridden, _) = await AiNodeProviderResolver.ResolveAsync(store, "qa", new AiAgentOverride(RemoteAiProviderOverrideMode.OverrideAll, plain));
        Assert.Equal("Plain", overridden!.Name);
    }

    [Theory]
    [InlineData(true, true, "Older marked")]
    [InlineData(false, false, "Oldest")]
    public async Task Without_exactly_one_marked_provider_the_oldest_marked_or_else_the_oldest_becomes_the_default(
        bool first, bool second, string expected)
    {
        await CreateOldSchemaAsync();
        await ProviderAsync("Oldest", isDefault: false, age: 30);
        await ProviderAsync("Newer marked", second, age: 1);
        await ProviderAsync("Older marked", first, age: 2);

        await MigrateAsync();

        await using var db = _db.Fresh();
        Assert.Equal(expected, (await db.AiAgents.SingleAsync(a => a.IsDefault, Ct)).Name);
    }
}
