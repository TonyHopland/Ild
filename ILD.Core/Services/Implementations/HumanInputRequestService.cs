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
        if (await ParkedVisitAsync(workItemId) is not var (run, visit, offered))
            return new(HumanInputRequestOutcome.NotParked);
        if (run.Id != runId)
            return new(HumanInputRequestOutcome.OtherRun);
        if (!offered.Contains(output))
            return new(HumanInputRequestOutcome.OutputNotOffered, OfferedOutputs: offered);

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
    private async Task<(LoopRun Run, LoopRunNode Visit, IReadOnlyList<string> Offered)?> ParkedVisitAsync(string workItemId)
    {
        if (await _runs.GetActiveByWorkItemAsync(workItemId) is not
            { HumanFeedbackReason: HumanFeedbackReasons.HumanInputNeeded or HumanFeedbackReasons.PrAwaitingMerge or HumanFeedbackReasons.OpenPrAwaitingApproval } run)
            return null;
        if (ParkedNode.WaitingVisitOf(run, await _runs.GetRunNodesAsync(run.Id)) is not { } visit)
            return null;
        var node = (await _runs.GetNodesForVersionAsync(run.LoopTemplateVersionId)).FirstOrDefault(n => n.Id == run.CurrentNodeId);
        // The reason must belong to the node kind, so the three cannot be mixed.
        var expected = run.HumanFeedbackReason == HumanFeedbackReasons.HumanInputNeeded ? NodeType.Human : NodeType.PR;
        if (node is null || node.NodeType != expected)
            return null;
        var outputs = ParkedNode.Outputs(node.Id, await _runs.GetEdgesForNodeIdsAsync([node.Id]));
        // The ask to open the pull request is sent back along OnFailure; approving it is the pending openPr request, which is already a request.
        return (run, visit, run.HumanFeedbackReason == HumanFeedbackReasons.OpenPrAwaitingApproval ? outputs.Where(o => o == LoopOutputs.OnFailure).ToList() : outputs);
    }
}
