using ILD.Core.Services.Implementations.Checks;
using ILD.Core.Services.Interfaces;
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations;

public sealed class PromptRenderingService : IPromptRenderingService
{
    private readonly IPromptTemplateResolver _resolver;
    private readonly IEventLogStore _eventLog;
    private readonly IRunConversationService _conversation;
    private readonly ILoopRunStore _runs;
    private readonly IGlobalVariableStore _globals;
    private readonly IRunChecks? _checks;
    private readonly IIssueTracker? _issues;
    private readonly ILogger<PromptRenderingService>? _logger;

    public PromptRenderingService(
        IPromptTemplateResolver resolver,
        IEventLogStore eventLog,
        IRunConversationService conversation,
        ILoopRunStore runs,
        IGlobalVariableStore globals,
        ILogger<PromptRenderingService>? logger = null,
        IRunChecks? checks = null,
        IIssueTracker? issues = null)
    {
        _resolver = resolver;
        _eventLog = eventLog;
        _conversation = conversation;
        _runs = runs;
        _globals = globals;
        _logger = logger;
        _checks = checks;
        _issues = issues;
    }

    public async Task<string> RenderAsync(
        string? template,
        Guid runId,
        WorkItemView workItem,
        string? previousNodeOutput)
    {
        if (string.IsNullOrEmpty(template)) return "";

        // Read once: the summary and the conversation are two views of the same log.
        IReadOnlyList<string>? summary = null;
        IReadOnlyList<RunConversationMessage> messages = Array.Empty<RunConversationMessage>();
        try
        {
            var events = await _eventLog.GetByRunIdAsync(runId);
            summary = events.Select(e => $"{e.EventType}: {e.Data}").ToList();
            // The AI turns and human replies of the run's conversation; its system
            // messages (starts, parks, failures) are not part of these variables.
            messages = (await _conversation.ProjectAsync(runId, events))
                .Where(m => m.Role is RunConversationMessage.Ai or RunConversationMessage.Human)
                .ToList();
        }
        catch { /* the event log is best-effort */ }

        var conversationAi = string.Join("\n\n", messages
            .Where(m => m.Role == RunConversationMessage.Ai)
            .Select(Format));
        var conversationHuman = string.Join("\n\n", messages
            .Where(m => m.Role == RunConversationMessage.Human)
            .Select(m => m.Text));
        var conversationFull = string.Join("\n\n", messages.Select(Format));

        LogConversationSize(runId, conversationFull);

        IReadOnlyDictionary<string, string>? variables = null;
        try
        {
            var vars = await _runs.GetVariablesAsync(runId);
            if (vars.Count > 0)
                variables = vars.ToDictionary(v => v.Name, v => v.Value, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            // Best-effort, like the event log, but never silent.
            _logger?.LogWarning(ex, "Run {RunId}: loop variables could not be read; Var placeholders render empty", runId);
        }

        // Not best-effort: rendering a global as empty because the read failed
        // would hand the node a prompt missing the rules it was written around.
        IReadOnlyDictionary<string, string>? globals = null;
        if (PromptPlaceholderRegistry.GlobalVariableNames(template).Count > 0)
            globals = (await _globals.GetAllAsync())
                .ToDictionary(g => g.Name, g => g.Value, StringComparer.OrdinalIgnoreCase);

        // Read only when the template asks, since it hashes the worktree. A failed read renders a visible marker, never nothing.
        IReadOnlyList<CheckNodeResult>? checkResults = null;
        if (_checks is not null && PromptPlaceholderRegistry.UsesChecks(template))
        {
            try { checkResults = await CheckNodeResults.ReadAsync(_checks, runId); }
            catch (CheckUnavailableException ex)
            {
                _logger?.LogWarning(ex, "Run {RunId}: check results could not be read; Checks placeholders render as unavailable", runId);
            }
        }

        // Read from what is stored, never from the provider; a failure renders the placeholders empty and never halts the node.
        IssuePlaceholders? issue = null;
        if (_issues is not null && PromptPlaceholderRegistry.UsesIssue(template))
        {
            try { issue = await _issues.DescribeAsync(workItem.RepositoryId, workItem.IssueUrl); }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Run {RunId}: the work item's issue link could not be read; WorkItem.Issue placeholders render empty", runId);
            }
        }

        var workTreeFiles = await _resolver.ReadWorkTreeFilesAsync(template, workItem.WorktreePath);

        return _resolver.Render(template, new PromptContext(
            WorkItemId: workItem.Id,
            WorkItemTitle: workItem.Title,
            WorkItemDescription: workItem.Description,
            WorkItemIssueUrl: issue?.Url,
            WorkItemIssueNumber: issue?.Number,
            WorkItemIssueRef: issue?.Ref,
            PreviousNodeOutput: previousNodeOutput,
            EventLogSummary: summary,
            WorktreePath: workItem.WorktreePath,
            ConversationFull: conversationFull,
            ConversationAI: conversationAi,
            ConversationHuman: conversationHuman,
            RunVariables: variables,
            GlobalVariables: globals,
            WorkTreeFiles: workTreeFiles,
            Checks: checkResults));
    }

    // Attribution for the Full and AI views: author plus source node, stable and
    // readable. Human view is rendered verbatim (no prefix) so it can be treated
    // as an authoritative spec amendment free of any framing.
    private static string Format(RunConversationMessage m)
        => m.Role == RunConversationMessage.Ai
            ? $"[AI · {m.Name}] {m.Text}"
            : $"[Human] {m.Text}";

    // {{Conversation.Full}} grows unbounded with run length; measure the rendered
    // size so the eventual truncation/summarization follow-up has data to act on.
    private void LogConversationSize(Guid runId, string conversationFull)
    {
        if (conversationFull.Length == 0) return;
        _logger?.LogDebug(
            "Rendered {{Conversation.Full}} for run {RunId}: {CharCount} chars.",
            runId, conversationFull.Length);
    }
}
