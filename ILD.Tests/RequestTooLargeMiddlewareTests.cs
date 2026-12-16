using System.Net;
using System.Net.Http.Headers;
using ILD.Api.Mcp;
using ILD.Api.Middleware;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace ILD.Tests;

public class RequestTooLargeMiddlewareTests : IAsyncLifetime
{
    private const int Limit = 1000;
    private WebApplication _app = null!;
    private readonly HttpClient _client = new();

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Listen(IPAddress.Loopback, 0);
            k.Limits.MaxRequestBodySize = Limit;
        });
        _app = builder.Build();
        _app.UseMiddleware<RequestTooLargeMiddleware>();
        _app.Run(async context => await context.Request.Body.CopyToAsync(Stream.Null));
        await _app.StartAsync();
        _client.BaseAddress = new Uri(_app.Urls.First());
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
    }

    private Task<HttpResponseMessage> PostAsync(string path, int bytes)
    {
        var content = new ByteArrayContent(new byte[bytes]);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return _client.PostAsync(path, content, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task An_api_body_over_the_servers_maximum_gets_an_error_naming_the_maximum()
    {
        var response = await PostAsync("/api/v1/agent/variables/log/append", Limit + 1);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("\"error\"", body);
        Assert.Contains("1,000 bytes", body);
    }

    [Fact]
    public async Task An_mcp_body_over_the_servers_maximum_gets_a_json_rpc_error_naming_the_maximum()
    {
        var response = await PostAsync(ExternalAgentMcp.Path, Limit + 1);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("\"jsonrpc\":\"2.0\"", body);
        Assert.Contains("1,000 bytes", body);
    }

    [Fact]
    public async Task A_body_within_the_maximum_passes_through()
    {
        Assert.Equal(HttpStatusCode.OK, (await PostAsync("/api/v1/anything", Limit)).StatusCode);
    }
}
