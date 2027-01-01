using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;
using Microsoft.Extensions.DependencyInjection;

namespace ILD.Tests.Integration;

/// <summary>What a person may send with their decision on an ask to open a pull request, over the HTTP API.</summary>
public class OpenPrApproveApiTests(OpenPrApproveApiTests.Host host) : IClassFixture<OpenPrApproveApiTests.Host>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public sealed class Host : IAsyncLifetime
    {
        public ApiFactory Factory { get; } = new();
        public HttpClient Operator { get; private set; } = null!;

        public async ValueTask InitializeAsync() => Operator = await Factory.CreateAuthenticatedClientAsync();

        public async ValueTask DisposeAsync() => await Factory.DisposeAsync();
    }

    private async Task<Guid> AskAsync(string kind, string payload)
    {
        using var scope = host.Factory.Services.CreateScope();
        var workItem = $"WI-{Guid.NewGuid():N}";
        var created = await scope.ServiceProvider.GetRequiredService<IRequestService>().CreateAsync(new NewRequest(
            kind, workItem, $"{kind}:{workItem}", payload, null, RequesterKinds.Run, Guid.NewGuid(), null), Ct);
        return created.Request!.Id;
    }

    private Task<Guid> AskToOpenAsync()
        => AskAsync(RequestKinds.OpenPr, new RequestPayloads.OpenPr(Guid.NewGuid(), "b", "main", "Asked title", "Asked body").ToJson());

    private async Task<JsonElement> ReadAsync(HttpResponseMessage response)
        => JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement.Clone();

    private async Task<string> StateOfAsync(Guid id)
        => (await ReadAsync(await host.Operator.GetAsync($"/api/v1/requests/{id}", Ct))).GetProperty("state").GetString()!;

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task An_empty_title_is_refused_and_nothing_is_decided(string title)
    {
        var id = await AskToOpenAsync();

        var response = await host.Operator.PostAsJsonAsync($"/api/v1/requests/{id}/approve", new { title, description = "x" }, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("title", (await ReadAsync(response)).GetProperty("error").GetString());
        Assert.Equal(RequestStates.Pending, await StateOfAsync(id));
    }

    [Fact]
    public async Task A_description_longer_than_the_forge_takes_is_refused()
    {
        var id = await AskToOpenAsync();

        var response = await host.Operator.PostAsJsonAsync($"/api/v1/requests/{id}/approve",
            new { description = new string('x', RequestPayloads.OpenPr.MaxBodyLength + 1) }, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(RequestStates.Pending, await StateOfAsync(id));
    }

    [Fact]
    public async Task A_title_or_description_for_another_kind_of_request_is_refused()
    {
        var id = await AskAsync(RequestKinds.IssueComment, new RequestPayloads.IssueComment("https://example.com/o/r/issues/1", "hi").ToJson());

        var response = await host.Operator.PostAsJsonAsync($"/api/v1/requests/{id}/approve", new { title = "A title" }, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(RequestStates.Pending, await StateOfAsync(id));
    }

    [Fact]
    public async Task A_long_reason_is_refused_for_another_kind_and_taken_for_a_pull_request()
    {
        var comment = await AskAsync(RequestKinds.IssueComment, new RequestPayloads.IssueComment("https://example.com/o/r/issues/1", "hi").ToJson());
        var open = await AskToOpenAsync();
        var body = new { reason = new string('r', Request.MaxReasonLength + 1) };

        var refused = await host.Operator.PostAsJsonAsync($"/api/v1/requests/{comment}/reject", body, Ct);
        var taken = await host.Operator.PostAsJsonAsync($"/api/v1/requests/{open}/reject", body, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains($"{Request.MaxReasonLength} characters", (await ReadAsync(refused)).GetProperty("error").GetString());
        Assert.Equal(RequestStates.Pending, await StateOfAsync(comment));
        Assert.Equal(HttpStatusCode.OK, taken.StatusCode);
        Assert.Equal(RequestStates.Rejected, await StateOfAsync(open));
    }
}
