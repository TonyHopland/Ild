using System.Net;
using System.Text.Json.Nodes;
using ILD.McpServer;
using ILD.McpServer.Tools;
using ILD.Tests.Fakes;
using ModelContextProtocol;

namespace ILD.Tests;

public sealed class AttachmentWriteToolsTests : IDisposable
{
    private const string BaseAddress = "http://ild-host:8080/";
    private const string WorkItemId = "42";
    private static readonly Guid AttachmentId = Guid.Parse("9c6f4a2e-1111-2222-3333-444455556666");

    private readonly string _dir = Directory.CreateTempSubdirectory("ild-attachment-tools").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static AttachmentWriteTools Tools(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond)
        => new(new IldClient(
            new HttpClient(new StubHandler(respond)) { BaseAddress = new Uri(BaseAddress) },
            new IldClientOptions(BaseAddress.TrimEnd('/'), "the-agent-token", LoopRunId: Guid.NewGuid().ToString())));

    private static HttpResponseMessage Created(string fileName, string contentType)
        => new(HttpStatusCode.Created)
        {
            Content = new StringContent(
                $$"""[{"id":"{{AttachmentId}}","fileName":"{{fileName}}","contentType":"{{contentType}}","sizeBytes":4,"createdAt":"2026-01-01T00:00:00Z"}]""",
                System.Text.Encoding.UTF8, "application/json"),
        };

    private string WriteFile(string name, byte[] bytes)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    [Fact]
    public async Task An_upload_sends_the_files_bytes_and_name_and_returns_the_metadata_with_an_inline_image_reference()
    {
        var bytes = AttachmentUpload.Bytes(2048);
        var path = WriteFile("fix.png", bytes);
        HttpRequestMessage? seen = null;
        byte[]? sentBytes = null;
        string? sentName = null;
        string? sentType = null;
        var tools = Tools(async req =>
        {
            seen = req;
            var form = Assert.IsType<MultipartFormDataContent>(req.Content);
            var part = Assert.Single(form);
            sentBytes = await part.ReadAsByteArrayAsync();
            sentName = part.Headers.ContentDisposition?.FileName?.Trim('"');
            sentType = part.Headers.ContentType?.MediaType;
            Assert.Equal("files", part.Headers.ContentDisposition?.Name?.Trim('"'));
            return Created("fix.png", "image/png");
        });

        var result = JsonNode.Parse(await tools.UploadWorkItemAttachment(WorkItemId, path))!.AsObject();

        Assert.Equal(HttpMethod.Post, seen!.Method);
        Assert.Equal($"{BaseAddress}api/v1/agent/workitems/{WorkItemId}/attachments", seen.RequestUri!.ToString());
        Assert.Equal(bytes, sentBytes);
        Assert.Equal("fix.png", sentName);
        Assert.Equal("image/png", sentType);
        Assert.Equal(AttachmentId, result["attachment"]!["id"]!.GetValue<Guid>());
        Assert.Equal($"![fix.png](/api/v1/workitems/{WorkItemId}/attachments/{AttachmentId})", result["markdown"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_file_that_is_not_an_image_has_no_inline_reference()
    {
        var path = WriteFile("build.log", [1, 2, 3, 4]);
        var tools = Tools(_ => Task.FromResult(Created("build.log", "text/plain")));

        var result = JsonNode.Parse(await tools.UploadWorkItemAttachment(WorkItemId, path))!.AsObject();

        Assert.Null(result["markdown"]);
        Assert.Equal("build.log", result["attachment"]!["fileName"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_missing_file_is_a_readable_error_and_nothing_is_sent()
    {
        var sent = false;
        var tools = Tools(_ => { sent = true; return Task.FromResult(Created("x.png", "image/png")); });

        var ex = await Assert.ThrowsAsync<McpException>(() => tools.UploadWorkItemAttachment(WorkItemId, Path.Combine(_dir, "nope.png")));

        Assert.Contains("No file at", ex.Message);
        Assert.Contains("nope.png", ex.Message);
        Assert.False(sent);
    }

    [Fact]
    public async Task A_file_the_api_finds_too_large_gives_the_apis_reason()
    {
        var path = WriteFile("huge.png", AttachmentUpload.Bytes(64));
        var tools = Tools(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("""{"error":"'huge.png' is larger than the 25 MB allowed per file."}"""),
        }));

        var ex = await Assert.ThrowsAsync<McpException>(() => tools.UploadWorkItemAttachment(WorkItemId, path));

        Assert.Contains("400", ex.Message);
        Assert.Contains("larger than the 25 MB allowed per file", ex.Message);
    }

    [Fact]
    public async Task A_delete_calls_the_agent_delete_route_and_a_refusal_carries_its_reason()
    {
        HttpRequestMessage? seen = null;
        var tools = Tools(req => { seen = req; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent)); });

        var answer = await tools.DeleteWorkItemAttachment(WorkItemId, AttachmentId.ToString());

        Assert.Equal(HttpMethod.Delete, seen!.Method);
        Assert.Equal($"{BaseAddress}api/v1/agent/workitems/{WorkItemId}/attachments/{AttachmentId}", seen.RequestUri!.ToString());
        Assert.Contains(AttachmentId.ToString(), answer);

        var refusing = Tools(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StringContent("""{"error":"This attachment was uploaded by a human"}"""),
        }));
        var ex = await Assert.ThrowsAsync<McpException>(() => refusing.DeleteWorkItemAttachment(WorkItemId, AttachmentId.ToString()));
        Assert.Contains("uploaded by a human", ex.Message);
    }

    [Fact]
    public void Only_a_run_is_listed_the_tools_never_a_chat_and_never_a_grant()
    {
        var type = typeof(AttachmentWriteTools);

        Assert.Contains(type, ExternalAgentTools.RunToolTypes);
        Assert.DoesNotContain(type, ExternalAgentTools.RunAndChatToolTypes);
        Assert.DoesNotContain(type, ExternalAgentTools.ChatToolTypes(controlTools: false));
        Assert.DoesNotContain(type, ExternalAgentTools.ChatToolTypes(controlTools: true));
        Assert.DoesNotContain(type, ExternalAgentTools.ToolTypes);
        Assert.DoesNotContain(type, ExternalAgentTools.ControlToolTypes);
        Assert.Contains(typeof(AttachmentTools), ExternalAgentTools.ToolTypes);
    }
}
