using System.Text.Json;
using System.Text.Json.Serialization;

namespace ILD.Data.Enums;

/// <summary>
/// Whether an act on a work item needs a person's approval (ADR-0047). Stored and sent as
/// the strings <c>"ask"</c> and <c>"allow"</c>.
/// </summary>
[JsonConverter(typeof(WorkItemPermissionStateConverter))]
public enum WorkItemPermissionState
{
    Ask = 0,
    Allow = 1,
}

public sealed class WorkItemPermissionStateConverter : JsonStringEnumConverter<WorkItemPermissionState>
{
    public WorkItemPermissionStateConverter() : base(JsonNamingPolicy.CamelCase, allowIntegerValues: false) { }
}
