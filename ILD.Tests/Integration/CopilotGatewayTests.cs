using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using ILD.Core.Services.Implementations.ModelGateway;
using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace ILD.Tests.Integration;

public class CopilotGatewayTests : IClassFixture<CopilotGatewayTests.Gateway>
{
    private const string UserJson = """
        {"login":"someone","endpoints":{"api":"https://api.individual.githubcopilot.com","telemetry":"https://telemetry.individual.githubcopilot.com"},"note":"https://github.com/stays"}
        """;

    private readonly Gateway gateway;

    public CopilotGatewayTests(Gateway gateway)
    {
        this.gateway = gateway;
        gateway.Reset();
    }

    public sealed class Gateway : IAsyncLifetime
    {
        private WebApplication _upstream = null!;
        private int _unlistedHits;
        private readonly StubSource _source = new();

        public ApiFactory Factory { get; private set; } = null!;
        public string? SeenAuthorization { get; private set; }
        public string? SeenAcceptEncoding { get; private set; }
        public int UnlistedHits => _unlistedHits;
        public List<string> RejectedRoutes => _source.RejectedRoutes;

        public void Reset()
        {
            SeenAuthorization = SeenAcceptEncoding = null;
            _unlistedHits = 0;
            RejectedRoutes.Clear();
        }

        public async ValueTask InitializeAsync()
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            _upstream = builder.Build();
            _upstream.MapGet("/copilot_internal/managed_settings", (HttpRequest request) =>
            {
                SeenAuthorization = request.Headers.Authorization.ToString();
                return Results.StatusCode(401);
            });
            _upstream.Map("/{**rest}", (HttpContext context) =>
            {
                Interlocked.Increment(ref _unlistedHits);
                return Results.Text("{\"token\":\"tid=minted-copilot-token\"}", "application/json");
            });
            _upstream.MapGet("/copilot_internal/user", (HttpRequest request) =>
            {
                SeenAuthorization = request.Headers.Authorization.ToString();
                SeenAcceptEncoding = request.Headers.AcceptEncoding.ToString();
                return Results.Text(UserJson, "application/json");
            });
            await _upstream.StartAsync(TestContext.Current.CancellationToken);
            var upstreamUrl = _upstream.Urls.First();

            var certificates = Directory.CreateTempSubdirectory("ild-gw-tls-").FullName;
            var tls = GatewayTlsEndpoint.Create(8442, certificates, (name, _) => Path.Combine(certificates, name));
            Factory = new ApiFactory(configureServices: services =>
            {
                services.AddSingleton(tls);
                _source.Upstream = new Uri(upstreamUrl);
                services.AddSingleton<IModelCredentialSource>(_source);
            });
        }

        public async ValueTask DisposeAsync()
        {
            await _upstream.DisposeAsync();
            await Factory.DisposeAsync();
        }
    }

    private async Task<ModelGatewayLeaseHolder> OpenAsync()
    {
        var provider = new AiProvider { Id = Guid.NewGuid(), Name = "copilot-gw", Type = "copilot", BaseUrl = "", Model = "" };
        await using var scope = gateway.Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IProviderStore>().CreateWithAgentAsync(provider);
        var lease = gateway.Factory.Services.GetRequiredService<IModelGatewayRegistry>()
            .Open(provider.Id, Guid.NewGuid(), "http://localhost", GatewayRoutes.ModelHosts(provider));
        return new ModelGatewayLeaseHolder(lease);
    }

    private sealed class ModelGatewayLeaseHolder(ILD.Data.DTOs.ModelGatewayLease lease) : IDisposable
    {
        public string GitHubToken => lease.GitHubPlaceholder;
        public void Dispose() => lease.Dispose();
    }

    private HttpRequestMessage Request(string path, string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.AcceptEncoding.ParseAdd("gzip");
        return request;
    }

    [Fact]
    public async Task The_user_answer_has_its_copilot_endpoints_rewritten_to_the_gateway_and_the_token_swapped()
    {
        using var lease = await OpenAsync();

        var request = Request("/gateway/github/copilot_internal/user", lease.GitHubToken);
        request.Headers.Host = "ild-api:8442";
        using var response = await gateway.Factory.CreateClient().SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement;
        Assert.Equal("https://ild-api:8442/_ep/api.individual.githubcopilot.com", body.GetProperty("endpoints").GetProperty("api").GetString());
        Assert.Equal("https://ild-api:8442/_ep/telemetry.individual.githubcopilot.com", body.GetProperty("endpoints").GetProperty("telemetry").GetString());
        Assert.Equal("https://github.com/stays", body.GetProperty("note").GetString());
        Assert.Equal("Bearer gho_real", gateway.SeenAuthorization);
        Assert.Equal("", gateway.SeenAcceptEncoding);
    }

    [Fact]
    public async Task Only_copilot_hosts_are_routed_through_the_endpoint_prefix()
    {
        using var lease = await OpenAsync();
        var client = gateway.Factory.CreateClient();

        using var foreign = await client.SendAsync(Request("/gateway/github/_ep/attacker.example.test/models", lease.GitHubToken), TestContext.Current.CancellationToken);
        using var suffixTrick = await client.SendAsync(Request("/gateway/github/_ep/api.githubcopilot.com.example.test/models", lease.GitHubToken), TestContext.Current.CancellationToken);
        using var otherGitHubApi = await client.SendAsync(Request("/gateway/github/user/repos", lease.GitHubToken), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, suffixTrick.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, otherGitHubApi.StatusCode);
    }

    [Fact]
    public async Task A_copilot_internal_path_off_the_list_is_refused_and_never_reaches_the_provider()
    {
        using var lease = await OpenAsync();

        using var response = await gateway.Factory.CreateClient()
            .SendAsync(Request("/gateway/github/copilot_internal/v2/token", lease.GitHubToken), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(0, gateway.UnlistedHits);
        Assert.DoesNotContain("minted-copilot-token", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_401_from_the_provider_tells_the_credential_source_it_was_rejected()
    {
        using var lease = await OpenAsync();

        using var response = await gateway.Factory.CreateClient()
            .SendAsync(Request("/gateway/github/copilot_internal/managed_settings", lease.GitHubToken), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal([GatewayRoutes.GitHub], gateway.RejectedRoutes);
    }

    private sealed class StubSource : IModelCredentialSource
    {
        public Uri Upstream { get; set; } = null!;
        public List<string> RejectedRoutes { get; } = [];

        public Task<ModelCredential?> ResolveAsync(AiProvider provider, string route, CancellationToken ct)
            => Task.FromResult<ModelCredential?>(new ModelCredential(Upstream, "gho_real", ModelCredential.NoHeaders));

        public void Rejected(AiProvider provider, string route) => RejectedRoutes.Add(route);
    }
}
