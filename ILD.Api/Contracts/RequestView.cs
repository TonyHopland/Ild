using System.Text.Json;
using System.Text.Json.Nodes;
using ILD.Data.Entities;

namespace ILD.Api.Contracts;

/// <summary>Where a request came from while that still exists, for the person reading it.</summary>
/// <param name="WorkItemId">The work item of the requesting run; null when that run is on another WorkItem Server.</param>
/// <param name="OwnerName">The user who owns the requesting chat.</param>
/// <param name="GrantName">The name of the requesting grant.</param>
/// <param name="Linkable">Whether the reader can open the requester: a run, or a chat of their own.</param>
/// <param name="OnAnotherServer">The requesting run is on another WorkItem Server than the one in use.</param>
public sealed record RequesterInfo(string? WorkItemId, string? OwnerName, string? GrantName, bool Linkable, bool OnAnotherServer = false);

/// <summary>A request as the operator API and the agent read routes show it.</summary>
public static class RequestView
{
    /// <param name="includeDocument">A loop template request's whole proposed document, which lists leave out.</param>
    /// <param name="repositoryId">The repository of the work item it concerns; null for a request that has none.</param>
    /// <param name="workItemTitle">The current title of that work item; null when it has none or could not be read.</param>
    public static object Of(Request r, RequesterInfo? requester = null, object? details = null, bool includeDocument = false, Guid? repositoryId = null, string? workItemTitle = null, Guid? unconfirmedRepositoryId = null) => new
    {
        id = r.Id,
        kind = r.Kind,
        workItemId = r.WorkItemId,
        repositoryId,
        unconfirmedRepositoryId,
        workItemTitle,
        requester = new
        {
            kind = r.RequesterKind,
            id = r.RequesterId,
            detail = r.RequesterDetail,
            workItemId = requester?.WorkItemId,
            runNodeId = r.RunNodeId,
            chatReplySequence = r.ChatReplySequence,
            ownerName = requester?.OwnerName,
            grantName = requester?.GrantName,
            linkable = requester?.Linkable ?? false,
            onAnotherServer = requester?.OnAnotherServer ?? false,
        },
        payload = ParsePayload(r, includeDocument),
        approvedPayload = r.ApprovedPayload is null ? null : Parse(r.ApprovedPayload),
        snapshot = r.Snapshot is null ? null : Parse(r.Snapshot),
        details,
        state = r.State,
        superseded = r.State == RequestStates.Stale && r.Reason == Request.SupersededReason,
        decidedBy = r.DecidedBy is null ? null : new { kind = r.DecidedByKind, name = r.DecidedBy },
        decidedAt = r.DecidedAt,
        reason = r.Reason,
        outcome = r.Outcome,
        failureMessage = r.FailureMessage,
        createdAt = r.CreatedAt,
    };

    private static JsonElement? ParsePayload(Request r, bool includeDocument)
    {
        if (includeDocument || r.Kind != RequestKinds.LoopTemplate)
            return Parse(r.Payload);

        try
        {
            var payload = JsonNode.Parse(r.Payload)!.AsObject();
            payload.Remove("document");
            return JsonSerializer.SerializeToElement(payload);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>One row that does not parse shows as null instead of failing the whole list.</summary>
    private static JsonElement? Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>The optional reason a person gives for rejecting a request.</summary>
public sealed class RejectRequestRequest
{
    [System.ComponentModel.DataAnnotations.StringLength(Request.MaxReasonLength)]
    public string? Reason { get; set; }
}

/// <summary>What a person may change before approving a request to open a pull request; a field left out keeps the request's.</summary>
public sealed class ApproveRequestRequest
{
    public string? Title { get; set; }

    public string? Description { get; set; }
}
