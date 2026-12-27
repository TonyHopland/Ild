using ILD.Core.Services.Implementations.ModelGateway;
using ILD.Data.DTOs;
using Microsoft.AspNetCore.Http;

namespace ILD.Tests.Integration;

/// <summary>The gateway's target rules, which need no host.</summary>
public class ModelGatewayTargetTests
{
    private const string RealKey = "sk-real-credential-0123456789";

    [Theory]
    [InlineData("/gateway/github/_ep/evil.example%23.githubcopilot.com/x")]
    [InlineData("/gateway/github/_ep/evil.example%3F.githubcopilot.com/x")]
    [InlineData("/gateway/github/_ep/a@evil.example%23.githubcopilot.com/x")]
    [InlineData("/gateway/github/_ep/%2Fevil.example/x")]
    public void A_copilot_endpoint_host_must_be_a_plain_githubcopilot_host(string path)
    {
        var rest = Uri.UnescapeDataString(path["/gateway/github/".Length..]);

        Assert.False(ILD.Api.Middleware.ModelGatewayMiddleware.TryBuildTarget(
            new Uri("https://api.github.com"), GatewayRoutes.GitHub, rest, default, out _, out _));
    }

    [Theory]
    [InlineData(GatewayRoutes.GitHub, "")]
    [InlineData(GatewayRoutes.GitHub, "_ep")]
    [InlineData(GatewayRoutes.GitHub, "copilot_internal/")]
    [InlineData(GatewayRoutes.GitHub, "copilot_internal/user/extra")]
    [InlineData(GatewayRoutes.GitHub, "copilot_internal/embeddings_index")]
    [InlineData(GatewayRoutes.GitHub, "copilot_internal/subscribe_limited_user")]
    [InlineData(GatewayRoutes.GitHub, "copilot_internal/denied")]
    [InlineData(GatewayRoutes.ChatGpt, "conversations")]
    [InlineData(GatewayRoutes.ChatGpt, "wham/tasks/x")]
    [InlineData(GatewayRoutes.ChatGpt, "wham/environments")]
    [InlineData(GatewayRoutes.ChatGpt, "wham/usage/x")]
    [InlineData(GatewayRoutes.Upstream, "v1/v1/messages")]
    [InlineData(GatewayRoutes.Upstream, "v1/admin")]
    [InlineData(GatewayRoutes.Anthropic, "v1/messagesX")]
    [InlineData(GatewayRoutes.Anthropic, "v1/messages/other")]
    [InlineData(GatewayRoutes.ChatGpt, "codexfoo")]
    [InlineData(GatewayRoutes.ChatGpt, "codex")]
    [InlineData(GatewayRoutes.Upstream, "modelsX")]
    [InlineData(GatewayRoutes.Upstream, "models/%2e%2e/x")]
    [InlineData(GatewayRoutes.Upstream, "models/./x")]
    public void A_path_outside_the_routes_allowlist_is_refused(string route, string rest)
    {
        Assert.False(ILD.Api.Middleware.ModelGatewayMiddleware.TryBuildTarget(
            new Uri("https://example.test/base"), route, rest, default, out _, out _));
    }

    [Fact]
    public void A_plain_copilot_endpoint_keeps_its_host_path_and_query()
    {
        Assert.True(ILD.Api.Middleware.ModelGatewayMiddleware.TryBuildTarget(
            new Uri("https://api.github.com"), GatewayRoutes.GitHub, "_ep/api.individual.githubcopilot.com/v1/messages",
            new QueryString("?a=1"), out var target, out var withCredential));

        Assert.Equal("https://api.individual.githubcopilot.com/v1/messages?a=1", target.ToString());
        Assert.True(withCredential);
    }

    [Theory]
    [InlineData("_ep/api.individual.githubcopilot.com/mcp/readonly")]
    [InlineData("_ep/api.githubcopilot.com/mcp/readonly")]
    [InlineData("_ep/api.individual.githubcopilot.com/user/repos")]
    [InlineData("_ep/api.individual.githubcopilot.com/v1/messagesX")]
    [InlineData("_ep/api.individual.githubcopilot.com/")]
    [InlineData("_ep/exp.individual.githubcopilot.com/experiments")]
    [InlineData("_ep/origin-tracker.individual.githubcopilot.com/origin")]
    [InlineData("_ep/proxy.individual.githubcopilot.com/v1/messages")]
    [InlineData("_ep/telemetry.individual.githubcopilot.com/mcp/readonly")]
    [InlineData("_ep/telemetry.individual.githubcopilot.com/v1/messages")]
    [InlineData("mcp/readonly")]
    public void A_copilot_path_outside_its_hosts_allowlist_is_refused(string rest)
    {
        Assert.False(ILD.Api.Middleware.ModelGatewayMiddleware.TryBuildTarget(
            new Uri("https://api.github.com"), GatewayRoutes.GitHub, rest, default, out _, out _));
    }

