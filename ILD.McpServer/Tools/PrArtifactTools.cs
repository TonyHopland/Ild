using System.ComponentModel;
using ModelContextProtocol.Server;

namespace ILD.McpServer.Tools;

/// <summary>
/// A run agent putting review evidence with images on its pull request (ADR-0053). Run-only, like the attachments its images
/// come from: the images are the ones the run uploaded to its own work item, and the provider hosts them when the PR node
/// publishes. Nothing is added to the repository.
/// </summary>
[McpServerToolType]
[RunOnly]
public sealed class PrArtifactTools
{
    private readonly IldClient _ild;

    public PrArtifactTools(IldClient ild) { _ild = ild; }

    [McpServerTool(Name = "publish_pr_artifact")]
    [ToolPermission(ToolPermissions.Manage)]
    [Description("Put review evidence on the pull request as a named Markdown report with images, whenever it helps a reviewer understand, verify or judge the change: screenshots of a new or changed screen, proof that a fix works or a flow runs end to end, before/after, a diagram, a chart of results that are easier to see than to read. First upload each image to your own work item with upload_workitem_attachment (png, jpeg, gif or webp), then paste the `markdown` reference it returned into your report exactly as returned; a reference to another item's file, or to something that is not an image, is refused with the reason. The report is published exactly as you write it, so start it with its own heading (the name is the artifact's title on GitHub, not added to the text). A report with no images is fine. The provider hosts the images (GitHub as a pull request artifact and a comment, Azure DevOps and Forgejo as a comment with the image attached to the pull request); no file is added to the repository or to any branch. Nothing is published when you call this: the report is QUEUED and the PR node sends it at the end of the round, where a human can drop it first; before the pull request exists the PR node sends it right after it opens the pull request, so a round that builds a UI can publish before then. Under prComments = ask it creates a request a person approves or rejects. Publishing again under the same name replaces your pending report, and once sent adds a new version of the same GitHub artifact (a comment elsewhere), so a re-run can refresh its evidence; different names are different reports. A name is up to 100 characters of letters, digits, spaces, . - and _, starting and ending with a letter or digit and not only digits (GitHub's rule for an artifact name); another name is refused with that rule. Take one back before it is sent with withdraw_pr_write. Returns {ok, writeId, message}; ok=false with a message is a refusal you can read.")]
    public Task<string> PublishPrArtifact(
        [Description("Work item id (a number).")] string workItemId,
        [Description("What this report shows, e.g. \"New settings page\", \"Fix proof\", \"Benchmark\". The same name replaces the earlier report.")] string name,
        [Description("The report, in Markdown. Images use the exact reference upload_workitem_attachment returned.")] string markdown)
        => _ild.PostJsonAsync(
            $"api/v1/agent/workitems/{Uri.EscapeDataString(workItemId)}/pr-review/artifact",
            new { name, markdown });
}
