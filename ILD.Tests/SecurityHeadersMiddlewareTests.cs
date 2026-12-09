using ILD.Api.Middleware;
using Microsoft.AspNetCore.Http;

namespace ILD.Tests;

public class SecurityHeadersMiddlewareTests
{
    private static async Task<string[]> SourcesOfAsync(string directive)
    {
        var context = new DefaultHttpContext();
        await new SecurityHeadersMiddleware(_ => Task.CompletedTask).InvokeAsync(context);
        var policy = context.Response.Headers["Content-Security-Policy"].ToString();
        return policy.Split(';', StringSplitOptions.TrimEntries)
            .Single(part => part.StartsWith(directive + " ", StringComparison.Ordinal))
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)[1..];
    }

    // The UI fetches an attachment with its token in a header and shows it from an object URL (AttachmentImage.tsx).
    [Fact]
    public async Task The_UI_may_show_an_image_from_an_object_url()
        => Assert.Contains("blob:", await SourcesOfAsync("img-src"));

    [Fact]
    public async Task Scripts_and_everything_unnamed_still_come_only_from_ILD_itself()
    {
        Assert.Equal(["'self'"], await SourcesOfAsync("default-src"));
        Assert.DoesNotContain("blob:", await SourcesOfAsync("script-src"));
    }
}
