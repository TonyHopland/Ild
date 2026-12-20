using System.Net;
using System.Net.Http.Headers;
using ILD.Api.Middleware;
using ILD.Core.Services.Implementations.ModelGateway;
using ILD.Core.Services.Implementations.Network;
using ILD.Core.Services.Interfaces;
using ILD.Data;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace ILD.Tests.Integration;

/// <summary>
/// The model gateway judged by the real network policy and logged by the real recorder (ADR-0031, ADR-0019): the middleware, the
/// policy, the entries in the database and the network log are all real; only the model provider is a loopback listener.
/// </summary>
public class ModelGatewayPolicyTests : IAsyncLifetime
{
    private readonly StubSource _source = new();
    private readonly List<string> _hits = [];
    private readonly LoggedRows _logged = new();
    private WebApplication _upstream = null!;
    private ApiFactory _factory = null!;
    private HttpClient _client = null!;
    private string _host = null!;
    private int _port;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _upstream = builder.Build();
        _upstream.Run(context =>
        {
            lock (_hits) _hits.Add(context.Request.Path.Value!);
            return context.Response.WriteAsync("upstream");
        });
        await _upstream.StartAsync(TestContext.Current.CancellationToken);
        var url = new Uri(_upstream.Urls.First());
        (_host, _port) = (url.Host, url.Port);
        _source.BaseUrl = url.ToString();

