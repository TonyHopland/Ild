using System.Text.Json;
using ILD.Data.Entities;

namespace ILD.Api.Contracts;

/// <summary>A request as the operator API and the agent read routes show it.</summary>
public static class RequestView
{
    public static object Of(Request r) => new
    {
        id = r.Id,
        kind = r.Kind,
        workItemId = r.WorkItemId,
        requester = new { kind = r.RequesterKind, id = r.RequesterId, detail = r.RequesterDetail },
        payload = ParsePayload(r.Payload),
        state = r.State,
        superseded = r.State == RequestStates.Stale && r.Reason == Request.SupersededReason,
        decidedBy = r.DecidedBy is null ? null : new { kind = r.DecidedByKind, name = r.DecidedBy },
        decidedAt = r.DecidedAt,
        reason = r.Reason,
        outcome = r.Outcome,
        failureMessage = r.FailureMessage,
        createdAt = r.CreatedAt,
    };

    private static JsonElement ParsePayload(string payload)
    {
        using var document = JsonDocument.Parse(payload);
        return document.RootElement.Clone();
    }
}

/// <summary>The optional reason a person gives for rejecting a request.</summary>
public sealed class RejectRequestRequest
{
    [System.ComponentModel.DataAnnotations.StringLength(Request.MaxReasonLength)]
    public string? Reason { get; set; }
}
