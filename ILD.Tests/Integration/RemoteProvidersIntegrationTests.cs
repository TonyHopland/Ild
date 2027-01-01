using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.RunHosts;
using ILD.Data.Entities;
using Microsoft.Extensions.DependencyInjection;

namespace ILD.Tests.Integration;

public class RemoteProvidersIntegrationTests(SharedApiFactory factory) : IClassFixture<SharedApiFactory>
{
    [Fact]
    public async Task GetAll_with_token_returns_200_and_empty_array()
    {
        // Own host: it asserts the whole provider list is empty.
        await using var ownHost = new ApiFactory();
        var client = await ownHost.CreateAuthenticatedClientAsync();
        var response = await client.GetAsync("/api/v1/remoteproviders", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var items = await response.Content.ReadFromJsonAsync<object[]>(TestContext.Current.CancellationToken);
        Assert.Empty(items!);
    }

    [Fact]
    public async Task GetTypes_with_token_returns_only_implemented_provider_types()
    {
        var client = await factory.CreateAuthenticatedClientAsync();

        var response = await client.GetAsync("/api/v1/remoteproviders/types", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var items = await response.Content.ReadFromJsonAsync<RemoteProviderTypeResponse[]>(TestContext.Current.CancellationToken);
        Assert.NotNull(items);
        Assert.Equal(new[] { "AzureDevOps", "Forgejo", "GitHub" }, items!.Select(i => i.Type).OrderBy(t => t).ToArray());
    }

    private static HttpClient CreateAgentClient(ApiFactory factory)
    {
        var client = factory.CreateClient();
        var token = factory.Services.IssueAgentToken();
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<string> SeedProviderAsync(ApiFactory factory, string type, string url)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var provider = new RemoteProvider { Id = Guid.NewGuid(), Name = "prov", Type = type, Url = url, ApiKey = "k-123" };
        db.RemoteProviders.Add(provider);
        await db.SaveChangesAsync();
        return provider.Id.ToString();
    }

    [Fact]
    public async Task A_client_that_still_sends_a_webhook_secret_can_create_and_update_a_provider()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await factory.CreateAuthenticatedClientAsync();
        var request = new { name = "old client", type = "Forgejo", baseUrl = "https://git.example.com", webhookSecret = "left-over" };

        var created = await client.PostAsJsonAsync("/api/v1/remoteproviders", request, ct);
        Assert.True(created.IsSuccessStatusCode, $"create -> {(int)created.StatusCode}");
        var body = await created.Content.ReadFromJsonAsync<JsonElement>(ct);
        var updated = await client.PutAsJsonAsync($"/api/v1/remoteproviders/{body.GetProperty("id").GetString()}", request, ct);
        Assert.True(updated.IsSuccessStatusCode, $"update -> {(int)updated.StatusCode}");

        foreach (var response in new[] { body, await updated.Content.ReadFromJsonAsync<JsonElement>(ct) })
        {
            Assert.False(response.TryGetProperty("webhookSecret", out _));
            Assert.False(response.TryGetProperty("hasWebhookSecret", out _));
        }
    }

    [Fact]
    public async Task A_commit_identity_is_the_providers_else_Settings_else_none_and_half_a_pair_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await factory.CreateAuthenticatedClientAsync();
        var providerId = await SeedProviderAsync(factory, "Forgejo", "https://git.example.com");
        var repositoryId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Repositories.Add(new Repository { Id = repositoryId, Name = "app", CloneUrl = "https://git.example.com/acme/app.git", RemoteProviderId = Guid.Parse(providerId) });
            await db.SaveChangesAsync(ct);
        }
        Task<CommitIdentity?> Used() => SavedCommitIdentity.ForRepositoryAsync(factory.Services.GetRequiredService<IServiceScopeFactory>(), repositoryId, ct);
        Task<HttpResponseMessage> PutProvider(object identity)
        {
            var body = JsonSerializer.SerializeToNode(identity)!.AsObject();
            (body["name"], body["type"], body["baseUrl"]) = ("prov", "Forgejo", "https://git.example.com");
            return client.PutAsJsonAsync($"/api/v1/remoteproviders/{providerId}", body, ct);
        }
        Task<HttpResponseMessage> PutSettings(string name, string email)
            => client.PutAsJsonAsync("/api/v1/settings/commit-identity", new { name, email }, ct);

