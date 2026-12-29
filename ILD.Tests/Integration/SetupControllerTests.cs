using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ILD.Tests.Integration;

public sealed class SetupControllerTests : IDisposable
{
    private readonly ApiFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<T> WithDb<T>(Func<AppDbContext, Task<T>> action)
    {
        using var scope = _factory.Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    /// <summary>The state of a fresh instance as a person sees it: example loops are installed, nothing else.</summary>
    private Task ClearAsync() => WithDb(async db =>
    {
        db.Repositories.RemoveRange(db.Repositories);
        db.RemoteProviders.RemoveRange(db.RemoteProviders);
        db.AiProviders.RemoveRange(db.AiProviders);
        await db.SaveChangesAsync();
        return 0;
    });

    private Task ArchiveAllTemplatesAsync() => WithDb(async db =>
    {
        await db.LoopTemplates.ExecuteUpdateAsync(s => s.SetProperty(t => t.IsArchived, true), Ct);
        return 0;
    });

    private Task AddCodeHostAsync() => WithDb(async db =>
    {
        db.RemoteProviders.Add(new RemoteProvider { Id = Guid.NewGuid(), Name = "setup-only-host", Type = "forgejo", Url = "https://example.invalid", CreatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        return 0;
    });

    private Task<Guid> AddRepositoryAsync() => WithDb(async db =>
    {
        var provider = new RemoteProvider { Id = Guid.NewGuid(), Name = "setup-host", Type = "forgejo", Url = "https://example.invalid", CreatedAt = DateTime.UtcNow };
        db.RemoteProviders.Add(provider);
        var repository = new Repository
        {
            Id = Guid.NewGuid(), Name = "setup-repo", CloneUrl = "https://example.invalid/r.git",
            RemoteProviderId = provider.Id, CreatedAt = DateTime.UtcNow,
        };
        db.Repositories.Add(repository);
        await db.SaveChangesAsync();
        return repository.Id;
    });

    private Task AddProviderAsync() => WithDb(async db =>
    {
        db.AiProviders.Add(new AiProvider { Id = Guid.NewGuid(), Name = "setup-ai", Type = "opencode", BaseUrl = "https://a.example.com", Model = "m", CreatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        return 0;
    });

    private async Task<JsonElement> GetAsync()
    {
        var client = await _factory.CreateAuthenticatedClientAsync();
        var response = await client.GetAsync("/api/v1/setup", Ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private Task<string?> StoredStateAsync() => WithDb(async db =>
        (await db.AppSettings.FirstOrDefaultAsync(s => s.Key == AppSettingKeys.SetupState, Ct))?.Value);

    [Fact]
    public async Task A_fresh_instance_shows_the_checklist_with_only_the_loops_done()
    {
        await ClearAsync();

        var status = await GetAsync();

        Assert.True(status.GetProperty("showChecklist").GetBoolean());
        Assert.False(status.GetProperty("hasRepository").GetBoolean());
        Assert.False(status.GetProperty("hasAiProvider").GetBoolean());
        Assert.True(status.GetProperty("hasLoopTemplate").GetBoolean());
        Assert.False(status.GetProperty("canRun").GetBoolean());
        Assert.False(status.GetProperty("hasWorkItem").GetBoolean());
        Assert.False(status.GetProperty("hasCodeHost").GetBoolean());
        Assert.Equal(AppSettingKeys.SetupStarted, await StoredStateAsync());
    }

    [Fact]
    public async Task A_code_host_without_a_repository_is_reported_apart_from_the_repository()
    {
        await ClearAsync();
        await AddCodeHostAsync();

        var status = await GetAsync();

        Assert.True(status.GetProperty("hasCodeHost").GetBoolean());
        Assert.False(status.GetProperty("hasRepository").GetBoolean());
        Assert.True(status.GetProperty("showChecklist").GetBoolean());
    }

    [Fact]
    public async Task A_started_checklist_stays_until_the_first_work_item_exists()
    {
        await ClearAsync();
        await GetAsync();
        var repositoryId = await AddRepositoryAsync();
        await AddProviderAsync();

        var ready = await GetAsync();

        Assert.True(ready.GetProperty("canRun").GetBoolean());
        Assert.False(ready.GetProperty("hasWorkItem").GetBoolean());
        Assert.True(ready.GetProperty("showChecklist").GetBoolean());
        Assert.Equal(AppSettingKeys.SetupStarted, await StoredStateAsync());

        var client = await _factory.CreateAuthenticatedClientAsync();
        var created = await client.PostAsJsonAsync("/api/v1/workitems",
            new { title = "first", description = "", repositoryId = repositoryId.ToString() }, Ct);
        created.EnsureSuccessStatusCode();

        var done = await GetAsync();

        Assert.True(done.GetProperty("hasWorkItem").GetBoolean());
        Assert.False(done.GetProperty("showChecklist").GetBoolean());
        Assert.Equal(AppSettingKeys.SetupCompleted, await StoredStateAsync());
    }

    [Fact]
    public async Task Steps_tick_from_what_exists()
    {
        await ClearAsync();
        await AddRepositoryAsync();

        var status = await GetAsync();

        Assert.True(status.GetProperty("hasRepository").GetBoolean());
        Assert.False(status.GetProperty("hasAiProvider").GetBoolean());
        Assert.True(status.GetProperty("showChecklist").GetBoolean());
    }

    [Fact]
    public async Task An_instance_with_all_three_never_shows_the_checklist_and_remembers_it()
    {
        await ClearAsync();
        await AddRepositoryAsync();
        await AddProviderAsync();

        var status = await GetAsync();

        Assert.False(status.GetProperty("showChecklist").GetBoolean());
        Assert.True(status.GetProperty("canRun").GetBoolean());
        Assert.Equal(AppSettingKeys.SetupCompleted, await StoredStateAsync());
    }

    [Fact]
    public async Task Deleting_the_last_repository_later_does_not_bring_the_checklist_back()
    {
        await ClearAsync();
        await AddRepositoryAsync();
        await AddProviderAsync();
        await GetAsync();

        await WithDb(async db =>
        {
            db.Repositories.RemoveRange(db.Repositories);
            await db.SaveChangesAsync();
            return 0;
        });
        var status = await GetAsync();

        Assert.False(status.GetProperty("hasRepository").GetBoolean());
        Assert.False(status.GetProperty("canRun").GetBoolean());
        Assert.False(status.GetProperty("showChecklist").GetBoolean());
    }

    [Fact]
    public async Task Dismissing_hides_the_checklist_for_good()
    {
        await ClearAsync();
        var client = await _factory.CreateAuthenticatedClientAsync();

        var response = await client.PostAsync("/api/v1/setup/dismiss", null, Ct);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.False((await GetAsync()).GetProperty("showChecklist").GetBoolean());
        Assert.Equal(AppSettingKeys.SetupDismissed, await StoredStateAsync());
    }

    [Fact]
    public async Task Archived_templates_do_not_count_as_a_loop()
    {
        await ClearAsync();
        await ArchiveAllTemplatesAsync();

        var status = await GetAsync();

        Assert.False(status.GetProperty("hasLoopTemplate").GetBoolean());
        Assert.True(status.GetProperty("showChecklist").GetBoolean());
    }

    [Fact]
    public async Task Importing_the_example_loops_adds_the_missing_ones_and_ticks_the_step()
    {
        await ClearAsync();
        await ArchiveAllTemplatesAsync();
        var client = await _factory.CreateAuthenticatedClientAsync();

        var response = await client.PostAsync("/api/v1/setup/example-loops", null, Ct);

        response.EnsureSuccessStatusCode();
        var imported = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("imported").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Equivalent(new[] { "Develop", "Prototype", "Ask", "Review" }, imported);
        Assert.True((await GetAsync()).GetProperty("hasLoopTemplate").GetBoolean());

        var again = await client.PostAsync("/api/v1/setup/example-loops", null, Ct);
        Assert.Empty((await again.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("imported").EnumerateArray());
    }

    [Fact]
    public async Task The_first_ai_provider_becomes_the_default_and_a_later_one_does_not()
    {
        await ClearAsync();
        var client = await _factory.CreateAuthenticatedClientAsync();

        async Task<bool> CreateAsync(string name)
        {
            var response = await client.PostAsJsonAsync("/api/v1/aiproviders",
                new { name, type = "opencode", baseUrl = "https://a.example.com", model = "m", isDefault = false }, Ct);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            var id = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetString();
            return (await client.GetFromJsonAsync<JsonElement>($"/api/v1/aiagents/{id}", Ct)).GetProperty("isDefault").GetBoolean();
        }

        Assert.True(await CreateAsync("first"));
        Assert.False(await CreateAsync("second"));
    }

    [Fact]
    public async Task An_unreachable_work_item_server_answers_503_and_leaves_the_state_alone()
    {
        var workItems = new Moq.Mock<ILD.Core.Services.Interfaces.IWorkItemManager>();
        workItems.Setup(m => m.CountAsync(Moq.It.IsAny<ILD.Core.Services.Interfaces.WorkItemListQuery>()))
            .Throws(new HttpRequestException("down"));
        using var factory = new ApiFactory(configureServices: services =>
        {
            services.RemoveAll<ILD.Core.Services.Interfaces.IWorkItemManager>();
            services.AddScoped(_ => workItems.Object);
        });
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.RemoteProviders.RemoveRange(db.RemoteProviders);
            db.Repositories.RemoveRange(db.Repositories);
            db.AiProviders.RemoveRange(db.AiProviders);
            var provider = new RemoteProvider { Id = Guid.NewGuid(), Name = "h", Type = "forgejo", Url = "https://example.invalid", CreatedAt = DateTime.UtcNow };
            db.RemoteProviders.Add(provider);
            db.Repositories.Add(new Repository { Id = Guid.NewGuid(), Name = "r", CloneUrl = "https://example.invalid/r.git", RemoteProviderId = provider.Id, CreatedAt = DateTime.UtcNow });
            db.AiProviders.Add(new AiProvider { Id = Guid.NewGuid(), Name = "a", Type = "opencode", BaseUrl = "https://a.example.com", Model = "m", CreatedAt = DateTime.UtcNow });
            db.AppSettings.Add(new AppSetting { Key = AppSettingKeys.SetupState, Value = AppSettingKeys.SetupStarted });
            await db.SaveChangesAsync(Ct);
        }
        var client = await factory.CreateAuthenticatedClientAsync();

        var response = await client.GetAsync("/api/v1/setup", Ct);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        using var after = factory.Services.CreateScope();
        var state = await after.ServiceProvider.GetRequiredService<AppDbContext>().AppSettings
            .SingleAsync(s => s.Key == AppSettingKeys.SetupState, Ct);
        Assert.Equal(AppSettingKeys.SetupStarted, state.Value);
    }
}
