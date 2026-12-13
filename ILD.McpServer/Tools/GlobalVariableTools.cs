using System.ComponentModel;
using ModelContextProtocol.Server;

namespace ILD.McpServer.Tools;

/// <summary>
/// MCP tools for the instance's global variables, which loop prompts read as
/// <c>{{Global.&lt;name&gt;}}</c>. An agent reads them and sets a whole new value for one. What a set comes to
/// follows the caller's change global variables permission (ADR-0027, ADR-0050): written at once, a request a human
/// approves or rejects, or refused. No tool deletes a variable.
/// </summary>
[McpServerToolType]
public sealed class GlobalVariableTools
{
    private readonly IldClient _ild;

    public GlobalVariableTools(IldClient ild) { _ild = ild; }

    [McpServerTool(Name = "get_global_variables")]
    [Description("List every global variable on this ILD instance, ordered by name. Returns an array of {name, value, updatedAt}. Loop prompts read these as {{Global.<name>}}. Read-only — use set_global_variable to change one.")]
    public Task<string> GetGlobalVariables()
        => _ild.GetRawAsync("api/v1/agent/global-variables");

    [McpServerTool(Name = "set_global_variable")]
    [ToolPermission(ToolPermissions.Variables)]
    [Description("Set the value of a global variable. What the call comes to depends on your change global variables permission (get_permissions tells you): under Allow the value is written at once and the answer says changed; under Ask the answer says `request created` with the request id, NOTHING changes until a person approves it (they may instead reject it, with a reason), and list_requests or get_request says what became of it; under Off it is refused with the reason and no request is made. The value is the COMPLETE new text that replaces the current value — there is no append or patch, so read the current value with get_global_variables and send it whole with your change. A name no variable has creates that variable. You cannot delete a variable. A value longer than the instance's length limit is refused with its length and the limit; consolidate it and send it again. A request goes stale, and nothing is applied, if the variable changes before a person approves it. A new request for the same variable replaces this session's earlier pending one.")]
    public Task<string> SetGlobalVariable(
        [Description("Variable name: a letter, then letters/digits/underscores (e.g. review_rules). Matched ignoring case.")] string name,
        [Description("The complete new text of the variable. May be empty.")] string value,
        [Description("Why the variable should say this (up to 2000 chars), shown to the person deciding. Required whatever the answer will be: you cannot know in advance whether the call acts or asks.")] string rationale)
        => _ild.PutJsonAsync($"api/v1/agent/global-variables/{Uri.EscapeDataString(name)}", new { value, rationale });
}
