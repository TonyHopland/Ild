using ILD.Api.Middleware;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace ILD.Tests;

public class RequestTooLargeMiddlewareTests
{
    private sealed class BodyLimit(long? max) : IHttpMaxRequestBodySizeFeature
    {
        public bool IsReadOnly => false;
        public long? MaxRequestBodySize { get; set; } = max;
    }

    private static async Task<(int Status, string Body)> InvokeAsync(string path, Exception thrown, long? limit)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.Features.Set<IHttpMaxRequestBodySizeFeature>(new BodyLimit(limit));
        context.Response.Body = new MemoryStream();

        await new RequestTooLargeMiddleware(_ => throw thrown).InvokeAsync(context);

        context.Response.Body.Position = 0;
        return (context.Response.StatusCode, await new StreamReader(context.Response.Body).ReadToEndAsync());
    }

    [Fact]
    public async Task A_body_over_the_servers_maximum_gets_a_readable_error_naming_the_maximum()
    {
        var (status, body) = await InvokeAsync(
            "/api/v1/agent/variables/log", new BadHttpRequestException("too large", StatusCodes.Status413PayloadTooLarge), 30_000_000);

        Assert.Equal(StatusCodes.Status413PayloadTooLarge, status);
        Assert.Contains("30,000,000 bytes", body);
        Assert.Contains("\"error\"", body);
    }

    [Fact]
    public async Task Other_bad_requests_are_left_alone()
    {
        await Assert.ThrowsAsync<BadHttpRequestException>(() => InvokeAsync(
            "/api/v1/agent/variables/log", new BadHttpRequestException("bad", StatusCodes.Status400BadRequest), 30_000_000));
    }
}
