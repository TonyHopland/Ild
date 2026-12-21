using System.Net;
using System.Text;
using ILD.Core.Services.Implementations.RemoteProviders;
using ILD.Core.Services.Interfaces;
using ILD.Data.DTOs;
using ILD.Data.Entities;

namespace ILD.Tests;

/// <summary>
/// A report with images published on a pull request (ADR-0053): the provider hosts the images, the report's references are
/// rewritten to the hosted URLs, and nothing fails the publish when the preview or the upload is refused.
/// </summary>
public class PrArtifactAdapterTests
{
    private const string Ref = "/api/v1/workitems/wi-1/attachments/11111111-1111-1111-1111-111111111111";
    private const string Report = $"Settings now look like this:\n\n![shot]({Ref})\n";
    private const string Head = "abc123abc123abc123abc123abc123abc123abcd";

    private static readonly PrArtifactImage Shot = new(Ref, "shot.png", "image/png", [1, 2, 3, 4]);

    private sealed record Call(HttpMethod Method, string Url, string? Version, string? ContentType, string Body, byte[] Bytes);

    private sealed class Handler(Func<Call, (HttpStatusCode, string, int?)> answer) : HttpMessageHandler
    {
        public List<Call> Calls { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var bytes = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(ct);
            var call = new Call(request.Method, request.RequestUri!.AbsoluteUri,
                request.Headers.TryGetValues("X-GitHub-Api-Version", out var v) ? v.Single() : null,
                request.Content?.Headers.ContentType?.MediaType, Encoding.UTF8.GetString(bytes), bytes);
            Calls.Add(call);
            var (status, body, retryAfter) = answer(call);
            var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            if (retryAfter is { } seconds)
                response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds));
            return response;
        }
    }

    private static (HttpStatusCode, string, int?) Ok(string body) => (HttpStatusCode.OK, body, null);

    private static Task<RemotePrWriteResult> Publish(
        RemoteGitProviderAdapterBase adapter, string type, string providerUrl, string repoUrl, Handler handler, string? head = Head,
        IReadOnlyList<PrArtifactImage>? images = null, string markdown = Report)
    {
        var provider = new RemoteProvider { Id = Guid.NewGuid(), Name = "p", Type = type, Url = providerUrl, ApiKey = "secret" };
        var repo = adapter.TryResolve(provider, new Uri(repoUrl))!;
        return adapter.PublishPullRequestArtifactAsync(new HttpClient(handler), repo, "7", head, "New settings", markdown, images ?? [Shot]);
    }

    private static Task<RemotePrWriteResult> OnGitHub(Handler handler, string? head = Head, IReadOnlyList<PrArtifactImage>? images = null)
        => Publish(new GitHubRemoteGitProviderAdapter(), "GitHub", "https://github.com", "https://github.com/team/repo", handler, head, images);

    private static (HttpStatusCode, string, int?) HappyGitHub(Call c) => c switch
    {
        { Method.Method: "GET" } when c.Url.EndsWith("/repos/team/repo") => Ok("""{"id":4242}"""),
        { Method.Method: "POST" } when c.Url.StartsWith("https://uploads.github.com/") => Ok("""{"url":"https://github.com/user-attachments/assets/abc"}"""),
        { Method.Method: "POST" } when c.Url.EndsWith("/issues/7/comments") => Ok("""{"id":99}"""),
        _ => Ok("{}"),
    };

    [Fact]
    public async Task GitHub_uploads_the_bytes_rewrites_the_reference_and_puts_the_artifact_on_the_head_commit()
    {
        var handler = new Handler(HappyGitHub);

        var result = await OnGitHub(handler);

        Assert.True(result.Ok);
        Assert.Null(result.Message);
        var upload = Assert.Single(handler.Calls, c => c.Url.StartsWith("https://uploads.github.com/"));
        Assert.Equal("https://uploads.github.com/user-attachments/assets?name=shot.png&content_type=image%2Fpng&repository_id=4242", upload.Url);
        Assert.Equal("application/octet-stream", upload.ContentType);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, upload.Bytes);

        var put = Assert.Single(handler.Calls, c => c.Method == HttpMethod.Put);
        Assert.Equal("https://api.github.com/repos/team/repo/pulls/7/artifacts/New%20settings", put.Url);
        Assert.Equal("2026-03-10", put.Version);
        Assert.Contains($"\"commit_oid\":\"{Head}\"", put.Body);
        Assert.Contains("https://github.com/user-attachments/assets/abc", put.Body);
        Assert.DoesNotContain(Ref, put.Body);

        var comment = Assert.Single(handler.Calls, c => c.Url.EndsWith("/issues/7/comments"));
        Assert.StartsWith("{\"body\":\"Settings now look like this", comment.Body);
        Assert.DoesNotContain("### New settings", comment.Body);
        Assert.Contains("https://github.com/user-attachments/assets/abc", comment.Body);
        Assert.Equal("99", result.Id);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task GitHub_falls_back_to_a_comment_when_the_artifact_is_refused(HttpStatusCode refusal)
    {
        var handler = new Handler(c => c.Method == HttpMethod.Put ? (refusal, "{}", null) : HappyGitHub(c));

        var result = await OnGitHub(handler);

        Assert.True(result.Ok);
        Assert.Contains($"HTTP {(int)refusal}", result.Message);
        Assert.Contains("Feature preview", result.Message);
        Assert.Contains(handler.Calls, c => c.Url.EndsWith("/issues/7/comments") && c.Body.Contains("user-attachments/assets/abc"));
    }

    [Fact]
    public async Task GitHub_quotes_its_own_reason_for_a_422_instead_of_pointing_at_Feature_preview()
    {
        const string reason = """{"message":"Validation Failed","errors":["identifier is invalid"]}""";
        var handler = new Handler(c => c.Method == HttpMethod.Put ? (HttpStatusCode.UnprocessableEntity, reason, null) : HappyGitHub(c));

        var result = await OnGitHub(handler);

        Assert.True(result.Ok);
        Assert.Contains("HTTP 422", result.Message);
        Assert.Contains("identifier is invalid", result.Message);
        Assert.DoesNotContain("Feature preview", result.Message);
    }

    [Fact]
    public async Task GitHub_posts_the_text_without_the_image_and_warns_when_the_upload_is_refused()
    {
        var handler = new Handler(c => c.Url.StartsWith("https://uploads.github.com/") ? (HttpStatusCode.Forbidden, "{}", null) : HappyGitHub(c));

        var result = await OnGitHub(handler);

        Assert.True(result.Ok);
        Assert.Contains("shot.png was not uploaded", result.Message);
        var comment = Assert.Single(handler.Calls, c => c.Url.EndsWith("/issues/7/comments"));
        Assert.Contains("Settings now look like this", comment.Body);
        Assert.DoesNotContain(Ref, comment.Body);
        Assert.DoesNotContain("![shot]", comment.Body);
    }

    [Fact]
    public async Task GitHub_reads_the_head_commit_from_the_pull_request_when_it_is_not_known()
    {
        var handler = new Handler(c => c.Method == HttpMethod.Get && c.Url.EndsWith("/pulls/7") ? Ok("{\"head\":{\"sha\":\"" + Head + "\"}}") : HappyGitHub(c));

        await OnGitHub(handler, head: null);

        Assert.Contains($"\"commit_oid\":\"{Head}\"", Assert.Single(handler.Calls, c => c.Method == HttpMethod.Put).Body);
    }

    [Fact]
    public async Task GitHub_waits_out_a_429_and_tries_again()
    {
        var limited = false;
        var handler = new Handler(c =>
        {
            if (c.Url.StartsWith("https://uploads.github.com/") && !limited)
            {
                limited = true;
                return (HttpStatusCode.TooManyRequests, "{}", 0);
            }
            return HappyGitHub(c);
        });

        var result = await OnGitHub(handler);

        Assert.Null(result.Message);
        Assert.Equal(2, handler.Calls.Count(c => c.Url.StartsWith("https://uploads.github.com/")));
    }

    [Fact]
    public async Task GitHub_Enterprise_Server_gets_the_comment_alone()
    {
        var handler = new Handler(_ => Ok("""{"id":5}"""));

        var result = await Publish(new GitHubRemoteGitProviderAdapter(), "GitHub", "https://ghe.example.com", "https://ghe.example.com/team/repo", handler);

        Assert.True(result.Ok);
        Assert.Contains("Enterprise Server", result.Message);
        Assert.DoesNotContain(handler.Calls, c => c.Method == HttpMethod.Put || c.Url.Contains("uploads.github.com"));
        Assert.Single(handler.Calls, c => c.Url.EndsWith("/issues/7/comments"));
    }

    [Fact]
    public async Task A_report_without_images_is_published_as_text()
    {
        var handler = new Handler(HappyGitHub);

        var result = await OnGitHub(handler, images: []);

        Assert.True(result.Ok);
        Assert.DoesNotContain(handler.Calls, c => c.Url.Contains("uploads.github.com"));
        Assert.Contains(handler.Calls, c => c.Method == HttpMethod.Put);
    }

    [Fact]
    public async Task A_comment_the_provider_refuses_fails_the_publish_when_nothing_else_reached_the_pull_request()
    {
        var handler = new Handler(c => c.Url.EndsWith("/issues/7/comments") ? (HttpStatusCode.Forbidden, "{}", null) : Ok("{}"));

        var result = await Publish(new GitHubRemoteGitProviderAdapter(), "GitHub", "https://ghe.example.com", "https://ghe.example.com/team/repo", handler);

        Assert.False(result.Ok);
        Assert.Contains("shot.png was not uploaded", result.Message);
        Assert.Contains("The comment was refused", result.Message);
    }

    [Fact]
    public async Task An_artifact_that_landed_keeps_the_publish_ok_when_the_comment_is_refused_and_no_warning_claims_the_comment_posted()
    {
        var handler = new Handler(c => c.Url.EndsWith("/issues/7/comments") ? (HttpStatusCode.Forbidden, "{}", null) : HappyGitHub(c));

        var result = await OnGitHub(handler);

        Assert.True(result.Ok);
        Assert.Contains("The comment was refused", result.Message);
        Assert.DoesNotContain("posted as a comment", result.Message);
    }

    [Fact]
    public async Task A_refused_artifact_warns_without_claiming_the_comment_was_posted()
    {
        var handler = new Handler(c => c.Method == HttpMethod.Put ? (HttpStatusCode.Forbidden, "{}", null) : HappyGitHub(c));

        var result = await OnGitHub(handler);

        Assert.DoesNotContain("posted as a comment", result.Message);
    }

    private const string Absolute = "https://ild.example:8080" + Ref;

    [Fact]
    public async Task An_absolute_reference_is_hosted_and_replaced_whole()
    {
        var handler = new Handler(HappyGitHub);

        var result = await Publish(new GitHubRemoteGitProviderAdapter(), "GitHub", "https://github.com", "https://github.com/team/repo", handler,
            images: [Shot with { Reference = Absolute }], markdown: $"See ![shot]({Absolute})");

        Assert.True(result.Ok);
        var comment = Assert.Single(handler.Calls, c => c.Url.EndsWith("/issues/7/comments"));
        Assert.Contains("(https://github.com/user-attachments/assets/abc)", comment.Body);
        Assert.DoesNotContain("ild.example", comment.Body);
        Assert.DoesNotContain("ild.example", Assert.Single(handler.Calls, c => c.Method == HttpMethod.Put).Body);
    }

    [Fact]
    public async Task An_absolute_reference_whose_upload_fails_leaves_no_trace_in_the_comment_or_the_artifact()
    {
        var handler = new Handler(c => c.Url.StartsWith("https://uploads.github.com/") ? (HttpStatusCode.Forbidden, "{}", null) : HappyGitHub(c));

        var result = await Publish(new GitHubRemoteGitProviderAdapter(), "GitHub", "https://github.com", "https://github.com/team/repo", handler,
            images: [Shot with { Reference = Absolute }], markdown: $"See ![shot]({Absolute}) and [full size]({Absolute} \"t\")");

        Assert.True(result.Ok);
        foreach (var call in handler.Calls.Where(c => c.Method == HttpMethod.Put || c.Url.EndsWith("/issues/7/comments")))
        {
            Assert.DoesNotContain("ild.example", call.Body);
            Assert.DoesNotContain("/api/v1/workitems", call.Body);
        }
    }

    [Fact]
    public async Task One_image_named_by_path_and_by_absolute_url_is_uploaded_once_and_both_are_rewritten()
    {
        var handler = new Handler(HappyGitHub);

        await Publish(new GitHubRemoteGitProviderAdapter(), "GitHub", "https://github.com", "https://github.com/team/repo", handler,
            images: [Shot, Shot with { Reference = Absolute }], markdown: $"![a]({Ref}) ![b]({Absolute})");

        Assert.Single(handler.Calls, c => c.Url.StartsWith("https://uploads.github.com/"));
        var comment = Assert.Single(handler.Calls, c => c.Url.EndsWith("/issues/7/comments"));
        Assert.DoesNotContain("ild.example", comment.Body);
        Assert.DoesNotContain("/api/v1/workitems", comment.Body);
        Assert.Equal(2, comment.Body.Split("user-attachments/assets/abc").Length - 1);
    }

    [Fact]
    public async Task One_image_named_both_ways_that_cannot_be_uploaded_is_removed_in_both_forms()
    {
        var handler = new Handler(c => c.Url.StartsWith("https://uploads.github.com/") ? (HttpStatusCode.Forbidden, "{}", null) : HappyGitHub(c));

        await Publish(new GitHubRemoteGitProviderAdapter(), "GitHub", "https://github.com", "https://github.com/team/repo", handler,
            images: [Shot, Shot with { Reference = Absolute }], markdown: $"![a]({Ref}) ![b]({Absolute})");

        var comment = Assert.Single(handler.Calls, c => c.Url.EndsWith("/issues/7/comments"));
        Assert.DoesNotContain("ild.example", comment.Body);
        Assert.DoesNotContain("/api/v1/workitems", comment.Body);
    }

    [Fact]
    public async Task The_repository_is_read_once_however_many_images_are_uploaded()
    {
        var other = "/api/v1/workitems/wi-1/attachments/22222222-2222-2222-2222-222222222222";
        var handler = new Handler(HappyGitHub);

        await OnGitHub(handler, images: [Shot, Shot with { Reference = other, FileName = "two.png" }]);

        Assert.Equal(2, handler.Calls.Count(c => c.Url.StartsWith("https://uploads.github.com/")));
        Assert.Single(handler.Calls, c => c.Method == HttpMethod.Get && c.Url.EndsWith("/repos/team/repo"));
    }

    [Fact]
    public async Task Forgejo_uploads_an_asset_to_the_pull_request_and_comments_with_its_url()
    {
        var handler = new Handler(c => c.Url.EndsWith("/issues/7/assets?name=shot.png")
            ? Ok("""{"browser_download_url":"https://forge.example/attachments/abc"}""")
            : Ok("""{"id":12}"""));

        var result = await Publish(new ForgejoRemoteGitProviderAdapter(), "Forgejo", "https://forge.example", "https://forge.example/team/repo", handler);

        Assert.True(result.Ok);
        Assert.Null(result.Message);
        var asset = Assert.Single(handler.Calls, c => c.Url.Contains("/assets"));
        Assert.Equal("multipart/form-data", asset.ContentType);
        Assert.Equal(HttpMethod.Post, asset.Method);
        var comment = Assert.Single(handler.Calls, c => c.Url.EndsWith("/issues/7/comments"));
        Assert.Contains("![shot](https://forge.example/attachments/abc)", comment.Body);
        Assert.DoesNotContain(Ref, comment.Body);
    }

    [Fact]
    public async Task Azure_DevOps_uploads_an_attachment_and_comments_with_its_url()
    {
        var handler = new Handler(c => c.Url.Contains("/attachments/")
            ? Ok("""{"url":"https://dev.azure.com/contoso/_apis/git/repositories/app/pullRequests/7/attachments/shot.png"}""")
            : Ok("""{"id":3,"comments":[{"id":1}]}"""));

        var result = await Publish(new AzureDevOpsRemoteGitProviderAdapter(), "AzureDevOps", "https://dev.azure.com/contoso", "https://dev.azure.com/contoso/widgets/_git/app", handler);

        Assert.True(result.Ok);
        Assert.Null(result.Message);
        var upload = Assert.Single(handler.Calls, c => c.Url.Contains("/attachments/"));
        Assert.Equal("https://dev.azure.com/contoso/widgets/_apis/git/repositories/app/pullrequests/7/attachments/shot.png?api-version=7.1", upload.Url);
        Assert.Equal("application/octet-stream", upload.ContentType);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, upload.Bytes);
        var thread = Assert.Single(handler.Calls, c => c.Url.Contains("/threads"));
        Assert.Contains("pullRequests/7/attachments/shot.png", thread.Body);
        Assert.DoesNotContain(Ref, thread.Body);
    }
}
