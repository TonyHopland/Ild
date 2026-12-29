using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace ILD.McpServer;

/// <summary>The operator's texts about single tasks (Settings → Agent instructions), added to the descriptions of the tools that do each task.</summary>
public sealed record OperatorInstructions(string? CreateWorkItem = null, string? UpdateWorkItem = null, string? Comment = null)
{
    public const string Label = "Instructions from the operator of this ILD:";

    /// <summary>Adds each text to the description of its tools in <paramref name="tools"/>.</summary>
    public void AddTo(IList<Tool> tools)
    {
        for (var i = 0; i < tools.Count; i++)
        {
            var text = tools[i].Name switch
            {
                "create_workitem" => CreateWorkItem,
                "update_workitem" => UpdateWorkItem,
                "comment_on_pr" or "reply_to_pr_review_comment" or "comment_on_issue" => Comment,
                _ => null,
            };
            if (string.IsNullOrWhiteSpace(text)) continue;

            // A copy: the listed tool can be the server's own instance, which the next listing is built from.
            var tool = JsonSerializer.Deserialize<Tool>(JsonSerializer.SerializeToUtf8Bytes(tools[i], McpJsonUtilities.DefaultOptions), McpJsonUtilities.DefaultOptions)!;
            tool.Description = $"{tool.Description}\n\n{Label}\n{text}";
            tools[i] = tool;
        }
    }
}
