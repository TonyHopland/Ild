using ILD.Data.Entities;

namespace ILD.Api.Services;

public static class AiSessionNames
{
    /// <summary>
    /// The names the loop gives a session of a run, or else the label of the step that used it last; null for one no step ran on.
    /// </summary>
    /// <param name="runNodes">Oldest first, with their loop node.</param>
    public static string? Of(string sessionId, IReadOnlyList<LoopRunSessionBinding> bindings, IReadOnlyList<LoopRunNode> runNodes)
    {
        var names = bindings.Where(b => b.SessionId == sessionId)
            .Select(b => b.PlaceholderId).Distinct().Order(StringComparer.Ordinal).ToList();
        if (names.Count > 0) return string.Join(", ", names);
        var last = runNodes.LastOrDefault(n => n.AiSessionId == sessionId);
        return last?.NodeLabel ?? last?.LoopNode?.Label;
    }
}