        // The "private" protection is on, and the upstream is on loopback: the proxy would refuse both; the gateway checks no address.
        _factory = new ApiFactory(configureServices: services =>
        {
            services.AddSingleton<IModelCredentialSource>(_source);
            services.AddSingleton<IProtectedDestinationSource>(new PrivateLoopback());
            services.AddSingleton<INetworkNotifier>(_logged);
        });
        _factory.UseKestrel(0);
        _factory.StartServer();
        _client = _factory.CreateDefaultClient();
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _upstream.DisposeAsync();
        await _factory.DisposeAsync();
    }

    private async Task SetModeAsync(string mode)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IAppSettingStore>().UpsertAsync(AppSettingKeys.NetworkMode, mode);
        _factory.Services.GetRequiredService<IEgressPolicy>().Invalidate();
    }

    private async Task AddEntryAsync(NetworkListKind kind, Guid? providerId)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<INetworkPolicyStore>()
            .AddEntryAsync(new NetworkPolicyEntry { Host = _host, ListKind = kind, AiProviderId = providerId });
        _factory.Services.GetRequiredService<IEgressPolicy>().Invalidate();
    }

    private async Task<(Guid Provider, string Token)> OpenAsync(Guid? owner = null, bool chat = false)
    {
        var provider = new AiProvider { Id = Guid.NewGuid(), Name = "gw-policy-" + Guid.NewGuid().ToString("N")[..6], Type = "opencode", BaseUrl = _source.BaseUrl, Model = "m" };
        await using var scope = _factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IProviderStore>().CreateAiProviderAsync(provider);
        var lease = _factory.Services.GetRequiredService<IModelGatewayRegistry>()
            .Open(provider.Id, owner ?? Guid.NewGuid(), "http://localhost", GatewayRoutes.ModelHosts(provider), chat);
        return (provider.Id, lease.GitHubPlaceholder);
    }

    private async Task<(HttpResponseMessage Response, string Body)> CallAsync(string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_client.BaseAddress!, "/gateway/upstream/chat/completions"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await _client.SendAsync(request, TestContext.Current.CancellationToken);
        return (response, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    // The recorder writes the row after the response, on the host's one SQLite connection. A statement of the test's own
    // beside that write makes it fail, and the recorder drops a row it could not write. So a test stays off the database
    // from a call until the recorder has announced that call's row, and only then reads it.
    private async Task<NetworkLogEntry> LogRowAsync(Guid provider)
    {
        try
        {
            await _logged.Of(provider).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        }
        catch (TimeoutException)
        {
            Assert.Fail("the call was not logged");
        }
        await using var scope = _factory.Services.CreateAsyncScope();
        var rows = (await scope.ServiceProvider.GetRequiredService<INetworkPolicyStore>().GetLogPageAsync(new NetworkLogQuery(100), TestContext.Current.CancellationToken)).Entries;
        return rows.Single(r => r.AiProviderId == provider);
    }

    private async Task AssertRowAsync(Guid provider, NetworkDecision decision)
    {
        var row = await LogRowAsync(provider);
        Assert.Equal(_host, row.Host);
        Assert.Equal(_port, row.Port);
        Assert.Equal(decision, row.Decision);
        Assert.Equal(ModelGatewayMiddleware.GatewayVia, row.Via);
        Assert.Null(row.Installer);
    }

    [Fact]
    public async Task The_proxy_refuses_both_a_LAN_address_and_the_loopback_upstream_used_here()
    {
        var snapshot = await _factory.Services.GetRequiredService<IEgressPolicy>().GetAsync(TestContext.Current.CancellationToken);

        Assert.Equal(ProtectedDestination.Private, snapshot.CheckAddresses([IPAddress.Parse("192.168.1.20")], isForward: false)!.ProtectedId);
        Assert.Equal(DestinationRefusal.LoopbackReason, snapshot.CheckAddresses([IPAddress.Loopback], isForward: false)!.Reason);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_call_is_logged_under_the_run_or_the_chat_that_owns_the_token(bool chat)
    {
        await SetModeAsync("monitor");
        var owner = Guid.NewGuid();
        var (provider, token) = await OpenAsync(owner, chat);

        await CallAsync(token);

        var row = await LogRowAsync(provider);
        Assert.Equal(chat ? null : owner, row.RunId);
        Assert.Equal(chat ? owner : null, row.ChatSessionId);
    }


    [Fact]
    public async Task Monitor_allows_the_call_and_logs_it_as_gateway_traffic()
    {
        await SetModeAsync("monitor");
        var (provider, token) = await OpenAsync();

        var (response, body) = await CallAsync(token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("upstream", body);
        await AssertRowAsync(provider, NetworkDecision.Advisory);
    }

    [Fact]
    public async Task Whitelist_refuses_an_upstream_that_is_not_listed_and_says_which_host_without_the_credential()
    {
        await SetModeAsync("whitelist");
        var (provider, token) = await OpenAsync();

        var (response, body) = await CallAsync(token);
        await AssertRowAsync(provider, NetworkDecision.Blocked);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains($"ILD's network policy refused {_host}", body);
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var name = (await scope.ServiceProvider.GetRequiredService<IProviderStore>().GetAiProviderByIdAsync(provider))!.Name;
            Assert.Contains($"provider '{name}'", body);
        }
        Assert.Contains("Settings > Network", body);
        Assert.DoesNotContain("real", body);
        Assert.DoesNotContain("upstream\"", body);
        Assert.Empty(_hits);
    }

    [Fact]
    public async Task Whitelist_allows_the_upstream_with_an_entry_scoped_to_the_provider_and_not_one_scoped_to_another()
    {
        await SetModeAsync("whitelist");
        var (provider, token) = await OpenAsync();
        var (otherProvider, otherToken) = await OpenAsync();
        await AddEntryAsync(NetworkListKind.Whitelist, provider);

        var (allowed, _) = await CallAsync(token);
        await AssertRowAsync(provider, NetworkDecision.Allowed);
        var (refused, _) = await CallAsync(otherToken);
        await AssertRowAsync(otherProvider, NetworkDecision.Blocked);

        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Single(_hits);
    }

    [Fact]
    public async Task Blacklist_refuses_a_listed_upstream_and_allows_an_unlisted_one()
    {
        await SetModeAsync("blacklist");
        var (provider, token) = await OpenAsync();
        var (allowed, _) = await CallAsync(token);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        await AssertRowAsync(provider, NetworkDecision.Allowed);

        await AddEntryAsync(NetworkListKind.Blacklist, null);
        var (second, secondToken) = await OpenAsync();
        var (refused, body) = await CallAsync(secondToken);

        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains(_host, body);
        await AssertRowAsync(second, NetworkDecision.Blocked);
        Assert.Single(_hits);
    }

    /// <summary>The rows the recorder has written, by the provider each call was for.</summary>
    private sealed class LoggedRows : INetworkNotifier
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, TaskCompletionSource> _written = new();

        public Task Of(Guid provider) => Written(provider).Task;

        public Task LogEntryAppendedAsync(NetworkLogEntry entry)
        {
            if (entry.AiProviderId is { } provider) Written(provider).TrySetResult();
            return Task.CompletedTask;
        }

        public Task PolicyChangedAsync() => Task.CompletedTask;

        public Task LogClearedAsync() => Task.CompletedTask;

        private TaskCompletionSource Written(Guid provider)
            => _written.GetOrAdd(provider, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
    }

    private sealed class PrivateLoopback : IProtectedDestinationSource
    {
        public ValueTask<IReadOnlyList<ProtectedDestination>> GetAsync(CancellationToken ct = default)
            => ValueTask.FromResult<IReadOnlyList<ProtectedDestination>>(
                [ProtectedDestination.PrivateRanges]);
    }

    private sealed class StubSource : IModelCredentialSource
    {
        public string BaseUrl { get; set; } = "";

        public Task<ModelCredential?> ResolveAsync(AiProvider provider, string route, CancellationToken ct)
            => Task.FromResult<ModelCredential?>(new ModelCredential(new Uri(BaseUrl), "real", ModelCredential.NoHeaders));

        public void Rejected(AiProvider provider, string route) { }
    }
}
