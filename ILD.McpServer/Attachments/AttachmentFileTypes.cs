namespace ILD.McpServer.Attachments;

/// <summary>The content type an uploaded file is stored under, from its extension: the uploader is who names it.</summary>
public static class AttachmentFileTypes
{
    private const string Fallback = "application/octet-stream";

    private static readonly Dictionary<string, string> ByExtension = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".webp"] = "image/webp",
        [".svg"] = "image/svg+xml",
        [".txt"] = "text/plain",
        [".log"] = "text/plain",
        [".md"] = "text/markdown",
        [".json"] = "application/json",
        [".pdf"] = "application/pdf",
    };

    public static string For(string fileName) => ByExtension.GetValueOrDefault(Path.GetExtension(fileName), Fallback);
}