    [Theory]
    [InlineData("_ep/api.individual.githubcopilot.com/models", "https://api.individual.githubcopilot.com/models")]
    [InlineData("_ep/api.individual.githubcopilot.com/models/claude-sonnet-4/policy", "https://api.individual.githubcopilot.com/models/claude-sonnet-4/policy")]
    [InlineData("_ep/api.individual.githubcopilot.com/v1/messages", "https://api.individual.githubcopilot.com/v1/messages")]
    [InlineData("_ep/api.individual.githubcopilot.com/v1/messages/count_tokens", "https://api.individual.githubcopilot.com/v1/messages/count_tokens")]
    [InlineData("_ep/api.individual.githubcopilot.com/chat/completions", "https://api.individual.githubcopilot.com/chat/completions")]
    [InlineData("_ep/api.business.githubcopilot.com/responses", "https://api.business.githubcopilot.com/responses")]
    [InlineData("_ep/api.githubcopilot.com/chat/completions", "https://api.githubcopilot.com/chat/completions")]
    public void A_copilot_model_endpoint_is_forwarded_with_the_credential(string rest, string expected)
    {
        Assert.True(ILD.Api.Middleware.ModelGatewayMiddleware.TryBuildTarget(
            new Uri("https://api.github.com"), GatewayRoutes.GitHub, rest, default, out var target, out var withCredential));

        Assert.Equal(expected, target.ToString());
        Assert.True(withCredential);
    }

    [Fact]
    public void Copilot_telemetry_is_forwarded_without_a_credential()
    {
        Assert.True(ILD.Api.Middleware.ModelGatewayMiddleware.TryBuildTarget(
            new Uri("https://api.github.com"), GatewayRoutes.GitHub, "_ep/telemetry.individual.githubcopilot.com/telemetry",
            default, out var target, out var withCredential));

        Assert.Equal("https://telemetry.individual.githubcopilot.com/telemetry", target.ToString());
        Assert.False(withCredential);
    }

    [Fact]
    public async Task A_request_forwarded_without_a_credential_carries_none_of_the_agents_credential_headers()
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Headers.Authorization = "Bearer gho_placeholder";
        context.Request.Headers["x-api-key"] = "placeholder";
        context.Request.Headers["api-key"] = "placeholder";
        context.Request.Headers[GatewayRoutes.TokenHeader] = "placeholder";
        context.Request.Headers["x-copilot-client"] = "kept";
        var target = new Uri("https://telemetry.individual.githubcopilot.com/telemetry");
        using var proxyRequest = new HttpRequestMessage(HttpMethod.Post, target);

        await new ILD.Api.Middleware.ModelGatewayMiddleware.SwapTransformer(target, credential: null, rewriteEndpointsTo: null)
            .TransformRequestAsync(context, proxyRequest, "https://telemetry.individual.githubcopilot.com", TestContext.Current.CancellationToken);

