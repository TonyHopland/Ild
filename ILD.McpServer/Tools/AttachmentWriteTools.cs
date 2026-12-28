using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using ILD.McpServer.Attachments;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace ILD.McpServer.Tools;

/// <summary>
/// A run agent attaching a file it wrote to its work item, and removing one an agent attached (ADR-0044). The server
/// runs beside the agent, so it reads the file from the agent's disk — which is why a grant served over HTTP, whose
/// paths would be the ILD server's, never gets these.
/// </summary>
[McpServerToolType]
[RunOnly]
public sealed class AttachmentWriteTools
{
    private readonly IldClient _ild;

    public AttachmentWriteTools(IldClient ild) { _ild = ild; }

    [McpServerTool(Name = "upload_workitem_attachment")]
    [Description("Attach a file from your disk to a work item, so the human sees it — a screenshot that proves a fix, a design sketch. Works on your own work item and the ones your run created. Returns the attachment's metadata and, for an image, a `markdown` reference: paste it into your reply and the image shows inline in the Action conversation. The same reference works in publish_pr_artifact, which puts the image on the pull request for the reviewer. The file also appears in the item's attachment list, marked as yours. Any file type is accepted; only images render inline. Limits apply per file and per item: delete a stale attachment you or an earlier run uploaded with delete_workitem_attachment.")]
    public async Task<string> UploadWorkItemAttachment(
        [Description("Work item id, as it appears on get_workitem (its id, a number).")] string workItemId,
        [Description("Path of the file to upload, on the machine you run on. Absolute, or relative to your working directory.")] string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
            throw new McpException($"No file at '{fullPath}'. Write the file first, and pass its path.");

        string response;
        try
        {
            await using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var fileName = Path.GetFileName(fullPath);
            response = await _ild.PostFileAsync(
                $"api/v1/agent/workitems/{Uri.EscapeDataString(workItemId)}/attachments",
                fileName, AttachmentFileTypes.For(fileName), stream);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new McpException($"The file at '{fullPath}' cannot be read: {ex.Message}");
        }

        var created = JsonNode.Parse(response)?.AsArray().FirstOrDefault()
            ?? throw new McpException("ILD accepted the upload but returned no attachment.");
        var attachmentId = created["id"]!.GetValue<Guid>();
        var contentType = created["contentType"]?.GetValue<string>() ?? "";
        var markdown = contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
            ? $"![{AltText(created["fileName"]?.GetValue<string>())}](/api/v1/workitems/{Uri.EscapeDataString(workItemId)}/attachments/{attachmentId})"
            : null;
        return new JsonObject { ["attachment"] = created.DeepClone(), ["markdown"] = markdown }.ToJsonString(new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }

    [McpServerTool(Name = "delete_workitem_attachment")]
    [Description("Remove an attachment an agent uploaded to a work item — usually a stale screenshot of yours or of an earlier run. get_workitem marks each attachment with uploadedByAgent. One a human attached is refused (403): only the human removes their own.")]
    public async Task<string> DeleteWorkItemAttachment(
        [Description("Work item id, as it appears on get_workitem (its id, a number).")] string workItemId,
        [Description("Attachment id, from the attachments array on get_workitem.")] string attachmentId)
    {
        await _ild.DeleteAsync($"api/v1/agent/workitems/{Uri.EscapeDataString(workItemId)}/attachments/{Uri.EscapeDataString(attachmentId)}");
        return $"Attachment {attachmentId} deleted from work item {workItemId}.";
    }

    private static string AltText(string? fileName)
        => (fileName ?? "attachment").Replace("[", "(").Replace("]", ")").Replace("\r", " ").Replace("\n", " ");
}
