using System.Text.RegularExpressions;

namespace ILD.Core.Services.Remote;

/// <summary>
/// The work item attachments a published report's Markdown refers to, in the form <c>upload_workitem_attachment</c> returns:
/// <c>/api/v1/workitems/{id}/attachments/{guid}</c>, with or without a <c>scheme://host</c> in front (an agent may paste an absolute URL; the whole URL as written is the reference). One owner for finding them, used when a report is queued and when it is sent.
/// </summary>
public static class PrArtifactReferences
{
    private static readonly Regex Pattern = new(
        @"(?:[a-zA-Z][a-zA-Z0-9+.-]*://[^/\s)]+)?/api/v1/workitems/(?<item>[^/)\s]+)/attachments/(?<id>[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})",
        RegexOptions.Compiled);

    /// <summary>One reference as written (<see cref="Reference"/>), and the work item and attachment it names.</summary>
    public sealed record Found(string Reference, string WorkItemId, Guid AttachmentId);

    /// <summary>
    /// The Markdown with every use of <paramref name="reference"/> replaced by <paramref name="placeholder"/>, for an image that cannot be shown:
    /// an image (with or without a title), a link, then a bare reference, so no dead internal URL reaches the pull request. A bare reference
    /// is not taken from the tail of a longer one (the path inside its absolute URL).
    /// </summary>
    public static string ReplaceReference(string markdown, string reference, string placeholder)
    {
        var escaped = Regex.Escape(reference);
        var title = @"(?:\s+(?:""[^""]*""|'[^']*'))?\s*";
        var text = Regex.Replace(markdown, $@"!\[[^\]]*\]\({escaped}{title}\)", _ => placeholder);
        text = Regex.Replace(text, $@"\[[^\]]*\]\({escaped}{title}\)", _ => placeholder);
        return Regex.Replace(text, $@"(?<![\w.:\-]){escaped}", _ => placeholder);
    }

    public static IReadOnlyList<Found> In(string markdown)
        => Pattern.Matches(markdown)
            .Select(m => new Found(m.Value, Uri.UnescapeDataString(m.Groups["item"].Value), Guid.Parse(m.Groups["id"].Value)))
            .DistinctBy(f => f.Reference)
            .ToList();
}
