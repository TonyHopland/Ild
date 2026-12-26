using ILD.Data;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;

namespace ILD.Core.Services.Implementations;

/// <summary>What a run parked on a person is waiting at, and what a person can answer there.</summary>
public static class ParkedNode
{
    /// <summary>
    /// The execution waiting at the node the run is parked at: that node's latest, when it waits. A retry leaves
    /// the execution it replaces as it was, so one left waiting at another node, or before a later visit of this
    /// one, asks a question the run no longer is at.
    /// </summary>
    public static LoopRunNode? WaitingVisit(IReadOnlyList<LoopRunNode> runNodes, Guid? currentNodeId)
        => runNodes
            .Where(n => n.LoopNodeId == currentNodeId)
            .OrderByDescending(n => n.StartedAt ?? DateTime.MinValue)
            .FirstOrDefault() is { Status: LoopRunNodeStatus.WaitingHuman } latest
                ? latest
                : null;

    /// <summary>
    /// The execution a Running run was left waiting at when ILD stopped part way: after its answer was stored, or
    /// while it was being parked. Null when there is none, or recovery has already handed the run to a person.
    /// </summary>
    public static async Task<LoopRunNode?> UnfinishedWaitAsync(ILoopRunStore store, LoopRun run)
    {
        if (run.Status != LoopRunStatus.Running || run.CurrentNodeId is not { } nodeId
            || run.HumanFeedbackReason == HumanFeedbackReasons.RecoveryRequiresReview)
            return null;
        return await store.GetRunNodeAsync(run.Id, nodeId) is { Status: LoopRunNodeStatus.WaitingHuman } visit ? visit : null;
    }

    /// <summary>The execution <paramref name="run"/> waits on a person at, or null when it is not waiting for one (running, ended or halted).</summary>
    public static LoopRunNode? WaitingVisitOf(LoopRun run, IReadOnlyList<LoopRunNode> runNodes)
        => run.Status == LoopRunStatus.WaitingHuman && !run.IsHalted ? WaitingVisit(runNodes, run.CurrentNodeId) : null;

    /// <summary>
    /// The names of the node's outgoing edges, the outputs an answer can take: a
    /// custom edge by its name, otherwise by its role (OnSuccess, OnFailure).
    /// </summary>
    public static IReadOnlyList<string> Outputs(Guid nodeId, IEnumerable<LoopNodeEdge> edges)
        => edges
            .Where(e => e.SourceNodeId == nodeId)
            .Select(e => e.EdgeType == EdgeType.Custom ? e.Name : e.EdgeType.ToString())
            .OfType<string>()
            .Where(name => name.Length > 0)
            .Distinct()
            .ToList();

    /// <summary>
    /// The outputs an answer can take at the node, each with the label of the node its edge leads to, so a
    /// named output such as send_back can be told from a reject.
    /// </summary>
    public static IReadOnlyList<ParkedAnswer> Answers(Guid nodeId, IEnumerable<LoopNodeEdge> edges, IEnumerable<LoopNode> versionNodes)
    {
        var labels = versionNodes.ToDictionary(n => n.Id, n => n.Label);
        return edges
            .Where(e => e.SourceNodeId == nodeId)
            .Select(e => new ParkedAnswer(
                e.EdgeType == EdgeType.Custom ? e.Name ?? string.Empty : e.EdgeType.ToString(),
                labels.GetValueOrDefault(e.TargetNodeId, string.Empty)))
            .Where(a => a.Output.Length > 0)
            .DistinctBy(a => a.Output)
            .ToList();
    }

    /// <summary><see cref="AnswersFor"/> the node <paramref name="run"/> parks at, read from its template version.</summary>
    public static async Task<IReadOnlyList<ParkedAnswer>> AnswersAtAsync(ILoopRunStore store, LoopRun run, Guid nodeId, string? reason)
        => AnswersFor(reason, nodeId,
            await store.GetEdgesForNodeIdsAsync([nodeId]),
            await store.GetNodesForVersionAsync(run.LoopTemplateVersionId));

    /// <summary>The answers as the work item's buttons, or null when there are none.</summary>
    public static string? Actions(IReadOnlyList<ParkedAnswer> answers)
        => answers.Count == 0 ? null : string.Join(",", answers.Select(a => a.Output));

    /// <summary>
    /// The answers a node parked for <paramref name="reason"/> takes: at the ask to open the pull request its own two (a yes opens it, a no
    /// leaves through on_rejected when that is wired), otherwise one per outgoing edge.
    /// </summary>
    public static IReadOnlyList<ParkedAnswer> AnswersFor(string? reason, Guid nodeId, IEnumerable<LoopNodeEdge> edges, IEnumerable<LoopNode> versionNodes)
        => reason == HumanFeedbackReasons.OpenPrAwaitingApproval
            ? OpenPrAnswers(nodeId, edges, versionNodes)
            : Answers(nodeId, edges, versionNodes);

    /// <summary>
    /// What the ask to open the pull request can be answered with: a yes (OnSuccess) opens it, and a no (OnFailure) leaves the PR node
    /// through on_rejected, offered only when that is wired.
    /// </summary>
    private static IReadOnlyList<ParkedAnswer> OpenPrAnswers(Guid nodeId, IEnumerable<LoopNodeEdge> edges, IEnumerable<LoopNode> versionNodes)
    {
        var rejected = Answers(nodeId, edges, versionNodes).FirstOrDefault(a => a.Output == LoopOutputs.OnRejected);
        var answers = new List<ParkedAnswer> { new(nameof(EdgeType.OnSuccess), "opens the pull request") };
        if (rejected is not null)
            answers.Add(new(nameof(EdgeType.OnFailure), rejected.LeadsTo));
        return answers;
    }

    /// <summary>
    /// Why <paramref name="output"/> cannot answer the node <paramref name="run"/> is parked at: the node has no edge for it in the
    /// run's template version. Null when it is connected (or the run is not at a node this can judge).
    /// </summary>
    public static async Task<string?> NotConnectedReasonAsync(ILoopRunStore store, LoopRun run, string output)
    {
        if (run.CurrentNodeId is not { } nodeId) return null;
        var nodes = await store.GetNodesForVersionAsync(run.LoopTemplateVersionId);
        if (nodes.FirstOrDefault(n => n.Id == nodeId) is not { } node) return null;
        var edges = await store.GetEdgesForNodeIdsAsync([nodeId]);
        var answers = AnswersFor(run.HumanFeedbackReason, nodeId, edges, nodes);
        return answers.Any(a => a.Output == output) ? null : NotConnected(node.Label, output, answers);
    }

    /// <summary>The refusal for an output the node has no edge for: names the node and lists the connected outputs.</summary>
    public static string NotConnected(string nodeLabel, string output, IReadOnlyList<ParkedAnswer> answers)
        => $"Node '{nodeLabel}' has no '{output}' connection. Connected outputs: "
            + (answers.Count == 0 ? "none" : string.Join(", ", answers)) + ".";
}

/// <summary>An output of a waiting node and the label of the node it leads to.</summary>
public sealed record ParkedAnswer(string Output, string LeadsTo)
{
    public override string ToString() => LeadsTo.Length == 0 ? Output : $"{Output} → {LeadsTo}";
}