        Assert.Null(proxyRequest.Headers.Authorization);
        foreach (var name in new[] { "x-api-key", "api-key", GatewayRoutes.TokenHeader })
            Assert.False(proxyRequest.Headers.Contains(name), name);
        Assert.Equal("kept", Assert.Single(proxyRequest.Headers.GetValues("x-copilot-client")));
        Assert.Equal(target, proxyRequest.RequestUri);
    }

    [Fact]
    public async Task A_request_forwarded_with_a_credential_carries_the_real_one()
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Headers.Authorization = "Bearer gho_placeholder";
        var target = new Uri("https://api.individual.githubcopilot.com/v1/messages");
        using var proxyRequest = new HttpRequestMessage(HttpMethod.Post, target);
        var credential = new ModelCredential(new Uri("https://api.github.com"), RealKey, ModelCredential.NoHeaders);

        await new ILD.Api.Middleware.ModelGatewayMiddleware.SwapTransformer(target, credential, rewriteEndpointsTo: null)
            .TransformRequestAsync(context, proxyRequest, "https://api.individual.githubcopilot.com", TestContext.Current.CancellationToken);

        Assert.Equal("Bearer " + RealKey, proxyRequest.Headers.Authorization?.ToString());
    }

    [Theory]
    [InlineData("v1beta/models", "https://generativelanguage.googleapis.com/v1beta/models")]
    [InlineData("v1/models", "https://generativelanguage.googleapis.com/v1/models")]
    [InlineData("v1beta/models/gemini-3.1-pro-preview:streamGenerateContent", "https://generativelanguage.googleapis.com/v1beta/models/gemini-3.1-pro-preview:streamGenerateContent")]
    public void An_antigravity_call_is_forwarded_to_the_gemini_host(string rest, string expected)
    {
        Assert.True(ILD.Api.Middleware.ModelGatewayMiddleware.TryBuildTarget(
            new Uri("https://" + GatewayRoutes.GoogleHost), GatewayRoutes.Google, rest, new QueryString("?alt=sse"), out var target, out var withCredential));

        Assert.Equal(expected + "?alt=sse", target.ToString());
        Assert.True(withCredential);
    }

    [Theory]
    [InlineData("v1beta/files")]
    [InlineData("v1beta/tunedModels")]
    [InlineData("v1beta/cachedContents")]
    [InlineData("v1beta/modelsX")]
    [InlineData("v1beta/models/../files")]
    public void A_gemini_path_outside_the_models_is_refused(string rest)
    {
        Assert.False(ILD.Api.Middleware.ModelGatewayMiddleware.TryBuildTarget(
            new Uri("https://" + GatewayRoutes.GoogleHost), GatewayRoutes.Google, rest, default, out _, out _));
    }

    [Theory]
    [InlineData("?key=ildgw_placeholder&alt=sse", "?alt=sse")]
    [InlineData("?alt=sse&KEY=ildgw_placeholder", "?alt=sse")]
    [InlineData("?%6bey=ildgw_placeholder", "")]
    [InlineData("?alt=sse&key=a&pageSize=1000&key=b", "?alt=sse&pageSize=1000")]
    [InlineData("?alt=sse&keys=1&monkey=2", "?alt=sse&keys=1&monkey=2")]
    [InlineData("", "")]
    public void A_gemini_key_in_the_query_is_dropped_and_the_other_parameters_are_kept(string query, string expected)
    {
        Assert.True(ILD.Api.Middleware.ModelGatewayMiddleware.TryBuildTarget(
            new Uri("https://" + GatewayRoutes.GoogleHost), GatewayRoutes.Google, "v1beta/models/m:streamGenerateContent",
            new QueryString(query), out var target, out _));

        Assert.Equal(expected, target.Query);
        Assert.DoesNotContain("placeholder", target.ToString());
    }

    [Fact]
    public void Other_routes_keep_a_key_parameter_in_the_query()
    {
        Assert.True(ILD.Api.Middleware.ModelGatewayMiddleware.TryBuildTarget(
            new Uri("https://example.test/base"), GatewayRoutes.Upstream, "models", new QueryString("?key=1"), out var target, out _));

        Assert.Equal("?key=1", target.Query);
    }

    [Fact]
    public async Task A_gemini_request_carries_the_real_key_in_the_gemini_header_and_no_bearer()
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Headers.Authorization = "Bearer ildgw_placeholder";
        context.Request.Headers["x-goog-api-key"] = "ildgw_placeholder";
        var target = new Uri("https://generativelanguage.googleapis.com/v1beta/models/m:streamGenerateContent");
        using var proxyRequest = new HttpRequestMessage(HttpMethod.Post, target);
        var credential = new ModelCredential(new Uri("https://generativelanguage.googleapis.com"), RealKey, ModelCredential.NoHeaders, GatewayRoutes.GoogleKeyHeader);

        await new ILD.Api.Middleware.ModelGatewayMiddleware.SwapTransformer(target, credential, rewriteEndpointsTo: null)
            .TransformRequestAsync(context, proxyRequest, "https://generativelanguage.googleapis.com", TestContext.Current.CancellationToken);

        Assert.Null(proxyRequest.Headers.Authorization);
        Assert.Equal(RealKey, Assert.Single(proxyRequest.Headers.GetValues("x-goog-api-key")));
    }

    [Theory]
    [InlineData(GatewayRoutes.GitHub, "copilot_internal/managed_settings")]
    [InlineData(GatewayRoutes.GitHub, "copilot_internal/team_customizations")]
    [InlineData(GatewayRoutes.GitHub, "copilot_internal/content_exclusion")]
    [InlineData(GatewayRoutes.ChatGpt, "codex/responses")]
    [InlineData(GatewayRoutes.ChatGpt, "wham/usage")]
    [InlineData(GatewayRoutes.Anthropic, "v1/messages/count_tokens")]
    [InlineData(GatewayRoutes.Upstream, "v1/messages")]
    [InlineData(GatewayRoutes.Upstream, "v1/chat/completions")]
    [InlineData(GatewayRoutes.Upstream, "v1beta/models/gemini:streamGenerateContent")]
    public void A_path_on_the_routes_allowlist_is_forwarded_under_the_base_path(string route, string rest)
    {
        Assert.True(ILD.Api.Middleware.ModelGatewayMiddleware.TryBuildTarget(
            new Uri("https://example.test/base"), route, rest, default, out var target, out var withCredential));

        Assert.Equal("https://example.test/base/" + rest, target.ToString());
        Assert.True(withCredential);
    }
}
