using System.Text.Json;
using System.Text.Json.Serialization;

namespace ILD.WorkItemServer.Domain;

/// <summary>What a work item permission lets Ild do without a human: Ask waits for approval, Allow does not (ADR-0047).</summary>
[JsonConverter(typeof(WorkItemPermissionStateConverter))]
public enum WorkItemPermissionState
{
    Ask = 0,
    Allow = 1,
}

/// <summary>Writes the state as <c>"ask"</c> or <c>"allow"</c> and refuses numbers and any other word.</summary>
public sealed class WorkItemPermissionStateConverter : JsonStringEnumConverter<WorkItemPermissionState>
{
    public WorkItemPermissionStateConverter() : base(JsonNamingPolicy.CamelCase, allowIntegerValues: false) { }
}
