using System.Text;
using System.Text.Json;
using ILD.Core.Services.Interfaces;
using ILD.Data.DTOs;
using ILD.Data.Entities;

namespace ILD.Core.Services.Implementations;

/// <summary>
/// What a chat is told when followed work items change (ADR-0043): the pending wake-ups, oldest first, as one
/// message. It names the item, the run and what happened, and for a stop the node, its prompt and its outputs.
/// </summary>
public static class ChatWakeUpText
{
    /// <summary>The most of a stop's prompt the message carries; the work item holds the rest.</summary>
    public const int MaxPromptLength = 12_000;

    public static string Render(IReadOnlyList<ChatWakeUp> wakeUps)
    {
        var text = new StringBuilder();
        text.Append(wakeUps.Count == 1
            ? "A work item you follow changed."
            : $"{wakeUps.Count} changes to work items you follow, oldest first.");
        text.Append(" You may review and answer it with your tools, as your permissions allow (get_permissions tells you); an answer that needs a person's approval becomes a request and says it is waiting.");
        foreach (var wakeUp in wakeUps.OrderBy(w => w.CreatedAt))
        {
            text.Append("\n\n");
            Append(text, wakeUp);
        }
        return text.ToString();
    }

    private static void Append(StringBuilder text, ChatWakeUp wakeUp)
    {
        var change = Read(wakeUp);
        var run = change.RunId is { } runId ? $", run {runId}" : string.Empty;
        // A request about no work item (a global variable, a loop template) has none to name.
        var subject = wakeUp.WorkItemId.Length == 0 ? "Request" : $"Work item {wakeUp.WorkItemId}";
        text.Append($"{subject}{run} ({wakeUp.CreatedAt:yyyy-MM-dd HH:mm:ss} UTC): ");
        switch (change.Kind)
        {
            case WorkItemChangeKind.Parked when change.NodeLabel is not null:
                text.Append($"the run parked at the {change.NodeType} node \"{change.NodeLabel}\".");
                break;
            case WorkItemChangeKind.Parked:
                text.Append("the run parked and waits for a person.");
                break;
            case WorkItemChangeKind.Completed:
                text.Append("the run completed.");
                break;
            case WorkItemChangeKind.Failed:
                text.Append(change.NodeLabel is null ? "the run failed." : $"the run failed at the node \"{change.NodeLabel}\".");
                break;
            case WorkItemChangeKind.PrChecksFinished when change.Ci == RemotePrCiStatus.Passed && !string.IsNullOrWhiteSpace(change.MergeRefusal):
                text.Append($"CI passed on PR {change.PrUrl} at {change.HeadSha}, but `merge_pull_request` is still refused: {change.MergeRefusal.Trim()}");
                break;
            case WorkItemChangeKind.PrChecksFinished when change.Ci == RemotePrCiStatus.Passed:
                text.Append($"CI passed on PR {change.PrUrl} at {change.HeadSha}; `merge_pull_request` is now allowed.");
                break;
            case WorkItemChangeKind.PrChecksFinished:
                text.Append($"CI failed on PR {change.PrUrl} at {change.HeadSha}; `merge_pull_request` stays refused until it passes. You can send the item back.");
                if (!string.IsNullOrWhiteSpace(change.FailedChecks))
                    text.Append("\nFailed checks:\n").Append(change.FailedChecks.Trim());
                break;
            case WorkItemChangeKind.RequestDecided:
                text.Append(RequestDecidedSentence(change));
                break;
            case WorkItemChangeKind.Deleted:
                text.Append("the work item was deleted.");
                break;
            default:
                text.Append(change.Status is { } status ? $"the work item moved to {status}." : "the work item changed.");
                break;
        }

        if (!string.IsNullOrWhiteSpace(change.Reason) && change.Kind is not (WorkItemChangeKind.Completed or WorkItemChangeKind.Deleted or WorkItemChangeKind.RequestDecided))
            text.Append($"\nReason: {change.Reason.Trim()}");
        if (!string.IsNullOrWhiteSpace(change.Prompt))
        {
            var prompt = change.Prompt.Trim();
            text.Append("\nPrompt:\n").Append(prompt.Length > MaxPromptLength
                ? prompt[..MaxPromptLength] + "\n… (cut; read the work item for the rest)"
                : prompt);
        }
        if (change.Outputs is { Count: > 0 } outputs)
            text.Append("\nOutputs you can answer with: ").Append(string.Join(", ", outputs));
        if (change.HaltReason == nameof(Data.Enums.HaltReason.MaxAiTraversals))
            text.Append("\nThis stop is the AI step limit: only the operator can continue it, so report it and wait.");
    }

    private static string RequestDecidedSentence(WorkItemChange change)
    {
        var request = $"your request {change.RequestId} ({change.RequestKind})";
        var reason = string.IsNullOrWhiteSpace(change.Reason) ? null : change.Reason.Trim();
        return change.RequestState switch
        {
            RequestStates.Approved => $"a person approved {request}." + (string.IsNullOrWhiteSpace(change.RequestOutcome) ? string.Empty : $" Result: {change.RequestOutcome.Trim()}"),
            RequestStates.Rejected => $"a person rejected {request}. " + (reason is null ? "No reason was given." : $"Reason: {reason}"),
            _ => $"{request} is stale and nothing was done." + (reason is null ? string.Empty : $" Why: {reason}") + " Ask again if it still matters.",
        };
    }

    private static WorkItemChange Read(ChatWakeUp wakeUp)
    {
        try
        {
            if (JsonSerializer.Deserialize<WorkItemChange>(wakeUp.Payload) is { } change) return change;
        }
        catch (JsonException)
        {
            // Falls through to what the row itself records.
        }
        return new WorkItemChange(wakeUp.WorkItemId, wakeUp.RunId, Enum.TryParse<WorkItemChangeKind>(wakeUp.Kind, out var kind) ? kind : WorkItemChangeKind.StatusChanged);
    }
}
