using ILD.Core.Services.Interfaces;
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
    /// for human input at a Human node or awaiting merge at a PR node, with the outputs that node offers.
    /// </summary>
    private async Task<(LoopRun Run, LoopRunNode Visit, IReadOnlyList<string> Offered)?> ParkedVisitAsync(string workItemId)
    {
        if (await _runs.GetActiveByWorkItemAsync(workItemId) is not
            { HumanFeedbackReason: HumanFeedbackReasons.HumanInputNeeded or HumanFeedbackReasons.PrAwaitingMerge } run)
            return null;
        if (ParkedNode.WaitingVisitOf(run, await _runs.GetRunNodesAsync(run.Id)) is not { } visit)
            return null;
        var node = (await _runs.GetNodesForVersionAsync(run.LoopTemplateVersionId)).FirstOrDefault(n => n.Id == run.CurrentNodeId);
        // The reason must belong to the node kind, so the two cannot be mixed.
        var expected = run.HumanFeedbackReason == HumanFeedbackReasons.PrAwaitingMerge ? NodeType.PR : NodeType.Human;
        if (node is null || node.NodeType != expected)
            return null;
        return (run, visit, ParkedNode.Outputs(node.Id, await _runs.GetEdgesForNodeIdsAsync([node.Id])));
    }
}
