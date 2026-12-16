using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.Entities;

namespace ILD.Core.Services.Implementations.Executors;

/// <summary>
/// What a person is shown when the Open PR permission is Ask: the pull request
/// that would be opened, exactly as it would be sent (ADR-0047).
/// </summary>
public sealed record OpenPrPreview(string Branch, string Target, string Title, string Body)
{
    public string ToMarkdown()
        => $"A pull request is ready to open. Nothing has been pushed yet.\n\n"
         + $"- **Branch:** `{Branch}`\n"
         + $"- **Target branch:** `{Target}`\n"
         + $"- **Title:** {Title}\n\n"
         + $"**Description**\n\n{(string.IsNullOrWhiteSpace(Body) ? "_(empty)_" : Body)}";
}

/// <summary>
/// The decision to ask before opening a pull request, kept apart from the node
/// so that whatever records the ask (a park today) is the only thing to change.
/// </summary>
public static class OpenPrAsk
{
    /// <summary>
    /// Whether opening the pull request needs a person's yes: the run has none
    /// yet and the work item's Open PR permission is Ask. A run that already
    /// has its pull request is never asked again; an item with no permissions
    /// block behaves as before.
    /// </summary>
    public static bool Applies(LoopRun run, WorkItemView workItem)
        => string.IsNullOrEmpty(run.PrUrl)
           && workItem.Permissions?.OpenPr == RemoteWorkItemPermissionState.Ask;
}
