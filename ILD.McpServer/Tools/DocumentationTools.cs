using System.ComponentModel;
using ModelContextProtocol.Server;

namespace ILD.McpServer.Tools;

/// <summary>ILD's user documentation, for the agents a person talks to about ILD.</summary>
[McpServerToolType]
[ActorOnly]
public sealed class DocumentationTools
{
    private readonly IldClient _ild;

    public DocumentationTools(IldClient ild) { _ild = ild; }

    [McpServerTool(Name = "get_ild_documentation")]
    [Description("Read ILD's own documentation: configuration, deployment and troubleshooting, for the running version. Call it before explaining how ILD works or is set up. Without arguments it lists the topics. For a setting you may not change, tell the person what to do.")]
    public Task<string> GetIldDocumentation(
        [Description("A topic id from the list, e.g. configuration#tools. Omit for the list.")] string? topic = null,
        [Description("Which part of a long section, from 1.")] int? part = null)
        => _ild.GetRawAsync(string.IsNullOrWhiteSpace(topic)
            ? "api/v1/agent/documentation"
            : $"api/v1/agent/documentation?topic={Uri.EscapeDataString(topic)}&part={part ?? 1}");
}
