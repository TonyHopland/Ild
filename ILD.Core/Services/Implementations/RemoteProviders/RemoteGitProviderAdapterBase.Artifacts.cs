using ILD.Core.Services.Remote;
using ILD.Core.Services.Interfaces;
using ILD.Data.DTOs;

namespace ILD.Core.Services.Implementations.RemoteProviders;

/// <summary>
/// Publishing a report with images on a pull request (ADR-0053): the provider hosts the images, the repository never does.
/// The default publishes the report as a comment; a provider that can host images overrides
/// <see cref="UploadArtifactImageAsync"/>, and GitHub also overrides the whole publish to add its artifact.
/// </summary>
public abstract partial class RemoteGitProviderAdapterBase
{
    /// <summary>The longest wait for a 429 honoured before the request is given up on.</summary>
    private static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(30);

    private const int MaxRateLimitedAttempts = 3;

    /// <summary>Hosts one image on the provider and returns the URL a reviewer's browser loads it from. Throws when it cannot.</summary>
    protected virtual Task<string> UploadArtifactImageAsync(
        HttpClient http, ResolvedRemoteRepository repo, string prNumber, PrArtifactImage image)
        => throw new NotSupportedException($"{ProviderType} cannot host images for a pull request.");

    public virtual async Task<RemotePrWriteResult> PublishPullRequestArtifactAsync(
        HttpClient http, ResolvedRemoteRepository repo, string prNumber, string? headSha, string name, string markdown,
        IReadOnlyList<PrArtifactImage> images)
    {
        var hosted = await HostImagesAsync(http, repo, prNumber, markdown, images);
        return await PostReportCommentAsync(http, repo, prNumber, name, hosted.Markdown, hosted.Warnings);
    }

    /// <summary>The report with each image reference swapped for its hosted URL, and why any image is missing.</summary>
    protected sealed record HostedReport(string Markdown, IReadOnlyList<string> Warnings);

    /// <summary>
    /// Uploads every image (with <paramref name="upload"/>, by default the provider's own), one failing never stopping the rest. An image that could not be hosted is taken out of the text,
    /// so the report never shows a link a reviewer cannot open, and a warning says why.
    /// </summary>
    protected async Task<HostedReport> HostImagesAsync(
        HttpClient http, ResolvedRemoteRepository repo, string prNumber, string markdown, IReadOnlyList<PrArtifactImage> images,
        Func<PrArtifactImage, Task<string>>? upload = null)
    {
        upload ??= image => UploadArtifactImageAsync(http, repo, prNumber, image);
        var warnings = new List<string>();
        var text = markdown;
        foreach (var image in images)
        {
            try
            {
                var url = await upload(image);
                text = text.Replace(image.Reference, url, StringComparison.Ordinal);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                warnings.Add($"Image {image.FileName} was not uploaded to {ProviderType}: {ex.Message}");
                text = PrArtifactReferences.ReplaceImage(text, image.Reference, $"_(image {image.FileName} could not be uploaded)_");
            }
        }

        return new HostedReport(text, warnings);
    }

    /// <summary>Posts the report as a pull request comment, exactly as the artifact shows it: the Markdown carries its own heading, the name is not added. Ok when the comment landed; the warnings travel as the message.</summary>
    protected async Task<RemotePrWriteResult> PostReportCommentAsync(
        HttpClient http, ResolvedRemoteRepository repo, string prNumber, string name, string markdown, IReadOnlyList<string> warnings)
    {
        var posted = await CreatePullRequestCommentAsync(http, repo, prNumber, markdown);
        if (!posted.Ok)
            return posted with { Message = string.Join(" ", warnings.Append(posted.Message ?? "The report comment was refused.")) };
        return posted with { Message = warnings.Count == 0 ? null : string.Join(" ", warnings) };
    }

    /// <summary>
    /// Sends a request, building it again and waiting out the provider's <c>Retry-After</c> when it answers 429. After the last
    /// attempt the 429 itself is returned.
    /// </summary>
    protected static async Task<HttpResponseMessage> SendRespectingRetryAfterAsync(HttpClient http, Func<HttpRequestMessage> build)
    {
        for (var attempt = 1; ; attempt++)
        {
            using var request = build();
            var resp = await http.SendAsync(request);
            if (resp.StatusCode != System.Net.HttpStatusCode.TooManyRequests || attempt >= MaxRateLimitedAttempts)
                return resp;

            var wait = resp.Headers.RetryAfter?.Delta
                ?? (resp.Headers.RetryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : TimeSpan.FromSeconds(1));
            resp.Dispose();
            if (wait > MaxRetryAfter)
                wait = MaxRetryAfter;
            if (wait > TimeSpan.Zero)
                await Task.Delay(wait);
        }
    }
}
