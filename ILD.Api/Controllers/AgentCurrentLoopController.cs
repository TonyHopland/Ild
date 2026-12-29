using ILD.Core.Documentation;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Data;
using ILD.Data.DTOs;
using ILD.Data.Stores.Interfaces;
using Microsoft.AspNetCore.Mvc;

namespace ILD.Api.Controllers;

public class AgentCurrentLoopController : AgentControllerBase
{
    private readonly IChatLoopScratchpad _loopScratchpad;
    private readonly IChatNotifier _chatNotifier;

    public AgentCurrentLoopController(
        IWorkItemManager workItems,
        ILoopRunStore runs,
        IChatLoopScratchpad loopScratchpad,
        IChatNotifier chatNotifier,
        IAgentSessionResolver sessions,
        IActorPolicy actors)
        : base(workItems, runs, sessions, actors)
    {
        _loopScratchpad = loopScratchpad;
        _chatNotifier = chatNotifier;
    }

    // -- Loop Editor context (ADR-0011) ----------------------------------------
    //
    // The browser stashes the loop currently open in the Loop Editor into a
    // per-session scratchpad on every chat message; the agent reads it here and
    // pushes a full-document replacement back to the open editor. Both are scoped
    // to the chat session its token names. The agent is never
    // given a persist tool — update_current_loop mutates transient client state
    // only; the sole write to a LoopTemplateVersion stays the editor's human Save.

    // The authoring guide is static text, so it is served without a chat session:
    // it describes the loop template model itself, not the loop anyone has open. The
    // chat pushes it once per agent session and this endpoint is how the agent gets
    // it back for the rest of that session (#27).
    [HttpGet("loop-authoring-guide")]
    public IActionResult GetLoopAuthoringGuide()
        => Content(LoopAuthoringGuide.Text, "text/plain");

    [HttpGet("documentation")]
    public IActionResult GetDocumentation([FromQuery] string? topic = null, [FromQuery] int part = 1)
    {
        if (string.IsNullOrWhiteSpace(topic))
            return Content(UserDocumentation.List(), "text/plain");

        return UserDocumentation.Read(topic, part) is { } section
            ? Content(section, "text/plain")
            : NotFound(new { error = $"No documentation topic '{topic}' with part {part}. Ask without a topic for the list." });
    }

    [HttpGet("current-loop")]
    public async Task<IActionResult> GetCurrentLoop()
    {
        var (chatSessionId, error) = await ResolveChatSessionAsync();
        if (error != null) return error;

        var document = _loopScratchpad.Get(chatSessionId);
        // No document stashed this turn means the Loop Editor is not open. Report it
        // as data (not an error) so the tool surfaces a clean "no loop open" notice.
        if (string.IsNullOrWhiteSpace(document))
            return Ok(new { loopEditorOpen = false });

        return Content(document, "application/json");
    }

    [HttpPut("current-loop")]
    public async Task<IActionResult> UpdateCurrentLoop([FromBody] AgentLoopUpdateRequest? request)
    {
        var (chatSessionId, error) = await ResolveChatSessionAsync();
        if (error != null) return error;
        if (request == null || string.IsNullOrWhiteSpace(request.Document))
            return BadRequest(new { error = "document is required — pass a complete ild-loop-template/v2 document." });
        if (request.Document.Length > LoopTemplateRequestService.MaxLoopDocumentChars)
            return BadRequest(new { error = $"document is too large ({request.Document.Length} chars); the limit is {LoopTemplateRequestService.MaxLoopDocumentChars}." });

        // Retrofit (ADR-0011): the server now validates the full replacement itself
        // (reject-on-invalid) and returns the same synchronous ack as the scoped
        // edits. A valid document is stashed and pushed to the canvas; a rejected one
        // leaves both untouched and the agent is told now, not next turn.
        var result = LoopDocumentEditor.ReplaceDocument(request.Document);
        return await ApplyEditAsync(chatSessionId, result);
    }

    [HttpGet("current-loop/file")]
    public async Task<IActionResult> GetLoopFile()
    {
        var (chatSessionId, error) = await ResolveChatSessionAsync();
        if (error != null) return error;

        var document = _loopScratchpad.Get(chatSessionId);
        if (string.IsNullOrWhiteSpace(document))
            return Ok(new { loopEditorOpen = false });

        return Content(document, "application/json");
    }

    [HttpPost("current-loop/file/edit")]
    public async Task<IActionResult> EditLoopFile([FromBody] AgentLoopFileEditRequest? request)
    {
        var (chatSessionId, error) = await ResolveChatSessionAsync();
        if (error != null) return error;
        if (request == null || string.IsNullOrEmpty(request.OldString))
            return BadRequest(new { error = "old_string is required." });

        var notOpen = RequireOpenLoop(chatSessionId, out var document);
        if (notOpen != null) return notOpen;

        var result = LoopDocumentEditor.EditFile(document, request.OldString, request.NewString ?? string.Empty);
        return await ApplyEditAsync(chatSessionId, result);
    }

