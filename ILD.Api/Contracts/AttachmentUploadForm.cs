using ILD.Core.Services.Attachments;
using ILD.Core.Services.Remote;
using Microsoft.AspNetCore.Mvc;

namespace ILD.Api.Contracts;

/// <summary>
/// An attachment upload as the human and the agent routes both receive it: files under one form field, within the
/// instance's limits. Reading it here keeps the two routes answering the same 400s.
/// </summary>
public static class AttachmentUploadForm
{
    private const string FieldName = "files";

    public static async Task<(IReadOnlyList<RemoteAttachmentUpload>? Uploads, IActionResult? Refusal)> ReadAsync(
        HttpRequest request, AttachmentLimits limits, CancellationToken cancellationToken)
    {
        if (!request.HasFormContentType)
            return (null, new BadRequestObjectResult(new { error = "Attachments are uploaded as multipart/form-data under the field 'files'." }));

        var form = await request.ReadFormAsync(cancellationToken);
        var files = form.Files.GetFiles(FieldName);

        if (files.Count == 0)
            return (null, new BadRequestObjectResult(new { error = "The request carried no files." }));
        if (files.Count > limits.MaxFilesPerRequest)
            return (null, new BadRequestObjectResult(new
            {
                error = $"One upload may carry at most {limits.MaxFilesPerRequest} files; "
                    + $"this one carried {files.Count}.",
            }));
        foreach (var file in files)
        {
            if (file.Length > limits.MaxBytesPerFile)
                return (null, new BadRequestObjectResult(new
                {
                    error = $"'{file.FileName}' is larger than the "
                        + $"{limits.MaxBytesPerFile / AttachmentLimits.Megabyte} MB allowed per file.",
                }));
        }

        var uploads = new List<RemoteAttachmentUpload>(files.Count);
        foreach (var file in files)
            uploads.Add(new RemoteAttachmentUpload(file.FileName, file.ContentType, await ReadExactlyAsync(file, cancellationToken)));
        return (uploads, null);
    }

    /// <summary>
    /// The file as one array of exactly its length. A <see cref="MemoryStream"/>
    /// would hold the bytes twice over — its own doubling buffer and the copy
    /// <c>ToArray</c> takes — which at ten files of the maximum size is the
    /// difference between one payload in memory and two.
    /// </summary>
    private static async Task<byte[]> ReadExactlyAsync(IFormFile file, CancellationToken cancellationToken)
    {
        var content = new byte[file.Length];
        await using var stream = file.OpenReadStream();
        await stream.ReadExactlyAsync(content, cancellationToken);
        return content;
    }
}
