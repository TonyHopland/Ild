using System.ComponentModel;
using ModelContextProtocol.Server;

namespace ILD.McpServer.Tools;

/// <summary>
/// The MCP tool for changing a saved loop template. Templates are read with get_loop_template; an agent sends an Edit List against the
/// version it read, or a whole new document. What the call comes to follows the caller's change loop templates permission (ADR-0028, ADR-0050):
/// saved at once as the next version, a request a human saves or rejects, or refused. No tool creates or deletes a template.
/// </summary>
[McpServerToolType]
public sealed class LoopTemplateTools
{
    private readonly IldClient _ild;

    public LoopTemplateTools(IldClient ild) { _ild = ild; }

    [McpServerTool(Name = "change_loop_template")]
    [ToolPermission(ToolPermissions.Templates)]
    [Description("Change a saved loop template. What the call comes to depends on your change loop templates permission (get_permissions tells you): under Allow the change is saved at once as the template's next version and the answer says changed with the version; under Ask the answer says `request created` with the request id, NOTHING is saved until a person saves it as a new version (as is, or after editing it in the Loop Editor; they may instead reject it, with a reason), and list_requests or get_request says what became of it; under Off it is refused with the reason and no request is made. Read the template with get_loop_template first, then send EITHER edits OR document, never both. "
        + "Prefer edits for most changes: an ordered list of the Loop Editor's own edits (editNodeField, setNodeField, editFile), applied in order to the template's latest version, all or nothing. Send a whole document only for a rewrite. "
        + "editNodeField finds and replaces in one node's decoded text field: put prompt text changes here, since you never handle JSON escaping. setNodeField replaces a whole field (a JSON array as text for outputs, matchRules, cases, toolAllowlist and assignments). editFile finds and replaces in the document JSON text exactly as get_loop_template returned it (compact, with characters such as ' < > & + and non-ASCII escaped as \\uXXXX), even after earlier edits in the list: use it for structure, such as adding a node or an edge. Each oldString must match exactly once. "
        + "Only the final document must be a valid graph: a step in between may break it (declare a node, then wire it, then route it). If an edit does not land, nothing is stored and the error names it as edits[i] (with editIndex i) and says why; fix that edit and send the change again. "
        + "A document is the COMPLETE ild-loop-template/v2 document, keeping the node ids of the nodes you keep. "
        + "baseVersion is the version get_loop_template returned, and it must be the template's LATEST version; a change against an older one is refused with the latest version number, so read it again and redo your change. The resulting document is checked the way a Loop Editor save is, and every error is returned at once for you to fix now. You cannot create a new template or delete one. If the template gets a newer version before a person decides on a request, the request goes Stale and can no longer be saved; send the change again against the latest version. A new request for the same template replaces this session's earlier pending one. Under Allow the answer is `changed` with the template id and the new version; under Ask it returns the request id, its kind, the template id and its state (pending), and list_requests or get_request says what became of it.")]
    public Task<string> ChangeLoopTemplate(
        [Description("Loop template GUID, or its exact name (case-insensitive; archived templates included), as get_loop_template takes it.")] string nameOrId,
        [Description("The version get_loop_template returned with the document; must be the template's latest version.")] int baseVersion,
        [Description("Why the loop should change this way (up to 2000 chars), shown to the person deciding. Required whatever the answer will be: you cannot know in advance whether the call acts or asks.")] string rationale,
        [Description("The edits to make, in order, to the latest version (an Edit List). Use this for most changes; omit document.")] LoopTemplateEdit[]? edits = null,
        [Description("The complete new ild-loop-template/v2 document, as JSON text, for a rewrite only; omit edits.")] string? document = null)
        => _ild.PutJsonAsync($"api/v1/agent/loop-templates/{Uri.EscapeDataString(nameOrId)}", new { baseVersion, document, edits, rationale });
}

/// <summary>
/// One edit of an Edit List: a Loop Editor edit named by <see cref="Op"/>, with that edit's own members.
/// The server reads it as <c>ILD.Data.DTOs.LoopTemplateEdit</c>, which has the same members.
/// </summary>
public sealed class LoopTemplateEdit
{
    [Description("editNodeField, setNodeField or editFile.")]
    public string? Op { get; init; }

    [Description("The node's id (editNodeField, setNodeField).")]
    public string? NodeId { get; init; }

    [Description("The config field, e.g. prompt or outputs (editNodeField, setNodeField).")]
    public string? Field { get; init; }

    [Description("The exact text to replace; must match exactly once (editNodeField: in the field's decoded text; editFile: in the document JSON as get_loop_template returned it).")]
    public string? OldString { get; init; }

    [Description("The replacement text (editNodeField, editFile).")]
    public string? NewString { get; init; }

    [Description("The field's whole new value as text; a JSON array as text for outputs, matchRules, cases, toolAllowlist and assignments (setNodeField).")]
    public string? Value { get; init; }
}