    [HttpGet("current-loop/nodes/{nodeId}")]
    public async Task<IActionResult> GetLoopNode(string nodeId)
    {
        var (chatSessionId, error) = await ResolveChatSessionAsync();
        if (error != null) return error;

        var document = _loopScratchpad.Get(chatSessionId);
        if (string.IsNullOrWhiteSpace(document))
            return Ok(new { loopEditorOpen = false });

        var (found, nodeJson, nodeError) = LoopDocumentEditor.GetNode(document, nodeId);
        if (!found)
            return NotFound(new { error = nodeError });
        return Content(nodeJson!, "application/json");
    }

    [HttpPost("current-loop/nodes/{nodeId}/edit-field")]
    public async Task<IActionResult> EditLoopNodeField(string nodeId, [FromBody] AgentLoopNodeFieldEditRequest? request)
    {
        var (chatSessionId, error) = await ResolveChatSessionAsync();
        if (error != null) return error;
        if (request == null || string.IsNullOrWhiteSpace(request.Field))
            return BadRequest(new { error = LoopDocumentEditor.FieldRequired });

        var notOpen = RequireOpenLoop(chatSessionId, out var document);
        if (notOpen != null) return notOpen;

        var result = LoopDocumentEditor.EditNodeField(
            document, nodeId, request.Field, request.OldString ?? string.Empty, request.NewString ?? string.Empty);
        return await ApplyEditAsync(chatSessionId, result);
    }

    [HttpPost("current-loop/nodes/{nodeId}/set-field")]
    public async Task<IActionResult> SetLoopNodeField(string nodeId, [FromBody] AgentLoopNodeFieldSetRequest? request)
    {
        var (chatSessionId, error) = await ResolveChatSessionAsync();
        if (error != null) return error;
        if (request == null || string.IsNullOrWhiteSpace(request.Field))
            return BadRequest(new { error = LoopDocumentEditor.FieldRequired });

        var notOpen = RequireOpenLoop(chatSessionId, out var document);
        if (notOpen != null) return notOpen;

        var result = LoopDocumentEditor.SetNodeField(document, nodeId, request.Field, request.Value ?? string.Empty);
        return await ApplyEditAsync(chatSessionId, result);
    }

    /// <summary>
    /// The scoped edits act on the document the browser stashed this turn. When no
    /// loop is open there is nothing to edit — reported as a clean <c>applied:false</c>
    /// ack (not an HTTP error) so the agent gets the same structured shape it gets for
    /// a bad match or a validation failure. Returns null (and the document) when a
    /// loop is open.
    /// </summary>
    private IActionResult? RequireOpenLoop(Guid chatSessionId, out string document)
    {
        document = _loopScratchpad.Get(chatSessionId) ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(document))
            return null;

        return Ok(new
        {
            applied = false,
            matchCount = 0,
            validationErrors = Array.Empty<string>(),
            error = "No loop is open in the Loop Editor, so there is nothing to edit.",
        });
    }

    /// <summary>
    /// Turn a <see cref="LoopEditResult"/> into the synchronous ack every loop edit
    /// surface returns, and — only when the edit applied — stash the new document in
    /// the scratchpad and push it to the open canvas via the same
    /// <c>LoopUpdateRequested</c> path a full replacement uses. A rejected edit (bad
    /// match or failed validation) leaves both the scratchpad and the canvas exactly
    /// as they were, but the agent is told now rather than next turn (ADR-0011).
    /// </summary>
    private async Task<IActionResult> ApplyEditAsync(Guid chatSessionId, LoopEditResult result)
    {
        if (result is { Applied: true, Document: not null })
        {
            if (result.Document.Length > LoopTemplateRequestService.MaxLoopDocumentChars)
                return Ok(new
                {
                    applied = false,
                    matchCount = result.MatchCount,
                    validationErrors = Array.Empty<string>(),
                    error = $"The edited document is too large ({result.Document.Length} chars); the limit is {LoopTemplateRequestService.MaxLoopDocumentChars}.",
                    summary = (string?)null,
                });

            _loopScratchpad.Set(chatSessionId, result.Document);
            await _chatNotifier.LoopUpdateRequestedAsync(chatSessionId, result.Document);
        }

        return Ok(new
        {
            applied = result.Applied,
            matchCount = result.MatchCount,
            validationErrors = result.ValidationErrors,
            error = result.Error,
            summary = result.Summary,
        });
    }
}
