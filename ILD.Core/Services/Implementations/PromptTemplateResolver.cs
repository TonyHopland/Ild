using System.Text.RegularExpressions;
using ILD.Core.Services.Implementations.Checks;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations;

public sealed class PromptTemplateResolver : IPromptTemplateResolver
{
    private readonly IRunFiles _host;

    private static readonly TimeSpan FileReadLimit = TimeSpan.FromSeconds(30);

    private readonly ILogger<PromptTemplateResolver>? _logger;

    public PromptTemplateResolver(IRunFiles host, ILogger<PromptTemplateResolver>? logger = null)
    {
        _host = host;
        _logger = logger;
    }

    public async Task<IReadOnlyDictionary<string, string>> ReadWorkTreeFilesAsync(string template, string? worktreePath, CancellationToken ct = default)
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(template) || string.IsNullOrEmpty(worktreePath)) return files;
        foreach (Match m in PromptPlaceholderRegistry.Pattern.Matches(template))
        {
            var key = m.Groups[1].Value;
            if (!key.StartsWith(PromptPlaceholderRegistry.WorkTreeFilePrefix, StringComparison.OrdinalIgnoreCase)) continue;
            var rel = key.Substring(PromptPlaceholderRegistry.WorkTreeFilePrefix.Length);
            if (files.ContainsKey(rel)) continue;
            if (InWorktree(worktreePath, rel) is not { } path)
            {
                _logger?.LogWarning("{{WorkTree.File:{Path}}} names a file outside the worktree; it renders empty", rel);
                continue;
            }
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(FileReadLimit);
                var text = await _host.ReadTextFileAsync(path, limit.Token);
                if (text is not null) files[rel] = text;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger?.LogWarning(ex, "{{WorkTree.File:{Path}}} could not be read; it renders empty", rel);
            }
        }
        return files;
    }

    /// <summary>The full path of <paramref name="relative"/> in the worktree; null when it is rooted, has a <c>..</c> segment, or resolves outside.</summary>
    private static string? InWorktree(string worktreePath, string relative)
    {
        if (relative.Length == 0 || Path.IsPathRooted(relative) || relative[0] is '/' or '\\'
            || relative.Split('/', '\\').Contains(".."))
            return null;
        var root = Path.GetFullPath(worktreePath).TrimEnd(Path.DirectorySeparatorChar);
        var full = Path.GetFullPath(Path.Combine(root, relative));
        return full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal) ? full : null;
    }

    public string Render(string template, PromptContext context)
    {
        if (string.IsNullOrEmpty(template)) return template ?? "";

        var summary = context.EventLogSummary ?? Array.Empty<string>();
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["WorkItem.Id"] = context.WorkItemId,
            ["WorkItem.Title"] = context.WorkItemTitle,
            ["WorkItem.Description"] = context.WorkItemDescription,
            ["WorkItem.IssueUrl"] = context.WorkItemIssueUrl,
            ["WorkItem.IssueNumber"] = context.WorkItemIssueNumber,
            ["WorkItem.IssueRef"] = context.WorkItemIssueRef,
            ["WorkTree.Diff"] = "",
            ["EventLog.Summary"] = string.Join("\n", summary),
            ["EventLog.LastN"] = string.Join("\n", summary.TakeLast(10)),
            ["Node.Input"] = context.PreviousNodeOutput,
            ["PreviousNode.Output"] = context.PreviousNodeOutput,
            ["Conversation.Full"] = context.ConversationFull,
            ["Conversation.AI"] = context.ConversationAI,
            ["Conversation.Human"] = context.ConversationHuman,
        };

        return PromptPlaceholderRegistry.Pattern.Replace(template, m =>
        {
            var key = m.Groups[1].Value;
            if (values.TryGetValue(key, out var v)) return v ?? "";
            if (key.StartsWith(PromptPlaceholderRegistry.WorkTreeFilePrefix, StringComparison.OrdinalIgnoreCase))
            {
                var rel = key.Substring(PromptPlaceholderRegistry.WorkTreeFilePrefix.Length);
                return context.WorkTreeFiles is not null && context.WorkTreeFiles.TryGetValue(rel, out var text) ? text : "";
            }
            if (key.StartsWith(PromptPlaceholderRegistry.VariablePrefix, StringComparison.OrdinalIgnoreCase))
            {
                // A loop variable that has not been written yet renders empty —
                // the handoff producer may run after this template is rendered.
                var name = key.Substring(PromptPlaceholderRegistry.VariablePrefix.Length);
                return context.RunVariables != null && context.RunVariables.TryGetValue(name, out var val) ? val : "";
            }
            if (PromptPlaceholderRegistry.TryCheckPlaceholder(key, out _, out _))
                return CheckNodeResults.Render(key, context.Checks);
            if (PromptPlaceholderRegistry.TryGlobalName(key, out var global))
            {
                // The engine halts before a node whose globals are missing; one
                // deleted after that check renders empty, like an unset loop variable.
                return context.GlobalVariables != null && context.GlobalVariables.TryGetValue(global, out var val) ? val : "";
            }
            return m.Value;
        });
    }
}
