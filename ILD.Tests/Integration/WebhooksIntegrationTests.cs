using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ILD.Data;
using ILD.Data.Entities;
using ILD.Data.Enums;
using Microsoft.Extensions.DependencyInjection;

namespace ILD.Tests.Integration;

public class WebhooksIntegrationTests(SharedApiFactory factory) : IClassFixture<SharedApiFactory>
{
    [Fact]
    public async Task Forgejo_with_token_but_no_secret_configured_returns_401()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        // No RemoteProvider.WebhookSecret configured -> verifier rejects with 401.
        var response = await client.PostAsJsonAsync("/api/v1/webhooks/forgejo", new { }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Forgejo_reaches_the_HMAC_check_with_no_token_and_with_one_that_is_no_longer_valid()
    {
        var client = factory.CreateClient();
        var anonymous = await client.PostAsJsonAsync("/api/v1/webhooks/forgejo", new { }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.DoesNotContain("No authentication token provided", await anonymous.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        // A webhook set up before, whose URL still carries a token that has since ended, keeps reaching the signature check.
        var response = await client.PostAsJsonAsync("/api/v1/webhooks/forgejo?access_token=ended", new { }, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        // The controller's own 401, not the authentication scheme's: the request
        // was let through and then refused by the signature check.
        Assert.DoesNotContain("No authentication token provided", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task GitHub_with_token_but_no_secret_configured_returns_401()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/webhooks/github")
        {
            Content = JsonContent.Create(new { }),
        };
        request.Headers.Add("X-GitHub-Event", "pull_request");
        request.Headers.Add("X-Hub-Signature-256", "sha256=deadbeef");

        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    // The run's repository is on the first provider; the delivery is signed with the second one's secret.
    [InlineData("own", "other", false)]
    [InlineData("shared", "shared", true)]
    public async Task A_delivery_only_reaches_the_runs_of_a_provider_whose_secret_signed_it(string first, string second, bool merged)
    {
        var ct = TestContext.Current.CancellationToken;
        var unique = Guid.NewGuid().ToString("N");
        var prUrl = $"https://git.example.com/team/repo/pulls/{unique}";
        var runId = await SeedRunAsync(prUrl, first + unique, second + unique);
        var body = JsonSerializer.Serialize(new
        {
            action = "closed",
            repository = new { id = 42, full_name = "team/repo" },
            pull_request = new { number = 7, merged = true, html_url = prUrl },
        });
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/webhooks/github") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add("X-GitHub-Event", "pull_request");
        request.Headers.Add("X-Hub-Signature-256",
            "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(second + unique), Encoding.UTF8.GetBytes(body))));

        var response = await factory.CreateClient().SendAsync(request, ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var scope = factory.Services.CreateScope();
        Assert.Equal(merged, (await scope.ServiceProvider.GetRequiredService<AppDbContext>().LoopRuns.FindAsync([runId], ct))!.IsPrMerged);
    }

    private async Task<Guid> SeedRunAsync(string prUrl, string firstSecret, string secondSecret)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var providers = new[] { firstSecret, secondSecret }
            .Select(secret => new RemoteProvider { Id = Guid.NewGuid(), Name = Guid.NewGuid().ToString(), Type = "GitHub", Url = "https://git.example.com", WebhookSecret = secret })
            .ToArray();
        var repository = new Repository { Id = Guid.NewGuid(), Name = Guid.NewGuid().ToString(), RemoteProviderId = providers[0].Id, CloneUrl = "https://git.example.com/team/repo.git" };
        var template = new LoopTemplate { Id = Guid.NewGuid(), Name = $"template-{Guid.NewGuid():N}" };
        var version = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, VersionNumber = 1 };
        var run = new LoopRun
        {
            Id = Guid.NewGuid(),
            WorkItemId = Guid.NewGuid().ToString(),
            RepositoryId = repository.Id,
            LoopTemplateVersionId = version.Id,
            Status = LoopRunStatus.Completed,
            PrUrl = prUrl,
        };
        db.RemoteProviders.AddRange(providers);
        db.AddRange(repository, template, version, run);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return run.Id;
    }
}