        Assert.Null(await Used());

        Assert.Equal(HttpStatusCode.BadRequest, (await PutSettings("Ada", "")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PutSettings("Ada <x>", "ada@example.test")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PutSettings(" Ada ", "ada@example.test")).StatusCode);
        Assert.Equal(new CommitIdentity("Ada", "ada@example.test"), await Used());

        Assert.Equal(HttpStatusCode.BadRequest, (await PutProvider(new { commitName = "Grace" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PutProvider(new { commitName = "Grace", commitEmail = "grace@example.test" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PutProvider(new { })).StatusCode);
        Assert.Equal(new CommitIdentity("Grace", "grace@example.test"), await Used());

        Assert.Equal(HttpStatusCode.OK, (await PutProvider(new { commitName = "", commitEmail = "" })).StatusCode);
        Assert.Equal(new CommitIdentity("Ada", "ada@example.test"), await Used());

        Assert.Equal(HttpStatusCode.OK, (await PutSettings("", "")).StatusCode);
        Assert.Null(await Used());
        var read = await client.GetFromJsonAsync<JsonElement>("/api/v1/settings/commit-identity", ct);
        Assert.Equal("", read.GetProperty("name").GetString());
        Assert.NotEqual("", read.GetProperty("fallback").GetProperty("email").GetString());
    }

    [Fact]
    public async Task Test_returns_the_result_as_data_for_a_stored_provider()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        // Not an absolute URL, so the test answers without leaving the process.
        var id = await SeedProviderAsync(factory, "Forgejo", "not a url");

        var response = await client.PostAsync($"/api/v1/remoteproviders/{id}/test", null, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        Assert.False(body.GetProperty("ok").GetBoolean());
        Assert.Equal("Misconfigured", body.GetProperty("outcome").GetString());
        Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("message").GetString()));
        Assert.True(body.TryGetProperty("detail", out _));
    }

    [Fact]
    public async Task Test_rejects_a_malformed_id_and_an_unknown_one()
    {
        var client = await factory.CreateAuthenticatedClientAsync();

        var malformed = await client.PostAsync("/api/v1/remoteproviders/not-a-guid/test", null, TestContext.Current.CancellationToken);
        var unknown = await client.PostAsync($"/api/v1/remoteproviders/{Guid.NewGuid()}/test", null, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task Test_is_for_signed_in_users_only()
    {
        var id = await SeedProviderAsync(factory, "Forgejo", "not a url");

        var anonymous = await factory.CreateClient().PostAsync($"/api/v1/remoteproviders/{id}/test", null, TestContext.Current.CancellationToken);
        var agent = await CreateAgentClient(factory).PostAsync($"/api/v1/remoteproviders/{id}/test", null, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, agent.StatusCode);
    }

    private sealed class RemoteProviderTypeResponse
    {
        public string Type { get; set; } = string.Empty;
    }

    [Fact]
    public async Task GetAll_pages_providers_with_the_same_name_in_a_stable_order()
    {
        // Own host: the page order is asserted over every row the host holds.
        await using var ownHost = new ApiFactory();
        var client = await ownHost.CreateAuthenticatedClientAsync();
        var ids = new[] { "33333333-0000-0000-0000-000000000000", "22222222-0000-0000-0000-000000000000", "11111111-0000-0000-0000-000000000000" };
        using (var scope = ownHost.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            foreach (var id in ids)
                db.RemoteProviders.Add(new RemoteProvider { Id = Guid.Parse(id), Name = "forge", Type = "Forgejo", Url = "https://git.example.com" });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var paged = new List<string>();
        for (var skip = 0; skip < ids.Length; skip++)
        {
            var page = await client.GetFromJsonAsync<JsonElement[]>($"/api/v1/remoteproviders?skip={skip}&take=1", TestContext.Current.CancellationToken);
            paged.Add(Assert.Single(page!).GetProperty("id").GetString()!);
        }

        Assert.Equal(new[] { ids[2], ids[1], ids[0] }, paged);
    }
}
