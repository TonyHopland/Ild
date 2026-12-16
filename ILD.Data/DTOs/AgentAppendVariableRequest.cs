namespace ILD.Data.DTOs;

/// <summary>
/// Request body for the agent-scoped append-loop-variable endpoint
/// (<c>POST /api/v1/agent/variables/{name}/append</c>): the text to add on a new line after the variable's value.
/// </summary>
public class AgentAppendVariableRequest
{
    public string Text { get; set; } = string.Empty;
}
