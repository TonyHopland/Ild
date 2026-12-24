using System.Net;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts;
using ILD.Core.Services.RunHosts.Local;
using ILD.Core.Services.Implementations.Executors;
using ILD.Core.Services.Implementations.Checks;
using ILD.Core.Services.Implementations.RemoteProviders;
using ILD.Core.Services.Remote;
using ILD.Data;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores;
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ILD.Core.Services.Implementations;

/// <summary>A person's (or a chat's or grant's) answer to the node a run waits on.</summary>
internal sealed class WorkItemAnswers
{
    private readonly ILoopRunStore _loopRunStore;
    private readonly ILoopEngine _engine;
    private readonly WorkItemReader _reader;

    public WorkItemAnswers(
        ILoopRunStore loopRunStore,
        ILoopEngine engine,
        WorkItemReader reader)
    {
        _loopRunStore = loopRunStore;
        _engine = engine;
        _reader = reader;
    }

    public Task<bool> SubmitHumanFeedbackInputAsync(string workItemId, Guid runId, string input, WorkItemActor? answeredBy = null, Guid? expectedRunNodeId = null)
        => DeliverHumanFeedbackAsync(workItemId, runId, HumanAnswer.Approval(input), expectedRunNodeId, answeredBy);

    public Task<bool> RejectHumanFeedbackAsync(string workItemId, Guid runId, string? input = null, WorkItemActor? answeredBy = null, Guid? expectedRunNodeId = null)
        => DeliverHumanFeedbackAsync(workItemId, runId, HumanAnswer.Rejection(input), expectedRunNodeId, answeredBy);

    public Task<bool> SubmitHumanFeedbackRespondAsync(string workItemId, Guid runId, string input, WorkItemActor? answeredBy = null, Guid? expectedRunNodeId = null)
        => SubmitHumanFeedbackEdgeAsync(workItemId, runId, "Respond", input, answeredBy, expectedRunNodeId);

    public Task<bool> SubmitHumanFeedbackEdgeAsync(string workItemId, Guid runId, string edgeName, string input, WorkItemActor? answeredBy = null, Guid? expectedRunNodeId = null)
        => DeliverHumanFeedbackAsync(workItemId, runId, HumanAnswer.Edge(edgeName, input), expectedRunNodeId, answeredBy);

    public Task<bool> SubmitHumanFeedbackAnswerAsync(string workItemId, Guid runId, Guid runNodeId, string output, string input, WorkItemActor? answeredBy = null, bool decidesOpenPrRequest = false)
        => DeliverHumanFeedbackAsync(workItemId, runId, output switch
        {
            nameof(EdgeType.OnSuccess) => HumanAnswer.Approval(input),
            nameof(EdgeType.OnFailure) => HumanAnswer.Rejection(input),
            _ => HumanAnswer.Edge(output, input),
        }, runNodeId, answeredBy, decidesOpenPrRequest);

    /// <summary>Why a chat or a grant is told no at the AI step limit: the stop is the operator's to answer (ADR-0018).</summary>
    public static string StepLimitReason(LoopRun run)
        => $"The run reached the AI step limit ({run.AiTraversalCount} steps without a person answering); only the operator can continue it.";

    /// <summary>What each answer button hands the engine: the node's signal, the feedback logged and the edge named.</summary>
    internal readonly record struct HumanAnswer(NodeSignal Signal, string Feedback, string? EdgeName)
    {
        /// <summary>The output of the node this answer takes: its role name, or the edge it names.</summary>
        public string Output => EdgeName ?? (Signal.Type == ExternalActionResultType.Success ? nameof(EdgeType.OnSuccess) : nameof(EdgeType.OnFailure));

        public static HumanAnswer Approval(string input) => new(NodeSignal.Success(input), input, null);

        public static HumanAnswer Rejection(string? input) => new(
            NodeSignal.Reject(NodeSignal.RejectedByUser, input),
            string.IsNullOrEmpty(input) ? "rejected by user" : $"rejected by user: {input}",
            null);

        public static HumanAnswer Edge(string edgeName, string input) => new(NodeSignal.Custom(edgeName, input), input, edgeName);
    }

    /// <summary>
    /// Hand an answer to the node it answers, which only the work item's active
    /// run can have, and only while that run waits on a person. The answer names
    /// the run the person was looking at, so one sent to a run that has since
    /// ended or been replaced is refused rather than landing on another. When
    /// <paramref name="expectedRunNodeId"/> is given, only that execution of the
    /// node may be the one waiting: an answer to one visit never lands on a later one.
    /// </summary>
    internal async Task<bool> DeliverHumanFeedbackAsync(
        string workItemId, Guid runId, HumanAnswer answer, Guid? expectedRunNodeId = null, WorkItemActor? answeredBy = null, bool decidesOpenPrRequest = false)
    {
        if (await _reader.GetWorkItemAsync(workItemId) is null) return false;

        var active = await _loopRunStore.GetActiveByWorkItemAsync(workItemId)
            ?? throw new HumanFeedbackRefusedException("This work item has no run waiting for an answer.");
        if (active.Id != runId)
            throw new HumanFeedbackRefusedException("The run this answer is for is no longer the work item's current run.");
        if (active.Status != LoopRunStatus.WaitingHuman)
            throw new HumanFeedbackRefusedException("The run is busy, not waiting for an answer.");
        if (active.IsHalted)
            throw new HumanFeedbackRefusedException(active.HaltReason == HaltReason.MaxAiTraversals && answeredBy is { Kind: RemoteWorkItemActorKind.Chat or RemoteWorkItemActorKind.ExternalAgent }
                ? StepLimitReason(active)
                : "The run is halted, not waiting for an answer; resume it instead.");
        if (active.HumanFeedbackReason == HumanFeedbackReasons.OpenPrAwaitingApproval)
        {
            // Only a person answers the run directly (ADR-0048): a chat or a grant decides the open-PR request, which then delivers the answer.
            if (!decidesOpenPrRequest && answeredBy is { Kind: not RemoteWorkItemActorKind.Human })
                throw new HumanFeedbackRefusedException("Only a person can decide whether the pull request is opened.");
            if (answer.EdgeName is not null)
                throw new HumanFeedbackRefusedException("The pull request can only be approved or rejected.");
        }
        var waiting = ParkedNode.WaitingVisit(await _loopRunStore.GetRunNodesAsync(runId), active.CurrentNodeId)
            ?? throw new HumanFeedbackRefusedException("The run has no question waiting for an answer.");
        if (expectedRunNodeId is { } expected && waiting.Id != expected)
            throw new HumanFeedbackRefusedException("The question this answer is for is no longer open.");
        // A chat or a grant is held to the outputs the node answers with (at the ask to open the pull request: a yes, and a no only when on_rejected is wired);
        // a person's own answer in the UI is not checked here.
        if (answeredBy is { Kind: not RemoteWorkItemActorKind.Human }
            && await ParkedNode.NotConnectedReasonAsync(_loopRunStore, active, answer.Output) is { } notConnected)
            throw new HumanFeedbackRefusedException(notConnected);
        await _engine.DeliverHumanFeedbackAsync(runId, waiting.Id, answer.Signal, answer.Feedback, answer.EdgeName, answeredBy);
        return true;
    }
}
