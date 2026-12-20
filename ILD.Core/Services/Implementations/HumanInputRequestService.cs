using ILD.Core.Services.Interfaces;
using ILD.Data;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores;
using ILD.Data.Stores.Interfaces;

namespace ILD.Core.Services.Implementations;

public sealed class HumanInputRequestService : IHumanInputRequestService
{
    private readonly IRequestAsker _requests;
    private readonly ILoopRunStore _runs;
    private readonly IWorkItemManager _workItems;

    public HumanInputRequestService(IRequestAsker requests, ILoopRunStore runs, IWorkItemManager workItems)
    {
        _requests = requests;
        _runs = runs;
        _workItems = workItems;
    }

    public async Task<HumanInputRequestResult> AskAsync(
        string workItemId, Guid runId, string output, string text, string rationale, AgentRequester proposer, CancellationToken ct)
    {
        if (await _workItems.GetWorkItemAsync(workItemId) is null)
            return new(HumanInputRequestOutcome.NotFound);
        if (await ParkedVisitAsync(workItemId) is not var (run, visit, nodeLabel, answers))
            return new(HumanInputRequestOutcome.NotParked);
        if (run.Id != runId)
            return new(HumanInputRequestOutcome.OtherRun);
        if (!answers.Any(a => a.Output == output))
            return new(HumanInputRequestOutcome.OutputNotOffered, OfferedOutputs: answers.Select(a => a.Output).ToList(), Refusal: ParkedNode.NotConnected(nodeLabel, output, answers));

        var created = await _requests.AskAsync(
            RequestKinds.AnswerRun, workItemId, RequestTargets.AnswerRun(workItemId),
            new RequestPayloads.AnswerRun(run.Id, visit.Id, output, text, rationale).ToJson(), null, proposer, ct);
        return created.Request is { } stored
            ? new(HumanInputRequestOutcome.Created, stored)
            : new(HumanInputRequestOutcome.TooManyPending);
    }

    /// <summary>
    /// The work item's active run and its waiting visit, when the run is parked
    /// for human input at a Human node, awaiting merge at a PR node, or awaiting approval to open the pull request at a PR node, with the outputs that node offers (the last offers only OnFailure: approving it is the pending openPr request).
    /// </summary>
    private async Task<(LoopRun Run, LoopRunNode Visit, string NodeLabel, IReadOnlyList<ParkedAnswer> Answers)?> ParkedVisitAsync(string workItemId)
    {
        if (await _runs.GetActiveByWorkItemAsync(workItemId) is not
            { HumanFeedbackReason: HumanFeedbackReasons.HumanInputNeeded or HumanFeedbackReasons.PrAwaitingMerge or HumanFeedbackReasons.OpenPrAwaitingApproval } run)
            return null;
        if (ParkedNode.WaitingVisitOf(run, await _runs.GetRunNodesAsync(run.Id)) is not { } visit)
            return null;
        var versionNodes = await _runs.GetNodesForVersionAsync(run.LoopTemplateVersionId);
        var node = versionNodes.FirstOrDefault(n => n.Id == run.CurrentNodeId);
        // The reason must belong to the node kind, so the three cannot be mixed.
        var expected = run.HumanFeedbackReason == HumanFeedbackReasons.HumanInputNeeded ? NodeType.Human : NodeType.PR;
        if (node is null || node.NodeType != expected)
            return null;
        var edges = await _runs.GetEdgesForNodeIdsAsync([node.Id]);
        // The ask to open the pull request is sent back along on_rejected, which a no answers as OnFailure; approving it is the pending openPr request, which is already a request.
        var answers = ParkedNode.AnswersFor(run.HumanFeedbackReason, node.Id, edges, versionNodes);
        return (run, visit, node.Label, run.HumanFeedbackReason == HumanFeedbackReasons.OpenPrAwaitingApproval
            ? answers.Where(o => o.Output == nameof(EdgeType.OnFailure)).ToList()
            : answers);
    }
}
